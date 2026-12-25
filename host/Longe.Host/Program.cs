using Longe.Core;
using Longe.Host;
using Longe.Terminal;

// S-48. bash and fish start this briefly on Ctrl+G. It opens no listener and reads no profile.
if (args is ["_","suggest",var directory])
    return await SuggestionClient.RunAsync(directory,Console.OpenStandardInput(),Console.OpenStandardOutput());

try
{
    var home = DevelopmentProfile.Home();
    using var lease = DevelopmentProfile.Acquire(home);
    var port = DevelopmentProfile.Port(home);
    var access = new LocalAccess(home, TimeProvider.System);
    await using var health = new StorageHealth(home);
    await using var runtime = new HostRuntime();
    await runtime.StartAsync();
    var settings=new ShellSettings(home);
    var services = BuiltinServices.ForProduction(home,health,() => settings.Read().UserInstructionsDir);
    services.Steward=()=>
    {
        try { return settings.Read().Steward; }
        catch (Exception ex) when (ex is HostError or IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return null; }
    };
    await using var center = new ApplicationCenter(home,runtime,services,health);
    services.RunningApps=center.RunningPackages;
    center.OnPackageStopped=packageId=>
    {
        var (desk,deskLease)=services.BorrowWorkbenchDesk();
        using (deskLease) desk?.PackageStopped(packageId);
    };
    access.BindViewLiveness(center.IsViewLive);
    await center.StartAsync();
    await using var cleaner=new StorageCleaner(home,health,settings,
        ()=>services.WorkbenchStore,()=>services.ActiveWorkbenchDesk,()=>services.WorkbenchOwners,
        borrowDesk:services.BorrowWorkbenchDesk);
    await using var terminals = new TerminalHub([Environment.ProcessPath!,
        ..Path.GetFileNameWithoutExtension(Environment.ProcessPath)=="dotnet" ? new[]{Path.Combine(AppContext.BaseDirectory,"Longe.Host.dll")} : []]);
    await using var app = LocalServer.Create(access,port,health);
    var rail=new RailSettings(home);
    HostRoutes.MapAll(app,access,center,terminals,settings,rail,health,cleaner);

    await LocalServer.RunAsync(app,access,home);
    return 0;
}
catch (Exception ex)
{
    // Never log profile paths, arguments, credentials or user content.
    Console.Error.WriteLine("Local Host unavailable: " + ex.GetType().Name);
    return 1;
}
