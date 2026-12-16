using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;

namespace Longe.Terminal;

public sealed record ShellChoice(string Name,string Path);

/// <summary>S-45, S-47. Which shells exist, how each starts, and the private files that add suggestions.</summary>
internal static class ShellCatalog
{
    private static readonly string[] Candidates=["zsh","bash","fish","pwsh"];
    // Same policy as longe-legacy EnvironmentScrub: secrets handed to the Host stay with the Host.
    private static readonly Regex Sensitive=new("KEY|PASSWORD|SECRET|TOKEN",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant);
    private static readonly string[] HostOnly=["DOTNET_ENVIRONMENT","DOTNET_URLS","DOTNET_CLI_TELEMETRY_OPTOUT",
        "ASPNETCORE_ENVIRONMENT","ASPNETCORE_URLS","ZDOTDIR","PWD","OLDPWD","SHLVL","TERM_PROGRAM","TERM_PROGRAM_VERSION",
        "TERM_SESSION_ID","COLUMNS","LINES","TMUX","TMUX_PANE"];

    /// <summary>The account's own shell first. Names are unique, so /bin/bash hides /usr/bin/bash.</summary>
    internal static ShellChoice[] Find()
    {
        var found=new List<ShellChoice>();
        void Add(string? path)
        {
            if (path==null || !Path.IsPathFullyQualified(path) || !Executable(path)) return;
            var name=Path.GetFileName(path);
            if (found.All(s=>s.Name!=name)) found.Add(new(name,path));
        }
        Add(Environment.GetEnvironmentVariable("SHELL"));
        var folders=(Environment.GetEnvironmentVariable("PATH") ?? "").Split(':')
            .Concat(["/bin","/usr/bin","/usr/local/bin","/opt/homebrew/bin"]).Where(Path.IsPathFullyQualified).Distinct().ToArray();
        foreach (var name in Candidates)
            Add(folders.Select(f=>Path.Combine(f,name)).FirstOrDefault(Executable));
        if (found.Count==0) Add("/bin/sh");
        return found.ToArray();
    }

    private static bool Executable(string path)
    {
        try
        {
            return File.Exists(path) && !OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute|UnixFileMode.GroupExecute|UnixFileMode.OtherExecute))!=0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static Dictionary<string,string> Environments(IDictionary? source=null)
    {
        var env=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach (DictionaryEntry e in source ?? Environment.GetEnvironmentVariables())
            if (e is {Key:string key,Value:string value} && !Sensitive.IsMatch(key) && !HostOnly.Contains(key) &&
                !key.StartsWith("LONGE_",StringComparison.OrdinalIgnoreCase))
                env[key]=value;
        env["TERM"]="xterm-256color";
        env["COLORTERM"]="truecolor";
        env["TERM_PROGRAM"]="Longe";
        if (!env.ContainsKey("LANG") && !env.ContainsKey("LC_ALL")) env["LANG"]=OperatingSystem.IsMacOS() ? "en_US.UTF-8" : "C.UTF-8";
        return env;
    }

    /// <summary>R-23. Only these shells report the line that was typed, and only they are handed the mark.</summary>
    internal static bool Reports(ShellChoice shell)=>shell.Name is "zsh" or "bash" or "fish";

    /// <summary>Start-up arguments. Nothing in the user's own configuration is edited.</summary>
    internal static (string[] Args,Dictionary<string,string> Extra) Launch(ShellChoice shell,string scripts,string own,
        string? mark,IDictionary? source=null)
    {
        var extra=new Dictionary<string,string> {["LONGE_TERMINAL_DIR"]=own,["SHELL"]=shell.Path};
        if (mark!=null) extra["LONGE_TERMINAL_MARK"]=mark;
        switch (shell.Name)
        {
            case "zsh":
                if ((source ?? Environment.GetEnvironmentVariables())["ZDOTDIR"] is string {Length:>0} original) extra["LONGE_USER_ZDOTDIR"]=original;
                extra["ZDOTDIR"]=scripts;
                return (["-i"],extra);
            case "bash": return (["--rcfile",Path.Combine(scripts,"bashrc"),"-i"],extra);
            case "fish": return (["-i","-C","source '"+Path.Combine(scripts,"longe.fish").Replace("'","\\'")+"'"],extra);
            case "pwsh": return (["-NoLogo"],extra);
            default: return (["-i"],extra);
        }
    }

    /// <summary>Write the scripts into the Host's private run directory.</summary>
    internal static void Publish(string scripts,IReadOnlyList<string> helper)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        const UnixFileMode file=UnixFileMode.UserRead|UnixFileMode.UserWrite;
        Directory.CreateDirectory(scripts,file|UnixFileMode.UserExecute);
        void Put(string name,string text,UnixFileMode mode=file)
        {
            using var stream=new FileStream(Path.Combine(scripts,name),new FileStreamOptions
                {Mode=FileMode.CreateNew,Access=FileAccess.Write,UnixCreateMode=mode});
            using var writer=new StreamWriter(stream);
            writer.Write(text);
        }
        Put(".zshenv",Script("zshenv.zsh"));
        Put(".zshrc",Script("zshrc.zsh"));
        Put("longe.zsh",Script("prompt.zsh")+"\n"+Script("autosuggest.zsh"));
        Put("bashrc","[ -f ~/.bashrc ] && . ~/.bashrc\n"+Script("longe.bash"));
        Put("longe.fish",Script("longe.fish"));
        Put("suggest","#!/bin/sh\nexec "+string.Join(' ',helper.Select(Quote))+" _ suggest \"$1\"\n",file|UnixFileMode.UserExecute);
    }

    private static string Quote(string word)=>"'"+word.Replace("'","'\\''")+"'";
    private static string Script(string name)
    {
        using var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("terminal/"+name) ??
            throw new InvalidOperationException("Missing terminal script "+name);
        return new StreamReader(stream).ReadToEnd();
    }
}
