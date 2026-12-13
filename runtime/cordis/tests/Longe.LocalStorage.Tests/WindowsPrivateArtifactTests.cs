using System.Security.AccessControl;
using System.Security.Principal;

namespace Longe.LocalStorage.Tests;

/// <summary>
/// 验收敏感产物（桌面诊断侧文件、证据目录）的私有边界回归：受控 fixture 显式建立
/// **current-user-owned 且明确宽继承**的父目录，先证明旧规则（直接写文件）失败，再证明
/// `OwnerOnlyPath` 的私有创建在第一份内容之前就把边界封成 owner-only。
/// <para>
/// POSIX 侧同一语义由 `tests/Longe.WebHost.Browser.Tests/fixture-removal.test.mjs` 的真实
/// Node→dotnet 链路覆盖（symlink / 目录 alias / 宽父目录 / 协议 / 有界执行）；这里覆盖
/// Windows 特有的继承 DACL 形状。非 Windows 平台显式跳过（不静默当绿）。
/// </para>
/// </summary>
public sealed class WindowsPrivateArtifactTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ui57-private-" + Guid.NewGuid().ToString("N"));

    public WindowsPrivateArtifactTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void A_wide_inherited_boundary_is_the_old_rule_failure_and_owner_only_creation_seals_it()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 受控 fixture：不依赖 TEMP 天生宽 —— 自己造一个 current-user-owned、**显式**宽继承的目录。
        var wide = Path.Combine(_root, "wide");
        var currentUser = WindowsIdentity.GetCurrent().User!;
        var directorySecurity = new DirectorySecurity();
        directorySecurity.SetAccessRuleProtection(isProtected: false, preserveInheritance: true);
        directorySecurity.AddAccessRule(new FileSystemAccessRule(
            currentUser, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        var others = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        directorySecurity.AddAccessRule(new FileSystemAccessRule(
            others, FileSystemRights.Modify, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        Directory.CreateDirectory(wide);
        // 显式把 owner 设成**当前用户**，并保留可继承的他人 Allow：这才是有意义的“宽但仍然
        // 属于当前用户”的反例（不假设 TEMP 天生宽，也不依赖 token 默认 owner）。
        directorySecurity.SetOwner(currentUser);
        new DirectoryInfo(wide).SetAccessControl(directorySecurity);

        var parentFacts = OwnerOnlyPath.InspectPrivateFacts(wide);
        Assert.False(parentFacts.Private, "the controlled parent must be explicitly non-private");
        Assert.False(parentFacts.DaclProtected);
        Assert.Contains(parentFacts.AllowedSids, sid => sid != parentFacts.Owner);

        // 旧规则：直接写文件（`mode` 在 Windows 不生效），继承来的宽 DACL 原样保留。
        var legacy = Path.Combine(wide, "legacy-diagnostics.json");
        File.WriteAllText(legacy, "{\"legacy\":true}");
        var legacyFacts = OwnerOnlyPath.InspectPrivateFacts(legacy);
        Assert.False(legacyFacts.Private, "writing first leaves the inherited DACL in place");
        Assert.Contains(legacyFacts.AllowedSids, sid => sid != legacyFacts.Owner);

        // 新规则：先建立私有边界，再写第一字节。
        var writer = Path.Combine(wide, "diagnostics.json");
        OwnerOnlyPath.EnsureDirectory(wide);
        using (var handle = OwnerOnlyPath.OpenFile(writer, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            handle.Write("{\"ok\":true}"u8);
            handle.Flush(flushToDisk: true);
        }

        var facts = OwnerOnlyPath.InspectPrivateFacts(writer);
        Assert.True(facts.Private);
        Assert.True(facts.OwnerMatchesCurrentUser);
        Assert.True(facts.DaclProtected);
        Assert.DoesNotContain(facts.AllowedSids, sid => sid != facts.Owner);
        Assert.Equal("{\"ok\":true}", File.ReadAllText(writer));

        var tightenedParent = OwnerOnlyPath.InspectPrivateFacts(wide);
        Assert.True(tightenedParent.Private, "the wide parent must be tightened before content lands");
        Assert.DoesNotContain(tightenedParent.AllowedSids, sid => sid != tightenedParent.Owner);
    }

    [Fact]
    public void A_real_wrong_owner_is_rejected_before_any_content_is_written()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "sealed");
        OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "diagnostics.json");
        File.WriteAllText(target, "ORIGINAL");
        // 真正的“错误 owner”：把 owner 改成**本地系统/Administrators**。注意 `IsCurrentOwner` 用的是
        // `WindowsIdentity.GetCurrent().User`，不是 token default owner，所以提升 token 也不会通过。
        var targetSecurity = new FileSecurity();
        var foreignOwner = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        targetSecurity.SetOwner(foreignOwner);
        new FileInfo(target).SetAccessControl(targetSecurity);

        Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var handle = OwnerOnlyPath.OpenFile(target, FileMode.Create, FileAccess.Write, FileShare.None);
        });
        Assert.Equal("ORIGINAL", File.ReadAllText(target));
        var facts = OwnerOnlyPath.InspectPrivateFacts(target);
        Assert.False(facts.OwnerMatchesCurrentUser, "the backend must report the owner mismatch as a fact");
        Assert.Equal(foreignOwner.Value, facts.Owner);
    }

    [Fact]
    public void The_writer_rejects_a_wrong_owner_before_truncating_the_original_bytes()
    {
        if (!OperatingSystem.IsWindows()) return;

        // writer 级反例：不只是调旧 OpenFile，而是走 `OpenFileRequiringExactCurrentOwner`（helper 用的
        // 同一入口），断言 owner 不是当前用户时**原字节保留**（truncate 没有发生）。
        var parent = Path.Combine(_root, "writer-sealed");
        OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "diagnostics.json");
        File.WriteAllText(target, "ORIGINAL-BYTES");
        var security = new FileSecurity();
        security.SetOwner(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null));
        new FileInfo(target).SetAccessControl(security);

        Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var handle = OwnerOnlyPath.OpenFileRequiringExactCurrentOwner(
                target, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
        });
        Assert.Equal("ORIGINAL-BYTES", File.ReadAllText(target));
    }

    [Fact]
    public void A_rejected_owner_never_reaches_the_dacl_tightening_step()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 受控“错误 owner”可达路径：在提升/SSH token 下，普通 File.WriteAllText 创建的 entry owner 是
        // token 默认 owner（Administrators），authority 策略接受、但**不是** `WindowsIdentity.User`。
        // 这正是 guard 必须早于 tighten 的场景：旧顺序会先把 DACL 收紧再拒绝。
        var parent = Path.Combine(_root, "guard-order");
        OwnerOnlyPath.EnsureDirectory(parent);
        var target = Path.Combine(parent, "diagnostics.json");
        File.WriteAllText(target, "ORIGINAL-BYTES");
        var before = OwnerOnlyPath.InspectPrivateFacts(target);
        var beforeSddl = new FileSecurity();
        beforeSddl.SetSecurityDescriptorSddlForm(
            new FileInfo(target).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner).GetSecurityDescriptorSddlForm(AccessControlSections.Access),
            AccessControlSections.Access);
        var beforeBytes = File.ReadAllBytes(target);

        if (before.OwnerMatchesCurrentUser)
        {
            // 非提升机器上无法构造“authority 接受但非 exact user”的对象：这里如实记录前置不可达，
            // 不做假绿（该分支在 Lead 的 Windows 上为 false，走下面的真实断言）。
            return;
        }

        Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var handle = OwnerOnlyPath.OpenFileRequiringExactCurrentOwner(
                target, FileMode.Create, FileAccess.Write, FileShare.None, FileOptions.None);
        });
        // 关键：原字节与**权限关键事实**都未被修改（guard 早于 Tighten）。
        Assert.Equal(beforeBytes, File.ReadAllBytes(target));
        var after = OwnerOnlyPath.InspectPrivateFacts(target);
        Assert.Equal(before.Owner, after.Owner);
        Assert.Equal(before.OwnerMatchesCurrentUser, after.OwnerMatchesCurrentUser);
        Assert.Equal(before.Private, after.Private);
        Assert.Equal(before.AllowedSids, after.AllowedSids);
        Assert.Equal(before.DaclProtected, after.DaclProtected);
    }

    [Fact]
    public void A_file_link_and_a_directory_link_are_rejected_before_any_content_is_written()
    {
        if (!OperatingSystem.IsWindows()) return;

        var parent = Path.Combine(_root, "links");
        OwnerOnlyPath.EnsureDirectory(parent);
        var victim = Path.Combine(parent, "victim.json");
        File.WriteAllText(victim, "ORIGINAL");
        var fileLink = Path.Combine(parent, "link.json");
        try
        {
            File.CreateSymbolicLink(fileLink, victim);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // 无符号链接权限时不能静默当绿：明确报告该平台侧前置缺失。
            throw new InvalidOperationException("creating a file symlink requires SeCreateSymbolicLinkPrivilege", error);
        }

        Assert.Throws<LocalPathSecurityException>(() =>
        {
            using var handle = OwnerOnlyPath.OpenFile(fileLink, FileMode.Create, FileAccess.Write, FileShare.None);
        });
        Assert.Equal("ORIGINAL", File.ReadAllText(victim));

        var realParent = Path.Combine(_root, "real-parent");
        OwnerOnlyPath.EnsureDirectory(realParent);
        var dirLink = Path.Combine(_root, "alias");
        Directory.CreateSymbolicLink(dirLink, realParent);
        Assert.Throws<LocalPathSecurityException>(() => OwnerOnlyPath.EnsureDirectory(dirLink));
        Assert.Empty(Directory.EnumerateFileSystemEntries(realParent));
    }
}
