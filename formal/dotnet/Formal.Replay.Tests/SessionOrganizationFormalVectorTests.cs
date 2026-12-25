using System.Text.Json;
using Formal.Vectors;
using Longe.Agent;
using Xunit;

namespace Formal.Replay.Tests;

/// <summary>Workbench R-56, R-57, R-58 (D-106, #261). Replay Formal.SessionOrganization:
/// <c>canAdd</c>, <c>reference</c>, and <c>preferred</c> on SessionOrganizationRules, and
/// <c>flow</c> on the real on-disk SessionOrganization catalog engine.</summary>
public sealed class SessionOrganizationFormalVectorTests
{
    private const string FileName = "session-organization-vectors.json";

    public static IEnumerable<object[]> Cases() =>
        FormalVectors.All(FileName).Select(v => new object[] { v.Op, v.Name });

    [Theory]
    [MemberData(nameof(Cases))]
    public void MatchesLean(string op, string name)
    {
        var v = FormalVectors.Load(FileName, op).Single(x => x.Name == name);
        switch (op)
        {
            case "canAdd":
            {
                var anchored = v.GetNullableString("anchored");
                var hasBroken = v.GetBoolean("hasBroken");
                var cand = v.GetNullableString("candidate") ?? "";
                var ok = SessionOrganizationRules.TryAcceptWorkspace(anchored, hasBroken, cand, out var next);
                var actual = ok ? "allow:" + (next ?? "none") : "CROSS_PROJECT";
                Assert.Equal(v.GetString("expected"), actual);
                break;
            }
            case "reference":
            {
                var actual = SessionOrganizationRules.CanReference(
                    v.GetBoolean("srcTutorial"),
                    v.GetBoolean("curTutorial"),
                    v.GetBoolean("srcArchived"),
                    v.GetBoolean("srcReadOnly"),
                    v.GetBoolean("curArchived"),
                    v.GetBoolean("curReadOnly"),
                    v.GetNullableString("srcWorkspace") ?? "",
                    v.GetNullableString("curWorkspace") ?? "",
                    v.GetBoolean("sameGroup"),
                    v.GetBoolean("orgBroken"));
                Assert.Equal(v.Expected.GetBoolean(), actual);
                break;
            }
            case "preferred":
            {
                var prefTag = v.Get("preferredTagId").ValueKind == JsonValueKind.Null
                    ? null : TagHex(v.Get("preferredTagId").GetInt32());
                var cands = v.Get("candidates").EnumerateArray().Select(c =>
                    new PreferredCandidate(
                        SessionHex(c.GetProperty("id").GetInt32()),
                        c.GetProperty("archived").GetBoolean(),
                        c.GetProperty("broken").GetBoolean(),
                        c.GetProperty("busy").GetBoolean(),
                        c.GetProperty("pending").GetBoolean(),
                        DateTimeOffset.FromUnixTimeSeconds(c.GetProperty("updated").GetInt64()),
                        c.GetProperty("hasPreferredTag").GetBoolean(),
                        c.GetProperty("visible").GetBoolean())).ToList();
                var actual = SessionOrganizationRules.ResolvePreferredTarget(prefTag, cands);
                var expected = v.Expected.ValueKind == JsonValueKind.Null
                    ? null : SessionHex(v.Expected.GetInt32());
                Assert.Equal(expected, actual);
                break;
            }
            case "flow":
                ReplayFlow(v);
                break;
            default:
                throw new InvalidDataException("Case has no implementation replay: " + op);
        }
    }

    [Fact]
    public void EveryOpIsReplayed() =>
        Assert.Equal(
            new[] { "canAdd", "reference", "preferred", "flow" },
            FormalVectors.All(FileName).Select(v => v.Op).Distinct().ToArray());

    private static string SessionHex(int n) => $"1000000000000000000000000000{n:x4}";
    private static string GroupHex(int n) => $"2000000000000000000000000000{n:x4}";
    private static string TagHex(int n) => $"3000000000000000000000000000{n:x4}";
    private static int DecodeHexNum(string hex) => Convert.ToInt32(hex[^4..], 16);

    private static void ReplayFlow(FormalVector v)
    {
        var dir = Directory.CreateTempSubdirectory("longe-org-replay-").FullName;
        try
        {
            var org = new SessionOrganization(dir, () => { }, OpenStorage.Instance, TimeProvider.System);
            var sessions = new Dictionary<string, OrganizationSessionFact>(StringComparer.Ordinal);
            foreach (var item in v.Get("sessions").EnumerateArray())
            {
                var idNum = item.GetProperty("id").GetInt32();
                var sid = SessionHex(idNum);
                sessions[sid] = new OrganizationSessionFact(
                    sid,
                    item.GetProperty("workspace").ValueKind == JsonValueKind.Null ? "" : item.GetProperty("workspace").GetString()!,
                    item.GetProperty("archived").GetBoolean(),
                    item.GetProperty("tutorial").GetBoolean(),
                    item.GetProperty("broken").GetBoolean(),
                    item.GetProperty("blank").GetBoolean(),
                    Busy: false,
                    Pending: false,
                    Updated: DateTimeOffset.FromUnixTimeSeconds(idNum * 10L));
            }

            var actual = new List<string>();
            foreach (var ev in v.Get("events").EnumerateArray())
            {
                var rev = org.ReadSnapshot(sessions, persistReconcile: false).OrgRevision;
                var action = ev.GetProperty("do").GetString()!;
                try
                {
                    switch (action)
                    {
                        case "createTag":
                        {
                            var tid = ev.GetProperty("tagId").GetInt32();
                            org.CreateTag(rev, $"tag-{tid}", sessions, explicitId: TagHex(tid));
                            break;
                        }
                        case "deleteTag":
                        {
                            var tid = ev.GetProperty("tagId").GetInt32();
                            org.DeleteTag(rev, TagHex(tid), sessions);
                            break;
                        }
                        case "setSessionTags":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            var tids = ev.GetProperty("tags").EnumerateArray().Select(x => TagHex(x.GetInt32())).ToArray();
                            org.SetSessionTags(rev, sid, tids, sessions);
                            break;
                        }
                        case "setPendingIntent":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            var gid = ev.GetProperty("group").ValueKind == JsonValueKind.Null
                                ? null : GroupHex(ev.GetProperty("group").GetInt32());
                            var tids = ev.GetProperty("tags").EnumerateArray().Select(x => TagHex(x.GetInt32())).ToArray();
                            org.SetPendingIntent(rev, sid, gid, tids, sessions);
                            break;
                        }
                        case "createGroup":
                        {
                            var gid = ev.GetProperty("group").GetInt32();
                            var sids = ev.GetProperty("sessions").EnumerateArray().Select(x => SessionHex(x.GetInt32())).ToArray();
                            var pref = ev.GetProperty("preferredTag").ValueKind == JsonValueKind.Null
                                ? null : TagHex(ev.GetProperty("preferredTag").GetInt32());
                            org.CreateGroup(rev, $"group-{gid}", sids, pref, sessions, explicitGroupId: GroupHex(gid));
                            break;
                        }
                        case "addToGroup":
                        {
                            var gid = GroupHex(ev.GetProperty("group").GetInt32());
                            var sids = ev.GetProperty("sessions").EnumerateArray().Select(x => SessionHex(x.GetInt32())).ToArray();
                            org.AddToGroup(rev, gid, sids, sessions);
                            break;
                        }
                        case "removeFromGroup":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            org.RemoveFromGroup(rev, sid, sessions);
                            break;
                        }
                        case "disbandGroup":
                        {
                            var gid = GroupHex(ev.GetProperty("group").GetInt32());
                            org.DisbandGroup(rev, gid, sessions);
                            break;
                        }
                        case "setPreferredTag":
                        {
                            var gid = GroupHex(ev.GetProperty("group").GetInt32());
                            var tid = ev.GetProperty("tagId").ValueKind == JsonValueKind.Null
                                ? null : TagHex(ev.GetProperty("tagId").GetInt32());
                            org.SetPreferredTag(rev, gid, tid, sessions);
                            break;
                        }
                        case "linkProject":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            var ws = ev.GetProperty("workspace").GetString()!;
                            if (!sessions.TryGetValue(sid, out var cur) || cur.Tutorial || cur.Broken || cur.Workspace.Length > 0)
                                throw new DeskError("BAD_INPUT");
                            sessions[sid] = cur with { Workspace = ws };
                            org.SyncAfterLinkProject(sid, ws, sessions);
                            break;
                        }
                        case "linkProjectCrashBeforeOrg":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            var ws = ev.GetProperty("workspace").GetString()!;
                            if (!sessions.TryGetValue(sid, out var cur) || cur.Tutorial || cur.Broken || cur.Workspace.Length > 0)
                                throw new DeskError("BAD_INPUT");
                            sessions[sid] = cur with { Workspace = ws };
                            // Simulate crash after .events write, before organization-v1.json write.
                            break;
                        }
                        case "reconcile":
                        {
                            org.ReadSnapshot(sessions, persistReconcile: true);
                            break;
                        }
                        case "markBroken":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            sessions[sid] = sessions[sid] with { Broken = true };
                            break;
                        }
                        case "markCatalogBroken":
                        {
                            File.WriteAllText(org.FilePath, "{corrupt json");
                            break;
                        }
                        case "submitPromote":
                        {
                            var sid = SessionHex(ev.GetProperty("session").GetInt32());
                            if (!sessions.TryGetValue(sid, out var cur) || !cur.Blank || cur.Archived || cur.Broken || cur.Tutorial)
                                throw new DeskError("BAD_INPUT");
                            sessions[sid] = cur with { Blank = false };
                            org.PromotePendingIntentOnSubmit(sid, sessions);
                            break;
                        }
                        case "forkSession":
                        {
                            var parent = SessionHex(ev.GetProperty("parent").GetInt32());
                            var child = SessionHex(ev.GetProperty("child").GetInt32());
                            if (!sessions.TryGetValue(parent, out var ps) || ps.Archived || ps.Broken || ps.Tutorial || sessions.ContainsKey(child))
                                throw new DeskError("BAD_INPUT");
                            sessions[child] = new OrganizationSessionFact(
                                child, ps.Workspace, false, false, false, false, false, false, ps.Updated.AddSeconds(1));
                            org.SyncAfterFork(parent, child, sessions);
                            break;
                        }
                        default:
                            throw new InvalidDataException("Unknown flow action: " + action);
                    }
                    actual.Add("ok");
                }
                catch (DeskError ex)
                {
                    actual.Add(ex.Code);
                }
            }

            // Summarize final catalog state matching Lean's summaryOf
            var snap = org.ReadSnapshot(sessions, persistReconcile: false);
            var gParts = snap.Groups
                .OrderBy(g => DecodeHexNum(g.Id))
                .Select(g =>
                {
                    var gidNum = DecodeHexNum(g.Id);
                    var ms = snap.Memberships
                        .Where(kv => kv.Value == g.Id)
                        .Select(kv => DecodeHexNum(kv.Key))
                        .Order()
                        .Select(x => x.ToString());
                    var prefStr = g.PreferredTagId == null ? "-" : DecodeHexNum(g.PreferredTagId).ToString();
                    var anchorStr = string.IsNullOrEmpty(g.AnchoredWorkspace) ? "none" : g.AnchoredWorkspace;
                    return $"g{gidNum}:{anchorStr}:{prefStr}:[{string.Join(",", ms)}]";
                });
            var tParts = sessions.Keys
                .OrderBy(DecodeHexNum)
                .Select(sid =>
                {
                    if (!snap.SessionTags.TryGetValue(sid, out var ts) || ts.Length == 0) return null;
                    var nums = ts.Select(DecodeHexNum).Order().Select(x => x.ToString());
                    return $"s{DecodeHexNum(sid)}=[{string.Join(",", nums)}]";
                })
                .Where(x => x != null);
            var pParts = sessions.Keys
                .OrderBy(DecodeHexNum)
                .Select(sid =>
                {
                    if (!snap.PendingIntents.TryGetValue(sid, out var pi)) return null;
                    var nums = pi.TagIds.Select(DecodeHexNum).Order().Select(x => x.ToString());
                    return $"p{DecodeHexNum(sid)}->g{DecodeHexNum(pi.GroupId)}[{string.Join(",", nums)}]";
                })
                .Where(x => x != null);
            var brokenStr = snap.OrganizationBroken ? "true" : "false";
            actual.Add($"end:broken={brokenStr}|G={string.Join(";", gParts)}|T={string.Join(";", tParts)}|P={string.Join(";", pParts)}");

            var expected = v.Get("expected").EnumerateArray().Select(x => x.GetString()!).ToList();
            Assert.Equal(expected, actual);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
