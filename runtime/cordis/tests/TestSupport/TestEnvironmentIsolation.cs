using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Longe.TestSupport;

/// <summary>
/// 测试进程环境隔离：每个测试程序集加载时，把 <c>LONGE_AGENTS_HOME</c> 与 <c>LONGE_HOME</c>
/// 指向进程私有的 owner-only 临时目录。
/// </summary>
/// <remarks>
/// <para>
/// <c>LONGE_AGENTS_HOME</c>（#923）：让进程内组合读到「不存在」的用户全局指令，而不是开发者真实的
/// <c>~/.agents/AGENTS.md</c>；上游 e2e 同样为每个进程显式设置 <c>DSH_AGENTS_HOME</c>。
/// </para>
/// <para>
/// <c>LONGE_HOME</c>（#1276）：<c>web</c> / <c>headless</c> / <c>cli</c> 组合自 #1233 起带
/// <c>debug-host</c> 行，<c>HostLogPlugin</c> 把 <c>host-&lt;日期&gt;-&lt;pid&gt;.ndjson</c> 写进
/// <see cref="BootPaths.Home"/> 的 <c>logs/</c>。任何没有显式 home 的 boot（进程内组合、以及继承
/// 环境的子进程）都会落到默认的 <c>~/.longe</c>，因此这里在**进程级**把 home 指到临时目录：
/// 每个用例不必各自隔离，例外（要验证默认 home 语义的用例）用
/// <see cref="EnvironmentScope"/> / 显式 home 覆盖，改完用 <see cref="RestoreHome"/> 回到隔离值。
/// </para>
/// <para>
/// 本类型由 <c>Directory.Build.targets</c> 编进每个测试程序集，<see cref="ModuleInitializer"/>
/// 在任何测试代码与子进程之前执行。需要「完全没有 LONGE_HOME」的用例请用
/// <see cref="EnvironmentScope"/>（它按快照恢复，不会把隔离值清掉）。
/// </para>
/// <para>
/// 只在**默认** <see cref="AssemblyLoadContext"/> 里做进程级装配（#1371）：ALC 回收用例会把
/// 测试程序集本身再装进一个 <c>isCollectible: true</c> 的 ALC，其模块初始化器此刻也会跑。
/// 模块初始化器若往进程级事件上挂委托，委托的<b>方法</b>属于那个可回收模块，
/// <see cref="AppDomain.ProcessExit"/> 是进程级根，于是该副本永远回收不掉，用例的
/// 「必须被回收」断言被测试脚手架自己打破。可回收副本因此直接返回：环境变量已由默认
/// 副本设置过，进程级清理也只该由默认副本登记一次。
/// </para>
/// </remarks>
internal static class TestEnvironmentIsolation
{
    private const string HomeVariable = "LONGE_HOME";
    private const string AgentsHomeVariable = "LONGE_AGENTS_HOME";

    private static readonly string ProcessHome = CreateProcessHome();

    /// <summary>本测试进程私有的 Longe home（owner-only 临时目录，进程退出时删除）。</summary>
    internal static string Home => ProcessHome;

    /// <summary>
    /// 把 <c>LONGE_HOME</c> 恢复成进程私有的临时 home。用例临时把它清空或改成别的值之后调用，
    /// 避免后续用例（以及它们派生的子进程）落回开发者真实的 <c>~/.longe</c>。
    /// </summary>
    internal static void RestoreHome() => Environment.SetEnvironmentVariable(HomeVariable, ProcessHome);

#pragma warning disable CA2255 // 测试程序集的进程级环境必须先于任何测试代码与子进程生效。
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Isolate()
    {
        // 见类型注释（#1371）：可回收 ALC 里的副本不得再登记任何进程级根。
        // 用 GetExecutingAssembly 而不是 typeof：本文件被链接进每个测试程序集，引用了别的测试程序集
        // 且对其内部可见的工程里，按名字取类型会有歧义（CS0436）。
        if (AssemblyLoadContext.GetLoadContext(System.Reflection.Assembly.GetExecutingAssembly())
            is { IsCollectible: true })
        {
            return;
        }

        Environment.SetEnvironmentVariable(
            AgentsHomeVariable,
            Path.Combine(ProcessHome, "absent-agents-home"));
        RestoreHome();
        AppDomain.CurrentDomain.ProcessExit += static (_, _) => TryDelete(ProcessHome);
    }

    /// <summary>创建一个 owner-only 的进程私有目录；POSIX 上显式 0700。</summary>
    /// <returns>目录绝对路径。</returns>
    private static string CreateProcessHome()
    {
        var root = Path.Combine(Path.GetTempPath(), $"longe-tests-home-{Environment.ProcessId}");
        Directory.CreateDirectory(root);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                root,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return root;
    }

    private static void TryDelete(string root)
    {
        try
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
