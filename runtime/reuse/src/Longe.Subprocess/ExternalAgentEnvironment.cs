using System.Collections;

namespace Longe.Subprocess;

/// <summary>
/// 外部 agent 子进程环境的凭据过滤（#584）：按显式规则构建，不整体继承宿主环境。
/// 放行名单只含进程生存/定位必需的变量；任何 *KEY*/*SECRET*/*TOKEN*/*PASSWORD*
/// 形态与全部 <c>LONGE_*</c> 一律剥除，凭据留在各 CLI 自己的配置里，
/// longe 不读取也不复制。
/// </summary>
public static class ExternalAgentEnvironment
{
    /// <summary>
    /// 内建窄放行名单：定位（PATH/HOME/USER/SHELL）、locale、终端与平台必需项。
    /// Windows 追加 SystemRoot/ComSpec/PATHEXT/USERPROFILE/HOMEDRIVE/HOMEPATH。
    /// </summary>
    private static readonly HashSet<string> PosixAllowlist = new(StringComparer.Ordinal)
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL",
        "LANG", "LC_ALL", "LC_CTYPE", "LC_MESSAGES",
        "TERM", "TERM_PROGRAM", "COLORTERM",
        "TMPDIR", "TMP", "TEMP",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME", "XDG_STATE_HOME",
        "XDG_RUNTIME_DIR",
        "TERM_SESSION_ID", "SSH_AUTH_SOCK",
        "NODE_OPTIONS", "SSL_CERT_FILE", "SSL_CERT_DIR",
    };

    private static readonly HashSet<string> WindowsAllowlist = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "HOME", "USER", "LOGNAME", "SHELL",
        "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
        "SystemRoot", "SystemDrive", "ComSpec", "PATHEXT", "OS",
        "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "APPDATA", "LOCALAPPDATA",
        "TMP", "TEMP",
        "LANG", "LC_ALL", "LC_CTYPE",
        "TERM", "TERM_PROGRAM", "COLORTERM",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE",
        "NODE_OPTIONS", "SSL_CERT_FILE", "SSL_CERT_DIR",
    };

    private static readonly System.Text.RegularExpressions.Regex SensitiveName = new(
        "KEY|PASSWORD|SECRET|TOKEN|CREDENTIAL|AUTH_",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase
        | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// 构建外部 agent 子进程环境：只含窄放行名单内的宿主变量（剥除一切
    /// 凭据形态名与 <c>LONGE_*</c>），再叠加显式条目（<see langword="null"/>
    /// 为 tombstone）。调用方传入的显式条目也必须通过凭据名检查——凭据名
    /// 不允许经显式条目混进子进程。
    /// </summary>
    /// <param name="extra">provider 显式声明的覆盖/删除条目。</param>
    /// <param name="extraAllowlist">配置级追加放行名。</param>
    public static IReadOnlyDictionary<string, string> Build(
        IReadOnlyDictionary<string, string?>? extra = null,
        IEnumerable<string>? extraAllowlist = null)
    {
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var allowlist = new HashSet<string>(
            OperatingSystem.IsWindows() ? WindowsAllowlist : PosixAllowlist,
            comparer);
        if (extraAllowlist is not null)
        {
            foreach (var name in extraAllowlist)
            {
                if (!string.IsNullOrWhiteSpace(name) && !SensitiveName.IsMatch(name))
                {
                    allowlist.Add(name);
                }
            }
        }

        var env = new Dictionary<string, string>(comparer);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = (string)entry.Key;
            if (entry.Value is not string value || !allowlist.Contains(key))
            {
                continue;
            }

            if (key.StartsWith("LONGE_", StringComparison.OrdinalIgnoreCase)
                || SensitiveName.IsMatch(key))
            {
                continue;
            }

            env[key] = value;
        }

        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                if (SensitiveName.IsMatch(key)
                    || key.StartsWith("LONGE_", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (value is null)
                {
                    env.Remove(key);
                }
                else
                {
                    env[key] = value;
                }
            }
        }

        return env;
    }
}
