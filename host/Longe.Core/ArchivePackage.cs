using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Longe.LocalStorage;
using Longe.PluginArtifacts;

namespace Longe.Core;

/// <summary>R-16. One dependency: the depended-on publisher's key fingerprint, its package ID and a
/// version range. It grants no access to the other application (D-52 first point).</summary>
public sealed record Dependency(string Publisher, string PackageId, string Versions)
{
    internal string Target => PackageId + "@" + Publisher;
}

// S-1/S-9, R-11. A local bundle carries its own application entry. The trusted key comes from the
// owner profile or the bundled catalogue. No key in the supplied file ever becomes a trust root.
public sealed record ApplicationManifest(string PackageId, string Name, string Version,
    string Kind, string Entry, string Contract, string[] Capabilities,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dependency[]? Dependencies = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Experimental = null,
    // R-29. Interfaces opened to others, interfaces wanted, and the opened ones that take over.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProvidedInterface[]? Provides = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConsumedInterface[]? Consumes = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Supersedes = null,
    // R-37. Its own background program. Only applications that come with Longe may bring one.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkerDeclaration? Worker = null,
    // R-77. Declared outbound network destinations proxied by Longe Host.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NetworkDestination[]? Network = null,
    // R-82, D-118, D-119. Declared remote account slots bound to network destinations.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AccountSlot[]? Accounts = null);

/// <summary>What the folder or archive bytes say, before any signature: the facts R-11 needs apart
/// from the envelope and the signer, and the parsed application when its fields are well formed.</summary>
internal sealed record Examined(PackageFacts Facts, ApplicationManifest? Application,
    PluginArtifactDigests? Archive, string? Html);

public sealed partial class VerifiedPackage
{
    // R-11, D-69. The page may be larger than the archive that carries it: text compresses, and the archive
    // is what the install request and the registry have to hold.
    public const int MaxPayload = 1024 * 1024;
    public const int MaxArchive = 512 * 1024;
    private const int MaxManifestBytes = 16 * 1024;
    public const string LocalPublisher = "本机开发者";
    public const string TrustFile = "author.spki";
    public ApplicationManifest? Application { get; }
    public string KeyFingerprint { get; }

    // R-11. The only top-level fields. Names are exact and case-sensitive.
    private static readonly HashSet<string> Fields =
        ["packageId", "name", "version", "kind", "entry", "contract", "capabilities", "dependencies", "experimental",
         "provides", "consumes", "supersedes", "worker", "network", "accounts"];
    private static readonly string[] RequiredFields =
        ["packageId", "name", "version", "kind", "entry", "contract", "capabilities"];

    private VerifiedPackage(SignedBundle bundle, ApplicationManifest app, PluginArtifactDigests digests,
        string fingerprint, AdmissionFacts facts, Contract contract, Signer signer)
        : this(bundle,app.PackageId + "@" + fingerprint,fingerprint,app.Version,digests.ArtifactDigest,
            digests.Snapshot.ReadText(app.Entry),facts,contract,
            (app.Dependencies ?? []).Select(d => new Requirement(d.Target,VersionRange.ParseDependency(d.Versions)!.Value)).ToArray(),
            app.Experimental ?? [],signer)
    {
        Application = app;
    }

    /// <summary>R-11 for the bundled catalogue: signed by the key it ships with, nothing relaxed.</summary>
    public static VerifiedPackage Inspect(SignedBundle? bundle, byte[] trustedKey) =>
        Inspect(bundle,trustedKey,Signer.Bundled,HostFacts.Closed);

    // R-11. This format admits neither native assemblies nor host scripts. A worker (R-37) is only named here. Browser markup is returned
    // only through an owner-authorized open call and runs in an opaque, sandboxed frame. The envelope and
    // the signature come first; an untrusted package is never parsed further. Every later check is the
    // single decision in Admission.Inspect.
    public static VerifiedPackage Inspect(SignedBundle? bundle, byte[] trustedKey, Signer signer, HostFacts host)
    {
        if (bundle == null || bundle.Archive is not { Length: > 0 and <= 720000 } ||
            bundle.Signature is not { Length: 88 } || bundle.Manifest is not { Length: > 0 and <= MaxManifestBytes } ||
            bundle.Runtime != "" || bundle.Html != "")
            throw Refusal(host,Admission.Inspect(host,Unparsed(false,Signer.Unknown)),null);
        byte[] bytes;
        bool signed;
        try
        {
            bytes = Convert.FromBase64String(bundle.Archive);
            var signature = Convert.FromBase64String(bundle.Signature);
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(trustedKey,out var read);
            signed = bytes.Length <= MaxArchive && signature.Length == 64 && read == trustedKey.Length &&
                key.KeySize == 256 && Convert.ToBase64String(bytes) == bundle.Archive &&
                Convert.ToBase64String(signature) == bundle.Signature &&
                key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(trustedKey) &&
                key.VerifyData(bytes,signature,HashAlgorithmName.SHA256,DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception error) when (error is FormatException or CryptographicException or ArgumentException)
        {
            signed = false;
            bytes = [];
        }
        var who = signed ? signer : Signer.Unknown;
        if (!Admission.Trusted(host,who))
            throw Refusal(host,Admission.Inspect(host,Unparsed(true,who)),null);

        var fingerprint = Hash(trustedKey);
        var examined = Examine(bytes,bundle.Manifest,fingerprint);
        var verdict = Admission.Inspect(host,examined.Facts with { Envelope = true, Signer = who });
        if (verdict.Accepted is not { } contract || examined.Application is not { } app || examined.Archive is not { } archive)
            throw Refusal(host,verdict,examined.Application);
        var facts = new AdmissionFacts(true,true,archive.ArtifactDigest == Hash(bytes),true);
        return new VerifiedPackage(bundle,app,archive,fingerprint,facts,contract,who);
    }

    // R-24. Packing decides on the folder before anything is signed: the same decision, with the
    // local development key as signer. `fingerprint` is that key's, or null before its first use.
    internal static (ApplicationManifest App, Contract Contract) CheckFolder(LocalContentSnapshot folder,
        string? fingerprint, HostFacts host, bool owner)
    {
        byte[] manifest;
        try { manifest = folder.ReadBytes(PluginArtifactArchive.ManifestPath); }
        catch (Exception error) when (error is FileNotFoundException or ArgumentException) { throw new HostError("BAD_PACKAGE",400); }
        byte[] archive;
        try { archive = PluginArtifactArchive.Encode(folder); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException) { throw new HostError("BAD_PACKAGE",400); }
        var text = Utf8(manifest);
        var examined = Examine(archive,text ?? "",fingerprint ?? "");
        var (signed,rejected) = Admission.Pack(host,owner,examined.Facts);
        if (signed is not { } contract || examined.Application is not { } app)
            throw rejected != null ? Refusal(host,rejected,examined.Application) : new HostError("DENIED",403);
        return (app,contract);
    }

    private static PackageFacts Unparsed(bool envelope, Signer signer) =>
        new(envelope,signer,[],false,false,"",[],[]);

    private static string? Utf8(byte[] bytes)
    {
        try { return new UTF8Encoding(false,true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    // R-6. The refusal itemizes what the UI and lg why explain. Never another application's facts.
    private static HostError Refusal(HostFacts host, AdmissionVerdict verdict, ApplicationManifest? app) =>
        verdict.Code switch
        {
            "UNSUPPORTED_DECLARATION" => new HostError(verdict.Code,400,verdict.Detail.ToArray()),
            "TERMINAL_TAKEOVER_FORBIDDEN" => new HostError(verdict.Code,409,verdict.Detail.ToArray()),
            "ACCOUNT_PROVIDER_APP_FORBIDDEN" => new HostError(verdict.Code,403),
            "GRAPHQL_MUTATION_FORBIDDEN" => new HostError(verdict.Code,400),
            "NETWORK_LOOPBACK_NOT_ALLOWED" => new HostError(verdict.Code,400,verdict.Detail.ToArray()),
            "INCOMPATIBLE" => new HostError(verdict.Code,400,new IncompatibleContractDetail(
                app?.Contract,
                host.Contracts.Select(c => c.Version.ToString()).ToArray())),
            _ => new HostError(verdict.Code,400)
        };

    // R-12. Declarations Longe does not take, read from the signed manifest whatever else it says.
    private static List<Declaration> Declarations(JsonElement root)
    {
        var found = new List<Declaration>();
        bool Has(string name) => root.EnumerateObject().Any(p => p.NameEquals(name));
        string? Text(string name) => root.EnumerateObject().Where(p => p.NameEquals(name))
            .Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault();
        if (Has("bundle") || Has("patches")) found.Add(Declaration.Patches);
        if (Has("replaces")) found.Add(Declaration.Replaces);
        if (Text("kind") == "assembly" || Has("catalog") ||
            Text("entry")?.EndsWith(".dll",StringComparison.OrdinalIgnoreCase) == true) found.Add(Declaration.Assembly);
        if (Has("sensorPresets")) found.Add(Declaration.Sensors);
        if (Has("blueprintTemplates")) found.Add(Declaration.Blueprints);
        if (Has("themes")) found.Add(Declaration.Themes);
        return found;
    }

    internal static bool PackageId(string? value) =>
        value is { Length: > 0 and <= 128 } && value.Split('.') is { Length: >= 2 } labels &&
        labels.All(l => l.Length > 0 && l[0] != '-' && l[^1] != '-' && l.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-'));

    private static bool LowerHex(string? value, int length) =>
        value is { } v && v.Length == length && v.All(char.IsAsciiHexDigitLower);

    private static bool Name(string? value) =>
        value is { Length: > 0 and <= 48 } && value.Trim() == value &&
        !value.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);

    // Type only. Which names are allowed is the capability and experimental decision (R-14, R-22).
    private static string[]? Strings(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array) return null;
        var items = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) return null;
            items.Add(item.GetString()!);
        }
        return items.ToArray();
    }

    // R-11, R-16, R-29, R-37. Exactly the known fields, each with its type. Unknown, repeated or mistyped is BAD_PACKAGE.
    private static ApplicationManifest? Strict(JsonElement root, string fingerprint)
    {
        var names = root.EnumerateObject().Select(p => p.Name).ToArray();
        if (names.Length != names.Distinct(StringComparer.Ordinal).Count() || !names.All(Fields.Contains) ||
            !RequiredFields.All(names.Contains)) return null;
        string? Text(string name) => root.GetProperty(name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
        var (packageId,name,version,kind,entry,contract) =
            (Text("packageId"),Text("name"),Text("version"),Text("kind"),Text("entry"),Text("contract"));
        if (!PackageId(packageId) || !Name(name) || Version3.Parse(version) == null || kind != "bundle" ||
            entry is not { Length: > 5 and <= 150 } || !entry.EndsWith(".html",StringComparison.Ordinal) ||
            contract == null || Strings(root.GetProperty("capabilities")) is not { } capabilities)
            return null;

        Dependency[]? dependencies = null;
        if (root.TryGetProperty("dependencies",out var list))
        {
            if (list.ValueKind != JsonValueKind.Array) return null;
            var parsed = new List<Dependency>();
            foreach (var item in list.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return null;
                var keys = item.EnumerateObject().Select(p => p.Name).ToArray();
                if (keys.Length != 3 || !keys.OrderBy(k => k,StringComparer.Ordinal)
                        .SequenceEqual(["packageId","publisher","versions"],StringComparer.Ordinal)) return null;
                string? Field(string key) => item.GetProperty(key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
                var dependency = new Dependency(Field("publisher")!,Field("packageId")!,Field("versions")!);
                if (!LowerHex(dependency.Publisher,64) || !PackageId(dependency.PackageId) ||
                    VersionRange.ParseDependency(dependency.Versions) == null ||
                    dependency.Publisher == fingerprint && dependency.PackageId == packageId ||
                    parsed.Any(p => p.Target == dependency.Target)) return null;
                parsed.Add(dependency);
            }
            dependencies = parsed.ToArray();
        }
        string[]? experimental = null;
        if (root.TryGetProperty("experimental",out var trial))
        {
            experimental = Strings(trial);
            if (experimental == null) return null;
        }
        // R-29. Structure, scope and one-or-many here; the interface names in Admission.Formed.
        ProvidedInterface[]? provides = null;
        if (root.TryGetProperty("provides",out var open) && (provides = Interfaces.Provides(open)) == null) return null;
        ConsumedInterface[]? consumes = null;
        if (root.TryGetProperty("consumes",out var wanted) && (consumes = Interfaces.Consumes(wanted)) == null) return null;
        string[]? supersedes = null;
        if (root.TryGetProperty("supersedes",out var taking) && (supersedes = Interfaces.Supersedes(taking)) == null) return null;
        WorkerDeclaration? worker = null;
        if (root.TryGetProperty("worker",out var brings) && (worker = Interfaces.Worker(brings)) == null) return null;
        // R-77, R-95. Strict structure for declared network destinations (including optional requiresConfirmation
        // and confirmNotice); semantic rules checked by Admission/AppNetworkPolicy.
        NetworkDestination[]? network = null;
        if (root.TryGetProperty("network", out var netElem))
        {
            if (netElem.ValueKind != JsonValueKind.Array) return null;
            var allowedNetKeys = new HashSet<string>(["id", "origin", "paths", "methods", "requiresConfirmation", "confirmNotice", "queries"], StringComparer.Ordinal);
            var requiredNetKeys = new[] { "id", "origin", "paths", "methods" };
            var parsedNet = new List<NetworkDestination>();
            foreach (var item in netElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return null;
                var keys = item.EnumerateObject().Select(p => p.Name).ToArray();
                if (keys.Length != keys.Distinct(StringComparer.Ordinal).Count() ||
                    !keys.All(allowedNetKeys.Contains) ||
                    !requiredNetKeys.All(keys.Contains)) return null;
                string? Field(string key) => item.GetProperty(key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
                var id = Field("id");
                var origin = Field("origin");
                var paths = Strings(item.GetProperty("paths"));
                var methods = Strings(item.GetProperty("methods"));
                if (id == null || origin == null || paths == null || methods == null) return null;

                ConfirmRule[]? reqConfirm = null;
                if (item.TryGetProperty("requiresConfirmation", out var rcElem) && rcElem.ValueKind != JsonValueKind.Null)
                {
                    if (rcElem.ValueKind != JsonValueKind.Array) return null;
                    var parsedRules = new List<ConfirmRule>();
                    foreach (var ruleEl in rcElem.EnumerateArray())
                    {
                        if (ruleEl.ValueKind != JsonValueKind.Object) return null;
                        var rKeys = ruleEl.EnumerateObject().Select(p => p.Name).ToArray();
                        if (rKeys.Length != 2 || !rKeys.OrderBy(k => k, StringComparer.Ordinal)
                                .SequenceEqual(["methods", "path"], StringComparer.Ordinal)) return null;
                        var rPath = ruleEl.GetProperty("path") is { ValueKind: JsonValueKind.String } pv ? pv.GetString() : null;
                        var rMethods = Strings(ruleEl.GetProperty("methods"));
                        if (rPath == null || rMethods == null) return null;
                        parsedRules.Add(new ConfirmRule(rPath, rMethods));
                    }
                    reqConfirm = parsedRules.ToArray();
                }

                string[]? confirmNotice = null;
                if (item.TryGetProperty("confirmNotice", out var cnElem) && cnElem.ValueKind != JsonValueKind.Null)
                {
                    confirmNotice = Strings(cnElem);
                    if (confirmNotice == null) return null;
                }

                // R-113. Optional manifest-pinned read-only GraphQL query table.
                ManifestGraphQlQuery[]? queries = null;
                if (item.TryGetProperty("queries", out var qElem) && qElem.ValueKind != JsonValueKind.Null)
                {
                    if (qElem.ValueKind != JsonValueKind.Array) return null;
                    var parsedQueries = new List<ManifestGraphQlQuery>();
                    foreach (var qObj in qElem.EnumerateArray())
                    {
                        if (qObj.ValueKind != JsonValueKind.Object) return null;
                        var qKeys = qObj.EnumerateObject().Select(p => p.Name).ToArray();
                        if (qKeys.Length != 2 || !qKeys.OrderBy(k => k, StringComparer.Ordinal)
                                .SequenceEqual(["document", "id"], StringComparer.Ordinal)) return null;
                        var qId = qObj.GetProperty("id") is { ValueKind: JsonValueKind.String } idv ? idv.GetString() : null;
                        var qDoc = qObj.GetProperty("document") is { ValueKind: JsonValueKind.String } docv ? docv.GetString() : null;
                        if (qId == null || qDoc == null) return null;
                        parsedQueries.Add(new ManifestGraphQlQuery(qId, qDoc));
                    }
                    queries = parsedQueries.ToArray();
                }

                parsedNet.Add(new NetworkDestination(id, origin, paths, methods, reqConfirm, confirmNotice, queries));
            }
            network = parsedNet.ToArray();
        }
        // R-82, D-118, D-119. Strict structure for declared remote account slots; semantic rules checked by Admission/AppAccountPolicy.
        AccountSlot[]? accounts = null;
        if (root.TryGetProperty("accounts", out var accElem))
        {
            if (accElem.ValueKind != JsonValueKind.Array) return null;
            var allowedAccKeys = new HashSet<string>(["id", "issuer", "clientId", "destination", "audience", "scopes", "paths", "methods"], StringComparer.Ordinal);
            var requiredAccKeys = new[] { "id", "clientId", "destination", "scopes", "paths", "methods" };
            var parsedAcc = new List<AccountSlot>();
            foreach (var item in accElem.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) return null;
                var keys = item.EnumerateObject().Select(p => p.Name).ToArray();
                if (keys.Length != keys.Distinct(StringComparer.Ordinal).Count() ||
                    !keys.All(allowedAccKeys.Contains) ||
                    !requiredAccKeys.All(keys.Contains)) return null;
                string? ReqStr(string key) => item.GetProperty(key) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
                bool OptStr(string key, out string? val)
                {
                    val = null;
                    if (!item.TryGetProperty(key, out var prop)) return true;
                    if (prop.ValueKind != JsonValueKind.String) return false;
                    val = prop.GetString();
                    return val != null;
                }
                var id = ReqStr("id");
                var clientId = ReqStr("clientId");
                var destination = ReqStr("destination");
                if (!OptStr("issuer", out var issuer) || !OptStr("audience", out var audience)) return null;
                var scopes = Strings(item.GetProperty("scopes"));
                var paths = Strings(item.GetProperty("paths"));
                var methods = Strings(item.GetProperty("methods"));
                if (id == null || clientId == null || destination == null || scopes == null || paths == null || methods == null)
                    return null;
                parsedAcc.Add(new AccountSlot(id, issuer, clientId, destination, audience, scopes, paths, methods));
            }
            accounts = parsedAcc.ToArray();
        }
        return new ApplicationManifest(packageId!,name!,version!,kind,entry,contract,capabilities,dependencies,experimental,
            provides,consumes,supersedes,worker,network,accounts);
    }

    // R-11..R-16, R-22. Everything the bytes say, independent of who signed them. `outer` is the
    // unsigned copy of the manifest carried beside the archive; it must equal the signed one.
    private static Examined Examine(byte[] bytes, string outer, string fingerprint)
    {
        var failed = new Examined(Unparsed(true,Signer.Unknown) with { Fields = false },null,null,null);
        LocalContentSnapshot snapshot;
        byte[] manifest;
        JsonDocument document;
        try
        {
            snapshot = PluginArtifactArchive.Decode(bytes);
            manifest = snapshot.ReadBytes(PluginArtifactArchive.ManifestPath);
            if (manifest.Length is 0 or > MaxManifestBytes) return failed;
            document = JsonDocument.Parse(manifest,new JsonDocumentOptions { MaxDepth = PluginArtifactArchive.MaximumDepth });
        }
        catch (Exception error) when (error is InvalidDataException or FileNotFoundException or JsonException or
            ArgumentException or IOException)
        {
            return failed;
        }
        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return failed;
            var declarations = Declarations(root);
            var outdated = root.EnumerateObject().Any(p => p.NameEquals("api") || p.NameEquals("data"));
            var contract = root.EnumerateObject().Where(p => p.NameEquals("contract"))
                .Select(p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null).FirstOrDefault() ?? "";
            var app = declarations.Count == 0 && !outdated ? Strict(root,fingerprint) : null;
            PluginArtifactDigests? archive = null;
            string? html = null;
            if (app != null && Utf8(manifest) == outer)
            {
                try
                {
                    // Reuse legacy archive validation: bounded, canonical, no duplicate or unsafe paths,
                    // exact manifest identity. No extraction into an executable directory.
                    archive = PluginArtifactArchive.Inspect(bytes,app.PackageId,app.Version);
                    var frozen = archive.Snapshot;
                    html = frozen.Paths.Count == 2 && frozen.Paths.Contains(app.Entry,StringComparer.Ordinal) &&
                        frozen.TotalBytes <= MaxPayload && archive.Kind == app.Kind ? frozen.ReadText(app.Entry) : null;
                    if (string.IsNullOrWhiteSpace(html) || html.Contains('\0')) (archive,html) = (null,null);
                }
                catch (Exception error) when (error is InvalidDataException or ArgumentException or JsonException or
                    FileNotFoundException or DecoderFallbackException)
                {
                    archive = null;
                }
            }
            var fields = app != null && archive != null;
            return new Examined(new PackageFacts(true,Signer.Unknown,declarations,outdated,fields,contract,
                    app?.Capabilities ?? [],app?.Experimental ?? [])
                {
                    PackageId=app?.PackageId ?? "",
                    Provides=(app?.Provides ?? []).Select(x => x.Interface).ToArray(),
                    Consumes=(app?.Consumes ?? []).Select(x => x.Interface).ToArray(),
                    Supersedes=app?.Supersedes ?? [],
                    Worker=app?.Worker != null,
                    Network=app?.Network ?? [],
                    Accounts=AppAccountPolicy.NormalizeAll(app?.Network, app?.Accounts)
                },
                fields ? app : null,archive,html);
        }
    }

    /// <summary>R-15. The data version a recorded copy was installed with, read without trusting it:
    /// the contract's, or the former <c>data</c> field. Null when neither can be read.</summary>
    internal static int? DataVersion(SignedBundle? bundle, IReadOnlyList<Contract> contracts)
    {
        if (bundle?.Manifest is not { Length: > 0 and <= MaxManifestBytes } text) return null;
        try
        {
            using var document = JsonDocument.Parse(text,new JsonDocumentOptions { MaxDepth = PluginArtifactArchive.MaximumDepth });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty("contract",out var c) && c.ValueKind == JsonValueKind.String &&
                VersionRange.ParseContract(c.GetString()) is { } range && Admission.Select(contracts,range) is { } chosen)
                return chosen.Data;
            return root.TryGetProperty("data",out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetInt32(out var data) ?
                data : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>R-37. The program archive a recorded copy names, read without trusting it: it only decides what
    /// is not deleted yet.</summary>
    internal static string? ProgramDigest(SignedBundle? bundle)
    {
        if (bundle?.Manifest is not { Length: > 0 and <= MaxManifestBytes } text) return null;
        try
        {
            using var document = JsonDocument.Parse(text,new JsonDocumentOptions { MaxDepth = PluginArtifactArchive.MaximumDepth });
            return document.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("worker",out var worker) &&
                worker.ValueKind == JsonValueKind.Object && worker.TryGetProperty("digest",out var digest) &&
                digest.ValueKind == JsonValueKind.String && LowerHex(digest.GetString(),64) ? digest.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>R-11. A slot's package source: one trust root, the signer it stands for and this Longe's
    /// current facts. A copy that no longer passes is diagnosed with the reason it fails.</summary>
    public static PackageSource Local(string identity, byte[] key, Signer signer = Signer.Local,
        Func<HostFacts>? facts = null)
    {
        var trusted = key.ToArray();
        var current = facts ?? (() => HostFacts.Closed);
        VerifiedPackage? Check(SignedBundle? bundle, HostFacts host)
        {
            if (bundle == null) return null;
            try
            {
                var candidate = Inspect(bundle,trusted,signer,host);
                return candidate.Owner == identity ? candidate : null;
            }
            catch (HostError) { return null; }
        }
        return new PackageSource(identity,LocalPublisher,Hash(trusted),bundle => Check(bundle,current()))
        {
            Facts = current,
            Look = bundle => Check(bundle,current() with { Mode = true }),
            Diagnose = bundle =>
            {
                if (bundle == null) return "BAD_PACKAGE";
                try { return Inspect(bundle,trusted,signer,current()).Owner == identity ? null : "BAD_PACKAGE"; }
                catch (HostError error) { return error.Code; }
            }
        };
    }
}
