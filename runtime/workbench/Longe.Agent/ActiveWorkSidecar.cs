using System.Text.Json;
using Longe.Agent.Core;
using Longe.LocalStorage;

namespace Longe.Agent;

// #224, Host R-27 (D-82), #160.
// Session-scoped atomic sidecar persisting the latest ActiveWorkSnapshot alongside <sessionId>.events.
// - Respects IStorageGate: skips disk writes when STORAGE_PAUSED and degrades gracefully to in-memory
//   Journal projection without blocking read-only inspection or stopping.
// - Registered as a session companion file (not a Layer 1 orphan in #160 StorageCleanup) and removed
//   cleanly whenever its owning session is deleted.
// - Every read strictly filters entries against (redactedThrough, throughSeq] and D-39 erased IDs.
internal static class ActiveWorkSidecar
{
    internal const string Suffix = ".active-work.json";

    internal static string FileName(string sessionId) => Wire.RequireId(sessionId) + Suffix;

    internal static string PathFor(string directory, string sessionId) =>
        Path.Combine(Wire.Absolute(directory), FileName(sessionId));

    internal static bool IsCompanionFile(string fileName)
    {
        if (!fileName.EndsWith(Suffix, StringComparison.Ordinal)) return false;
        var stem = fileName[..^Suffix.Length];
        return Wire.ValidId(stem);
    }

    internal static bool TrySave(string directory, string sessionId, ActiveWorkSnapshot snapshot, IStorageGate? storage)
    {
        if (storage is not null && !storage.AllowsChange)
            return false;

        try
        {
            var path = PathFor(directory, sessionId);
            OwnerOnlyPath.EnsureDirectory(Path.GetDirectoryName(path)!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, AgentJsonContext.Strict.ActiveWorkSnapshot);
            Wire.Write(path, bytes);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError)
        {
            storage?.Report(ex, "sessions");
            return false;
        }
    }

    internal static ActiveWorkSnapshot? ReadFiltered(
        string directory,
        string sessionId,
        long redactedThroughSeq,
        long throughSeq,
        IReadOnlySet<string>? erasedAttachmentIds)
    {
        try
        {
            var path = PathFor(directory, sessionId);
            if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile)
                return null;
            var raw = Wire.Read(path, 256 * 1024);
            var loaded = JsonSerializer.Deserialize(raw, AgentJsonContext.Strict.ActiveWorkSnapshot);
            return ActiveWorkCompactor.FilterSnapshot(loaded, redactedThroughSeq, throughSeq, erasedAttachmentIds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DeskError)
        {
            return null;
        }
    }

    internal static bool Delete(string directory, string sessionId)
    {
        try
        {
            var path = PathFor(directory, sessionId);
            if (LocalPathProbe.InspectKind(path) != LocalPathEntryKind.RegularFile)
                return false;
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DeskError)
        {
            return false;
        }
    }
}
