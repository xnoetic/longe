namespace Longe.Skill.Library.Local.Tests;

/// <summary>
/// #122：库目录和导出记录目录只收宿主显式传入的绝对路径；本机发现取不到绝对的用户主目录时，
/// 不留相对路径的根，免得扫描跟着当前工作目录走进项目里的技能目录（技能库 R-1）。
/// 改 <c>HOME</c> 的用例与同套件其余改环境变量的测试同在串行 collection，并配
/// <see cref="EnvironmentScope"/> 快照恢复。
/// </summary>
[Collection(SkillLibraryEnvironmentCollection.Name)]
public sealed class ExplicitRootTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "longe-skill-roots-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void Library_rejects_a_blank_directory()
        => Assert.Throws<ArgumentException>(() => new LocalSkillLibrary("   "));

    [Fact]
    public void Library_rejects_a_relative_directory_without_creating_it()
    {
        var relative = "skill-library-" + Guid.NewGuid().ToString("N");
        Assert.Throws<ArgumentException>(() => new LocalSkillLibrary(relative));
        Assert.False(Directory.Exists(Path.GetFullPath(relative)));
    }

    [Fact]
    public void Exports_reject_a_blank_directory()
    {
        using var library = new LocalSkillLibrary(Path.Combine(_root, "library"));
        Assert.Throws<ArgumentException>(() => new LocalSkillExports("   ", library));
    }

    [Fact]
    public void Exports_reject_a_relative_directory_without_creating_it()
    {
        var relative = "skill-exports-" + Guid.NewGuid().ToString("N");
        using var library = new LocalSkillLibrary(Path.Combine(_root, "library"));
        Assert.Throws<ArgumentException>(() => new LocalSkillExports(relative, library));
        Assert.False(Directory.Exists(Path.GetFullPath(relative)));
    }

    [Fact]
    public void Discovery_keeps_no_relative_root_when_home_is_not_absolute()
    {
        if (OperatingSystem.IsWindows()) return; // Windows 的用户主目录不取自 HOME。
        using var environment = new EnvironmentScope(nameof(ExplicitRootTests))
            .Set("HOME", "relative-home")
            .Set("XDG_CONFIG_HOME", "relative-xdg")
            .Set("CODEX_HOME", "relative-codex")
            .Set("CLAUDE_CONFIG_DIR", "relative-claude");
        var roots = LocalSkillDiscovery.DefaultRoots();
        Assert.Empty(roots);
    }

    [Fact]
    public void Discovery_keeps_the_roots_under_an_absolute_home()
    {
        if (OperatingSystem.IsWindows()) return; // Windows 的用户主目录不取自 HOME。
        var home = Path.Combine(_root, "home");
        Directory.CreateDirectory(home);
        using var environment = new EnvironmentScope(nameof(ExplicitRootTests))
            .Set("HOME", home)
            .Set("XDG_CONFIG_HOME", null);
        var roots = LocalSkillDiscovery.DefaultRoots();
        Assert.Contains(roots, root => root.Location == Path.Combine(home, ".agents", "skills"));
        Assert.Contains(roots, root => root.Location == Path.Combine(home, ".claude", "skills"));
    }
}
