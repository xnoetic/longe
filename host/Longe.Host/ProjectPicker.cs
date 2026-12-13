using System.Diagnostics;
using Longe.Core;

namespace Longe.Host;

// The system chooser runs only in response to the local owner's button. Never evaluate
// a supplied script, path or process argument. Revalidate the live lease after the wait.
internal static class ProjectPicker
{
    internal static async Task<IResult> ChooseAsync(ApplicationCenter center,ServiceRequest request,
        CancellationToken token)
    {
        if (!OperatingSystem.IsMacOS() || request.Operation!="picker") throw new HostError("UNAVAILABLE");
        _=await center.DecideAsync(request);
        var options=new ProcessStartInfo("/usr/bin/osascript")
        {
            UseShellExecute=false, RedirectStandardOutput=true, RedirectStandardError=true,
            ArgumentList={"-e","POSIX path of (choose folder with prompt \"选择本次使用的项目文件夹\")"}
        };
        options.Environment.Clear();
        using var chooser=Process.Start(options) ?? throw new HostError("UNAVAILABLE");
        try
        {
            var value=await chooser.StandardOutput.ReadToEndAsync(token);
            await chooser.WaitForExitAsync(token);
            _=await center.DecideAsync(request);
            return Results.Json(new { root=chooser.ExitCode==0 ? value.TrimEnd('\r','\n') : "" });
        }
        finally
        {
            if (!chooser.HasExited) chooser.Kill();
        }
    }
}
