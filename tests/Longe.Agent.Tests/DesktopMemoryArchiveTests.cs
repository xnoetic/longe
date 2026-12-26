using Longe.Agent.Core.Memory;
using Longe.Agent.Memory;
using Microsoft.Data.Sqlite;

namespace Longe.Agent.Tests;

public sealed partial class DesktopMemoryTests
{
    [Fact]
    public async Task ArchiveRejectsEdits_RestorePreservesOriginal_AndCascadePurgesTwoBatches()
    {
        await using var h = new DesktopHarness(new ScriptedModel("loop", "回环", false));
        var session = h.CreateSession();
        const string original = "测试条目 M285 每周五提交周报";
        string Add() => h.Call("memorySave", new { action = "create", session, content = original, scopeKind = "global" })
            .GetProperty("memory").GetProperty("memoryId").GetString()!;
        string Merge()
        {
            var result = h.Call("memoryMaintain", new { action = "consolidate", session, scopeKind = "global" });
            Assert.True(result.GetProperty("ok").GetBoolean());
            Assert.Equal(1, result.GetProperty("deduplicatedCount").GetInt32());
            return result.GetProperty("batchId").GetString()!;
        }

        var first = Add();
        var second = Add();
        using var db = new DesktopSqliteMemoryStore(h.Store, h.Gate);
        var before = Assert.IsType<MemoryRecord>(await db.GetMemoryByIdAsync(first));
        var batch = Merge();
        var archived = Assert.IsType<MemoryRecord>(await db.GetMemoryByIdAsync(first));
        Assert.Equal(MemoryLifecycleStatus.ArchivedSuperseded, archived.Status);
        var rejected = h.Call("memorySave", new { action = "update", session, memoryId = first, content = "改写标记", pinned = true });
        Assert.False(rejected.GetProperty("ok").GetBoolean());
        Assert.Equal("MEMORY_ARCHIVED", rejected.GetProperty("errorCode").GetString());
        Assert.Null(await db.UpdateMemoryAsync(before with { Pinned = true }));
        Assert.Equal(archived, await db.GetMemoryByIdAsync(first));

        var restored = h.Call("memoryMaintain", new { action = "restore", session, batchId = batch });
        Assert.True(restored.GetProperty("ok").GetBoolean());
        var active = Assert.IsType<MemoryRecord>(await db.GetMemoryByIdAsync(first));
        Assert.Equal(before.Content, active.Content);
        Assert.Equal(before.ContentSha256, active.ContentSha256);
        Assert.False(active.Pinned);

        Merge();
        var middle = (await db.GetMemoryByIdAsync(first))!.SupersededBy!;
        var third = Add();
        Merge();
        var top = (await db.GetMemoryByIdAsync(middle))!.SupersededBy!;
        var vector = new MemoryVectorRecord(top, "loop", "m1", 2, [1, 0], before.ContentSha256, DateTimeOffset.UtcNow);
        await db.UpsertVectorAsync(vector);
        await db.CreateCandidateAsync(new MemoryCandidateRecord(first, before.TenantId, before.ClientAppId, before.AccountId,
            before.ScopeKind, before.ScopeId, before.Category, original, "测试", MemorySourceOriginKind.UserMultiTurn,
            null, null, before.SensitivityLevel, "UTC", null, DateTimeOffset.UtcNow));
        Assert.True(h.Call("memoryDelete", new { action = "delete", session, memoryId = top }).GetProperty("ok").GetBoolean());
        foreach (var id in new[] { first, second, third, middle, top })
            Assert.Null(await db.GetMemoryByIdAsync(id));
        Assert.Null(await db.GetCandidateByIdAsync(first));
        await db.UpsertVectorAsync(vector);
        using var conn = new SqliteConnection($"Data Source={db.DatabasePath};Mode=ReadOnly;Pooling=False");
        conn.Open();
        using var check = conn.CreateCommand();
        check.CommandText = "SELECT count(*) FROM memory_vectors";
        Assert.Equal(0L, check.ExecuteScalar());
    }
}
