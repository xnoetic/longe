using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.Agent;
using Longe.Agent.Core.Team;
using Longe.Agent.Team;
using Longe.LocalStorage;

namespace Longe.Host.Team;

// R-9, R-10. Only an explicit private action can call RunAsync. Neither a feed event
// nor the TeamHostServer can reach it. The workbench owns and rechecks model lifetimes.
internal interface ITeamPrivateDesk
{
    TeamLocalModel[] Choices();
    Task<string> RunAsync(string choice, string input, bool organize, CancellationToken token);
}

internal sealed class TeamPrivateDesk(BuiltinServices services) : ITeamPrivateDesk
{
    public TeamLocalModel[] Choices()
    {
        var (desk, hold) = services.BorrowWorkbenchDesk();
        using (hold) return desk?.TeamLocalModels() ?? [];
    }

    public async Task<string> RunAsync(string choice, string input, bool organize, CancellationToken token)
    {
        var (desk, hold) = services.BorrowWorkbenchDesk();
        using (hold)
        {
            if (desk == null) throw new TeamProtocolException("MODEL_CHANGED", 403, "请重新选择本机模型。");
            return await desk.RunTeamPrivateAsync(choice, input, organize, token);
        }
    }
}

internal sealed record TeamSavedOrigin(string TeamHostUrl, string TeamName, string DisplayName);
internal sealed record TeamLocalStatus(string Context, bool Connected, TeamConnectionMetadata? Member,
    bool Hosting, bool CanHost, TeamSavedOrigin? Saved, TeamLocalModel[] Models);
internal sealed record TeamDecisionCancelled(bool Cancelled);
internal sealed record TeamLocalText(string Text);
internal sealed record TeamFailure(string Code, TeamSlotView? CurrentSlot);
internal sealed record TeamConnect(string Mode, string? Origin = null, string? Invite = null,
    string? DisplayName = null, string? TeamName = null);
internal sealed record TeamPreview(string? Model, string? Body, LocalSnippetSource[]? Snippets = null,
    string? SlotId = null, long? ExpectedSlotVersion = null, bool PublicMention = false);
internal sealed record TeamReview(string Id, string Body, MaterializationResult[] Sources,
    string? SlotId, long? ExpectedSlotVersion, bool PublicMention);
internal sealed record TeamPrivateTurn(string Choice, string Text, bool Organize = false,
    string? QuotedSlot = null, long? QuotedVersion = null);
internal sealed record TeamSnapshot(TeamFeedResponse Feed, TeamParticipationPolicyDto Policy,
    TeamCapabilitiesResponse Capabilities, TeamMemberView[] Members, TeamLocalModel[] Models);

// R-1, R-2, R-5, R-8. The profile owns at most one live team connection. Construction
// and status checks never start a listener, unlock a vault or contact a team endpoint.
internal sealed class TeamWorkspace(string home, ITeamPrivateDesk desk,
    Func<string, Func<bool>, TeamMemberClient>? factory = null, TimeProvider? time = null) : IAsyncDisposable
{
    private sealed record Pending(string Page, string Context, long Start, TeamReview Review,
        string? Model, LocalSnippetSource[] Sources);
    private readonly string hostFolder = Path.Combine(home, "team-host-v1");
    private readonly string memberFile = Path.Combine(home, "team-member-v1.json");
    private readonly TimeProvider clock = time ?? TimeProvider.System;
    private readonly SemaphoreSlim serial = new(1, 1);
    private readonly Dictionary<string, Pending> pending = new(StringComparer.Ordinal);
    private TeamHostStore? store;
    private TeamHostServer? server;
    private TeamMemberClient? client;
    private TeamConnectionMetadata? identity;
    private string context = Stamp();
    private string? selected;
    private IReadOnlyList<TeamSlotView> visible = [];
    private bool closed;
    private static string Stamp() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
    internal static string Page(HttpRequest request) => Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(request.Headers.Authorization.ToString())));

    private static TeamProtocolException Error(string code = "BAD_INPUT", int status = 400) =>
        new(code, status, "团队操作未通过校验。");

    private TeamConnectionMetadata? ReadMember()
    {
        if (!OwnerOnlyPath.ValidateFileIfExists(memberFile, false)) return null;
        var expected = OwnerOnlyPath.CaptureFile(memberFile, false);
        using var input = OwnerOnlyPath.OpenFile(memberFile, FileMode.Open, FileAccess.Read, FileShare.Read);
        OwnerOnlyPath.ValidateFile(input, expected);
        if (input.Length > 8192) throw Error("STORAGE", 503);
        return JsonSerializer.Deserialize(input, TeamFilesJson.Default.TeamConnectionMetadata) ?? throw Error("STORAGE", 503);
    }

    private async Task StoreMemberAsync(TeamConnectionMetadata meta)
    {
        // Public connection metadata only, never the invite or member token.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(meta, TeamFilesJson.Default.TeamConnectionMetadata);
        await AtomicFile.WriteAsync(memberFile, (stream, ct) => stream.WriteAsync(bytes, ct),
            AtomicFilePermissions.OwnerOnly, AtomicFileTargetExpectation.Missing, CancellationToken.None);
        OwnerOnlyPath.SyncDirectory(Path.GetDirectoryName(memberFile)!);
    }

    private bool Allowed(string? choice) => choice is { Length: 64 } && desk.Choices().Any(m => m.Choice == choice);
    private TeamMemberClient Connect(string origin) => factory == null
        ? new(origin, () => Allowed(selected)) : factory(origin, () => Allowed(selected));

    internal async Task<T> Locked<T>(Func<Task<T>> action, CancellationToken token)
    {
        await serial.WaitAsync(token);
        try
        {
            if (closed) throw Error("DISCONNECTED", 409);
            return await action();
        }
        catch (TeamProtocolException error) when (error.StatusCode == 401 || error.Code == "REVOKED")
        {
            // Do not leave cached quote authority or old confirmation receipts reachable in another page.
            if (identity != null) await CloseAsync();
            throw;
        }
        finally { selected = null; serial.Release(); }
    }

    internal object Status()
    {
        var known = identity == null ? ReadMember() : null;
        return new TeamLocalStatus(context, identity != null, identity, server != null,
            server != null || TeamHostStore.HasOwner(hostFolder),
            known == null ? null : new TeamSavedOrigin(known.TeamHostUrl, known.TeamName, known.DisplayName),
            identity == null ? [] : desk.Choices());
    }

    internal async Task<object> OpenAsync(string generation, TeamConnect input, CancellationToken token)
    {
        CheckContext(generation);
        if (client != null) throw Error("ALREADY_CONNECTED", 409);
        var saved = ReadMember();
        try
        {
            if (input.Mode is "create" or "host")
            {
                if (input.Mode == "create")
                {
                    TeamMemberClient.CheckName(input.DisplayName);
                    TeamMemberClient.CheckName(input.TeamName);
                }
                else if (!TeamHostStore.HasOwner(hostFolder)) throw Error();
                store = new TeamHostStore(hostFolder, input.TeamName?.Trim() ?? "团队空间");
                var owner = store.LocalOwner();
                if ((owner == null) != (input.Mode == "create")) throw Error("HOST_CHANGED", 409);
                server = new TeamHostServer(store, owner == null ? 0 : new Uri(owner.TeamHostUrl).Port);
                await server.StartAsync(token);
                var target = Connect(server.BaseUri.GetLeftPart(UriPartial.Authority));
                client = target;
                if (owner == null)
                    store.EnsureBootstrapOrganizer(input.DisplayName!, (member, secret) =>
                        target.RegisterOwner(store.TeamHostId, store.TeamName, member, secret), server.BaseUri.Port);
                identity = store.LocalOwner() ?? throw Error("STORAGE", 503);
            }
            else if (input.Mode == "join" && saved == null && input.Origin is { Length: > 0 and <= 512 })
            {
                client = Connect(input.Origin);
                var member = await client.RedeemInviteAsync(input.Invite ?? "", input.DisplayName ?? "", token);
                await StoreMemberAsync(member);
                identity = member;
            }
            else if (input.Mode == "resume" && saved != null)
            {
                client = Connect(saved.TeamHostUrl);
                identity = saved;
            }
            else throw Error();
            await SnapshotAsync(context, token);
            context = Stamp();
            return Status();
        }
        catch
        {
            await CloseAsync();
            throw;
        }
    }

    internal void CheckContext(string generation)
    {
        if (string.IsNullOrEmpty(generation) || generation != context) throw Error("TEAM_CHANGED", 409);
    }

    internal (TeamMemberClient Client, TeamConnectionMetadata Meta) Bound(string generation)
    {
        CheckContext(generation);
        return (client ?? throw Error("DISCONNECTED", 409), identity ?? throw Error("DISCONNECTED", 409));
    }

    internal async Task<TeamSnapshot> SnapshotAsync(string generation, CancellationToken token)
    {
        var (link, member) = Bound(generation);
        var feed = await link.GetFeedAsync(member, token);
        if (feed.TeamHostId != member.TeamHostId || feed.BaseScope != "team" || feed.ReverseRpcSupported ||
            feed.ProtocolDirection != "member_to_host_only" || feed.Slots == null || feed.Slots.Count > 100000 ||
            feed.Slots.Any(s => s == null || !TeamMemberClient.ValidId(s.SlotId) || s.CurrentVersion < 1 ||
                s.Snippets == null || s.Versions == null || s.Body == null) ||
            feed.Slots.Select(s => s.SlotId).Distinct(StringComparer.Ordinal).Count() != feed.Slots.Count)
            throw Error("BAD_RESPONSE", 502);
        var policy = await link.GetPolicyAsync(member, token);
        var capabilities = await link.GetCapabilitiesAsync(member, token);
        if (capabilities.MemberId != member.MemberId || capabilities.Role != member.Role)
            throw Error("REVOKED", 403);
        var members = member.Role == "organizer" ? await link.ListMembersAsync(member, token) : [];
        visible = feed.Slots;
        return new(feed, policy, capabilities, members, desk.Choices());
    }

    // R-9. Preparing/cancelling a review never performs network IO. Confirm accepts
    // only the single-use receipt; payload, model binding and version are immutable.
    internal TeamReview Prepare(string generation, string page, TeamPreview request)
    {
        var (_, member) = Bound(generation);
        var sources = request.Snippets ?? [];
        var text = (request.Body ?? "").Trim();
        if (text.Length > 32768 || sources.Length > 16 || text.Length == 0 && sources.Length == 0 ||
            sources.Any(s => s == null || s.ExcerptText is not { Length: > 0 and <= 8000 } ||
                s.DisplayTitle is not { Length: > 0 and <= 200 }) ||
            (request.SlotId == null) != (request.ExpectedSlotVersion == null))
            throw Error();
        if (request.SlotId != null && (sources.Length != 0 || !TeamMemberClient.ValidId(request.SlotId) ||
            request.ExpectedSlotVersion is null or < 1 || request.PublicMention)) throw Error();
        if ((request.Model != null && !Allowed(request.Model)) ||
            (request.Model == null && (sources.Length != 0 || request.SlotId != null || !request.PublicMention)) ||
            (request.PublicMention && !TeamHostPolicy.IsPublicQuestion(text)))
            throw Error("PUBLIC_MENTION_REQUIRED", 403);

        var sanitized = sources.Select(s => TeamSnippetMaterializer.Materialize(s, member.DisplayName)).ToArray();
        var excerpts = sanitized.Select(x => x.Snippet).ToArray();
        TeamOutboundGuard.EnsureSafeForTeam(text, excerpts);
        var valid = TeamSnippetMaterializer.ValidateSubmission(text,
            excerpts.Select(x => JsonSerializer.SerializeToElement(x, TeamJsonContext.Wire.MaterializedSnippet)).ToArray(), member.DisplayName);
        if (!valid.Ok) throw Error(valid.ErrorCode ?? "INVALID_REFERENCE");
        var sent = excerpts.Select(s => new LocalSnippetSource(s.DisplayTitle, s.ExcerptText)).ToArray();
        if (!sent.Select(s => TeamSnippetMaterializer.Materialize(s, member.DisplayName).Snippet).SequenceEqual(excerpts))
            throw Error("UNSANITIZED_SNIPPET");
        var review = new TeamReview(Stamp(), text, sanitized, request.SlotId, request.ExpectedSlotVersion, request.PublicMention);
        foreach (var (id, item) in pending.ToArray())
            if (item.Page == page || Expired(item)) pending.Remove(id);
        if (pending.Count >= 16) throw Error("BUSY", 429);
        pending.Add(review.Id, new(page, generation, clock.GetTimestamp(), review, request.Model, sent));
        return review;
    }

    private bool Expired(Pending item) => clock.GetElapsedTime(item.Start) >= TimeSpan.FromMinutes(2);

    internal async Task<object> DecideAsync(string generation, string page, string id, bool confirm,
        CancellationToken token)
    {
        var (link, member) = Bound(generation);
        if (id is not { Length: 48 } || !pending.TryGetValue(id, out var item) ||
            item.Page != page || item.Context != generation) throw Error("PREVIEW_EXPIRED", 409);
        pending.Remove(id);
        if (!confirm) return new TeamDecisionCancelled(true);
        if (Expired(item) || item.Model != null && !Allowed(item.Model)) throw Error("PREVIEW_EXPIRED", 409);
        selected = item.Model;
        var review = item.Review;
        if (review.SlotId != null)
            return await link.ReviseSlotAsync(member, review.SlotId, review.ExpectedSlotVersion!.Value,
                review.Body, item.Sources.Length == 0 ? null : item.Sources, true, token);
        return await link.SubmitAsync(member, review.Body, item.Sources, true, review.PublicMention,
            selected != null, token);
    }

    internal string Wrap(string generation, string slot, long version)
    {
        Bound(generation);
        var source = visible.SingleOrDefault(s => s.SlotId == slot && s.CurrentVersion == version)
            ?? throw Error("STALE_SLOT", 409);
        var text = string.Join("\n", source.Snippets.Select(s =>
            $"{s.SourceLabel}（未经主机核验） · {s.DisplayTitle}：{s.ExcerptText}").Prepend(source.Body));
        return TeamHostPolicy.WrapUntrustedTeamExcerpt(source.SlotId, source.LastEditorDisplayName, text);
    }

    internal async Task<object> RunAsync(string generation, TeamPrivateTurn turn, CancellationToken token)
    {
        var text = await Locked(() =>
        {
            Bound(generation);
            if (!Allowed(turn.Choice)) throw Error("MODEL_CHANGED", 403);
            if (string.IsNullOrWhiteSpace(turn.Text) || turn.Text.Length > 32768 ||
                (turn.QuotedSlot == null) != (turn.QuotedVersion == null)) throw Error();
            var value = turn.QuotedSlot == null ? turn.Text :
                Wrap(generation, turn.QuotedSlot, turn.QuotedVersion!.Value) + "\n" + turn.Text;
            return Task.FromResult(value);
        }, token);
        var response = await desk.RunAsync(turn.Choice, text, turn.Organize, token);
        return await Locked(() =>
        {
            Bound(generation);
            if (!Allowed(turn.Choice)) throw Error("MODEL_CHANGED", 403);
            return Task.FromResult(new TeamLocalText(response));
        }, token);
    }

    internal async Task<object> DisconnectAsync(string generation)
    {
        CheckContext(generation);
        await CloseAsync();
        return Status();
    }

    internal object ForgetMember(string generation)
    {
        CheckContext(generation);
        if (client != null) throw Error("ALREADY_CONNECTED", 409);
        var saved = ReadMember() ?? throw Error();
        using var link = Connect(saved.TeamHostUrl);
        var stamp = OwnerOnlyPath.CaptureFile(memberFile, false);
        link.Forget(saved);
        OwnerOnlyPath.ValidateFile(memberFile, stamp, false);
        File.Delete(memberFile);
        context = Stamp();
        return Status();
    }

    private async Task CloseAsync()
    {
        context = Stamp();
        selected = null;
        identity = null;
        visible = [];
        pending.Clear();
        client?.Dispose();
        client = null;
        try
        {
            if (server != null) await server.DisposeAsync();
        }
        finally
        {
            server = null;
            store?.Dispose();
            store = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await serial.WaitAsync();
        try { closed = true; await CloseAsync(); }
        finally { serial.Release(); }
    }
}
