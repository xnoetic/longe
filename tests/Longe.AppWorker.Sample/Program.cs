using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Longe.AppWorker;

// A-80..A-90. The worker of a test application. It never ships. It writes down every start and every request in
// its private folder, so a test counts what really reached a process instead of what the Host says it sent.
// A file named mode.<name>.dll in the program archive makes a version fail in one particular way. A trial runs
// in a folder that is thrown away, and there every version behaves, except `never`, which quits, and `mute`, which
// says nothing for as long as Longe waits.
var modes = Directory.GetFiles(AppContext.BaseDirectory,"mode.*.dll").Select(f => Path.GetFileName(f).Split('.')[1]).ToHashSet();
if (modes.Contains("never")) return 9;
if (modes.Contains("mute")) { Console.In.ReadToEnd(); return 0; }
if (modes.Overlaps(["silent","stubborn","odd"])) return Raw(modes.Contains("stubborn"),modes.Contains("odd"));

return await WorkerConnection.RunAsync((home,_) =>
{
    var real = !home.Contains("longe-trial-",StringComparison.Ordinal);
    if (real)
    {
        Append(home,"starts",Environment.ProcessId.ToString());
        // `flaky` comes up once a file named ok is there.
        if (modes.Contains("exit") || modes.Contains("flaky") && !File.Exists(Path.Combine(home,"ok"))) Environment.Exit(7);
    }
    return Task.FromResult<WorkerAnswer>(async (request,stop) =>
    {
        Append(home,"requests",request.Interface + "/" + request.Operation + " " + request.Input.GetRawText());
        if (modes.Contains("crash")) Environment.Exit(8);
        return request.Operation switch
        {
            "list" => Items(Notes(home)),
            // What tests/applications/worker-notes opens to others.
            "find" => JsonSerializer.SerializeToElement(new { lines=Notes(home).Where(n => n.Contains(request.Input.GetProperty("query").GetString()!)) }),
            "count" => JsonSerializer.SerializeToElement(new { total=Notes(home).Length }),
            "put" => Put(home,request.Input),
            // Released by a file, so a test decides when it goes on.
            "wait" => await Wait(home,request.Input,stop),
            "facts" => Items(Facts(home,args)),
            "wrong" => JsonSerializer.SerializeToElement(new { items=new[] { "x" },extra=1 }),
            "large" => Items(new string('长',70_000)),
            "huge" => Items(new string('长',400_000)),
            "surrogate" => JsonDocument.Parse("""{"items":["\uD83D\uDE80\uD83D"]}""").RootElement.Clone(),
            _ => throw new InvalidOperationException(request.Operation)
        };
    });
});

static string[] Notes(string home) => Directory.GetFiles(home,"*.note").Select(f => File.ReadAllText(f)).Order(StringComparer.Ordinal).ToArray();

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
    while (!File.Exists(Path.Combine(home,name + ".go")))
    {
        // `late` is still writing when it is asked to stop, and finishes that first.
        if (name == "late" && stop.IsCancellationRequested)
        {
            await Task.Delay(1500,CancellationToken.None);
            File.WriteAllText(Path.Combine(home,"late.done"),"");
        }
        stop.ThrowIfCancellationRequested();
        await Task.Delay(10,CancellationToken.None);
    }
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

// Without the library: it reads and answers, but never says it is ready, never stops when asked to, or writes
// lines that are no answers.
static int Raw(bool stubborn, bool odd)
{
    using var input = new StreamReader(Console.OpenStandardInput(),Encoding.UTF8);
    using var output = Console.OpenStandardOutput();
    var first = input.ReadLine()!;
    var home = JsonDocument.Parse(first).RootElement.GetProperty("home").GetString()!;
    var real = !home.Contains("longe-trial-",StringComparison.Ordinal);
    void Line(string text) { output.Write(Encoding.UTF8.GetBytes(text + "\n")); output.Flush(); }
    void Say(object message) => Line(JsonSerializer.Serialize(message));
    if (real)
    {
        Append(home,"starts",Environment.ProcessId.ToString());
        Append(home,"told",first);
    }
    if (stubborn || odd || !real) Say(new { ready=true });
    if (stubborn && real)
    {
        using var child = Process.Start(new ProcessStartInfo("/bin/sleep") { ArgumentList={ "600" } })!;
        Append(home,"children",child.Id.ToString());
    }
    while (input.ReadLine() is { } line)
    {
        var request = JsonDocument.Parse(line).RootElement;
        var id = request.GetProperty("id").GetInt64();
        Append(home,"requests",line);
        if (odd)
        {
            foreach (var other in new[] { "","x","[]","{}","{\"id\":\"1\"}","{\"\\ud83d\":1}" }) Line(other);
            var asked = request.GetProperty("operation").GetString();
            if (asked == "wrong") Line("{\"id\":" + id + ",\"output\":{\"\\ud83d\":1}}");
            else Say(new { id,output=new { items=new[] { asked switch { "large" => new string('a',70_000),"huge" => new string('a',1_200_000),_ => "odd" } } } });
        }
        else Say(new { id,output=new { items=new[] { "stubborn" } } });
    }
    if (real && !odd) Thread.Sleep(Timeout.Infinite);
    return 0;
}
