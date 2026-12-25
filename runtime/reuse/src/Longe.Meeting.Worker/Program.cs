using System.Text.Json;
using Longe.AppWorker;
using Longe.Core;
using Longe.Meeting;
using Longe.Plugin.Meeting;

// D-72 (first point), D-99, S-40. The moved meeting code, unchanged, in a process of its own. Only the boundary
// check of M8 uses it (tests/Longe.Meeting.Worker.Tests). It is not the meeting application, and it never ships.
return await WorkerConnection.RunAsync((home,_) =>
{
    var file = Path.Combine(home,"meeting.json");
    Noted[] events = File.Exists(file) ? JsonSerializer.Deserialize<Noted[]>(File.ReadAllBytes(file))! : [];
    var state = MeetingProjectionState.Empty;
    for (var i = 0; i < events.Length; i++) state = MeetingProjectionFold.Apply(state,events[i].At(i));
    var gate = new Lock();

    return Task.FromResult<WorkerAnswer>((request,_) =>
    {
        lock (gate)
        {
            switch (request)
            {
                // Whoever is wired to it reads how the meeting stands.
                case { Interface: not null,Operation:"read" }:
                    return Task.FromResult(JsonSerializer.SerializeToElement(state.View,MeetingJsonContext.Default.MeetingProjectionView));
                // Its own page writes down what happened.
                case { Interface: null,Operation:"record" }:
                    var noted = new Noted(request.Input.GetProperty("type").GetString()!,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),request.Input.GetProperty("data"));
                    var next = MeetingProjectionFold.Apply(state,noted.At(events.Length));
                    if (ReferenceEquals(next,state)) throw new ArgumentException("It says nothing about this meeting.");
                    // Replaced in one step: a process that is killed leaves the file from before or the one after.
                    Noted[] after = [..events,noted];
                    File.WriteAllBytes(file + ".new",JsonSerializer.SerializeToUtf8Bytes(after));
                    File.Move(file + ".new",file,overwrite:true);
                    (events,state) = (after,next);
                    return Task.FromResult(JsonSerializer.SerializeToElement(new { count=events.Length }));
                default:
                    throw new InvalidOperationException(request.Operation);
            }
        }
    });
});

/// <summary>One event as it was written down. The moved contracts read its payload.</summary>
internal sealed record Noted(string Type, long Time, JsonElement Data)
{
    internal SessionEvent At(long seq) => new(Type,new SessionSeq(seq),Time,Data,ignorable:true,null,null);
}
