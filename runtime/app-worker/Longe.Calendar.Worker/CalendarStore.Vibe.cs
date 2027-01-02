using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Calendar.Worker;

// D-138, Calendar R-7, R-8 §3, S-10, A-12.
// Private-directory persistence for Vibe Coding tracked people & GitHub account alias groups (`vibe-config.json`).
// Never merged into `journal.txt`, `reminders.txt`, `calendar.ics`, or `search_calendar_journal`.
internal sealed partial class CalendarStore
{
    private const int MaxVibePeople = 30;
    private const int MaxVibeLoginsPerPerson = 10;
    private const int MaxVibePersonNameChars = 40;
    private const int MaxVibePersonIdChars = 64;

    private static readonly Regex VibeGithubLoginPattern = new(@"^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,38})$", RegexOptions.Compiled);
    private static readonly Regex VibePersonIdPattern = new(@"^[a-zA-Z0-9_-]{1,64}$", RegexOptions.Compiled);

    internal sealed class VibeConfigDoc
    {
        public int Schema { get; set; } = 1;
        public string? DefaultPersonId { get; set; }
        public bool HideMerges { get; set; }
        public List<VibePersonDoc> People { get; set; } = [];
    }

    internal sealed class VibePersonDoc
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsSelf { get; set; }
        public List<string> Logins { get; set; } = [];
    }

    private VibeConfigDoc LoadVibeConfigForRead() =>
        File.Exists(vibeConfigPath) ? ReadJson<VibeConfigDoc>(vibeConfigPath) : new VibeConfigDoc();

    private void WriteVibeConfigAtomic(VibeConfigDoc doc) => WriteJsonAtomic(vibeConfigPath, doc);

    private async Task<JsonElement> GetVibeConfigAsync(CancellationToken stop)
    {
        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndexForRead();
            var config = LoadVibeConfigForRead();
            return ProjectVibeConfig(index.Revision, config);
        }
        finally { gate.Release(); }
    }

    private async Task<JsonElement> SaveVibeConfigAsync(JsonElement input, CancellationToken stop)
    {
        var expectedRev = OptionalLong(input, "revision");
        var hideMerges = OptionalBool(input, "hideMerges", false);
        var defaultPersonId = OptionalText(input, "defaultPersonId")?.Trim();
        if (string.IsNullOrEmpty(defaultPersonId)) defaultPersonId = null;

        if (input.ValueKind != JsonValueKind.Object ||
            !input.TryGetProperty("people", out var peopleEl) ||
            peopleEl.ValueKind != JsonValueKind.Array)
        {
            throw new Refusal("bad_input", "缺少人物列表。");
        }

        var people = new List<VibePersonDoc>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenLogins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var selfCount = 0;

        foreach (var item in peopleEl.EnumerateArray())
        {
            if (people.Count >= MaxVibePeople)
                throw new Refusal("limit_exceeded", $"追踪人物最多支持 {MaxVibePeople} 个。");
            if (item.ValueKind != JsonValueKind.Object)
                throw new Refusal("bad_input", "人物配置格式无效。");

            var rawId = OptionalText(item, "id")?.Trim();
            var id = string.IsNullOrEmpty(rawId) ? "p_" + Guid.NewGuid().ToString("N")[..8] : rawId;
            if (id.Length > MaxVibePersonIdChars || !VibePersonIdPattern.IsMatch(id))
                throw new Refusal("bad_input", "人物标识格式无效。");
            if (!seenIds.Add(id))
                throw new Refusal("duplicate_id", "存在重复的人物标识。");

            var name = (OptionalText(item, "name") ?? "").Trim();
            if (string.IsNullOrEmpty(name))
                throw new Refusal("bad_input", "人物名称不能为空。");
            if (name.Length > MaxVibePersonNameChars)
                throw new Refusal("bad_input", $"人物名称不能超过 {MaxVibePersonNameChars} 个字。");
            if (!seenNames.Add(name))
                throw new Refusal("duplicate_name", $"人物名称「{name}」已存在。");

            var isSelf = OptionalBool(item, "isSelf", false);
            if (isSelf)
            {
                selfCount++;
                if (selfCount > 1)
                    throw new Refusal("bad_input", "只能标记一个人物为本人。");
            }

            if (!item.TryGetProperty("logins", out var loginsEl) || loginsEl.ValueKind != JsonValueKind.Array)
                throw new Refusal("bad_input", $"人物「{name}」缺少 GitHub 账号列表。");

            var logins = new List<string>();
            var personSeenLogins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var loginEl in loginsEl.EnumerateArray())
            {
                if (loginEl.ValueKind != JsonValueKind.String)
                    throw new Refusal("bad_input", "GitHub 账号必须为文本。");
                var login = (loginEl.GetString() ?? "").Trim();
                if (!VibeGithubLoginPattern.IsMatch(login))
                    throw new Refusal("bad_input", $"GitHub 账号「{login}」格式无效。");
                if (!personSeenLogins.Add(login))
                    continue;
                if (logins.Count >= MaxVibeLoginsPerPerson)
                    throw new Refusal("limit_exceeded", $"单个人物最多绑定 {MaxVibeLoginsPerPerson} 个 GitHub 账号。");
                if (!seenLogins.Add(login))
                    throw new Refusal("duplicate_login", $"GitHub 账号「{login}」已绑定到其他人物。");
                logins.Add(login);
            }

            if (logins.Count == 0)
                throw new Refusal("bad_input", $"人物「{name}」至少需要绑定 1 个 GitHub 账号。");

            people.Add(new VibePersonDoc
            {
                Id = id,
                Name = name,
                IsSelf = isSelf,
                Logins = logins
            });
        }

        if (defaultPersonId is not null && !seenIds.Contains(defaultPersonId))
            defaultPersonId = null;

        await gate.WaitAsync(stop).ConfigureAwait(false);
        try
        {
            var index = LoadIndex();
            if (expectedRev.HasValue && expectedRev.Value != index.Revision)
                throw new Refusal("STALE", "配置已在别处更新，请刷新后再试。");

            var config = new VibeConfigDoc
            {
                Schema = 1,
                DefaultPersonId = defaultPersonId,
                HideMerges = hideMerges,
                People = people
            };

            index.Revision++;
            WriteVibeConfigAtomic(config);
            WriteIndexAtomic(index);

            return ProjectVibeConfig(index.Revision, config);
        }
        finally { gate.Release(); }
    }

    private static JsonElement ProjectVibeConfig(long revision, VibeConfigDoc config) => Wire(new
    {
        revision,
        defaultPersonId = config.DefaultPersonId,
        hideMerges = config.HideMerges,
        people = config.People.Select(p => new
        {
            id = p.Id,
            name = p.Name,
            isSelf = p.IsSelf,
            logins = p.Logins.ToArray()
        }).ToArray()
    });
}
