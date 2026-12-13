using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Longe.LocalStorage;

#pragma warning disable CA1416
internal static class WindowsPathSecurity
{
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint FileShareDelete = 0x00000004;
    private const uint FileTraverse = 0x00000020;
    private const uint FileReadAttributes = 0x00000080;
    private const uint DeleteAccess = 0x00010000;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint ReadControl = 0x00020000;
    private const uint WriteDac = 0x00040000;
    private const uint WriteOwner = 0x00080000;
    private const uint CreateNew = 1;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000;
    private const uint FileFlagOpenReparsePoint = 0x00200000;
    private const uint FileAttributeDirectory = 0x00000010;
    private const uint FileAttributeReparsePoint = 0x00000400;
    private const uint FileAttributeNormal = 0x00000080;
    private const uint MoveFileWriteThrough = 0x00000008;
    private const uint FileTypeDisk = 0x00000001;
    private const uint SecurityAnonymous = 0x00000000;
    private const uint SecuritySqosPresent = 0x00100000;
    private const uint ObjectCaseInsensitive = 0x00000040;
    private const uint FileOpenForBackupIntent = 0x00004000;
    private const uint FileOpenReparsePoint = 0x00200000;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint DaclSecurityInformation = 0x00000004;
    private const uint ProtectedDaclSecurityInformation = 0x80000000;
    private const uint UnprotectedDaclSecurityInformation = 0x20000000;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidDrive = 15;
    internal const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorBadNetPath = 53;
    private const int ErrorBadNetName = 67;
    private const int ErrorFileExists = 80;
    private const int ErrorInsufficientBuffer = 122;
    private const int ErrorInvalidName = 123;
    private const int ErrorAlreadyExists = 183;
    private const int FileAttributeTagInfoClass = 9;
    private const int FileBasicInfoClass = 0;
    private const int FileIdInfoClass = 18;
    private const int FileDispositionInfoExClass = 21;
    private const int FileRenameInformationClass = 10;
    private const uint FileDispositionDelete = 0x00000001;
    private const uint FileDispositionPosixSemantics = 0x00000002;
    private const uint FileDispositionIgnoreReadOnlyAttribute = 0x00000010;
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
    internal static string CurrentOwner => CurrentOwnerIdentifier().Value;

    internal static string CurrentTokenOwner
        => WindowsIdentity.GetCurrent().Owner?.Value
            ?? throw new InvalidOperationException("current Windows identity has no default owner SID");

    /// <summary>owner 是否**精确**等于当前进程用户（<see cref="WindowsIdentity.User"/>）。</summary>
    internal static bool IsExactCurrentUserOwner(string? owner)
        => owner is not null
            && string.Equals(owner, WindowsIdentity.GetCurrent().User?.Value, StringComparison.Ordinal);

    internal static bool IsCurrentAuthorityOwner(string? owner)
        => owner is not null
            && (string.Equals(owner, CurrentOwner, StringComparison.Ordinal)
                || string.Equals(owner, CurrentTokenOwner, StringComparison.Ordinal));

    internal static void RequireStableDirectoryAuthority(LocalEntry entry, string path)
    {
        if (!IsTrustedDirectoryAuthority(entry.Owner, path))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.WrongOwner,
                $"local directory chain crosses an untrusted owner boundary: {path}");
        }

        if (entry.WindowsSecurity is null)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local directory authority DACL could not be verified: {path}");
        }

        var descriptor = new RawSecurityDescriptor(entry.WindowsSecurity);
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0
            || descriptor.DiscretionaryAcl is null)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local directory chain contains a null or missing DACL: {path}");
        }

        var security = new DirectorySecurity();
        security.SetSecurityDescriptorSddlForm(
            entry.WindowsSecurity,
            AccessControlSections.Access);
        const FileSystemRights authorityMutation = FileSystemRights.Delete
            | FileSystemRights.DeleteSubdirectoriesAndFiles
            | FileSystemRights.ChangePermissions
            | FileSystemRights.TakeOwnership;
        var unsafeRule = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .FirstOrDefault(rule =>
                rule.AccessControlType == AccessControlType.Allow
                && (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0
                && !IsTrustedDirectoryAuthority(
                    ((SecurityIdentifier)rule.IdentityReference).Value,
                    path)
                && (rule.FileSystemRights & authorityMutation) != 0);
        if (unsafeRule is not null)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"local directory chain grants path-replacement authority to an untrusted principal: {path}");
        }
    }

    /// <summary>
    /// Win32 路径型 API（<c>CreateFileW</c>/<c>MoveFileExW</c>）不像 .NET 的 FileStream /
    /// DirectoryInfo 那样自动加长路径前缀；对已规范化的绝对路径补 <c>\\?\</c>
    /// （UNC 用 <c>\\?\UNC\</c>），使超过 MAX_PATH 的路径不再依赖机器 registry 的
    /// <c>LongPathsEnabled</c> 开关。
    ///
    /// 保守边界（不改变既有语义）：
    /// - 短路径（&lt; <c>MaxPath</c>）：原样返回，常见路径继续走 Win32 的既有归一化；
    /// - 已是 <c>\\?\</c> / <c>\\.\</c> 设备命名空间：原样返回，不引入也不篡改设备命名空间；
    /// - 相对路径：原样返回，由 Win32 按当前目录解析（加前缀会变成非法路径）；
    /// - 含 <c>/</c>、<c>.</c>/<c>..</c> 段、或段尾空格/点：原样返回——<c>\\?\</c> 会禁用
    ///   这类归一化，加了会改变这些路径的含义；调用方应先 <see cref="Path.GetFullPath(string)"/> 规范化。
    /// </summary>
    internal static string ExtendedPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < MaxPath)
        {
            return path;
        }

        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)
            || path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return path;
        }

        if (!IsWindowsFullyQualified(path) || path.Contains('/', StringComparison.Ordinal))
        {
            return path;
        }

        foreach (var segment in path.Split('\\'))
        {
            if (segment is "." or "..")
            {
                return path;
            }

            if (segment.Length > 0 && (segment[^1] == ' ' || segment[^1] == '.'))
            {
                return path;
            }
        }

        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..]
            : @"\\?\" + path;
    }

    /// <summary>Windows legacy 路径上限（不含终止符）；与 .NET 的 <c>EnsureExtendedPrefixOverMaxPath</c> 同阈值。</summary>
    private const int MaxPath = 260;

    /// <summary>
    /// 按 Windows 规则判断绝对路径（盘符绝对或 UNC）；不用 <see cref="Path.IsPathFullyQualified(string)"/>，
    /// 因为它的判定依赖宿主平台，而这段只处理 Windows 路径。
    /// </summary>
    private static bool IsWindowsFullyQualified(string path)
        => path.Length >= 3
            && ((path[0] == '\\' && path[1] == '\\')
                || (char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\'));

    internal static LocalEntry Inspect(string path)
    {
        using var handle = CreateFile(
            ExtendedPath(path),
            FileReadAttributes | ReadControl,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return Inspect(handle);
        }

        var error = Marshal.GetLastPInvokeError();
        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            return LocalEntry.Missing;
        }

        throw new IOException(
            $"failed to inspect local path without following reparse points: {path}",
            new Win32Exception(error));
    }

    /// <summary>
    /// libuv realpath.native 的 Windows 等价：backup semantics 打开（目录亦可）后取规范化的最终
    /// DOS 路径；路径缺席返回 false，其余失败按类别抛出。
    /// </summary>
    internal static bool TryResolveRealPath(string path, out string resolved)
    {
        using var handle = CreateFile(
            ExtendedPath(path),
            0,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            var inner = new Win32Exception(error);
            resolved = string.Empty;
            return error switch
            {
                ErrorFileNotFound or ErrorPathNotFound or ErrorInvalidDrive or ErrorInvalidName
                    or ErrorBadNetPath or ErrorBadNetName => false,
                ErrorAccessDenied => throw new UnauthorizedAccessException(
                    $"cannot resolve \"{path}\": {inner.Message}", inner),
                _ => throw new IOException($"cannot resolve \"{path}\": {inner.Message}", inner),
            };
        }

        var buffer = new char[260];
        while (true)
        {
            var length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);
            if (length == 0)
            {
                var inner = new Win32Exception(Marshal.GetLastPInvokeError());
                throw new IOException($"cannot resolve \"{path}\": {inner.Message}", inner);
            }

            if (length < buffer.Length)
            {
                // 与 libuv 一致剥掉扩展长度前缀：\\?\C:\x → C:\x，\\?\UNC\server\share → \\server\share。
                var final = new string(buffer, 0, (int)length);
                resolved = final.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\" + final[7..]
                    : final.StartsWith(@"\\?\", StringComparison.Ordinal) ? final[4..]
                    : final;
                return true;
            }

            // 缓冲不足时返回值是所需容量（含终止符）。
            buffer = new char[length];
        }
    }

    internal static bool IsPrivate(LocalEntry entry)
    {
        if (entry.WindowsSecurity is null || !IsCurrentAuthorityOwner(entry.Owner))
        {
            return false;
        }

        FileSystemSecurity security = entry.Kind == LocalEntryKind.Directory
            ? new DirectorySecurity()
            : new FileSecurity();
        security.SetSecurityDescriptorSddlForm(
            entry.WindowsSecurity,
            AccessControlSections.Access);
        if (!security.AreAccessRulesProtected)
        {
            return false;
        }

        var allowed = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .Where(rule => rule.AccessControlType == AccessControlType.Allow)
            .ToArray();
        return allowed.Length > 0
            && allowed.All(rule => string.Equals(
                ((SecurityIdentifier)rule.IdentityReference).Value,
                CurrentOwner,
                StringComparison.Ordinal));
    }

    private const FileSystemRights ReadOnlyFileRights = FileSystemRights.Read
        | FileSystemRights.ChangePermissions | FileSystemRights.Delete | FileSystemRights.Synchronize;

    internal static bool IsPrivateReadOnly(LocalEntry entry)
    {
        if (!IsPrivate(entry)) return false;
        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm(entry.WindowsSecurity!, AccessControlSections.Access);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>().ToArray();
        return rules.Length == 1 && rules[0].AccessControlType == AccessControlType.Allow
            && rules[0].FileSystemRights == ReadOnlyFileRights;
    }

    internal static void TightenReadOnly(FileStream stream)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(CurrentOwnerIdentifier(), ReadOnlyFileRights, AccessControlType.Allow));
        if (!SetKernelObjectSecurity(stream.SafeFileHandle,
            DaclSecurityInformation | ProtectedDaclSecurityInformation, security.GetSecurityDescriptorBinaryForm()))
            throw new IOException("failed to seal an opened local file DACL as read-only",
                new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    /// <summary>
    /// 以 <c>READ_CONTROL | WRITE_DAC</c>、no-follow 打开一个已有 entry，用于把此前已验证的 DACL
    /// 原样写回（#1249：<c>ReplaceFile</c> 不保留被替换文件的 DACL）。只做 DACL 读写，
    /// 不带 <c>WRITE_DATA</c>/<c>WRITE_OWNER</c>，因此与收紧路径同一授权面。
    /// </summary>
    /// <param name="path">要打开的 entry 路径；reparse point 不被跟随。</param>
    /// <returns>持有 <c>WRITE_DAC</c> 的 handle；调用方必须先复核 identity 再写入。</returns>
    /// <exception cref="LocalPathSecurityException">路径已消失。</exception>
    /// <exception cref="IOException">其余打开失败。</exception>
    internal static SafeFileHandle OpenDaclAuthority(string path)
    {
        var handle = CreateFile(
            ExtendedPath(path),
            FileReadAttributes | ReadControl | WriteDac,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Missing,
                $"local path for DACL restore is missing: {path}");
        }

        throw new IOException(
            $"failed to open local path for DACL restore: {path}",
            new Win32Exception(error));
    }

    /// <summary>
    /// 把一个此前已验证的 DACL 原样写回已打开的 entry。
    /// </summary>
    /// <remarks>
    /// 必须走 <c>SetKernelObjectSecurity</c> 的 DACL 段而不是托管 <c>SetAccessControl</c>：
    /// 托管路径在写入前会重新计算继承（把继承 ACE 折叠成显式 ACE 并追加父目录继承 ACE），
    /// 结果不再等于被恢复的 DACL。这里按 DACL 自身的保护位显式选择 <c>PROTECTED</c>/
    /// <c>UNPROTECTED_DACL_SECURITY_INFORMATION</c>，写入结果不取决于写回前该 entry 的保护状态。
    /// </remarks>
    /// <param name="handle">承载目标的已打开 handle，调用方保证 identity 已复核。</param>
    /// <param name="security">先前由 <see cref="Inspect(string)"/> 捕获的 DACL SDDL（Access 段）。</param>
    /// <exception cref="IOException">内核拒绝写入。</exception>
    internal static void RestoreDacl(SafeFileHandle handle, string security)
    {
        var parsed = new FileSecurity();
        parsed.SetSecurityDescriptorSddlForm(security, AccessControlSections.Access);
        var information = DaclSecurityInformation
            | (parsed.AreAccessRulesProtected
                ? ProtectedDaclSecurityInformation
                : UnprotectedDaclSecurityInformation);
        if (!SetKernelObjectSecurity(handle, information, parsed.GetSecurityDescriptorBinaryForm()))
        {
            throw new IOException(
                "failed to restore the preserved local path DACL",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    internal static bool HaveEquivalentPermissions(string? left, string? right)
    {
        if (string.Equals(left, right, StringComparison.Ordinal))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        return string.Equals(
            NormalizeDaclProvenance(left),
            NormalizeDaclProvenance(right),
            StringComparison.Ordinal);
    }

    /// <summary>
    /// 剥掉 DACL 段的继承来源标记（provenance）并对相邻完全相同的标准普通
    /// （Allow/Deny）ACE 进行幂等折叠，保留真实授权语义：
    /// 1. header 的 <c>AI</c>（auto-inherited）flag 与每个 ACE flags 字段里的
    ///    <c>ID</c>（inherited）flag。Windows 的原子发布（<c>File.Replace</c>）会
    ///    把发布目标的同一 DACL 重新报告为 auto-inherited 并把 ACE 标为
    ///    inherited（<c>D:(A;;FA;;;…)</c> → <c>D:AI(A;ID;FA;;;…)</c>）。
    /// 2. 在非受保护（无 <c>P</c> 保护位）继承目标上，<c>File.Replace</c> 发布时
    ///    会同时报告显式 ACE 与父目录继承的相同 ACE（如
    ///    <c>D:AI(A;;FA;;;SID)(A;ID;FA;;;SID)</c>），剥掉 <c>ID</c> 后产生相邻完全相同
    ///    的普通 Allow/Deny ACE。Windows AccessCheck 算法按顺序求值，相邻完全相同
    ///    的 Allow/Deny ACE 在任意安全主体和权限请求下的授权判定与单次出现完全等价。
    ///    因此仅对剥掉 provenance 后相邻完全相同的标准普通（<c>(A;</c> 或 <c>(D;</c>）
    ///    ACE 进行幂等折叠。
    /// protection（<c>P</c>）、非相邻 ACE 顺序、不同权利/主体、audit/callback/object
    /// 等非普通 ACE 及 SACL 和 owner 文本一律保持原样参与比较。
    /// </summary>
    internal static string NormalizeDaclProvenance(string security)
    {
        var dacl = security.IndexOf("D:", StringComparison.Ordinal);
        if (dacl < 0)
        {
            return security;
        }

        var contentStart = dacl + 2;
        var saclStart = security.IndexOf("S:", contentStart, StringComparison.Ordinal);
        var daclEnd = saclStart >= 0 ? saclStart : security.Length;

        var builder = new StringBuilder(security.Length);
        builder.Append(security, 0, contentStart);

        var firstAce = security.IndexOf('(', contentStart);
        var headerEnd = firstAce >= 0 && firstAce < daclEnd ? firstAce : daclEnd;
        for (var i = contentStart; i < headerEnd; i++)
        {
            // DACL header flags（P/AI/AR…）中 "AI" 只由 auto-inherited flag 产生。
            if (security[i] == 'A' && i + 1 < headerEnd && security[i + 1] == 'I')
            {
                i++;
                continue;
            }

            builder.Append(security[i]);
        }

        var index = headerEnd;
        string? previousNormalizedAce = null;
        while (index < daclEnd)
        {
            if (security[index] != '('
                || security.IndexOf(')', index) is not (>= 0 and var aceEnd)
                || aceEnd >= daclEnd)
            {
                builder.Append(security, index, daclEnd - index);
                break;
            }

            var normalizedAce = NormalizeAce(security, index, aceEnd);
            if (IsStandardPlainAce(normalizedAce)
                && string.Equals(normalizedAce, previousNormalizedAce, StringComparison.Ordinal))
            {
                // 折叠相邻、完全相同的标准普通 (A;/D;) ACE
            }
            else
            {
                builder.Append(normalizedAce);
                previousNormalizedAce = normalizedAce;
            }

            index = aceEnd + 1;
        }

        builder.Append(security, daclEnd, security.Length - daclEnd);
        return builder.ToString();
    }

    private static bool IsStandardPlainAce(string ace)
        => ace.StartsWith("(A;", StringComparison.Ordinal)
            || ace.StartsWith("(D;", StringComparison.Ordinal);

    /// <summary>
    /// 规范化一个 ACE，只剥掉其 flags 字段里的 <c>ID</c>（INHERITED_ACE）
    /// provenance token。ACE flags 是 {CI, OI, IO, NP, ID} 的二字符 token
    /// 串接，子串 "ID" 只能由 token <c>ID</c> 产生，逐字符跳过安全。
    /// </summary>
    private static string NormalizeAce(
        string security,
        int aceStart,
        int aceEnd)
    {
        var firstSemi = security.IndexOf(';', aceStart, aceEnd - aceStart);
        var secondSemi = firstSemi < 0
            ? -1
            : security.IndexOf(';', firstSemi + 1, aceEnd - firstSemi - 1);
        if (secondSemi < 0)
        {
            return security.Substring(aceStart, aceEnd - aceStart + 1);
        }

        var builder = new StringBuilder(aceEnd - aceStart + 1);
        builder.Append(security, aceStart, firstSemi - aceStart + 1);
        for (var i = firstSemi + 1; i < secondSemi; i++)
        {
            if (security[i] == 'I' && i + 1 < secondSemi && security[i + 1] == 'D')
            {
                i++;
                continue;
            }

            builder.Append(security[i]);
        }

        builder.Append(security, secondSemi, aceEnd - secondSemi + 1);
        return builder.ToString();
    }

    internal static LocalEntry Inspect(FileStream stream)
        => Inspect(stream.SafeFileHandle);

    internal static LocalEntry Inspect(SafeFileHandle handle)
    {
        var attributes = ReadAttributes(handle);
        var kind = KindOf(handle, attributes);
        var identity = Identity(handle);
        if (kind is LocalEntryKind.ReparsePoint or LocalEntryKind.Other)
        {
            return new LocalEntry(kind, identity, "", null, null);
        }

        var (owner, security) = ReadSecurity(handle);
        return new LocalEntry(kind, identity, owner, null, security);
    }

    internal static void Tighten(FileStream stream, LocalEntryKind kind)
    {
        if (kind != LocalEntryKind.RegularFile)
        {
            throw new ArgumentException("an opened file stream can only secure a regular file", nameof(kind));
        }

        Tighten(stream.SafeFileHandle, kind);
    }

    internal static void Tighten(SafeFileHandle handle, LocalEntryKind kind)
    {
        FileSystemSecurity security = kind == LocalEntryKind.Directory
            ? PrivateDirectorySecurity(includeOwner: false)
            : PrivateFileSecurity(includeOwner: false);
        var binary = security.GetSecurityDescriptorBinaryForm();
        if (!SetKernelObjectSecurity(
                handle,
                DaclSecurityInformation | ProtectedDaclSecurityInformation,
                binary))
        {
            throw new IOException(
                "failed to tighten an opened local path DACL",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    internal static void RequireGeneratedFileOwnerAndDacl(LocalEntry entry, string path)
    {
        if (string.Equals(entry.Owner, CurrentOwner, StringComparison.Ordinal))
        {
            return;
        }

        if (!string.Equals(entry.Owner, CurrentTokenOwner, StringComparison.Ordinal))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.WrongOwner,
                $"generated local file is owned by an unrelated principal: {path}");
        }

        if (!HasCurrentUserOnlyFullControlDacl(entry))
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Permissions,
                $"generated local file owned by the token default owner does not grant current-user-only FullControl: {path}");
        }
    }

    internal static void AdoptGeneratedFile(SafeFileHandle handle, LocalEntry entry)
    {
        if (string.Equals(entry.Owner, CurrentOwner, StringComparison.Ordinal))
        {
            Tighten(handle, LocalEntryKind.RegularFile);
            return;
        }

        var security = PrivateFileSecurity(includeOwner: true);
        var binary = security.GetSecurityDescriptorBinaryForm();
        if (!SetKernelObjectSecurity(
                handle,
                OwnerSecurityInformation | DaclSecurityInformation | ProtectedDaclSecurityInformation,
                binary))
        {
            throw new IOException(
                "failed to adopt a generated local file for the current user",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    internal static SafeFileHandle LockDirectory(string path)
    {
        var handle = CreateFile(
            ExtendedPath(path),
            FileTraverse | FileReadAttributes | ReadControl | WriteDac,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw new IOException(
                $"failed to lock local directory for owner-only tightening: {path}",
                new Win32Exception(error));
        }

        return handle;
    }

    internal static SafeFileHandle OpenGeneratedFile(string path)
    {
        var handle = CreateFile(
            ExtendedPath(path),
            FileReadAttributes | ReadControl | WriteDac | WriteOwner,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics | SecuritySqosPresent | SecurityAnonymous,
            IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            throw new LocalPathSecurityException(
                LocalPathSecurityFailure.Missing,
                $"required generated local file is missing: {path}");
        }

        throw new IOException(
            $"failed to open generated local file for owner-only adoption: {path}",
            new Win32Exception(error));
    }

    internal static void CreateDirectory(string path)
        => new DirectoryInfo(path).Create(PrivateDirectorySecurity(includeOwner: true));

    internal static FileStream OpenFile(
        string path,
        FileMode mode,
        FileAccess access,
        FileShare share,
        FileOptions options,
        bool requireCurrentOwner = true)
    {
        if (!requireCurrentOwner && (mode != FileMode.Open || access != FileAccess.Read))
        {
            throw new ArgumentException("owner-neutral opening is read-only");
        }

        if (mode is not FileMode.Open and not FileMode.CreateNew)
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "secure Windows open accepts only Open or CreateNew");
        }

        var desiredAccess = access switch
        {
            FileAccess.Read => GenericRead,
            FileAccess.Write => GenericWrite,
            FileAccess.ReadWrite => GenericRead | GenericWrite,
            _ => throw new ArgumentOutOfRangeException(nameof(access)),
        };
        if (requireCurrentOwner)
        {
            desiredAccess |= ReadControl | WriteDac;
        }
        var shareMode = 0u;
        if ((share & FileShare.Read) != 0)
        {
            shareMode |= FileShareRead;
        }

        if ((share & FileShare.Write) != 0)
        {
            shareMode |= FileShareWrite;
        }

        if ((share & FileShare.Delete) != 0)
        {
            shareMode |= FileShareDelete;
        }

        var flags = FileAttributeNormal
            | FileFlagOpenReparsePoint
            | FileFlagBackupSemantics
            | SecuritySqosPresent
            | SecurityAnonymous
            | unchecked((uint)(int)options);
        var handle = mode == FileMode.CreateNew
            ? CreatePrivateFile(path, desiredAccess, shareMode, flags)
            : CreateFile(
                ExtendedPath(path),
                desiredAccess,
                shareMode,
                IntPtr.Zero,
                OpenExisting,
                flags,
                IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            var mapped = requireCurrentOwner ? MapOpenFailure(path, error) : MapRegularReadFailure(path, error);
            if (mapped is LocalPathSecurityException)
            {
                throw mapped;
            }

            if (share == FileShare.None && error is ErrorSharingViolation or ErrorLockViolation)
            {
                throw new LocalPathLeaseException(
                    $"exclusive local file lease is already held: {path}",
                    new Win32Exception(error));
            }

            throw mapped;
        }

        try
        {
            var opened = requireCurrentOwner
                ? Inspect(handle)
                : new LocalEntry(KindOf(handle, ReadAttributes(handle)), "", "", null, null);
            PathSecurity.Require(opened, LocalEntryKind.RegularFile, path, requireCurrentOwner);
            return new PathBoundFileStream(
                handle,
                path,
                access,
                isAsync: (options & FileOptions.Asynchronous) != 0);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    internal static bool MoveFileNoReplace(string source, string target)
    {
        // 两侧都按同一规则加长路径前缀；目标与源在同一目录族，语义仍是 MoveFileEx 的 no-replace。
        if (MoveFileEx(ExtendedPath(source), ExtendedPath(target), MoveFileWriteThrough))
        {
            return true;
        }

        var error = Marshal.GetLastPInvokeError();
        if (error is ErrorFileExists or ErrorAlreadyExists)
        {
            return false;
        }

        throw new IOException(
            $"failed to atomically publish a new local file without replacement: {source}, {target}",
            new Win32Exception(error));
    }

    internal static SafeFileHandle OpenEntryForRename(
        SafeFileHandle parent,
        string name,
        string path)
        => OpenEntryAt(
            parent,
            name,
            path,
            DeleteAccess | FileReadAttributes | ReadControl,
            FileShareRead | FileShareWrite,
            FileOpenForBackupIntent | FileOpenReparsePoint,
            "quarantine");

    internal static SafeFileHandle OpenDirectoryAt(
        SafeFileHandle parent,
        string name,
        string path)
        => OpenEntryAt(
            parent,
            name,
            path,
            FileTraverse | FileReadAttributes | ReadControl,
            FileShareRead | FileShareWrite | FileShareDelete,
            FileOpenForBackupIntent | FileOpenReparsePoint,
            "directory traversal");

    internal static LocalEntry InspectAt(
        SafeFileHandle parent,
        string name,
        string path)
    {
        try
        {
            using var handle = OpenEntryAt(
                parent,
                name,
                path,
                FileReadAttributes | ReadControl,
                FileShareRead | FileShareWrite | FileShareDelete,
                FileOpenForBackupIntent | FileOpenReparsePoint,
                "inspection");
            return Inspect(handle);
        }
        catch (IOException ex) when (ex.InnerException is Win32Exception
        {
            NativeErrorCode: ErrorFileNotFound or ErrorPathNotFound,
        })
        {
            return LocalEntry.Missing;
        }
    }

    internal static SafeFileHandle OpenFileAt(
        SafeFileHandle parent,
        string name,
        string path)
        => OpenEntryAt(
            parent,
            name,
            path,
            GenericRead | FileReadAttributes | ReadControl,
            FileShareRead,
            FileOpenForBackupIntent | FileOpenReparsePoint,
            "bounded read");

    private static SafeFileHandle OpenEntryAt(
        SafeFileHandle parent,
        string name,
        string path,
        uint desiredAccess,
        uint shareAccess,
        uint openOptions,
        string operation)
    {
        var nameBuffer = Marshal.StringToHGlobalUni(name);
        var unicodeStringBuffer = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        var parentAdded = false;
        try
        {
            var unicodeString = new UnicodeString
            {
                Length = checked((ushort)(name.Length * sizeof(char))),
                MaximumLength = checked((ushort)((name.Length + 1) * sizeof(char))),
                Buffer = nameBuffer,
            };
            Marshal.StructureToPtr(unicodeString, unicodeStringBuffer, fDeleteOld: false);
            parent.DangerousAddRef(ref parentAdded);
            var attributes = new ObjectAttributes
            {
                Length = (uint)Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = parent.DangerousGetHandle(),
                ObjectName = unicodeStringBuffer,
                Attributes = ObjectCaseInsensitive,
            };
            var status = NtOpenFile(
                out var nativeHandle,
                desiredAccess,
                ref attributes,
                out _,
                shareAccess,
                openOptions);
            if (status >= 0)
            {
                return new SafeFileHandle(nativeHandle, ownsHandle: true);
            }

            throw new IOException(
                $"failed to open an exact parent-bound local entry for {operation}: {path}",
                new Win32Exception(unchecked((int)RtlNtStatusToDosError(status))));
        }
        finally
        {
            if (parentAdded)
            {
                parent.DangerousRelease();
            }

            Marshal.FreeHGlobal(unicodeStringBuffer);
            Marshal.FreeHGlobal(nameBuffer);
        }
    }

    internal static bool MoveEntryNoReplace(
        SafeFileHandle source,
        SafeFileHandle targetParent,
        string targetName)
    {
        var name = System.Text.Encoding.Unicode.GetBytes(targetName);
        var rootOffset = IntPtr.Size == 8 ? 8 : 4;
        var lengthOffset = rootOffset + IntPtr.Size;
        var nameOffset = lengthOffset + sizeof(int);
        var structureSize = IntPtr.Size == 8 ? 24 : 16;
        var bufferSize = checked(structureSize + name.Length);
        var buffer = Marshal.AllocHGlobal(bufferSize);
        var parentAdded = false;
        try
        {
            for (var offset = 0; offset < nameOffset; offset += sizeof(int))
            {
                Marshal.WriteInt32(buffer, offset, 0);
            }

            targetParent.DangerousAddRef(ref parentAdded);
            Marshal.WriteIntPtr(buffer, rootOffset, targetParent.DangerousGetHandle());
            Marshal.WriteInt32(buffer, lengthOffset, name.Length);
            Marshal.Copy(name, 0, IntPtr.Add(buffer, nameOffset), name.Length);
            var status = NtSetInformationFile(
                source,
                out _,
                buffer,
                (uint)bufferSize,
                FileRenameInformationClass);
            if (status >= 0)
            {
                return true;
            }

            var error = unchecked((int)RtlNtStatusToDosError(status));
            if (error is ErrorFileExists or ErrorAlreadyExists)
            {
                return false;
            }

            throw new IOException(
                $"failed to move an exact local entry without replacement: {targetName}",
                new Win32Exception(error));
        }
        finally
        {
            if (parentAdded)
            {
                targetParent.DangerousRelease();
            }

            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static void DeleteEntry(SafeFileHandle handle)
    {
        var disposition = new FileDispositionInfoEx
        {
            Flags = FileDispositionDelete
                | FileDispositionPosixSemantics
                | FileDispositionIgnoreReadOnlyAttribute,
        };
        if (!SetFileDisposition(
                handle,
                FileDispositionInfoExClass,
                ref disposition,
                (uint)Marshal.SizeOf<FileDispositionInfoEx>()))
        {
            throw new IOException(
                "failed to delete an exact quarantined local entry by handle",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
    }

    private static DirectorySecurity PrivateDirectorySecurity(bool includeOwner)
    {
        var owner = CurrentOwnerIdentifier();
        var security = new DirectorySecurity();
        if (includeOwner)
        {
            security.SetOwner(owner);
        }

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            owner,
            FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None,
            AccessControlType.Allow));
        return security;
    }

    private static FileSecurity PrivateFileSecurity(bool includeOwner)
    {
        var owner = CurrentOwnerIdentifier();
        var security = new FileSecurity();
        if (includeOwner)
        {
            security.SetOwner(owner);
        }

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            owner,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        return security;
    }

    private static SecurityIdentifier CurrentOwnerIdentifier()
        => WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("current Windows identity has no SID");

    private static bool HasCurrentUserOnlyFullControlDacl(LocalEntry entry)
    {
        if (entry.WindowsSecurity is null)
        {
            return false;
        }

        var descriptor = new RawSecurityDescriptor(entry.WindowsSecurity);
        if ((descriptor.ControlFlags & ControlFlags.DiscretionaryAclPresent) == 0
            || descriptor.DiscretionaryAcl is null)
        {
            return false;
        }

        var security = new FileSecurity();
        security.SetSecurityDescriptorSddlForm(
            entry.WindowsSecurity,
            AccessControlSections.Access);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier))
            .OfType<FileSystemAccessRule>()
            .ToArray();
        if (rules.Length == 0
            || rules.Any(rule =>
                rule.AccessControlType != AccessControlType.Allow
                || !string.Equals(
                    ((SecurityIdentifier)rule.IdentityReference).Value,
                    CurrentOwner,
                    StringComparison.Ordinal)))
        {
            return false;
        }

        var effectiveRights = rules
            .Where(rule => (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0)
            .Aggregate(
                (FileSystemRights)0,
                (rights, rule) => rights | rule.FileSystemRights);
        return (effectiveRights & FileSystemRights.FullControl) == FileSystemRights.FullControl;
    }

    internal static bool IsTrustedAuthority(string sid)
        => string.Equals(sid, CurrentOwner, StringComparison.Ordinal)
            || string.Equals(
                sid,
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value,
                StringComparison.Ordinal)
            || string.Equals(
                sid,
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null).Value,
                StringComparison.Ordinal)
            || string.Equals(sid, TrustedInstallerSid, StringComparison.Ordinal);

    private static bool IsTrustedDirectoryAuthority(string sid, string path)
        => IsTrustedAuthority(sid)
            || IsLocalVolumeRoot(path)
            && string.Equals(
                sid,
                new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null).Value,
                StringComparison.Ordinal);

    private static bool IsLocalVolumeRoot(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full);
        return root is not null
            && root.Length == 3
            && char.IsAsciiLetter(root[0])
            && root[1] == Path.VolumeSeparatorChar
            && root[2] == Path.DirectorySeparatorChar
            && string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
    }

    private static SafeFileHandle CreatePrivateFile(
        string path,
        uint desiredAccess,
        uint shareMode,
        uint flags)
    {
        var descriptor = PrivateFileSecurity(includeOwner: true).GetSecurityDescriptorBinaryForm();
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var attributes = new SecurityAttributes
            {
                Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                SecurityDescriptor = pinned.AddrOfPinnedObject(),
                InheritHandle = 0,
            };
            return CreateFileWithSecurity(
                ExtendedPath(path),
                desiredAccess,
                shareMode,
                ref attributes,
                CreateNew,
                flags,
                IntPtr.Zero);
        }
        finally
        {
            pinned.Free();
        }
    }

    private static Exception MapRegularReadFailure(string path, int error)
    {
        var inner = new Win32Exception(error);
        return error switch
        {
            ErrorFileNotFound or ErrorPathNotFound => new LocalPathSecurityException(
                LocalPathSecurityFailure.Missing, $"file is missing: {path}", inner),
            5 => new UnauthorizedAccessException($"file is not readable: {path}", inner),
            _ => new IOException($"failed to open regular file: {path}", inner),
        };
    }

    private static Exception MapOpenFailure(string path, int error)
    {
        try
        {
            PathSecurity.RequireOwnerControlledDirectoryChain(
                Path.GetDirectoryName(Path.GetFullPath(path))
                    ?? throw new IOException($"local file has no parent directory: {path}"));
            var entry = Inspect(path);
            if (entry.Kind != LocalEntryKind.Missing)
            {
                PathSecurity.Require(entry, LocalEntryKind.RegularFile, path);
            }
        }
        catch (LocalPathSecurityException security)
        {
            return security;
        }
        catch (IOException)
        {
            // Preserve the original CreateFile error when metadata is inconclusive.
        }

        return new IOException(
            $"failed to open local file without following reparse points: {path}",
            new Win32Exception(error));
    }

    internal static LocalFileContentVersion CaptureContentVersion(FileStream stream)
    {
        var handle = stream.SafeFileHandle;
        var basic = default(FileBasicInfo);
        if (!GetFileBasicInfo(handle, FileBasicInfoClass, ref basic, Marshal.SizeOf<FileBasicInfo>()))
        {
            throw new IOException(
                "failed to read opened local file timestamps",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return new LocalFileContentVersion(
            Identity(handle),
            RandomAccess.GetLength(handle),
            FileTimeNanoseconds(basic.LastWriteTime),
            FileTimeNanoseconds(basic.ChangeTime));
    }

    private static long FileTimeNanoseconds(long fileTime)
        => checked((fileTime - 116_444_736_000_000_000L) * 100L);

    internal static string Identity(SafeFileHandle handle)
    {
        var info = new FileIdInfo { FileId = new byte[16] };
        if (!GetFileInformationByHandleEx(handle, FileIdInfoClass, ref info, Marshal.SizeOf<FileIdInfo>()))
        {
            throw new IOException(
                "failed to read an opened local file identity",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return $"{info.VolumeSerialNumber:x16}:{Convert.ToHexString(info.FileId)}";
    }

    internal static bool RefersToPath(FileStream stream, string path)
        => RefersToPath(stream.SafeFileHandle, path);

    internal static bool RefersToPath(SafeFileHandle handle, string path)
    {
        var opened = InspectIdentity(handle);
        var atPath = InspectPathIdentity(path);
        return opened.Kind == atPath.Kind
            && string.Equals(opened.Identity, atPath.Identity, StringComparison.Ordinal);
    }

    private static LocalEntry InspectPathIdentity(string path)
    {
        // A zero-access metadata handle remains compatible with an existing
        // FileShare.None handle.  Sharing every access category also avoids
        // blocking the already-open handle while FileId binds the path without
        // falling back to a string comparison.
        using var handle = CreateFile(
            ExtendedPath(path),
            desiredAccess: 0,
            FileShareRead | FileShareWrite | FileShareDelete,
            IntPtr.Zero,
            OpenExisting,
            FileFlagOpenReparsePoint | FileFlagBackupSemantics,
            IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            return InspectIdentity(handle);
        }

        var error = Marshal.GetLastPInvokeError();
        if (error is ErrorFileNotFound or ErrorPathNotFound)
        {
            return LocalEntry.Missing;
        }

        throw new IOException(
            $"failed to bind an opened handle to its local path identity: {path}",
            new Win32Exception(error));
    }

    private static LocalEntry InspectIdentity(SafeFileHandle handle)
    {
        var attributes = ReadAttributes(handle);
        var kind = KindOf(handle, attributes);
        return new LocalEntry(kind, Identity(handle), "", null, null);
    }

    private static FileAttributeTagInfo ReadAttributes(SafeFileHandle handle)
    {
        var attributes = new FileAttributeTagInfo();
        if (!GetFileAttributeTagInfo(
                handle,
                FileAttributeTagInfoClass,
                ref attributes,
                Marshal.SizeOf<FileAttributeTagInfo>()))
        {
            throw new IOException(
                "failed to read opened local path attributes",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return attributes;
    }

    private static LocalEntryKind KindOf(SafeFileHandle handle, FileAttributeTagInfo attributes)
        => (attributes.FileAttributes & FileAttributeReparsePoint) != 0
            ? LocalEntryKind.ReparsePoint
            : GetFileType(handle) != FileTypeDisk
                ? LocalEntryKind.Other
                : (attributes.FileAttributes & FileAttributeDirectory) != 0
                    ? LocalEntryKind.Directory
                    : LocalEntryKind.RegularFile;

    private static (string Owner, string Security) ReadSecurity(SafeFileHandle handle)
    {
        const uint requested = OwnerSecurityInformation | DaclSecurityInformation;
        if (GetKernelObjectSecurity(handle, requested, null, 0, out var required))
        {
            throw new IOException("opened local path returned an empty security descriptor");
        }

        var error = Marshal.GetLastPInvokeError();
        if (error != ErrorInsufficientBuffer || required == 0)
        {
            throw new IOException(
                "failed to determine opened local path security descriptor size",
                new Win32Exception(error));
        }

        var binary = new byte[required];
        if (!GetKernelObjectSecurity(handle, requested, binary, required, out _))
        {
            throw new IOException(
                "failed to read opened local path security descriptor",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        var security = new RawSecurityDescriptor(binary, 0);
        var owner = security.Owner?.Value
            ?? throw new IOException("opened local path owner could not be resolved");
        return (owner, security.GetSddlForm(AccessControlSections.Access));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        internal uint FileAttributes;

        internal uint ReparseTag;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileBasicInfo
    {
        internal long CreationTime;
        internal long LastAccessTime;
        internal long LastWriteTime;
        internal long ChangeTime;
        internal uint FileAttributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        internal ulong VolumeSerialNumber;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)]
        internal byte[] FileId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;

        internal IntPtr SecurityDescriptor;

        internal int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoEx
    {
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        internal ushort Length;

        internal ushort MaximumLength;

        internal IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        internal uint Length;

        internal IntPtr RootDirectory;

        internal IntPtr ObjectName;

        internal uint Attributes;

        internal IntPtr SecurityDescriptor;

        internal IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        internal IntPtr Status;

        internal UIntPtr Information;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileWithSecurity(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        ref SecurityAttributes securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string existingFileName, string newFileName, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileIdInfo fileInformation,
        int bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file,
        int fileInformationClass,
        IntPtr fileInformation,
        uint bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileDisposition(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileDispositionInfoEx fileInformation,
        uint bufferSize);

    [DllImport("ntdll.dll")]
    private static extern int NtOpenFile(
        out IntPtr fileHandle,
        uint desiredAccess,
        ref ObjectAttributes objectAttributes,
        out IoStatusBlock ioStatusBlock,
        uint shareAccess,
        uint openOptions);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(
        SafeFileHandle fileHandle,
        out IoStatusBlock ioStatusBlock,
        IntPtr fileInformation,
        uint length,
        int fileInformationClass);

    [DllImport("ntdll.dll")]
    private static extern uint RtlNtStatusToDosError(int status);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileBasicInfo(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileBasicInfo fileInformation,
        int bufferSize);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributeTagInfo(
        SafeFileHandle file,
        int fileInformationClass,
        ref FileAttributeTagInfo fileInformation,
        int bufferSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandle(
        SafeFileHandle file,
        [Out] char[] filePath,
        uint filePathLength,
        uint flags);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(
        SafeFileHandle handle,
        uint requestedInformation,
        [Out] byte[]? securityDescriptor,
        uint length,
        out uint lengthNeeded);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetKernelObjectSecurity(
        SafeFileHandle handle,
        uint securityInformation,
        byte[] securityDescriptor);
}
#pragma warning restore CA1416
