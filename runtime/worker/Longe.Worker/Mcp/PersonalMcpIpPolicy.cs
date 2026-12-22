using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Longe.Worker.Storage;

namespace Longe.Worker.Mcp;

// F-5, D-88, D-90 Q5 Option A, R-12, S-13, A-17.
// Pure deterministic IP & CIDR SSRF policy for Employee Self-Service Personal MCP:
// - Unwraps IPv4-mapped IPv6 addresses (::ffff:127.0.0.1, ::ffff:169.254.169.254, ::ffff:10.0.0.1) BEFORE checks.
// - Permanently forbids loopback, link-local, cloud metadata (169.254.169.254/32, fd00:ec2::254/128,
//   metadata.google.internal, metadata.goog), unspecified, multicast, and broadcast — NEVER allowed even with admin exception.
// - Default-blocks private/internal ranges (RFC1918 10/8, 172.16/12, 192.168/16; CGNAT 100.64/10; IPv6 ULA fc00::/7),
//   permitting ONLY explicit admin (domain, port, allowedCidr) exceptions evaluated at actual connect time!
// - IPv6 translation prefixes that embed an IPv4 address (NAT64 well-known 64:ff9b::/96, 6to4 2002::/16) are
//   canonicalized to the embedded IPv4 for policy evaluation (so 64:ff9b::7f00:1 is judged as 127.0.0.1);
//   local-use NAT64 64:ff9b:1::/48 (variable embedding position) is forbidden outright.

public enum IpPolicyDecision
{
    Allowed = 0,
    DeniedReserved = 1,
    DeniedPrivateNoException = 2
}

public sealed record AdminExceptionValidationResult(
    bool Valid,
    string? NormalizedDomain = null,
    string? NormalizedCidr = null,
    string? ErrorCode = null,
    string? ErrorMessage = null);

public readonly record struct CidrRange(
    AddressFamily Family,
    UInt128 Start,
    UInt128 End,
    int PrefixLength,
    string CanonicalText);

public static class PersonalMcpIpPolicy
{
    private static readonly HashSet<string> ForbiddenHostnames = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "metadata.google.internal",
        "metadata.goog"
    };

    // Permanently forbidden IPv4 CIDRs (D-90 Q5 A — NEVER allow via admin exception!)
    private static readonly CidrRange[] PermanentlyForbiddenV4 =
    [
        MustParse("0.0.0.0/8"),          // Unspecified / "this network"
        MustParse("127.0.0.0/8"),        // Loopback
        MustParse("169.254.0.0/16"),     // Link-local (includes 169.254.169.254/32 cloud metadata)
        MustParse("224.0.0.0/4"),        // Multicast
        MustParse("240.0.0.0/4"),        // Reserved + limited broadcast 255.255.255.255/32
    ];

    // Permanently forbidden IPv6 CIDRs (D-90 Q5 A — NEVER allow via admin exception!)
    private static readonly CidrRange[] PermanentlyForbiddenV6 =
    [
        MustParse("::/128"),             // Unspecified
        MustParse("::1/128"),            // Loopback
        MustParse("fe80::/10"),          // Link-local
        MustParse("fd00:ec2::254/128"),  // Cloud metadata (AWS IMDSv2 IPv6)
        MustParse("ff00::/8"),           // Multicast
        MustParse("64:ff9b:1::/48"),     // Local-use NAT64 (RFC 8215) — embedded IPv4 position not fixed, forbid outright
    ];

    // IPv6 ranges that embed an IPv4 address; an admin IPv6 exception must never cover them.
    private static readonly CidrRange[] Ipv4EmbeddingV6 =
    [
        MustParse("::ffff:0:0/96"),      // IPv4-mapped
        MustParse("64:ff9b::/96"),       // NAT64 well-known prefix (RFC 6052)
        MustParse("64:ff9b:1::/48"),     // Local-use NAT64 (RFC 8215)
        MustParse("2002::/16"),          // 6to4 (RFC 3056)
    ];

    // Default-blocked private/internal CIDRs (allowed ONLY with explicit admin (domain, port, allowedCidr) exception)
    private static readonly CidrRange[] DefaultBlockedPrivateV4 =
    [
        MustParse("10.0.0.0/8"),         // RFC1918
        MustParse("172.16.0.0/12"),      // RFC1918
        MustParse("192.168.0.0/16"),     // RFC1918
        MustParse("100.64.0.0/10"),      // CGNAT (RFC6598)
        MustParse("192.0.0.0/24"),       // IETF protocol assignments (RFC 6890)
        MustParse("198.18.0.0/15"),      // Benchmarking (RFC 2544)
    ];

    private static readonly CidrRange[] DefaultBlockedPrivateV6 =
    [
        MustParse("fc00::/7"),           // IPv6 ULA
        MustParse("fec0::/10"),          // Deprecated site-local (RFC 3879)
    ];

    public static string NormalizeHost(string? host) =>
        (host ?? string.Empty).Trim().TrimEnd('.').ToLowerInvariant();

    public static bool IsForbiddenHostname(string? host)
    {
        var normalized = NormalizeHost(host);
        if (string.IsNullOrEmpty(normalized))
            return true;
        if (ForbiddenHostnames.Contains(normalized))
            return true;
        return normalized.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Unwraps IPv4-mapped IPv6 addresses (e.g. ::ffff:127.0.0.1, ::ffff:169.254.169.254, ::ffff:10.0.0.1)
    /// and deprecated IPv4-compatible IPv6 addresses (::a.b.c.d) to canonical IPv4 before policy evaluation.
    /// </summary>
    public static IPAddress UnwrapAddress(IPAddress ip)
    {
        ArgumentNullException.ThrowIfNull(ip);

        if (ip.IsIPv4MappedToIPv6)
            return ip.MapToIPv4();

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            Span<byte> bytes = stackalloc byte[16];
            if (ip.TryWriteBytes(bytes, out var written) && written == 16)
            {
                // Detect IPv4-compatible IPv6 (::a.b.c.d where first 12 bytes are 0 and last 4 bytes are neither :: nor ::1).
                var allZeroPrefix = true;
                for (var i = 0; i < 12; i++)
                {
                    if (bytes[i] != 0)
                    {
                        allZeroPrefix = false;
                        break;
                    }
                }

                if (allZeroPrefix)
                {
                    var v4 = BinaryPrimitives.ReadUInt32BigEndian(bytes[12..]);
                    if (v4 > 1)
                        return new IPAddress(bytes[12..]);
                }
            }
        }

        return ip;
    }

    /// <summary>
    /// R-12, D-90 Q5: Canonical address used for POLICY EVALUATION ONLY (never for dialing). On top of
    /// <see cref="UnwrapAddress"/> it extracts the IPv4 embedded in NAT64 well-known prefix 64:ff9b::/96
    /// (last 32 bits) and 6to4 2002::/16 (bits 16..47), so IPv4 rules apply to them.
    /// </summary>
    public static IPAddress CanonicalizeForPolicy(IPAddress ip)
    {
        var unwrapped = UnwrapAddress(ip);
        if (unwrapped.AddressFamily != AddressFamily.InterNetworkV6)
            return unwrapped;

        Span<byte> bytes = stackalloc byte[16];
        if (!unwrapped.TryWriteBytes(bytes, out var written) || written != 16)
            return unwrapped;

        // 64:ff9b::/96 -> bytes 0..11 = 00 64 ff 9b 00 .. 00
        if (bytes[0] == 0x00 && bytes[1] == 0x64 && bytes[2] == 0xff && bytes[3] == 0x9b)
        {
            var zeros = true;
            for (var i = 4; i < 12; i++)
            {
                if (bytes[i] != 0)
                {
                    zeros = false;
                    break;
                }
            }
            if (zeros)
                return new IPAddress(bytes[12..]);
        }

        // 2002::/16 -> embedded IPv4 in bytes 2..5
        if (bytes[0] == 0x20 && bytes[1] == 0x02)
            return new IPAddress(bytes[2..6]);

        return unwrapped;
    }

    public static bool TryParseCidr(string? cidrText, out CidrRange range, out string? error)
    {
        range = default;
        error = null;

        if (string.IsNullOrWhiteSpace(cidrText))
        {
            error = "网段 CIDR 不能为空。";
            return false;
        }

        var trimmed = cidrText.Trim();
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx <= 0 || slashIdx == trimmed.Length - 1 || trimmed.IndexOf('/', slashIdx + 1) >= 0)
        {
            error = $"无效的 CIDR 格式：{trimmed}（需为 IP/前缀长度，如 10.20.0.0/16）。";
            return false;
        }

        var ipPart = trimmed[..slashIdx];
        var prefixPart = trimmed[(slashIdx + 1)..];
        if (!IPAddress.TryParse(ipPart, out var parsedIp) || !int.TryParse(prefixPart, out var prefix))
        {
            error = $"无法解析 CIDR：{trimmed}。";
            return false;
        }

        // Unwrap IPv4-mapped IPv6 CIDRs like ::ffff:127.0.0.0/104 -> 127.0.0.0/8.
        if (parsedIp.IsIPv4MappedToIPv6 && prefix >= 96)
        {
            parsedIp = parsedIp.MapToIPv4();
            prefix -= 96;
        }

        var maxBits = parsedIp.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefix < 0 || prefix > maxBits)
        {
            error = $"CIDR 前缀长度越界（{prefix} 不在 0..{maxBits} 范围内）。";
            return false;
        }

        var rawVal = ToUInt128(parsedIp);
        var hostBits = maxBits - prefix;
        UInt128 mask;
        if (hostBits == 128)
            mask = UInt128.Zero;
        else if (maxBits == 32)
            mask = prefix == 0 ? UInt128.Zero : (UInt128)((uint)(0xFFFF_FFFFu << hostBits));
        else
            mask = prefix == 0 ? UInt128.Zero : (UInt128.MaxValue << hostBits);

        UInt128 maxAddr = maxBits == 32 ? (UInt128)uint.MaxValue : UInt128.MaxValue;
        var start = rawVal & mask;
        var end = start | (~mask & maxAddr);

        var networkIp = FromUInt128(parsedIp.AddressFamily, start);
        range = new CidrRange(parsedIp.AddressFamily, start, end, prefix, $"{networkIp}/{prefix}");
        return true;
    }

    public static bool Overlaps(CidrRange a, CidrRange b) =>
        a.Family == b.Family && a.Start <= b.End && b.Start <= a.End;

    public static bool Contains(CidrRange range, IPAddress ip)
    {
        var canonical = CanonicalizeForPolicy(ip);
        if (canonical.AddressFamily != range.Family)
            return false;
        var val = ToUInt128(canonical);
        return val >= range.Start && val <= range.End;
    }

    /// <summary>
    /// R-12, D-90 Q5 A, A-17: Validates an admin (domain, port, allowedCidr) private network exception.
    /// Permanently rejects any CIDR overlapping loopback, link-local, cloud metadata, unspecified,
    /// multicast, or broadcast ranges (`FORBIDDEN_RESERVED_CIDR`).
    /// </summary>
    public static AdminExceptionValidationResult ValidateAdminException(
        string? domain,
        int port,
        string? allowedCidr)
    {
        var normalizedDomain = NormalizeHost(domain);
        if (string.IsNullOrWhiteSpace(normalizedDomain) ||
            normalizedDomain.Contains('/') ||
            normalizedDomain.Contains('*') ||
            normalizedDomain.Any(char.IsWhiteSpace))
        {
            return new(false, ErrorCode: "INVALID_EXCEPTION_DOMAIN", ErrorMessage: "例外域名必须为精确域名（禁止通配符或空白）。");
        }

        if (IsForbiddenHostname(normalizedDomain))
        {
            return new(false, ErrorCode: "FORBIDDEN_RESERVED_CIDR", ErrorMessage: $"禁止为回环或云元数据域名 {normalizedDomain} 开放例外（R-12、D-90 Q5）。");
        }

        if (port is <= 0 or > 65535)
        {
            return new(false, ErrorCode: "INVALID_EXCEPTION_PORT", ErrorMessage: "例外端口必须在 1..65535 之间。");
        }

        if (!TryParseCidr(allowedCidr, out var parsedRange, out var parseErr))
        {
            return new(false, ErrorCode: "INVALID_CIDR", ErrorMessage: parseErr ?? "CIDR 格式无效。");
        }

        // Also reject IPv6 ranges overlapping any IPv4-embedding space (mapped, NAT64, 6to4): they can carry
        // loopback/metadata IPv4 addresses (R-12, D-90 Q5).
        if (parsedRange.Family == AddressFamily.InterNetworkV6)
        {
            foreach (var embedding in Ipv4EmbeddingV6)
            {
                if (Overlaps(parsedRange, embedding))
                {
                    return new(
                        false,
                        ErrorCode: "FORBIDDEN_RESERVED_CIDR",
                        ErrorMessage: $"例外网段 {parsedRange.CanonicalText} 覆盖了内嵌 IPv4 的地址段 {embedding.CanonicalText}，可能包含回环与云元数据地址，永久禁止放行（R-12、D-90 Q5）。");
                }
            }
        }

        var forbiddenList = parsedRange.Family == AddressFamily.InterNetwork
            ? PermanentlyForbiddenV4
            : PermanentlyForbiddenV6;

        foreach (var forbidden in forbiddenList)
        {
            if (Overlaps(parsedRange, forbidden))
            {
                return new(
                    false,
                    ErrorCode: "FORBIDDEN_RESERVED_CIDR",
                    ErrorMessage: $"例外网段 {parsedRange.CanonicalText} 与永久禁止网段 {forbidden.CanonicalText} 重叠（回环/链路本地/云元数据/保留段永不允许例外，R-12、D-90 Q5）。");
            }
        }

        return new(true, normalizedDomain, parsedRange.CanonicalText);
    }

    /// <summary>
    /// R-12, D-90 Q5 A, A-17: Evaluates one resolved IP address at actual TCP connect time against
    /// permanently forbidden ranges and admin (domain, port, allowedCidr) private exceptions.
    /// </summary>
    public static IpPolicyDecision EvaluateResolvedIp(
        string host,
        int port,
        IPAddress ip,
        IReadOnlyList<PersonalMcpExceptionRecord> exceptions)
    {
        ArgumentNullException.ThrowIfNull(ip);

        var normalizedHost = NormalizeHost(host);
        if (IsForbiddenHostname(normalizedHost))
            return IpPolicyDecision.DeniedReserved;

        var canonical = CanonicalizeForPolicy(ip);
        var val = ToUInt128(canonical);

        // Step 1: Permanently forbidden ranges — NEVER allow even if an exception exists!
        var forbiddenList = canonical.AddressFamily == AddressFamily.InterNetwork
            ? PermanentlyForbiddenV4
            : PermanentlyForbiddenV6;
        foreach (var f in forbiddenList)
        {
            if (val >= f.Start && val <= f.End)
                return IpPolicyDecision.DeniedReserved;
        }

        // Step 2: Default-blocked private/internal ranges — allow ONLY via exact (domain, port, allowedCidr) exception!
        var privateList = canonical.AddressFamily == AddressFamily.InterNetwork
            ? DefaultBlockedPrivateV4
            : DefaultBlockedPrivateV6;
        var isPrivate = false;
        foreach (var p in privateList)
        {
            if (val >= p.Start && val <= p.End)
            {
                isPrivate = true;
                break;
            }
        }

        if (!isPrivate)
            return IpPolicyDecision.Allowed;

        if (exceptions is not null)
        {
            foreach (var ex in exceptions)
            {
                if (!string.Equals(NormalizeHost(ex.Domain), normalizedHost, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ex.Port != port)
                    continue;
                if (TryParseCidr(ex.AllowedCidr, out var allowedRange, out _) && Contains(allowedRange, canonical))
                    return IpPolicyDecision.Allowed;
            }
        }

        return IpPolicyDecision.DeniedPrivateNoException;
    }

    internal static CidrRange MustParse(string text)
    {
        if (!TryParseCidr(text, out var range, out var err))
            throw new InvalidOperationException($"Built-in CIDR invalid: {text} ({err})");
        return range;
    }

    private static UInt128 ToUInt128(IPAddress ip)
    {
        if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            Span<byte> b4 = stackalloc byte[4];
            ip.TryWriteBytes(b4, out _);
            return BinaryPrimitives.ReadUInt32BigEndian(b4);
        }

        Span<byte> b16 = stackalloc byte[16];
        ip.TryWriteBytes(b16, out _);
        var hi = BinaryPrimitives.ReadUInt64BigEndian(b16[..8]);
        var lo = BinaryPrimitives.ReadUInt64BigEndian(b16[8..]);
        return new UInt128(hi, lo);
    }

    private static IPAddress FromUInt128(AddressFamily family, UInt128 value)
    {
        if (family == AddressFamily.InterNetwork)
        {
            Span<byte> b4 = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b4, (uint)value);
            return new IPAddress(b4);
        }

        Span<byte> b16 = stackalloc byte[16];
        BinaryPrimitives.WriteUInt64BigEndian(b16[..8], (ulong)(value >> 64));
        BinaryPrimitives.WriteUInt64BigEndian(b16[8..], (ulong)value);
        return new IPAddress(b16);
    }
}
