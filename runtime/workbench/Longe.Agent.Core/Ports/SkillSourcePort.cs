using System.Text.Json;
using System.Text.Json.Serialization;

namespace Longe.Agent.Core.Ports;

// D-88, R-4, R-6, R-13, R-14. Port 3: Skill Source Port.
// Skills describe working procedures only; they never grant tool/egress permissions or bypass confirmation cards.
// Submissions carrying stale catalog revisions or digests are deterministically rejected without losing drafts.

[JsonConverter(typeof(SkillTriggerModeJson))]
public enum SkillTriggerMode
{
    Manual = 0,
    AlwaysOn = 1
}

internal sealed class SkillTriggerModeJson() : JsonStringEnumConverter<SkillTriggerMode>(JsonNamingPolicy.CamelCase, allowIntegerValues: false);

public sealed record SkillPackageDescriptor(
    string Id,
    string Name,
    string Version,
    string Description,
    SkillTriggerMode TriggerMode,
    string Content,
    string ContentSha256,
    int ByteLength);

public sealed record SkillCatalogSnapshot(
    long Revision,
    string Digest,
    IReadOnlyList<SkillPackageDescriptor> Skills);

public sealed record SkillSelectionValidationResult(
    bool IsValid,
    IReadOnlyList<SkillPackageDescriptor> AlwaysOnSkills,
    IReadOnlyList<SkillPackageDescriptor> SelectedManualSkills,
    string? ErrorCode = null,
    string? ErrorMessage = null)
{
    public IReadOnlyList<SkillPackageDescriptor> AllActiveSkills =>
        [..AlwaysOnSkills, ..SelectedManualSkills];
}

/// <summary>
/// Port 3: Unified skill source abstraction (embedded desktop SKILL.md or versioned server catalog).
/// </summary>
public interface ISkillSourcePort
{
    Task<SkillCatalogSnapshot> GetCatalogAsync(CancellationToken ct = default);

    /// <summary>
    /// Validates a submitted skill selection against the live catalog revision and digest (R-4)
    /// and enforces R-5/R-6/R-13/R-14 non-granting and integrity constraints.
    /// </summary>
    SkillSelectionValidationResult ValidateSelection(
        long submittedRevision,
        string? submittedDigest,
        IReadOnlyList<string> selectedSkillIds);
}

/// <summary>
/// Reusable R-4 / R-6 / R-13 / R-14 skill catalog digest and selection validation helpers.
/// </summary>
public static class SkillCatalogValidator
{
    public static string ComputeCatalogDigest(long revision, IReadOnlyList<SkillPackageDescriptor> skills) =>
        CoreDigest.ObjectSha256(
            new SkillCatalogDigestPayload(
                revision,
                skills.OrderBy(s => s.Id, StringComparer.Ordinal)
                    .Select(s => new SkillDigestItem(s.Id, s.Version, s.TriggerMode, s.ContentSha256))
                    .ToArray()),
            AgentCoreJsonContext.Strict.SkillCatalogDigestPayload);

    public static SkillSelectionValidationResult Validate(
        SkillCatalogSnapshot current,
        long submittedRevision,
        string? submittedDigest,
        IReadOnlyList<string> selectedSkillIds)
    {
        // R-4: Stale catalog revision or digest must be rejected cleanly so caller preserves user draft.
        if (submittedRevision != current.Revision)
        {
            return new SkillSelectionValidationResult(
                IsValid: false,
                AlwaysOnSkills: [],
                SelectedManualSkills: [],
                ErrorCode: "STALE_SKILL_CATALOG",
                ErrorMessage: $"技能目录修订已过期（提交 {submittedRevision}，当前 {current.Revision}）。");
        }

        if (submittedDigest is not null && !string.Equals(submittedDigest, current.Digest, StringComparison.Ordinal))
        {
            return new SkillSelectionValidationResult(
                IsValid: false,
                AlwaysOnSkills: [],
                SelectedManualSkills: [],
                ErrorCode: "STALE_SKILL_DIGEST",
                ErrorMessage: "技能目录摘要与当前版本不一致。");
        }

        var byId = new Dictionary<string, SkillPackageDescriptor>(StringComparer.Ordinal);
        var alwaysOn = new List<SkillPackageDescriptor>();
        foreach (var skill in current.Skills)
        {
            var actualSha = CoreDigest.Sha256Hex(skill.Content);
            var actualBytes = CoreDigest.Utf8ByteCount(skill.Content);
            if (!string.Equals(actualSha, skill.ContentSha256, StringComparison.Ordinal) ||
                actualBytes != skill.ByteLength)
            {
                return new SkillSelectionValidationResult(
                    IsValid: false,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: "SKILL_INTEGRITY_FAILED",
                    ErrorMessage: $"技能「{skill.Id}」内容摘要或字节数校验失败。");
            }

            if (!byId.TryAdd(skill.Id, skill))
            {
                return new SkillSelectionValidationResult(
                    IsValid: false,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: "DUPLICATE_SKILL_ID",
                    ErrorMessage: $"技能目录中存在重复标识：{skill.Id}。");
            }

            if (skill.TriggerMode == SkillTriggerMode.AlwaysOn)
                alwaysOn.Add(skill);
        }

        var selectedManual = new List<SkillPackageDescriptor>();
        var seenSelected = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in selectedSkillIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !byId.TryGetValue(id, out var found))
            {
                return new SkillSelectionValidationResult(
                    IsValid: false,
                    AlwaysOnSkills: [],
                    SelectedManualSkills: [],
                    ErrorCode: "UNKNOWN_OR_DISABLED_SKILL",
                    ErrorMessage: $"所选技能「{id}」不存在或已停用。");
            }

            if (!seenSelected.Add(id))
                continue;

            // Always-on skills are already attached automatically; manual selections resolve Manual skills.
            if (found.TriggerMode == SkillTriggerMode.Manual)
                selectedManual.Add(found);
        }

        return new SkillSelectionValidationResult(
            IsValid: true,
            AlwaysOnSkills: alwaysOn,
            SelectedManualSkills: selectedManual);
    }
}
