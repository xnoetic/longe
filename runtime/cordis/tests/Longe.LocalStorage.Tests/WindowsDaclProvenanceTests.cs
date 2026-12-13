namespace Longe.LocalStorage.Tests;

/// <summary>
/// 验证 <see cref="WindowsPathSecurity.NormalizeDaclProvenance"/> 与
/// <see cref="WindowsPathSecurity.HaveEquivalentPermissions"/> 对 Windows
/// ReplaceFile 产物中重复等价 ACE 的折叠与授权等价判定。
///
/// 背景：在非受保护（无 P）继承文件上执行 ReplaceFile 时，Windows 会保留显式 ACE
/// 并重新继承父目录 ACE，产生如 D:AI(A;;FA;;;SID)(A;ID;FA;;;SID) 的 published DACL。
/// 剥掉 AI 与 ID 后，两个 ACE 在文本上相邻且完全相同，在 Windows AccessCheck
/// 顺序求值下授权判定与单次出现完全等价。
/// </summary>
public sealed class WindowsDaclProvenanceTests
{
    private const string TestSid1 = "S-1-5-21-4110851796-3583435605-4076830873-1002";
    private const string TestSid2 = "S-1-5-21-4110851796-3583435605-4076830873-1003";

    [Fact]
    public void Probe_case_reproducing_windows_replace_file_duplicate_aces_is_accepted()
    {
        // 实机探针复现：File.WriteAllTextAsync 继承目标 before 与 AtomicFile.WriteAsync published
        const string before = $"D:(A;ID;FA;;;{TestSid1})";
        const string published = $"D:AI(A;;FA;;;{TestSid1})(A;ID;FA;;;{TestSid1})";

        var normalizedBefore = WindowsPathSecurity.NormalizeDaclProvenance(before);
        var normalizedPublished = WindowsPathSecurity.NormalizeDaclProvenance(published);

        Assert.Equal($"D:(A;;FA;;;{TestSid1})", normalizedBefore);
        Assert.Equal($"D:(A;;FA;;;{TestSid1})", normalizedPublished);
        Assert.True(WindowsPathSecurity.HaveEquivalentPermissions(before, published));
    }

    [Fact]
    public void Multiple_adjacent_identical_allow_aces_fold_to_single()
    {
        var dacl = $"D:(A;;FA;;;{TestSid1})(A;ID;FA;;;{TestSid1})(A;;FA;;;{TestSid1})";
        var normalized = WindowsPathSecurity.NormalizeDaclProvenance(dacl);

        Assert.Equal($"D:(A;;FA;;;{TestSid1})", normalized);
    }

    [Fact]
    public void Adjacent_identical_deny_aces_fold_to_single()
    {
        var dacl = $"D:(D;;FA;;;{TestSid1})(D;ID;FA;;;{TestSid1})";
        var normalized = WindowsPathSecurity.NormalizeDaclProvenance(dacl);

        Assert.Equal($"D:(D;;FA;;;{TestSid1})", normalized);
    }

    [Fact]
    public void Rights_change_is_rejected()
    {
        var left = $"D:(A;;FA;;;{TestSid1})";
        var right = $"D:(A;;FR;;;{TestSid1})";

        Assert.False(WindowsPathSecurity.HaveEquivalentPermissions(left, right));
    }

    [Fact]
    public void Allow_deny_order_change_is_rejected()
    {
        var order1 = $"D:(D;;FA;;;{TestSid1})(A;;FA;;;{TestSid2})";
        var order2 = $"D:(A;;FA;;;{TestSid2})(D;;FA;;;{TestSid1})";

        Assert.False(WindowsPathSecurity.HaveEquivalentPermissions(order1, order2));
    }

    [Fact]
    public void Protection_flag_P_change_is_rejected()
    {
        var protectedDacl = $"D:P(A;;FA;;;{TestSid1})";
        var unProtectedDacl = $"D:(A;;FA;;;{TestSid1})";

        Assert.False(WindowsPathSecurity.HaveEquivalentPermissions(protectedDacl, unProtectedDacl));
    }

    [Fact]
    public void Interleaved_non_adjacent_identical_aces_are_not_folded()
    {
        // 交错出现的非相邻同名 ACE 必须原样保留，以防破坏与中间 ACE 的相对次序
        var interleaved = $"D:(A;;FA;;;{TestSid1})(A;;FA;;;{TestSid2})(A;;FA;;;{TestSid1})";
        var normalized = WindowsPathSecurity.NormalizeDaclProvenance(interleaved);

        Assert.Equal(interleaved, normalized);
    }

    [Fact]
    public void Owner_text_difference_is_rejected()
    {
        var left = $"O:BAD:(A;;FA;;;{TestSid1})";
        var right = $"O:{TestSid1}D:(A;;FA;;;{TestSid1})";

        Assert.False(WindowsPathSecurity.HaveEquivalentPermissions(left, right));
    }

    [Fact]
    public void Sacl_difference_is_rejected()
    {
        var left = $"D:(A;;FA;;;{TestSid1})S:(AU;;FA;;;{TestSid1})";
        var right = $"D:(A;;FA;;;{TestSid1})S:(AU;;FR;;;{TestSid1})";

        Assert.False(WindowsPathSecurity.HaveEquivalentPermissions(left, right));
    }

    [Fact]
    public void Non_applicable_aces_are_not_folded()
    {
        // 审计（AU）、回调（XA）与对象（OA）ACE 不适用普通 Allow/Deny 幂等折叠
        var audit = $"D:(AU;;FA;;;{TestSid1})(AU;;FA;;;{TestSid1})";
        Assert.Equal(audit, WindowsPathSecurity.NormalizeDaclProvenance(audit));

        var callback = $"D:(XA;;FA;;;{TestSid1})(XA;;FA;;;{TestSid1})";
        Assert.Equal(callback, WindowsPathSecurity.NormalizeDaclProvenance(callback));

        var objAce = $"D:(OA;;FA;;;{TestSid1})(OA;;FA;;;{TestSid1})";
        Assert.Equal(objAce, WindowsPathSecurity.NormalizeDaclProvenance(objAce));
    }
}
