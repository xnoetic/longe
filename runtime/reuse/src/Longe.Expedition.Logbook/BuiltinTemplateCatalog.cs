using System.Security.Cryptography;
using System.Text.Json;
using Longe.Expedition.Definitions;
using Longe.LocalStorage;

namespace Longe.Expedition.Logbook;

/// <summary>
/// 加载并校验内建官方模板清单（<c>blueprints/builtin/index.json</c>）以及经由
/// <see cref="IExpeditionTemplateSource"/> 注册的第三方扩展模板。
/// 任一官方文件 digest 与清单不一致或未通过封闭 schema 校验时立即 fail closed；
/// 第三方扩展模板源与单条目校验则按源与按条隔离，防止故障插件拖垮官方模板。
/// </summary>
internal sealed class BuiltinTemplateCatalog
{
    private const int MaxTemplateFileBytes = 256 * 1024;

    private readonly string _builtinDirectory;
    private readonly Func<IReadOnlyList<IExpeditionTemplateSource>> _sourcesAccessor;

    public BuiltinTemplateCatalog(
        ExpeditionLogbookOptions options,
        Func<IReadOnlyList<IExpeditionTemplateSource>>? sourcesAccessor = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _builtinDirectory = ResolveBuiltinDirectory(options.BuiltinTemplatesDirectory);
        _sourcesAccessor = sourcesAccessor ?? EmptySources;
    }

    public async ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> ListVerifiedTemplatesAsync(
        CancellationToken cancellation = default)
    {
        List<ExpeditionBlueprintTemplateEntry> results = [];
        HashSet<string> seenTemplateIds = new(StringComparer.Ordinal);

        foreach (ExpeditionBlueprintTemplateEntry builtin in await LoadAndVerifyBuiltinTemplatesAsync(cancellation).ConfigureAwait(false))
        {
            if (seenTemplateIds.Add(builtin.TemplateId))
            {
                results.Add(builtin);
            }
        }

        IReadOnlyList<IExpeditionTemplateSource> externalSources = _sourcesAccessor();
        foreach (IExpeditionTemplateSource source in externalSources)
        {
            cancellation.ThrowIfCancellationRequested();

            IReadOnlyList<ExpeditionBlueprintTemplateEntry> candidates;
            try
            {
                candidates = await source.GetTemplatesAsync(cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // 按第三方源隔离异常，不因某个插件故障而阻塞官方或其它健康模板。
                continue;
            }

            if (candidates is null)
            {
                continue;
            }

            foreach (ExpeditionBlueprintTemplateEntry entry in candidates)
            {
                try
                {
                    ValidateExternalEntry(entry);
                    if (seenTemplateIds.Add(entry.TemplateId))
                    {
                        results.Add(entry);
                    }
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // 跳过无效或重名冲突的第三方贡献条目，保障官方及剩余条目正常加载。
                }
            }
        }

        return results;
    }

    private async ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> LoadAndVerifyBuiltinTemplatesAsync(
        CancellationToken cancellation)
    {
        string canonicalDir;
        try
        {
            canonicalDir = LocalRealPath.CanonicalizeExisting(_builtinDirectory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalPathSecurityException or ArgumentException)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.TemplateDigestMismatch,
                $"Builtin template directory '{_builtinDirectory}' could not be resolved securely.",
                inner: ex);
        }

        byte[] indexBytes = await ReadBoundedBuiltinFileAsync(canonicalDir, "index.json", cancellation)
            .ConfigureAwait(false);

        BuiltinTemplateIndexManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize(
                indexBytes,
                ExpeditionJsonContext.Default.BuiltinTemplateIndexManifest);
        }
        catch (JsonException ex)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintInvalid,
                "Builtin template index JSON is malformed.",
                inner: ex);
        }

        if (manifest is null
            || manifest.Templates.Count == 0
            || !string.Equals(manifest.PackageId, "builtin", StringComparison.Ordinal))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintInvalid,
                "Builtin template index is empty or has invalid metadata.");
        }

        List<ExpeditionBlueprintTemplateEntry> entries = new(manifest.Templates.Count);
        foreach (BuiltinTemplateIndexItem item in manifest.Templates)
        {
            if (string.IsNullOrWhiteSpace(item.File)
                || string.IsNullOrWhiteSpace(item.TemplateId)
                || !IsSafeRelativePosixPath(item.File)
                || !IsHexSha256(item.Sha256))
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.TemplateDigestMismatch,
                    $"Builtin template manifest entry '{item.TemplateId}' has invalid metadata or digest.");
            }

            byte[] contentBytes = await ReadBoundedBuiltinFileAsync(canonicalDir, item.File, cancellation)
                .ConfigureAwait(false);
            string actualSha = Convert.ToHexStringLower(SHA256.HashData(contentBytes));
            if (!string.Equals(actualSha, item.Sha256, StringComparison.Ordinal))
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.TemplateDigestMismatch,
                    $"Digest mismatch for builtin template '{item.TemplateId}': expected '{item.Sha256}', actual '{actualSha}'.");
            }

            JsonDocument jsonDoc;
            try
            {
                jsonDoc = JsonDocument.Parse(contentBytes);
            }
            catch (JsonException ex)
            {
                throw new ExpeditionDomainException(
                    ExpeditionErrorCodes.BlueprintInvalid,
                    $"Builtin template '{item.TemplateId}' contains invalid JSON.",
                    inner: ex);
            }

            using (jsonDoc)
            {
                ExpeditionBlueprintValidationResult validation = BlueprintValidator.Validate(jsonDoc.RootElement);
                if (!validation.Ok)
                {
                    throw new ExpeditionDomainException(
                        ExpeditionErrorCodes.BlueprintInvalid,
                        $"Builtin template '{item.TemplateId}' failed closed schema validation.");
                }

                (ExpeditionBlueprintDocument doc, _) = BlueprintValidator.NormalizeAndHash(jsonDoc.RootElement);
                if (!string.Equals(doc.Id, item.TemplateId, StringComparison.Ordinal))
                {
                    throw new ExpeditionDomainException(
                        ExpeditionErrorCodes.BlueprintInvalid,
                        $"Builtin template id '{doc.Id}' does not match index templateId '{item.TemplateId}'.");
                }

                entries.Add(new ExpeditionBlueprintTemplateEntry(item.TemplateId, "builtin", actualSha, doc));
            }
        }

        return entries;
    }

    private static async ValueTask<byte[]> ReadBoundedBuiltinFileAsync(
        string canonicalDir,
        string relativePath,
        CancellationToken cancellation)
    {
        try
        {
            return await BoundedPathRead
                .ReadFileAsync(canonicalDir, relativePath, MaxTemplateFileBytes, cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or LocalPathSecurityException or ArgumentException)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.TemplateDigestMismatch,
                $"Builtin template file '{relativePath}' failed bounded realpath verification or exceeded size limit.",
                inner: ex);
        }
    }

    private static bool IsSafeRelativePosixPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)
            || path.StartsWith('/')
            || path.EndsWith('/')
            || path.Contains('\\')
            || path.Contains('\0'))
        {
            return false;
        }

        foreach (char ch in path)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        string[] segments = path.Split('/');
        foreach (string seg in segments)
        {
            if (seg.Length == 0 || seg is "." or "..")
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateExternalEntry(ExpeditionBlueprintTemplateEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (string.IsNullOrWhiteSpace(entry.TemplateId)
            || string.IsNullOrWhiteSpace(entry.PackageId)
            || !IsValidExternalSha256(entry.Sha256))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.TemplateDigestMismatch,
                $"External template '{entry.TemplateId}' from '{entry.PackageId}' lacks a valid sha256 digest.");
        }

        if (!string.Equals(entry.Document.Id, entry.TemplateId, StringComparison.Ordinal))
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintInvalid,
                $"External template document id '{entry.Document.Id}' does not match '{entry.TemplateId}'.");
        }

        ExpeditionBlueprintValidationResult validation = BlueprintValidator.ValidateDocument(entry.Document);
        if (!validation.Ok)
        {
            throw new ExpeditionDomainException(
                ExpeditionErrorCodes.BlueprintInvalid,
                $"External template '{entry.TemplateId}' from '{entry.PackageId}' failed blueprint schema validation.");
        }
    }

    private static bool IsValidExternalSha256(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        const string Prefix = "sha256:";
        string normalized = value.StartsWith(Prefix, StringComparison.Ordinal)
            ? value[Prefix.Length..]
            : value;
        return IsHexSha256(normalized);
    }

    private static bool IsHexSha256(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length != 64)
        {
            return false;
        }

        foreach (char ch in value)
        {
            if (!(ch is (>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    private static string ResolveBuiltinDirectory(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        string baseCandidate = Path.Combine(AppContext.BaseDirectory, "blueprints", "builtin");
        if (Directory.Exists(baseCandidate))
        {
            return baseCandidate;
        }

        string? asmDir = Path.GetDirectoryName(typeof(BuiltinTemplateCatalog).Assembly.Location);
        if (!string.IsNullOrEmpty(asmDir))
        {
            string asmCandidate = Path.Combine(asmDir, "blueprints", "builtin");
            if (Directory.Exists(asmCandidate))
            {
                return asmCandidate;
            }
        }

        return baseCandidate;
    }

    private static IReadOnlyList<IExpeditionTemplateSource> EmptySources()
        => Array.Empty<IExpeditionTemplateSource>();
}
