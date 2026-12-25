using System.Text;
using System.Text.Json;
using Longe.LocalStorage;

namespace Longe.Agent;

internal sealed record SuggestionInput(string Action,string? Model=null,string? Destination=null,string? Grant=null);

// R-23, S-48. What the user confirmed, and nothing else: no key, no line and no reply.
// D-59. The owner identity is part of the consent, so a copied or rotated bundled store does not
// inherit a terminal completion grant from an earlier development signature.
internal sealed record SuggestionRecord(string Model,string Destination,string Connection,long Generation,string Package,string Owner="");

// R-23, S-48. Shell completion has its own consent, separate from every conversation. The record
// outlives a restart only for the same model, connection and workbench generation.
public sealed partial class AgentDesk
{
    internal const int MaxSuggestionLine=4000, MaxSuggestionTokens=48;
    private static readonly TimeSpan SuggestionBudget=TimeSpan.FromSeconds(4);
    private enum SuggestionConsentPhase { Off, Active, Revoked }
    private sealed record SuggestionGrant(string Id,RouteModel Model,string Destination);
    private readonly record struct SuggestionConsent(SuggestionConsentPhase Phase,SuggestionGrant? Grant=null)
    {
        internal static readonly SuggestionConsent Off=new(SuggestionConsentPhase.Off);
        internal static readonly SuggestionConsent Revoked=new(SuggestionConsentPhase.Revoked);
        internal static SuggestionConsent Active(SuggestionGrant grant)=>new(SuggestionConsentPhase.Active,grant);
        internal bool IsActive=>Phase==SuggestionConsentPhase.Active && Grant!=null;
    }
    private SuggestionConsent suggestionConsent=SuggestionConsent.Off;
    private string SuggestionFile=>Path.Combine(Wire.Absolute(binding.Store),"connection","shell-completion.json");

    private void RestoreSuggestions()
    {
        if (providers==null) return;
        try
        {
            if (LocalPathProbe.InspectKind(SuggestionFile)==null) return;
            suggestionConsent=SuggestionConsent.Revoked;
            var kept=JsonSerializer.Deserialize(Wire.Read(SuggestionFile,16*1024),AgentJsonContext.Strict.SuggestionRecord);
            if (kept!=null && kept.Owner==binding.Identity &&
                kept.Generation==binding.Generation && kept.Package==binding.PackageHash &&
                providers.Find(kept.Model) is RouteModel model && model.Profile.Destination==kept.Destination &&
                model.RouteFingerprint==kept.Connection)
            {
                model.Check("",null);
                suggestionConsent=SuggestionConsent.Active(new(Wire.Id(),model,kept.Destination));
                return;
            }
        }
        // An unreadable or outdated record means off. It never stops the workbench from opening.
        catch (Exception e) when (e is DeskError or JsonException or IOException or UnauthorizedAccessException or
            InvalidOperationException or ArgumentException) { }
        try { File.Delete(SuggestionFile); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // Any change to a provider is checked at once, also one that failed halfway. Changing it back
    // later does not bring the consent back.
    private object Rechecked(Func<object> change)
    {
        try { return change(); }
        finally { if (suggestionConsent.IsActive) Suggestion(new("state")); }
    }

    // Stop sending first. A record that cannot be removed is reported, not ignored.
    private void ForgetSuggestions(bool revoked=false)
    {
        suggestionConsent=revoked ? SuggestionConsent.Revoked : SuggestionConsent.Off;
        if (LocalPathProbe.InspectKind(SuggestionFile)!=null) File.Delete(SuggestionFile);
    }

    private object Suggestion(SuggestionInput input)
    {
        switch (input.Action)
        {
            case "offer":
                // Practice and metered acceptance routes never complete a shell line.
                return new SuggestionOfferView(AllModels().OfType<RouteModel>().Select(DescribeRouteModel).ToArray(),providers?.Default?.Id);
            case "enable":
            {
                if (Resolve(input.Model) is not RouteModel model) throw new DeskError("NO_ROUTE");
                // R-10. The user confirmed this exact destination. A changed one needs a new look.
                if (input.Destination!=model.Profile.Destination) throw new DeskError("STALE");
                model.Check("",null);
                OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(SuggestionFile)!);
                Wire.Write(SuggestionFile,JsonSerializer.SerializeToUtf8Bytes(new SuggestionRecord(model.Id,
                    model.Profile.Destination,model.RouteFingerprint,binding.Generation,binding.PackageHash,
                    binding.Identity),AgentJsonContext.Strict.SuggestionRecord));
                suggestionConsent=SuggestionConsent.Active(new(Wire.Id(),model,model.Profile.Destination));
                break;
            }
            case "disable":
                ForgetSuggestions(revoked:false);
                break;
            case "state":
                break;
            default: throw new DeskError("BAD_INPUT");
        }
        if (!suggestionConsent.IsActive)
            return suggestionConsent.Phase==SuggestionConsentPhase.Revoked
                ? new SuggestionDisabledView(false,"REVOKED") : new SuggestionDisabledView(false);
        var live=suggestionConsent.Grant!;
        try
        {
            if (Resolve(live.Model.Id) is not RouteModel) throw new DeskError("REVOKED");
            live.Model.Check("",null);
        }
        catch (DeskError)
        {
            ForgetSuggestions(revoked:true);
            return new SuggestionDisabledView(false,"REVOKED");
        }
        return new SuggestionEnabledView(true,live.Id,live.Model.Id,live.Model.Profile.Label,live.Destination);
    }

    private RouteModel Suggesting(string? grant)
    {
        if (closed || !suggestionConsent.IsActive || suggestionConsent.Grant!.Id!=grant) throw new DeskError("REVOKED");
        var live=suggestionConsent.Grant!;
        try
        {
            if (Resolve(live.Model.Id) is not RouteModel) throw new DeskError("REVOKED");
            live.Model.Check("",null);
        }
        catch (DeskError) { ForgetSuggestions(revoked:true); throw new DeskError("REVOKED"); }
        return live.Model;
    }

    /// <summary>One line in, at most one continuation out. The line is the only terminal content sent.</summary>
    public async Task<string?> SuggestAsync(string grant,string line,CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(line) || line.Length>MaxSuggestionLine || line.Any(char.IsControl)) return null;
        if (!binding.Space.AllowsAutomatic) return null; // Host R-27. Nobody pressed send.
        using var limit=CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(SuggestionBudget);
        Task<Completion>? pending=null;
        try
        {
            await binding.AtBoundary(()=>
            {
                lock (sync) pending=Suggesting(grant).SuggestAsync(grant,line,MaxSuggestionTokens,limit.Token);
            },limit.Token).ConfigureAwait(false);
            var reply=await pending!.ConfigureAwait(false);
            // A provider edited, a key replaced or a switch turned off while waiting voids the reply.
            lock (sync) Suggesting(grant);
            return reply.Calls.Length==0 ? ShellContinuation.From(line,reply.Text) : null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new DeskError("TIMEOUT"); }
        catch (ModelError e) when (e.Code=="EMPTY_RESPONSE") { return null; }
        catch (ModelError e) { throw new DeskError(e.Code); }
    }
}

/// <summary>
/// S-47/S-48. Clean a model reply into the text after the cursor. Ported from longe-legacy 7d9f6a6
/// src/Longe.Terminal.Autosuggest.Llm/SuggestionText.cs. Not idempotent: apply it exactly once.
/// </summary>
internal static class ShellContinuation
{
    internal static string Prompt(string line)=>
        "Complete this shell command. Output ONLY the missing continuation (what comes after the cursor), "+
        "as a single line, with no newline, no quotation marks, and no explanation. "+
        "If no sensible continuation exists, output nothing.\n$ "+line;

    internal static string? From(string line,string? candidate)
    {
        if (candidate==null) return null;
        var kept=new StringBuilder(candidate.Length);
        for (var i=0;i<candidate.Length;)
        {
            var c=candidate[i];
            if (c=='\x1b' && i+1<candidate.Length && candidate[i+1]=='[')
            {
                for (i+=2;i<candidate.Length && candidate[i] is <'\x40' or >'\x7e';) i++;
                i=Math.Min(i+1,candidate.Length);
                continue;
            }
            if (c=='\x1b' && i+1<candidate.Length && candidate[i+1]==']')
            {
                for (i+=2;i<candidate.Length;i++)
                {
                    if (candidate[i]=='\a') { i++; break; }
                    if (candidate[i]=='\x1b' && i+1<candidate.Length && candidate[i+1]=='\\') { i+=2; break; }
                }
                i=Math.Min(i,candidate.Length);
                continue;
            }
            if (c is '\n' or '\r') break;
            if (!char.IsControl(c)) kept.Append(c);
            i++;
        }
        var text=kept.ToString().TrimEnd();
        var fence=text.IndexOf("<|",StringComparison.Ordinal);
        if (fence>=0) text=text[..fence].TrimEnd();
        if (text is [('"' or '\''),_,..] && text[^1]==text[0]) text=text[1..^1];
        // Drop the longest head that repeats the end of the typed line, never a part of it.
        for (var n=Math.Min(line.Length,text.Length);n>=1;n--)
            if (string.CompareOrdinal(line,line.Length-n,text,0,n)==0)
            {
                text=text[n..];
                break;
            }
        return text.Length is 0 or >1000 ? null : text;
    }
}
