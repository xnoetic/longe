using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Text.Json;
using Longe.Expedition.Definitions;
using Longe.Storage;

namespace Longe.Expedition.Logbook.Tests;

internal sealed class InMemoryQuarantineStorageBackend : IStorageBackend, IStorageRecordQuarantine
{
    private readonly ConcurrentDictionary<string, StorageEnvelope> _records = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, StorageEnvelope> _quarantined = new(StringComparer.Ordinal);
    private long _etagCounter;

    public string Medium => "memory";

    public IReadOnlyDictionary<string, StorageEnvelope> QuarantinedRecords => _quarantined;

    public bool FailWrites { get; set; }

    public ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
    {
        _records.TryGetValue(key, out StorageEnvelope? envelope);
        return ValueTask.FromResult(envelope);
    }

    public ValueTask<StorageEnvelope> WriteAsync(
        string key,
        StorageEnvelope envelope,
        StorageExpectation? expectation,
        CancellationToken cancellation = default)
    {
        if (FailWrites)
        {
            throw new IOException("Simulated write failure.");
        }

        string nextEtag = $"e{Interlocked.Increment(ref _etagCounter)}";
        StorageEnvelope stored = new(envelope.Version, envelope.Payload.Clone(), nextEtag);

        if (expectation is not null)
        {
            if (expectation.Etag is null)
            {
                if (!_records.TryAdd(key, stored))
                {
                    throw new StorageException(StorageErrorCodes.Conflict, $"Record '{key}' already exists.");
                }

                return ValueTask.FromResult(stored);
            }

            if (!_records.TryGetValue(key, out StorageEnvelope? current)
                || !string.Equals(current.Etag, expectation.Etag, StringComparison.Ordinal))
            {
                throw new StorageException(StorageErrorCodes.Conflict, $"ETag mismatch for '{key}'.");
            }

            if (!_records.TryUpdate(key, stored, current))
            {
                throw new StorageException(StorageErrorCodes.Conflict, $"Concurrent update conflict for '{key}'.");
            }

            return ValueTask.FromResult(stored);
        }

        _records[key] = stored;
        return ValueTask.FromResult(stored);
    }

    public ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
    {
        _records.TryRemove(key, out _);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
        => ValueTask.FromResult<IReadOnlyList<string>>(_records.Keys.ToList());

    public ValueTask<string> QuarantineRecordAsync(string key, string expectedEtag, CancellationToken cancellation = default)
    {
        if (!_records.TryGetValue(key, out StorageEnvelope? current)
            || !string.Equals(current.Etag, expectedEtag, StringComparison.Ordinal))
        {
            throw new StorageException(StorageErrorCodes.Conflict, $"Quarantine conflict for '{key}'.");
        }

        if (!_records.TryRemove(new KeyValuePair<string, StorageEnvelope>(key, current)))
        {
            throw new StorageException(StorageErrorCodes.Conflict, $"Concurrent quarantine conflict for '{key}'.");
        }

        string locator = $"quarantine/{key}/{expectedEtag}";
        _quarantined[locator] = current;
        return ValueTask.FromResult(locator);
    }

    public void InjectRaw(string key, int version, JsonElement payload)
    {
        string etag = $"raw{Interlocked.Increment(ref _etagCounter)}";
        _records[key] = new StorageEnvelope(version, payload.Clone(), etag);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeTemplateSource(IReadOnlyList<ExpeditionBlueprintTemplateEntry> entries)
    : IExpeditionTemplateSource
{
    public ValueTask<IReadOnlyList<ExpeditionBlueprintTemplateEntry>> GetTemplatesAsync(CancellationToken cancellation = default)
        => ValueTask.FromResult(entries);
}

internal static class ExpeditionTestEvents
{
    public static JsonElement ParseJson(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static JsonElement CreateValidBlueprintJson(
        string id = "com.example.guild-watch",
        string name = "值守哨楼",
        string anchor = "plaza",
        string part = "wall/stone")
        => ParseJson($$"""
        {
          "schema": "longe.expedition.blueprint/v1",
          "id": "{{id}}",
          "kind": "building",
          "name": "{{name}}",
          "parts": [
            { "part": "{{part}}", "x": 0, "y": 0, "w": 2, "h": 2 }
          ],
          "pixel": {
            "w": 4,
            "h": 4,
            "rows": [
              "KKKK",
              "KrrK",
              "KyyK",
              "KKKK"
            ]
          },
          "placement": { "anchor": "{{anchor}}", "w": 2, "h": 2 },
          "external": { "label": "查看", "href": "https://example.com/status" },
          "rules": [
            { "kind": "tool-family", "value": "commands" }
          ]
        }
        """);
}
