using System.Runtime.CompilerServices;
using Longe.Core;

namespace Longe.Sandbox;

/// <summary>
/// 构建者会话的收窄文件域（v0.24 #self-evolution 收口）：控制器创建的 builder 会话
/// 在 <see cref="SandboxPolicy.WorkspaceWrite"/> 之外再声明一份可读/可写根清单与环境
/// 覆写，seatbelt profile 与进程内 fs 门都按它裁剪——普通会话不受任何影响
/// （workspace-write/read-only/danger-full-access 语义不变，dsh 对齐）。
/// </summary>
/// <param name="ReadRoots">
/// 允许读取的 canonical 绝对路径根（经 <c>LocalRealPath</c>/realpath 规范化、no-follow）。
/// 进程内 fs 读取按 canonical target key 前缀判定；seatbelt 按 subpath 放行——两条路径对
/// 项目内指向禁区的符号链接都 fail closed。
/// </param>
/// <param name="WriteRoots">允许写入的 canonical 绝对路径根（替代 <see cref="SandboxPolicy.WorkspaceWrite"/> 的缺省可写集）。</param>
/// <param name="Environment">
/// 子进程环境覆写（如 <c>HOME</c>/<c>TMPDIR</c> 指向项目内私有目录）：
/// 只在启动时并入 <c>SubprocessSpawnSpec.Environment</c>，进程外再无 env 泄漏渠道。
/// </param>
public sealed record SessionSandboxScope
{
    /// <summary>Creates a scope; 根清单只收规范化绝对路径，脏输入 fail closed。</summary>
    public SessionSandboxScope(
        IReadOnlyList<string> readRoots,
        IReadOnlyList<string> writeRoots,
        IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(readRoots);
        ArgumentNullException.ThrowIfNull(writeRoots);
        ArgumentNullException.ThrowIfNull(environment);
        if (readRoots.Count == 0 || writeRoots.Count == 0)
        {
            throw new ArgumentException("sandbox scope requires at least one readable and one writable root");
        }
        foreach (var root in readRoots.Concat(writeRoots))
        {
            if (string.IsNullOrWhiteSpace(root) || !Path.IsPathFullyQualified(root))
            {
                throw new ArgumentException($"sandbox scope root must be an absolute path: '{root}'");
            }
        }
        ReadRoots = readRoots;
        WriteRoots = writeRoots;
        Environment = environment;
    }

    /// <summary>允许读取的 canonical 绝对路径根。</summary>
    public IReadOnlyList<string> ReadRoots { get; }

    /// <summary>允许写入的 canonical 绝对路径根。</summary>
    public IReadOnlyList<string> WriteRoots { get; }

    /// <summary>子进程环境覆写（如 HOME/TMPDIR）。</summary>
    public IReadOnlyDictionary<string, string> Environment { get; }
}

/// <summary>
/// Provider-neutral builder-scope registry：控制器按 exact <see cref="ISession"/>
/// 登记收窄域，沙箱 provider 在每次快照时按 ambient 会话查询。作用域只经
/// <see cref="Register"/> 进入——会话本身写不了；unregistered = 无收窄（普通会话语义）。
/// </summary>
public interface ISessionSandboxScopes
{
    /// <summary>为一个 exact 会话登记收窄域；重复登记同一 exact 会话即失败。</summary>
    void Register(ISession session, SessionSandboxScope scope);

    /// <summary>移除一个 exact 会话的收窄域（构建结束/会话回收时）。</summary>
    void Clear(ISession session);

    /// <summary>返回会话的收窄域；未登记返回 <see langword="null"/>（无收窄）。</summary>
    SessionSandboxScope? Get(ISession session);
}

/// <summary>
/// 进程内实现：exact 会话引用即键，会话回收后条目随 GC 消失。
/// 表本体是进程级 static（AGENTS.md 共享身份边界允许 host-object 键控的
/// <see cref="ConditionalWeakTable{TKey, TValue}"/>，与 <see cref="SessionPolicyGate"/>
/// 同一模式）：收窄域是构建者会话的安全属性，HMR 重挂载 sandbox provider
/// 产生新注册表实例时不能让存活构建者静默落回无收窄——否则进程内 fs 门与
/// seatbelt profile 都会放行禁区读。键是 exact ISession，同一进程内无论哪一
/// 代 provider 都能看到同一份登记；ISession 会话对象回收后键随 GC 消失，不
/// 泄漏。
/// </summary>
public sealed class SessionSandboxScopes : ISessionSandboxScopes
{
    private static readonly ConditionalWeakTable<ISession, Entry> Scopes = new();

    /// <inheritdoc />
    public void Register(ISession session, SessionSandboxScope scope)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(scope);
        if (Scopes.TryGetValue(session, out _))
        {
            throw new SandboxException(
                SandboxErrorCodes.BadWorkspace,
                "sandbox scope is already registered for this session");
        }
        Scopes.Add(session, new Entry(scope));
    }

    /// <inheritdoc />
    public void Clear(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        Scopes.Remove(session);
    }

    /// <inheritdoc />
    public SessionSandboxScope? Get(ISession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return Scopes.TryGetValue(session, out var entry) ? entry.Scope : null;
    }

    private sealed class Entry(SessionSandboxScope scope)
    {
        public SessionSandboxScope Scope { get; } = scope;
    }
}
