using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Worker.Auth;
using Longe.Worker.Policy;
using Longe.Worker.Sessions;
using Longe.Worker.Storage;

namespace Longe.Worker.ControlPlane;

// F-3, D-88, R-4 §3, R-5, R-6, S-8, A-8, A-9.
// Tenant-scoped unified Skills catalog supporting `manual` ('/' user-selected) and `always_on`
// (Profile-resident, client-visible) modes, atomic SKILL.md package validation (size <= 32 KiB,
// rejecting symlinks/special files/path traversal/missing SKILL.md), monotonic catalog revisions
// with rollback, profile fixed-header capacity impact checks, and strict non-granting semantics.

public sealed record SkillPackageFileEntry(
    string RelativePath,
    string? Content = null,
    int? ByteLength = null,
    bool IsSymlink = false,
    bool IsSpecialFile = false);

public sealed record ImportSkillRequest(
    string SkillId,
    string Name,
    string Version,
    string Description,
    SkillTriggerMode TriggerMode,
    string? Content = null,
    IReadOnlyList<SkillPackageFileEntry>? Files = null,
    string? DirectoryPath = null,
    bool Enabled = true);

public sealed record SetSkillEnabledRequest(bool Enabled);
public sealed record RollbackSkillCatalogRequest(long TargetRevision);

public sealed record SkillCatalogMutationResult(
    long Revision,
    string Digest,
    IReadOnlyList<WorkerSkillPackageRecord> Skills);

public sealed record DataPlaneSkillCatalogView(
    long Revision,
    string Digest,
    IReadOnlyList<SkillSummaryView> AlwaysOnSkills,
    IReadOnlyList<SkillSummaryView> ManualSkills);

public sealed record SkillSummaryView(
    string SkillId,
    string Name,
    string Version,
    string Description,
    SkillTriggerMode TriggerMode,
    string ContentSha256,
    int ByteLength);

public sealed record TurnSkillAdmissionOutcome(
    bool Accepted,
    int StatusCode,
    long CatalogRevision,
    string CatalogDigest,
    IReadOnlyList<SkillPackageDescriptor> AlwaysOnSkills,
    IReadOnlyList<SkillPackageDescriptor> SelectedManualSkills,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    public IReadOnlyList<SkillPackageDescriptor> AllActiveSkills => [..AlwaysOnSkills, ..SelectedManualSkills];
}

/// <summary>
/// Delegate checking whether updating a tenant's skill set would overflow any Agent Profile's fixed header (R-5).
/// </summary>
public delegate Task<ServiceOutcome<bool>> AlwaysOnSkillCapacityValidator(
    string tenantId,
    IReadOnlyList<WorkerSkillPackageRecord> proposedSkills,
    CancellationToken ct);

public sealed class WorkerSkillCatalogService(
    IWorkerStore store,
    TimeProvider? timeProvider = null)
{
    public const int MaxSkillBytes = 32 * 1024; // 32 KiB per skill (R-6)

    private readonly IWorkerStore store = store ?? throw new ArgumentNullException(nameof(store));
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private AlwaysOnSkillCapacityValidator? capacityValidator;

    internal void SetCapacityValidator(AlwaysOnSkillCapacityValidator validator) =>
        capacityValidator = validator ?? throw new ArgumentNullException(nameof(validator));

    public async Task<SkillCatalogSnapshot> GetActiveCatalogSnapshotAsync(string tenantId, CancellationToken ct = default)
    {
        var latest = await store.GetLatestSkillCatalogRevisionAsync(tenantId, ct).ConfigureAwait(false);
        var packages = await store.ListSkillPackagesAsync(tenantId, ct).ConfigureAwait(false);
        var enabled = packages
            .Where(p => p.Enabled)
            .OrderBy(p => p.SkillId, StringComparer.Ordinal)
            .Select(ToDescriptor)
            .ToArray();

        var revision = latest?.Revision ?? 0;
        var digest = latest?.Digest ?? SkillCatalogValidator.ComputeCatalogDigest(revision, enabled);
        return new SkillCatalogSnapshot(revision, digest, enabled);
    }

    public Task<IReadOnlyList<WorkerSkillPackageRecord>> ListAllPackagesAsync(string tenantId, CancellationToken ct = default) =>
        store.ListSkillPackagesAsync(tenantId, ct);

    public async Task<DataPlaneSkillCatalogView> GetDataPlaneCatalogViewAsync(
        string tenantId,
        IReadOnlyList<string>? profileAlwaysOnSkillIds = null,
        CancellationToken ct = default)
    {
        var snap = await GetActiveCatalogSnapshotAsync(tenantId, ct).ConfigureAwait(false);
        HashSet<string>? profileFilter = profileAlwaysOnSkillIds is { Count: > 0 }
            ? new HashSet<string>(profileAlwaysOnSkillIds, StringComparer.Ordinal)
            : null;

        var alwaysOn = snap.Skills
            .Where(s => s.TriggerMode == SkillTriggerMode.AlwaysOn && (profileFilter is null || profileFilter.Contains(s.Id)))
            .Select(ToSummary)
            .ToArray();
        var manual = snap.Skills
            .Where(s => s.TriggerMode == SkillTriggerMode.Manual)
            .Select(ToSummary)
            .ToArray();

        return new DataPlaneSkillCatalogView(snap.Revision, snap.Digest, alwaysOn, manual);
    }

    /// <summary>
    /// R-6, A-8, A-9: Atomically validates and imports/updates a `SKILL.md` package.
    /// Rejects missing SKILL.md, bad metadata, oversize > 32 KiB, symlinks, special files, path traversal,
    /// OR fixed-header overflow on any profile binding an `always_on` skill — leaving catalog revision untouched!
    /// </summary>
    public async Task<ServiceOutcome<SkillCatalogMutationResult>> ImportOrUpdateSkillAsync(
        string tenantId,
        ImportSkillRequest request,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var validated = ValidatePackage(request);
        if (!validated.Succeeded)
            return ServiceOutcome<SkillCatalogMutationResult>.Fail(validated.StatusCode, validated.ErrorCode!, validated.ErrorMessage!);

        var (skillMdContent, byteLen, sha256) = validated.Value;
        var existing = (await store.ListSkillPackagesAsync(tenantId, ct).ConfigureAwait(false)).ToList();
        var latest = await store.GetLatestSkillCatalogRevisionAsync(tenantId, ct).ConfigureAwait(false);
        var nextRev = (latest?.Revision ?? 0) + 1;
        var now = clock.GetUtcNow();

        var nextPkg = new WorkerSkillPackageRecord(
            TenantId: tenantId,
            SkillId: request.SkillId.Trim(),
            Name: request.Name.Trim(),
            Version: request.Version.Trim(),
            Description: request.Description.Trim(),
            TriggerMode: request.TriggerMode,
            Content: skillMdContent,
            ContentSha256: sha256,
            ByteLength: byteLen,
            Enabled: request.Enabled,
            Revision: nextRev,
            UpdatedAtUtc: now);

        var nextList = existing
            .Where(p => !string.Equals(p.SkillId, nextPkg.SkillId, StringComparison.Ordinal))
            .Append(nextPkg)
            .OrderBy(p => p.SkillId, StringComparer.Ordinal)
            .ToArray();

        // R-5 / A-7 / A-8: Updating an always_on skill re-runs fixed-header capacity check on all binding Profiles!
        if (nextPkg.TriggerMode == SkillTriggerMode.AlwaysOn && nextPkg.Enabled && capacityValidator is not null)
        {
            var capCheck = await capacityValidator(tenantId, nextList, ct).ConfigureAwait(false);
            if (!capCheck.Succeeded)
                return ServiceOutcome<SkillCatalogMutationResult>.Fail(capCheck.StatusCode, capCheck.ErrorCode!, capCheck.ErrorMessage!);
        }

        return await CommitCatalogRevisionAsync(tenantId, nextList, nextRev, actor, "skills.import", $"skill:{nextPkg.SkillId}", ct).ConfigureAwait(false);
    }

    public async Task<ServiceOutcome<SkillCatalogMutationResult>> SetSkillEnabledAsync(
        string tenantId,
        string skillId,
        bool enabled,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var existing = (await store.ListSkillPackagesAsync(tenantId, ct).ConfigureAwait(false)).ToList();
        var target = existing.FirstOrDefault(p => string.Equals(p.SkillId, skillId, StringComparison.Ordinal));
        if (target is null)
            return ServiceOutcome<SkillCatalogMutationResult>.Fail(StatusCodes.Status404NotFound, "SKILL_NOT_FOUND", $"技能 {skillId} 不存在。");

        var latest = await store.GetLatestSkillCatalogRevisionAsync(tenantId, ct).ConfigureAwait(false);
        var nextRev = (latest?.Revision ?? 0) + 1;
        var updated = target with { Enabled = enabled, Revision = nextRev, UpdatedAtUtc = clock.GetUtcNow() };
        var nextList = existing
            .Select(p => string.Equals(p.SkillId, skillId, StringComparison.Ordinal) ? updated : p)
            .OrderBy(p => p.SkillId, StringComparer.Ordinal)
            .ToArray();

        if (enabled && updated.TriggerMode == SkillTriggerMode.AlwaysOn && capacityValidator is not null)
        {
            var capCheck = await capacityValidator(tenantId, nextList, ct).ConfigureAwait(false);
            if (!capCheck.Succeeded)
                return ServiceOutcome<SkillCatalogMutationResult>.Fail(capCheck.StatusCode, capCheck.ErrorCode!, capCheck.ErrorMessage!);
        }

        return await CommitCatalogRevisionAsync(
            tenantId, nextList, nextRev, actor,
            enabled ? "skills.enable" : "skills.disable",
            $"skill:{skillId}",
            ct).ConfigureAwait(false);
    }

    public async Task<ServiceOutcome<SkillCatalogMutationResult>> RemoveSkillAsync(
        string tenantId,
        string skillId,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var existing = (await store.ListSkillPackagesAsync(tenantId, ct).ConfigureAwait(false)).ToList();
        if (!existing.Any(p => string.Equals(p.SkillId, skillId, StringComparison.Ordinal)))
            return ServiceOutcome<SkillCatalogMutationResult>.Fail(StatusCodes.Status404NotFound, "SKILL_NOT_FOUND", $"技能 {skillId} 不存在。");

        var latest = await store.GetLatestSkillCatalogRevisionAsync(tenantId, ct).ConfigureAwait(false);
        var nextRev = (latest?.Revision ?? 0) + 1;
        var nextList = existing
            .Where(p => !string.Equals(p.SkillId, skillId, StringComparison.Ordinal))
            .OrderBy(p => p.SkillId, StringComparer.Ordinal)
            .ToArray();

        return await CommitCatalogRevisionAsync(tenantId, nextList, nextRev, actor, "skills.remove", $"skill:{skillId}", ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R-4 §4: Rollback restores a previous catalog snapshot as a NEW strictly greater monotonic revision
    /// (never reuses invalidated revision numbers!).
    /// </summary>
    public async Task<ServiceOutcome<SkillCatalogMutationResult>> RollbackCatalogAsync(
        string tenantId,
        long targetRevision,
        AuthenticatedAdminPrincipal actor,
        CancellationToken ct = default)
    {
        var target = await store.GetSkillCatalogRevisionAsync(tenantId, targetRevision, ct).ConfigureAwait(false);
        if (target is null)
            return ServiceOutcome<SkillCatalogMutationResult>.Fail(StatusCodes.Status404NotFound, "CATALOG_REVISION_NOT_FOUND", $"技能目录修订 {targetRevision} 不存在。");

        var restored = JsonSerializer.Deserialize<WorkerSkillPackageRecord[]>(target.SnapshotJson, CoreDigest.Json) ?? [];
        var latest = await store.GetLatestSkillCatalogRevisionAsync(tenantId, ct).ConfigureAwait(false);
        var nextRev = (latest?.Revision ?? 0) + 1;
        var now = clock.GetUtcNow();
        var nextList = restored
            .Select(p => p with { Revision = nextRev, UpdatedAtUtc = now })
            .OrderBy(p => p.SkillId, StringComparer.Ordinal)
            .ToArray();

        if (nextList.Any(p => p.Enabled && p.TriggerMode == SkillTriggerMode.AlwaysOn) && capacityValidator is not null)
        {
            var capCheck = await capacityValidator(tenantId, nextList, ct).ConfigureAwait(false);
            if (!capCheck.Succeeded)
                return ServiceOutcome<SkillCatalogMutationResult>.Fail(capCheck.StatusCode, capCheck.ErrorCode!, capCheck.ErrorMessage!);
        }

        return await CommitCatalogRevisionAsync(
            tenantId, nextList, nextRev, actor,
            "skills.rollback",
            $"catalog:rev:{targetRevision}->rev:{nextRev}",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// R-4 §3, R-6, A-8: Validates turn submission's explicit skill selection &amp; catalog revision via
    /// <see cref="WorkerConfigPolicy.CheckSubmit"/> (1:1 with Lean). Stale revision or digest mismatch
    /// returns 409 while leaving the user's draft completely intact!
    /// </summary>
    public async Task<TurnSkillAdmissionOutcome> ValidateTurnSkillSelectionAsync(
        string tenantId,
        long? submittedCatalogRevision,
        string? submittedCatalogDigest,
        IReadOnlyList<string>? selectedManualSkillIds,
        IReadOnlyList<string>? profileAlwaysOnSkillIds,
        CancellationToken ct = default)
    {
        var snapshot = await GetActiveCatalogSnapshotAsync(tenantId, ct).ConfigureAwait(false);
        var hasExplicitSubmission = submittedCatalogRevision.HasValue ||
                                    !string.IsNullOrWhiteSpace(submittedCatalogDigest) ||
                                    (selectedManualSkillIds is { Count: > 0 });

        if (hasExplicitSubmission)
        {
            if (!submittedCatalogRevision.HasValue)
            {
                return new TurnSkillAdmissionOutcome(
                    Accepted: false,
                    StatusCode: StatusCodes.Status409Conflict,
                    CatalogRevision: snapshot.Revision,
                    CatalogDigest: snapshot.Digest,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: "STALE_SKILL_CATALOG",
                    ErrorMessage: "提交手工技能选择时必须携带当前 SkillCatalogRevision（R-4）。");
            }

            var digestMatch = submittedCatalogDigest is null ||
                              string.Equals(submittedCatalogDigest, snapshot.Digest, StringComparison.Ordinal);

            var submitDecision = WorkerConfigPolicy.CheckSubmit(
                submittedCatalogRevision.Value,
                snapshot.Revision,
                digestMatch);

            if (submitDecision == WorkerSubmitDecision.RejectStaleCatalog)
            {
                return new TurnSkillAdmissionOutcome(
                    Accepted: false,
                    StatusCode: StatusCodes.Status409Conflict,
                    CatalogRevision: snapshot.Revision,
                    CatalogDigest: snapshot.Digest,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: "STALE_SKILL_CATALOG",
                    ErrorMessage: $"技能目录修订已过期（提交 {submittedCatalogRevision.Value}，当前 {snapshot.Revision}），已原样保留草稿（R-4）。");
            }

            if (submitDecision == WorkerSubmitDecision.RejectDigestMismatch)
            {
                return new TurnSkillAdmissionOutcome(
                    Accepted: false,
                    StatusCode: StatusCodes.Status409Conflict,
                    CatalogRevision: snapshot.Revision,
                    CatalogDigest: snapshot.Digest,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: "STALE_SKILL_DIGEST",
                    ErrorMessage: "技能目录内容摘要与当前有效版本不一致，已原样保留草稿（R-4）。");
            }

            var validation = SkillCatalogValidator.Validate(
                snapshot,
                submittedCatalogRevision.Value,
                submittedCatalogDigest,
                selectedManualSkillIds ?? []);

            if (!validation.IsValid)
            {
                return new TurnSkillAdmissionOutcome(
                    Accepted: false,
                    StatusCode: StatusCodes.Status409Conflict,
                    CatalogRevision: snapshot.Revision,
                    CatalogDigest: snapshot.Digest,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: validation.ErrorCode ?? "STALE_SKILL_CATALOG",
                    ErrorMessage: validation.ErrorMessage ?? "技能校验失败，已原样保留草稿。");
            }

            var filteredAlwaysOn = FilterAlwaysOnForProfile(validation.AlwaysOnSkills, profileAlwaysOnSkillIds);
            return new TurnSkillAdmissionOutcome(
                Accepted: true,
                StatusCode: StatusCodes.Status200OK,
                CatalogRevision: snapshot.Revision,
                CatalogDigest: snapshot.Digest,
                AlwaysOnSkills: filteredAlwaysOn,
                SelectedManualSkills: validation.SelectedManualSkills);
        }

        // No explicit manual skill choice: automatically attach profile's resident always_on skills.
        var allAlwaysOn = snapshot.Skills.Where(s => s.TriggerMode == SkillTriggerMode.AlwaysOn).ToArray();
        var activeAlwaysOn = FilterAlwaysOnForProfile(allAlwaysOn, profileAlwaysOnSkillIds);
        return new TurnSkillAdmissionOutcome(
            Accepted: true,
            StatusCode: StatusCodes.Status200OK,
            CatalogRevision: snapshot.Revision,
            CatalogDigest: snapshot.Digest,
            AlwaysOnSkills: activeAlwaysOn,
            SelectedManualSkills: []);
    }

    public static ServiceOutcome<(string Content, int ByteLength, string Sha256)> ValidatePackage(ImportSkillRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SkillId) || request.SkillId.Length > 128 || request.SkillId.Any(char.IsControl))
            return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_METADATA", "技能标识不能为空或含控制字符。");
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128 || request.Name.Any(char.IsControl))
            return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_METADATA", "技能名称不能为空或含控制字符。");
        if (string.IsNullOrWhiteSpace(request.Version) || request.Version.Length > 64 || request.Version.Any(char.IsControl))
            return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_METADATA", "技能版本不能为空或含控制字符。");
        if (string.IsNullOrWhiteSpace(request.Description) || request.Description.Length > 1024)
            return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_METADATA", "技能说明不能为空或超过 1024 字符。");
        if (!Enum.IsDefined(request.TriggerMode))
            return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_METADATA", "技能触发模式非法（仅支持 manual 或 always_on）。");

        string? skillMdContent = null;
        var totalPackageBytes = 0;

        // Mode 1: On-disk package directory scan (never follows symlinks, rejects special files & traversal).
        if (!string.IsNullOrWhiteSpace(request.DirectoryPath))
        {
            var dirCheck = ScanAndValidateDirectory(request.DirectoryPath);
            if (!dirCheck.Succeeded || dirCheck.Value is null)
                return ServiceOutcome<(string, int, string)>.Fail(dirCheck.StatusCode, dirCheck.ErrorCode!, dirCheck.ErrorMessage!);

            skillMdContent = dirCheck.Value.Value.Content;
            totalPackageBytes = dirCheck.Value.Value.TotalBytes;
        }
        // Mode 2: Structured package file manifest (supports testing missing SKILL.md, symlinks, special files, traversal over HTTP).
        else if (request.Files is not null)
        {
            foreach (var file in request.Files)
            {
                if (file.IsSymlink)
                    return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "SKILL_SYMLINK_FORBIDDEN", $"技能包包含禁止的符号链接：{file.RelativePath}（R-6）。");
                if (file.IsSpecialFile)
                    return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "SKILL_SPECIAL_FILE_FORBIDDEN", $"技能包包含禁止的特殊文件：{file.RelativePath}（R-6）。");
                if (!IsSafeRelativePath(file.RelativePath))
                    return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "SKILL_PATH_TRAVERSAL_FORBIDDEN", $"技能包路径非法（禁止路径穿越或绝对路径）：{file.RelativePath}（R-6）。");

                var entryBytes = file.ByteLength ?? (file.Content is null ? 0 : CoreDigest.Utf8ByteCount(file.Content));
                if (entryBytes < 0)
                    return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_PACKAGE", "技能文件字节数非法。");
                totalPackageBytes += entryBytes;
                if (totalPackageBytes > MaxSkillBytes)
                    return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "SKILL_SIZE_EXCEEDED", $"技能包总大小 {totalPackageBytes} 字节超过单技能上限 {MaxSkillBytes} 字节（32 KiB，R-6）。");

                if (string.Equals(file.RelativePath.Trim(), "SKILL.md", StringComparison.Ordinal))
                    skillMdContent = file.Content;
            }

            if (string.IsNullOrWhiteSpace(skillMdContent))
                return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "MISSING_SKILL_MD", "技能包根目录缺少必填的 SKILL.md 文件（R-6）。");
        }
        // Mode 3: Direct SKILL.md content submission.
        else
        {
            if (string.IsNullOrWhiteSpace(request.Content))
                return ServiceOutcome<(string, int, string)>.Fail(StatusCodes.Status400BadRequest, "MISSING_SKILL_MD", "缺少 SKILL.md 技能正文内容（R-6）。");
            skillMdContent = request.Content;
            totalPackageBytes = CoreDigest.Utf8ByteCount(skillMdContent);
        }

        var contentBytes = CoreDigest.Utf8ByteCount(skillMdContent);
        if (contentBytes > MaxSkillBytes || totalPackageBytes > MaxSkillBytes)
        {
            var actual = Math.Max(contentBytes, totalPackageBytes);
            return ServiceOutcome<(string, int, string)>.Fail(
                StatusCodes.Status400BadRequest,
                "SKILL_SIZE_EXCEEDED",
                $"技能体量 {actual} 字节超过单技能上限 {MaxSkillBytes} 字节（32 KiB，R-6）。");
        }

        var sha = CoreDigest.Sha256Hex(skillMdContent);
        return ServiceOutcome<(string, int, string)>.Ok((skillMdContent, contentBytes, sha));
    }

    private static ServiceOutcome<(string Content, int TotalBytes)?> ScanAndValidateDirectory(string directoryPath)
    {
        var root = new DirectoryInfo(directoryPath);
        if (!root.Exists)
            return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "INVALID_SKILL_PACKAGE", "技能包目录不存在。");
        if (root.LinkTarget is not null || (root.Attributes & FileAttributes.ReparsePoint) != 0)
            return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "SKILL_SYMLINK_FORBIDDEN", "技能包根目录不允许为符号链接（R-6）。");

        var fullRoot = Path.GetFullPath(root.FullName);
        var queue = new Queue<DirectoryInfo>();
        queue.Enqueue(root);

        string? skillMdContent = null;
        var totalBytes = 0;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var entry in current.EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
            {
                if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "SKILL_SYMLINK_FORBIDDEN", $"技能包包含禁止的符号链接：{entry.Name}（R-6）。");

                var rel = Path.GetRelativePath(fullRoot, entry.FullName).Replace('\\', '/');
                if (!IsSafeRelativePath(rel))
                    return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "SKILL_PATH_TRAVERSAL_FORBIDDEN", $"技能包路径非法：{rel}（R-6）。");

                if (entry is DirectoryInfo subDir)
                {
                    queue.Enqueue(subDir);
                    continue;
                }

                if (entry is not FileInfo fileInfo)
                    return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "SKILL_SPECIAL_FILE_FORBIDDEN", $"技能包包含禁止的特殊文件：{rel}（R-6）。");

                if ((fileInfo.Attributes & (FileAttributes.Device | FileAttributes.Offline)) != 0)
                    return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "SKILL_SPECIAL_FILE_FORBIDDEN", $"技能包包含禁止的特殊文件：{rel}（R-6）。");

                if (fileInfo.Length > MaxSkillBytes || totalBytes + fileInfo.Length > MaxSkillBytes)
                    return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "SKILL_SIZE_EXCEEDED", $"技能包总大小超过单技能上限 {MaxSkillBytes} 字节（32 KiB，R-6）。");

                totalBytes += (int)fileInfo.Length;
                if (string.Equals(rel, "SKILL.md", StringComparison.Ordinal))
                    skillMdContent = File.ReadAllText(fileInfo.FullName, CoreDigest.Utf8);
            }
        }

        if (string.IsNullOrWhiteSpace(skillMdContent))
            return ServiceOutcome<(string, int)?>.Fail(StatusCodes.Status400BadRequest, "MISSING_SKILL_MD", "技能包根目录缺少必填的 SKILL.md 文件（R-6）。");

        return ServiceOutcome<(string, int)?>.Ok((skillMdContent, totalBytes));
    }

    private static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        if (path.Contains('\0') || path.StartsWith('/') || path.StartsWith('\\') || path.Contains(':'))
            return false;

        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.None);
        foreach (var seg in segments)
        {
            if (seg.Length == 0 || seg == "." || seg == "..")
                return false;
        }
        return true;
    }

    private async Task<ServiceOutcome<SkillCatalogMutationResult>> CommitCatalogRevisionAsync(
        string tenantId,
        IReadOnlyList<WorkerSkillPackageRecord> nextList,
        long nextRevision,
        AuthenticatedAdminPrincipal actor,
        string auditAction,
        string targetRef,
        CancellationToken ct)
    {
        var enabledDescriptors = nextList.Where(p => p.Enabled).Select(ToDescriptor).ToArray();
        var digest = SkillCatalogValidator.ComputeCatalogDigest(nextRevision, enabledDescriptors);
        var snapshotJson = JsonSerializer.Serialize(nextList, CoreDigest.Json);

        await store.ReplaceSkillsAndRecordRevisionAsync(tenantId, nextList, nextRevision, digest, snapshotJson, ct).ConfigureAwait(false);

        await store.AppendAuditLogAsync(new WorkerAuditLogRecord(
            AuditId: $"aud_{Guid.NewGuid():N}",
            TenantId: tenantId,
            ActorKind: actor.AdminKind == WorkerAdminKind.PlatformOps ? "platform_ops" : "tenant_admin",
            ActorId: actor.AdminId,
            Action: auditAction,
            TargetRef: targetRef,
            Outcome: "committed",
            DetailsJson: JsonSerializer.Serialize(new { revision = nextRevision, digest, totalSkills = nextList.Count, enabledSkills = enabledDescriptors.Length }, CoreDigest.Json),
            CreatedAtUtc: clock.GetUtcNow()), ct).ConfigureAwait(false);

        return ServiceOutcome<SkillCatalogMutationResult>.Ok(new SkillCatalogMutationResult(nextRevision, digest, nextList));
    }

    private static IReadOnlyList<SkillPackageDescriptor> FilterAlwaysOnForProfile(
        IReadOnlyList<SkillPackageDescriptor> allAlwaysOn,
        IReadOnlyList<string>? profileAlwaysOnSkillIds)
    {
        if (profileAlwaysOnSkillIds is null || profileAlwaysOnSkillIds.Count == 0)
            return allAlwaysOn;

        var allowed = new HashSet<string>(profileAlwaysOnSkillIds, StringComparer.Ordinal);
        return allAlwaysOn.Where(s => allowed.Contains(s.Id)).ToArray();
    }

    public static SkillPackageDescriptor ToDescriptor(WorkerSkillPackageRecord record) =>
        new(
            Id: record.SkillId,
            Name: record.Name,
            Version: record.Version,
            Description: record.Description,
            TriggerMode: record.TriggerMode,
            Content: record.Content,
            ContentSha256: record.ContentSha256,
            ByteLength: record.ByteLength);

    private static SkillSummaryView ToSummary(SkillPackageDescriptor s) =>
        new(s.Id, s.Name, s.Version, s.Description, s.TriggerMode, s.ContentSha256, s.ByteLength);
}
