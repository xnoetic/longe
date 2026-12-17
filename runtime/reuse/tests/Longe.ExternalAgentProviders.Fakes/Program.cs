
if (args.Length > 0 && args[0] == "--version")
{
    Console.WriteLine("fake-agent 1.0.0");
    return 0;
}

var mode = args.Length > 0 ? args[0] : throw new InvalidOperationException("usage: fakes <mode> [--scenario X] [--dir DIR]");
var scenario = args.Skip(1).SkipWhile(argument => argument != "--scenario").Skip(1).FirstOrDefault() ?? "default";

switch (mode)
{
    case "peer-reader-fault":
        var audit = args[1];
        Console.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"permission\"}");
        Console.Out.Flush();
        while (Console.In.ReadLine() is { } input)
        {
            File.AppendAllText(audit, input + "\n");
            if (input.Contains("fault-now", StringComparison.Ordinal))
            {
                Console.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":\"invalid\",\"method\":\"fault\"}");
                Console.Out.Flush();
            }
        }
        return 0;
    case "fake-cli":
        return FakeCliAgent.Run(args);
    case "fake-acp":
        return await FakeAcpAgent.RunAsync(scenario, args.Skip(1).SkipWhile(argument => argument != "--audit").Skip(1).FirstOrDefault());
    case "fake-codex":
        return await FakeCodexAppServer.RunAsync(scenario);
    case "fake-claude":
        return await FakeClaudeCli.RunAsync(scenario, args);
    default:
        Console.Error.WriteLine($"unknown mode {mode}");
        return 2;
}
