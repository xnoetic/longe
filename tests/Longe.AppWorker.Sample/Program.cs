using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Longe.AppWorker;

// A-80..A-90. The worker of a test application. It never ships. It writes down every start and every request in
// its private folder, so a test counts what really reached a process instead of what the Host says it sent.
// A file named mode.<name>.dll in the program archive makes a version fail in one particular way. A trial runs
// in a folder that is thrown away, and there every version behaves, except `never`.
var modes = Directory.GetFiles(AppContext.BaseDirectory,"mode.*.dll").Select(f => Path.GetFileName(f).Split('.')[1]).ToHashSet();
if (modes.Contains("never")) return 9;
if (modes.Contains("silent") || modes.Contains("stubborn")) return Raw(modes.Contains("stubborn"));

return await WorkerConnection.RunAsync((home,_) =>
{
    var real = !home.Contains("longe-trial-",StringComparison.Ordinal);
    if (real)
    {
        Append(home,"starts",Environment.ProcessId.ToString());
        if (modes.Contains("exit")) Environment.Exit(7);
    }
    return Task.FromResult<WorkerAnswer>(async (request,stop) =>
    {
        Append(home,"requests",request.Interface + "/" + request.Operation + " " + request.Input.GetRawText());
        if (modes.Contains("crash")) Environment.Exit(8);
        return request.Operation switch
        {
            "list" => Items(Directory.GetFiles(home,"*.note").Select(f => File.ReadAllText(f)).Order(StringComparer.Ordinal).ToArray()),
            "put" => Put(home,request.Input),
            // Released by a file, so a test decides when it goes on.
            "wait" => await Wait(home,request.Input,stop),
            "facts" => Items(Facts(home,args)),
            "wrong" => JsonSerializer.SerializeToElement(new { items=new[] { "x" },extra=1 }),
            "large" => Items(new string('长',70_000)),
            _ => throw new InvalidOperationException(request.Operation)
        };
    });
});

static JsonElement Items(params string[] items) => JsonSerializer.SerializeToElement(new { items });

static void Append(string home, string name, string line)
{
    lock (typeof(Program)) File.AppendAllText(Path.Combine(home,name + ".log"),line + "\n");
}

static JsonElement Put(string home, JsonElement input)
{
    File.WriteAllText(Path.Combine(home,input.GetProperty("name").GetString() + ".note"),input.GetProperty("text").GetString());
    return Items("ok");
}

static async Task<JsonElement> Wait(string home, JsonElement input, CancellationToken stop)
{
    var name = input.GetProperty("name").GetString()!;
    File.WriteAllText(Path.Combine(home,name + ".waiting"),"");
    while (!File.Exists(Path.Combine(home,name + ".go"))) await Task.Delay(10,stop);
    return Items(name);
}

// Everything it can learn about where it came from.
static string[] Facts(string home, string[] args) =>
[
    ..Environment.GetEnvironmentVariables().Keys.Cast<string>().Select(k => "env " + k).Order(StringComparer.Ordinal),
    ..args.Select(a => "arg " + a),
    "home " + home,"cwd " + Environment.CurrentDirectory,"command " + Environment.CommandLine,
    "runtime " + Environment.Version
];

// Without the library: it reads and answers, but never says it is ready, or never stops when asked to.
static int Raw(bool stubborn)
{
    using var input = new StreamReader(Console.OpenStandardInput(),Encoding.UTF8);
    using var output = Console.OpenStandardOutput();
    var home = JsonDocument.Parse(input.ReadLine()!).RootElement.GetProperty("home").GetString()!;
    var real = !home.Contains("longe-trial-",StringComparison.Ordinal);
    void Say(object message) { output.Write([..JsonSerializer.SerializeToUtf8Bytes(message),(byte)'\n']); output.Flush(); }
    if (real) Append(home,"starts",Environment.ProcessId.ToString());
    if (stubborn || !real) Say(new { ready=true });
    if (stubborn && real)
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep") { ArgumentList={ "600" } })!;
        Append(home,"children",child.Id.ToString());
    }
    while (input.ReadLine() is { } line)
    {
        var id = JsonDocument.Parse(line).RootElement.GetProperty("id").GetInt64();
        Append(home,"requests",line);
        Say(new { id,output=new { items=new[] { "stubborn" } } });
    }
    if (real) Thread.Sleep(Timeout.Infinite);
    return 0;
}
