using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using Longe.Core;

namespace Longe.Host;

// R-5 / W06. Only the owner surface can request a system chooser. The result is
// still a suggestion. Selection, preview and grants run through their own checks.
internal static class ProjectPicker
{
    internal const string ProjectPrompt = "选择本次使用的项目文件夹";
    // R-24. Packing chooses the application folder through the same system chooser.
    internal const string PackPrompt = "选择要打包的应用文件夹";
    internal const string InstructionsPrompt = "选择用户级指令目录（仅读取其中的 AGENTS.md / CLAUDE.md）";
    private static Func<string, CancellationToken, Task<string>>? shellPicker;

    /// <summary>R-62 (docs/desktop-app-plan.md §4.4). Under --shell-pipe, folder picking goes to the
    /// native shell NSOpenPanel over the bidirectional control pipe instead of spawning osascript.</summary>
    internal static void BindShellPicker(Func<string, CancellationToken, Task<string>>? handler) =>
        shellPicker = handler;

    internal static ProcessStartInfo Command(bool linux, string prompt = ProjectPrompt)
    {
        var options=new ProcessStartInfo(linux?"/usr/bin/zenity":"/usr/bin/osascript")
        {
            WorkingDirectory="/",UseShellExecute=false,RedirectStandardInput=true,
            RedirectStandardOutput=true,RedirectStandardError=true,StandardOutputEncoding=new UTF8Encoding(false,true)
        };
        options.Environment.Clear();
        if (linux)
        {
            options.ArgumentList.Add("--file-selection");
            options.ArgumentList.Add("--directory");
            options.ArgumentList.Add("--title=" + prompt);
            options.Environment["LANG"]="C.UTF-8";
            options.Environment["GIO_USE_VFS"]="local";
            foreach (var name in new[]{"DISPLAY","WAYLAND_DISPLAY","XDG_RUNTIME_DIR","XAUTHORITY"})
                if (Environment.GetEnvironmentVariable(name) is {Length:>0} value)
                    options.Environment[name]=value;
        }
        else
        {
            options.ArgumentList.Add("-e");
            options.ArgumentList.Add("POSIX path of (choose folder with prompt \"" + prompt + "\")");
        }
        return options;
    }

    internal static string Result(int exit,string output)
    {
        if (exit!=0) return "";
        // Strip only the helper's single terminator. Ambiguous/multiline paths
        // must never silently turn into the name of another directory.
        if (!output.EndsWith('\n')) throw new HostError("BAD_PATH");
        string path=output[..^1];
        if (path.Length>4096 || !path.StartsWith('/') || path.StartsWith("//",StringComparison.Ordinal) ||
            path.Any(char.IsControl) || path.TrimEnd()!=path) throw new HostError("BAD_PATH");
        return path;
    }

    internal static async Task<IResult> ChooseAsync(ApplicationCenter center,ServiceRequest request,
        CancellationToken token)
    {
        if (request.Operation!="picker" || !(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()))
            throw new HostError("UNAVAILABLE");
        _=await center.DecideAsync(request);
        var root=await RunAsync(ProjectPrompt,token);
        _=await center.DecideAsync(request);
        return Results.Json(new RootPayload(root), HostJsonContext.Strict.RootPayload);
    }

    // The chooser's answer is a suggestion; every later step checks the folder again. Empty when cancelled.
    internal static async Task<string> RunAsync(string prompt,CancellationToken token)
    {
        if (shellPicker is { } nativePicker)
        {
            var chosen = await nativePicker(prompt, token);
            return string.IsNullOrEmpty(chosen) ? "" : Result(0, chosen + "\n");
        }
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())) throw new HostError("UNAVAILABLE");
        var options=Command(OperatingSystem.IsLinux(),prompt);
        if (!File.Exists(options.FileName)) throw new HostError("UNAVAILABLE");
        try
        {
            using var chooser=Process.Start(options) ?? throw new HostError("UNAVAILABLE");
            try
            {
                chooser.StandardInput.Close();
                var drain=chooser.StandardError.BaseStream.CopyToAsync(Stream.Null,token);
                var chars=new char[4098];
                int read=await chooser.StandardOutput.ReadBlockAsync(chars,token);
                if (read==chars.Length) throw new HostError("BAD_PATH");
                await chooser.WaitForExitAsync(token);
                await drain;
                return Result(chooser.ExitCode,new string(chars,0,read));
            }
            finally
            {
                if (!chooser.HasExited) chooser.Kill();
            }
        }
        catch (Exception e) when (e is Win32Exception or IOException or DecoderFallbackException)
        {
            throw new HostError("UNAVAILABLE");
        }
    }
}
