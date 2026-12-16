using System.Text.Json;

static class FakeCliAgent
{
    public static int Run(string[] args)
    {
        using var input = JsonDocument.Parse(Console.In.ReadToEnd());
        var payload = input.RootElement;
        var capture = args.SkipWhile(x => x != "--capture-dir").Skip(1).First();
        File.WriteAllText(Path.Combine(capture, "turn-" + payload.GetProperty("turn").GetInt32() + ".json"), payload.GetRawText());
        var prompt = payload.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
        if (prompt == "hang") { Thread.Sleep(60000); return 0; }
        if (prompt == "crash") { Console.Error.WriteLine("untrusted private detail"); return 42; }
        if (prompt == "oversize") { Console.Write(new string('x', 100000)); return 0; }
        if (prompt == "malformed") { Console.Write("{not-json"); return 0; }
        Console.Write(JsonSerializer.Serialize(new { version = 1, text = "answer:" + prompt }));
        return 0;
    }
}
