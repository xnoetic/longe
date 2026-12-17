using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Longe.LocalStorage;
using Longe.Storage;
using Longe.Storage.Json;

namespace Longe.Storage.Json.Tests;

public class JsonStorageBackendTests : IDisposable
{
    private readonly string _directory;

    public JsonStorageBackendTests()
    {
        _directory = OwnerOnlyTempDirectory.Create("longe-storage-json-");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private JsonStorageBackend Open() => new(new JsonStorageOptions { Directory = _directory });

    private JsonStorageBackend Open(JsonStorageBackendTestHooks hooks)
        => new(new JsonStorageOptions { Directory = _directory }, hooks);

    [Fact]
    public async Task Restart_round_trips_records_with_owner_only_permissions()
    {
        await using (var backend = Open())
        {
            var payload = JsonSerializer.SerializeToElement(new { name = "alpha", count = 3 });
            await backend.WriteAsync("domain:sample", new StorageEnvelope(1, payload, string.Empty), null);
        }

        await using (var reopened = Open())
        {
            var record = await reopened.ReadAsync("domain:sample");
            Assert.NotNull(record);
            Assert.Equal(1, record!.Version);
            Assert.Equal(3, record!.Payload.GetProperty("count").GetInt32());
            Assert.False(string.IsNullOrEmpty(record!.Etag));
            Assert.Equal(["domain:sample"], await reopened.ListAsync());
        }

        if (!OperatingSystem.IsWindows())
        {
            var recordPath = Path.Combine(_directory, "domain%3Asample.json");
            var mode = File.GetUnixFileMode(recordPath);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode & (UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead));
            Assert.Equal(UnixFileMode.None, mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.OtherRead | UnixFileMode.OtherWrite));
        }
    }

    [Fact]
    public async Task Raw_payload_with_utf16_keys_and_values_survives_reopen()
    {
        const string raw = "{\"\\uD800\":[\"\\uDC00\",\"\\u0000\",12345678901234567890]}";
        using var document = JsonDocument.Parse(raw);
        await using (var backend = Open())
        {
            await backend.WriteAsync("domain:utf16", new StorageEnvelope(1, document.RootElement, string.Empty), null);
        }
        await using var reopened = Open();
        var record = await reopened.ReadAsync("domain:utf16");
        Assert.NotNull(record);
        Assert.Equal(raw, record.Payload.GetRawText());
    }

    [Fact]
    public async Task Corrupt_medium_fails_loud_on_read()
    {
        await using (var backend = Open())
        {
            var payload = JsonSerializer.SerializeToElement(new { ok = true });
            await backend.WriteAsync("kv:broken", new StorageEnvelope(1, payload, string.Empty), null);
        }

        // 直接破坏介质文件内容。
        var recordPath = Path.Combine(_directory, "kv%3Abroken.json");
        await File.WriteAllTextAsync(recordPath, "{ not-json");

        await using (var backend = Open())
        {
            var failure = await Assert.ThrowsAsync<StorageException>(() => backend.ReadAsync("kv:broken").AsTask());
            Assert.Equal(StorageErrorCodes.CorruptMedium, failure.Code);
        }
    }

    [Fact]
    public async Task Cas_expectations_fail_with_conflict()
    {
        await using var backend = Open();
        var payload = JsonSerializer.SerializeToElement(1);
        var stored = await backend.WriteAsync("kv:cas", new StorageEnvelope(1, payload, string.Empty), new StorageExpectation(Etag: null));

        var stale = await Assert.ThrowsAsync<StorageException>(() =>
            backend.WriteAsync("kv:cas", new StorageEnvelope(1, payload, string.Empty), new StorageExpectation(Etag: null)).AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, stale.Code);

        var mismatch = await Assert.ThrowsAsync<StorageException>(() =>
            backend.WriteAsync("kv:cas", new StorageEnvelope(1, payload, string.Empty), new StorageExpectation(Etag: "deadbeef")).AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, mismatch.Code);

        await backend.WriteAsync("kv:cas", new StorageEnvelope(1, payload, string.Empty), new StorageExpectation(Etag: stored.Etag));
    }

    [Fact]
    public async Task Delete_is_idempotent_and_missing_reads_null()
    {
        await using var backend = Open();
        Assert.Null(await backend.ReadAsync("kv:ghost"));

        var payload = JsonSerializer.SerializeToElement(1);
        await backend.WriteAsync("kv:temp", new StorageEnvelope(1, payload, string.Empty), null);
        await backend.DeleteAsync("kv:temp");
        await backend.DeleteAsync("kv:temp");
        Assert.Null(await backend.ReadAsync("kv:temp"));
    }

    [Fact]
    public async Task Concurrent_backends_can_both_open_and_mutations_are_visible_cross_instance()
    {
        await using var backendA = Open();
        await using var backendB = Open();

        var payloadA = JsonSerializer.SerializeToElement(new { author = "A", value = 42 });
        var envelopeA = await backendA.WriteAsync("sample:key", new StorageEnvelope(1, payloadA, string.Empty), null);

        var readByB = await backendB.ReadAsync("sample:key");
        Assert.NotNull(readByB);
        Assert.Equal(envelopeA.Etag, readByB!.Etag);
        Assert.Equal("A", readByB.Payload.GetProperty("author").GetString());

        var payloadB = JsonSerializer.SerializeToElement(new { author = "B", value = 99 });
        var envelopeB = await backendB.WriteAsync("sample:key", new StorageEnvelope(1, payloadB, string.Empty), null);

        var readByA = await backendA.ReadAsync("sample:key");
        Assert.NotNull(readByA);
        Assert.Equal(envelopeB.Etag, readByA!.Etag);
        Assert.Equal("B", readByA.Payload.GetProperty("author").GetString());

        Assert.Equal(["sample:key"], await backendA.ListAsync());
        Assert.Equal(["sample:key"], await backendB.ListAsync());
    }

    [Fact]
    public async Task Concurrent_blind_writes_across_instances_all_succeed_without_security_exception()
    {
        await using var backendA = Open();
        await using var backendB = Open();

        const int iterations = 50;
        var tasks = new List<Task>();

        for (var i = 0; i < iterations; i++)
        {
            var index = i;
            tasks.Add(Task.Run(async () =>
            {
                var payload = JsonSerializer.SerializeToElement(new { instance = "A", index });
                await backendA.WriteAsync("concurrent:blind", new StorageEnvelope(1, payload, string.Empty), null);
            }));
            tasks.Add(Task.Run(async () =>
            {
                var payload = JsonSerializer.SerializeToElement(new { instance = "B", index });
                await backendB.WriteAsync("concurrent:blind", new StorageEnvelope(1, payload, string.Empty), null);
            }));
        }

        await Task.WhenAll(tasks);

        var finalRecordA = await backendA.ReadAsync("concurrent:blind");
        var finalRecordB = await backendB.ReadAsync("concurrent:blind");
        Assert.NotNull(finalRecordA);
        Assert.NotNull(finalRecordB);
        Assert.Equal(finalRecordA!.Etag, finalRecordB!.Etag);
        var instance = finalRecordA.Payload.GetProperty("instance").GetString();
        Assert.True(instance is "A" or "B");
    }

    [Fact]
    public async Task Cross_instance_cas_expectation_fails_with_conflict()
    {
        await using var backendA = Open();
        await using var backendB = Open();

        var initial = await backendA.WriteAsync(
            "cas:key",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { step = 0 }), string.Empty),
            new StorageExpectation(Etag: null));

        var updatedByB = await backendB.WriteAsync(
            "cas:key",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { step = 1 }), string.Empty),
            new StorageExpectation(initial.Etag));

        var conflict = await Assert.ThrowsAsync<StorageException>(() =>
            backendA.WriteAsync(
                "cas:key",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { step = 2 }), string.Empty),
                new StorageExpectation(initial.Etag)).AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);

        // 使用 B 的最新 etag 写成功
        await backendA.WriteAsync(
            "cas:key",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { step = 2 }), string.Empty),
            new StorageExpectation(updatedByB.Etag));
    }

    [Fact]
    public async Task Cross_instance_create_only_race_yields_one_success_and_one_conflict()
    {
        await using var backendA = Open();
        await using var backendB = Open();

        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var taskA = Task.Run(async () =>
        {
            await barrier.Task;
            return await backendA.WriteAsync(
                "create:race",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { from = "A" }), string.Empty),
                new StorageExpectation(Etag: null));
        });

        var taskB = Task.Run(async () =>
        {
            await barrier.Task;
            return await backendB.WriteAsync(
                "create:race",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { from = "B" }), string.Empty),
                new StorageExpectation(Etag: null));
        });

        barrier.SetResult();

        var outcomes = await Task.WhenAll(
            ObserveAsync(taskA),
            ObserveAsync(taskB));

        Assert.Single(outcomes, o => o.Envelope is not null);
        var failed = Assert.Single(outcomes, o => o.Failure is not null);
        var storageEx = Assert.IsType<StorageException>(failed.Failure);
        Assert.Equal(StorageErrorCodes.Conflict, storageEx.Code);
    }

    [Fact]
    public async Task Concurrent_delete_and_write_across_instances_does_not_throw_identity_or_security_exception()
    {
        await using var backendA = Open();
        await using var backendB = Open();

        const int iterations = 30;
        var tasks = new List<Task>();

        for (var i = 0; i < iterations; i++)
        {
            var index = i;
            tasks.Add(Task.Run(async () =>
            {
                await backendA.WriteAsync(
                    "cycle:key",
                    new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { cycle = index }), string.Empty),
                    null);
            }));
            tasks.Add(Task.Run(async () =>
            {
                await backendB.DeleteAsync("cycle:key");
            }));
        }

        await Task.WhenAll(tasks);
    }

    [Fact]
    public async Task Test_holds_writer_interval_write_waits_until_release()
    {
        var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks = new JsonStorageBackendTestHooks
        {
            WriterIntervalContended = _ => contended.TrySetResult(),
        };

        await using var backend = Open(hooks);
        var lockPath = Path.Combine(_directory, ".writer");

        using var heldLease = OwnerOnlyPath.OpenExclusiveLease(lockPath);

        var writeTask = Task.Run(async () =>
        {
            await backend.WriteAsync(
                "wait:key",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { done = true }), string.Empty),
                null);
        });

        // 确定性观察到写入因锁争用进入等待
        await contended.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(writeTask.IsCompleted);

        // 释放独占锁，写入应顺利完成
        heldLease.Dispose();

        await writeTask.WaitAsync(TimeSpan.FromSeconds(5));

        var record = await backend.ReadAsync("wait:key");
        Assert.NotNull(record);
        Assert.True(record!.Payload.GetProperty("done").GetBoolean());
    }

    [Fact]
    public async Task Writer_interval_contention_timeout_throws_conflict()
    {
        var hooks = new JsonStorageBackendTestHooks
        {
            WriterWaitTimeout = TimeSpan.FromMilliseconds(50),
        };

        await using var backend = Open(hooks);
        var lockPath = Path.Combine(_directory, ".writer");

        using var heldLease = OwnerOnlyPath.OpenExclusiveLease(lockPath);

        var conflict = await Assert.ThrowsAsync<StorageException>(() =>
            backend.WriteAsync(
                "timeout:key",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { test = 1 }), string.Empty),
                null).AsTask());

        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);
        Assert.IsType<LocalPathLeaseException>(conflict.InnerException);

        // 外部读在同一 .writer interval 上争用：lease 被持时读同样 Conflict，不是 missing。
        var readConflict = await Assert.ThrowsAsync<StorageException>(() =>
            backend.ReadAsync("timeout:key").AsTask());
        Assert.Equal(StorageErrorCodes.Conflict, readConflict.Code);
        Assert.IsType<LocalPathLeaseException>(readConflict.InnerException);

        // 释放锁后可正常读写
        heldLease.Dispose();
        Assert.Null(await backend.ReadAsync("timeout:key"));

        var success = await backend.WriteAsync(
            "timeout:key",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { test = 2 }), string.Empty),
            null);
        Assert.NotNull(success.Etag);
    }

    [Fact]
    public async Task Writer_interval_released_immediately_after_mutation()
    {
        await using var backend = Open();
        await backend.WriteAsync(
            "immediate:release",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { ok = true }), string.Empty),
            null);

        // mutation 结束后，测试线程应能立刻拿到独占锁（证明不再是生命周期锁）
        var lockPath = Path.Combine(_directory, ".writer");
        using var lease = OwnerOnlyPath.OpenExclusiveLease(lockPath);
        Assert.NotNull(lease);
    }

    [Fact]
    public async Task Concurrent_exact_etag_writes_yield_one_success_and_one_conflict()
    {
        var race = new ConcurrentPublicationRace();
        await using var backend = Open(race.Hooks);
        var initial = await backend.WriteAsync(
            "concurrent-etag",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));
        race.Arm();

        var first = backend.WriteAsync(
            "concurrent-etag",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "first" }), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask();
        await race.FirstPublication.WaitAsync(TimeSpan.FromSeconds(10));
        var second = backend.WriteAsync(
            "concurrent-etag",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "second" }), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask();

        MutationOutcome[] outcomes;
        try
        {
            outcomes = await Task.WhenAll(ObserveAsync(first), ObserveAsync(second))
                .WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            race.Release();
        }

        var success = Assert.Single(outcomes, outcome => outcome.Envelope is not null);
        var failed = Assert.Single(outcomes, outcome => outcome.Failure is not null);
        var conflict = Assert.IsType<StorageException>(failed.Failure);
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);

        var durable = await backend.ReadAsync("concurrent-etag");
        Assert.NotNull(durable);
        Assert.Equal(success.Envelope!.Etag, durable!.Etag);
        Assert.Equal(success.Envelope.Payload.GetRawText(), durable.Payload.GetRawText());
        Assert.Equal(
            success.Envelope.Etag,
            HashOf(await File.ReadAllBytesAsync(Path.Combine(_directory, "concurrent-etag.json"))));
    }

    [Fact]
    public async Task Concurrent_create_only_writes_yield_one_success_and_one_conflict_without_replacing_winner()
    {
        var race = new ConcurrentPublicationRace();
        await using var backend = Open(race.Hooks);
        race.Arm();

        var first = backend.WriteAsync(
            "create-race",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "first" }), string.Empty),
            new StorageExpectation(Etag: null)).AsTask();
        await race.FirstPublication.WaitAsync(TimeSpan.FromSeconds(10));
        var second = backend.WriteAsync(
            "create-race",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "second" }), string.Empty),
            new StorageExpectation(Etag: null)).AsTask();

        MutationOutcome[] outcomes;
        try
        {
            outcomes = await Task.WhenAll(ObserveAsync(first), ObserveAsync(second))
                .WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            race.Release();
        }

        var success = Assert.Single(outcomes, outcome => outcome.Envelope is not null);
        var failed = Assert.Single(outcomes, outcome => outcome.Failure is not null);
        var conflict = Assert.IsType<StorageException>(failed.Failure);
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);

        var durable = await backend.ReadAsync("create-race");
        Assert.NotNull(durable);
        Assert.Equal(success.Envelope!.Etag, durable!.Etag);
        Assert.Equal(success.Envelope.Payload.GetRawText(), durable.Payload.GetRawText());
        Assert.Equal(
            success.Envelope.Etag,
            HashOf(await File.ReadAllBytesAsync(Path.Combine(_directory, "create-race.json"))));
    }

    [Fact]
    public async Task External_create_after_missing_validation_maps_to_conflict_and_preserves_winner()
    {
        var blocker = new BlockingPublication();
        blocker.Arm();
        await using var backend = Open(blocker.Hooks);

        var create = backend.WriteAsync(
            "external-create",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
            new StorageExpectation(Etag: null)).AsTask();
        await blocker.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var recordPath = Path.Combine(_directory, "external-create.json");
        var winnerBytes = Encoding.UTF8.GetBytes("{\"version\":1,\"payload\":{\"winner\":\"external-create\"}}");
        await WriteOwnerOnlyBytesAsync(recordPath, winnerBytes);
        blocker.Release();

        var outcome = await ObserveAsync(create).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(winnerBytes, await File.ReadAllBytesAsync(recordPath));
        var conflict = Assert.IsType<StorageException>(outcome.Failure);
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);

        var durable = await backend.ReadAsync("external-create");
        Assert.NotNull(durable);
        Assert.Equal("external-create", durable!.Payload.GetProperty("winner").GetString());
        Assert.Equal(HashOf(winnerBytes), durable.Etag);
    }

    [Fact]
    public async Task External_replacement_after_atomic_validation_maps_to_conflict_and_preserves_winner()
    {
        var blocker = new BlockingPublication();
        await using var backend = Open(blocker.Hooks);
        var initial = await backend.WriteAsync(
            "external-race",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));
        blocker.Arm();

        var update = backend.WriteAsync(
            "external-race",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask();
        await blocker.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var recordPath = Path.Combine(_directory, "external-race.json");
        var expectedIdentity = OwnerOnlyPath.CaptureFile(recordPath);
        var winnerBytes = Encoding.UTF8.GetBytes("{\"version\":1,\"payload\":{\"winner\":\"external\"}}");
        await WriteOwnerOnlyBytesAsync(recordPath, winnerBytes, FileMode.Truncate);
        OwnerOnlyPath.ValidateFile(recordPath, expectedIdentity);
        blocker.Release();

        var outcome = await ObserveAsync(update).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(winnerBytes, await File.ReadAllBytesAsync(recordPath));
        var conflict = Assert.IsType<StorageException>(outcome.Failure);
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);

        var durable = await backend.ReadAsync("external-race");
        Assert.NotNull(durable);
        Assert.Equal("external", durable!.Payload.GetProperty("winner").GetString());
        Assert.Equal(HashOf(winnerBytes), durable.Etag);
    }

    [Fact]
    public async Task Dispose_waits_for_admitted_mutation_and_rejects_later_mutations()
    {
        var blocker = new BlockingPublication();
        blocker.Arm();
        var backend = Open(blocker.Hooks);
        var admitted = backend.WriteAsync(
            "dispose-race",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "admitted" }), string.Empty),
            new StorageExpectation(Etag: null)).AsTask();
        Task? disposal = null;
        try
        {
            await blocker.Entered.WaitAsync(TimeSpan.FromSeconds(10));
            disposal = backend.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);

            await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.WriteAsync(
                "dispose-late",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(2), string.Empty),
                new StorageExpectation(Etag: null)).AsTask());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.DeleteAsync("dispose-race").AsTask());

            blocker.Release();
            var stored = await admitted.WaitAsync(TimeSpan.FromSeconds(15));
            await disposal.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.False(string.IsNullOrEmpty(stored.Etag));

            await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.WriteAsync(
                "dispose-after",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(3), string.Empty),
                new StorageExpectation(Etag: null)).AsTask());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.DeleteAsync("dispose-race").AsTask());

            await using var reopened = Open();
            var durable = await reopened.ReadAsync("dispose-race");
            Assert.NotNull(durable);
            Assert.Equal("admitted", durable!.Payload.GetProperty("value").GetString());
        }
        finally
        {
            blocker.Release();
            try
            {
                await admitted.WaitAsync(TimeSpan.FromSeconds(15));
            }
            catch
            {
            }

            if (disposal is null)
            {
                await backend.DisposeAsync();
            }
            else
            {
                try
                {
                    await disposal.WaitAsync(TimeSpan.FromSeconds(15));
                }
                catch
                {
                }
            }
        }
    }

    [Theory]
    [InlineData(SnapshotMutation.Replace)]
    [InlineData(SnapshotMutation.Delete)]
    public async Task Read_overlapping_same_backend_mutation_returns_the_opened_snapshot(
        SnapshotMutation mutation)
    {
        var barrier = new SnapshotReadBarrier("snapshot-race");
        await using var backend = Open(barrier.Hooks);
        var initial = await backend.WriteAsync(
            "snapshot-race",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "before" }), string.Empty),
            new StorageExpectation(Etag: null));
        barrier.Arm();

        var read = backend.ReadAsync("snapshot-race").AsTask();
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            if (mutation == SnapshotMutation.Replace)
            {
                await backend.WriteAsync(
                    "snapshot-race",
                    new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "after" }), string.Empty),
                    new StorageExpectation(initial.Etag));
            }
            else
            {
                await backend.DeleteAsync("snapshot-race");
            }
        }
        finally
        {
            barrier.Release();
        }

        var snapshot = await read.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(snapshot);
        Assert.Equal(initial.Etag, snapshot!.Etag);
        Assert.Equal("before", snapshot.Payload.GetProperty("value").GetString());
        var current = await backend.ReadAsync("snapshot-race");
        if (mutation == SnapshotMutation.Replace)
        {
            Assert.NotNull(current);
            Assert.Equal("after", current!.Payload.GetProperty("value").GetString());
        }
        else
        {
            Assert.Null(current);
        }
    }

    [Fact]
    public async Task Read_started_before_disposal_finishes_from_its_open_handle_after_terminal_disposal()
    {
        var barrier = new SnapshotReadBarrier("dispose-snapshot");
        await using var backend = Open(barrier.Hooks);
        await backend.WriteAsync(
            "dispose-snapshot",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "snapshot" }), string.Empty),
            new StorageExpectation(Etag: null));
        barrier.Arm();

        var read = backend.ReadAsync("dispose-snapshot").AsTask();
        await barrier.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await backend.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var path = Path.Combine(_directory, "dispose-snapshot.json");
            File.Move(path, path + ".opened");
        }
        finally
        {
            barrier.Release();
        }

        var snapshot = await read.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(snapshot);
        Assert.Equal("snapshot", snapshot!.Payload.GetProperty("value").GetString());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.ReadAsync("dispose-snapshot").AsTask());
    }

    [Fact]
    public async Task Reads_and_list_remain_available_while_disposal_waits_for_an_admitted_mutation()
    {
        var blocker = new BlockingPublication();
        await using var backend = Open(blocker.Hooks);
        await backend.WriteAsync(
            "stable-read",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "stable" }), string.Empty),
            new StorageExpectation(Etag: null));
        blocker.Arm();
        var admitted = backend.WriteAsync(
            "dispose-blocker",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "pending" }), string.Empty),
            new StorageExpectation(Etag: null)).AsTask();
        await blocker.Entered.WaitAsync(TimeSpan.FromSeconds(10));
        var readContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contendedHooks = new JsonStorageBackendTestHooks
        {
            WriterIntervalContended = _ => readContended.TrySetResult(),
        };
        await using var backend2 = Open(contendedHooks);
        var disposal = backend.DisposeAsync().AsTask();
        Task<StorageEnvelope?> readTask;
        try
        {
            Assert.False(disposal.IsCompleted);
            // 外部读与写共用 .writer interval：mutation 持 lease 时读在 interval 上
            // 争用（WriterIntervalContended 确定性信号），list 不持 lease 仍可用。
            readTask = backend2.ReadAsync("stable-read").AsTask();
            await readContended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(readTask.IsCompleted);
            Assert.Contains("stable-read", await backend.ListAsync());
        }
        finally
        {
            blocker.Release();
        }

        // 原 readTask 在 mutation 释放 lease 后真正完成——有界 await 不丢弃。
        var snapshot = await readTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(snapshot);
        Assert.Equal("stable", snapshot!.Payload.GetProperty("value").GetString());

        await admitted.WaitAsync(TimeSpan.FromSeconds(15));
        await disposal.WaitAsync(TimeSpan.FromSeconds(15));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.ReadAsync("stable-read").AsTask());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => backend.ListAsync().AsTask());
    }

    [Fact]
    public async Task Freshness_io_failure_preserves_the_exact_inner_exception()
    {
        var expected = new IOException("synthetic freshness read failure");
        var hooks = new JsonStorageBackendTestHooks
        {
            BeforeFreshnessValidation = (_, _) => throw expected,
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "freshness-io",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(1), string.Empty),
            new StorageExpectation(Etag: null));

        var actual = await Assert.ThrowsAsync<IOException>(() => backend.WriteAsync(
            "freshness-io",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(2), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask());

        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task Freshness_security_failure_preserves_the_exact_inner_exception()
    {
        var expected = new UnauthorizedAccessException("synthetic freshness ACL failure");
        var hooks = new JsonStorageBackendTestHooks
        {
            BeforeFreshnessValidation = (_, _) => throw expected,
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "freshness-security",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(1), string.Empty),
            new StorageExpectation(Etag: null));

        var actual = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => backend.WriteAsync(
            "freshness-security",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(2), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask());

        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task Freshness_cancellation_is_not_mapped_to_conflict()
    {
        var expected = new OperationCanceledException("synthetic freshness cancellation");
        var hooks = new JsonStorageBackendTestHooks
        {
            BeforeFreshnessValidation = (_, _) => throw expected,
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "freshness-cancel",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(1), string.Empty),
            new StorageExpectation(Etag: null));

        var actual = await Assert.ThrowsAsync<OperationCanceledException>(() => backend.WriteAsync(
            "freshness-cancel",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(2), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask());

        Assert.Same(expected, actual);
    }

    [Fact]
    public async Task Late_cancellation_before_displaced_freshness_does_not_abort_successful_publication()
    {
        var target = Path.Combine(_directory, "late-cancel-success.json");
        using var cancellation = new CancellationTokenSource();
        var targetChecks = 0;
        string? displacedCandidate = null;
        var hooks = new JsonStorageBackendTestHooks
        {
            BeforeFreshnessValidation = (_, candidate) =>
            {
                if (SamePath(candidate, target))
                {
                    Interlocked.Increment(ref targetChecks);
                    return;
                }

                displacedCandidate = candidate;
                cancellation.Cancel();
            },
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "late-cancel-success",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));

        var stored = await backend.WriteAsync(
            "late-cancel-success",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "published" }), string.Empty),
            new StorageExpectation(initial.Etag),
            cancellation.Token);

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(2, targetChecks);
        Assert.NotNull(displacedCandidate);
        Assert.False(SamePath(target, displacedCandidate!));
        var durable = await backend.ReadAsync("late-cancel-success");
        Assert.NotNull(durable);
        Assert.Equal(stored.Etag, durable!.Etag);
        Assert.Equal("published", durable.Payload.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Post_syscall_pre_receipt_recovery_ignores_late_caller_cancellation_on_restored_target()
    {
        var target = Path.Combine(_directory, "post-syscall-pre-receipt.json");
        using var cancellation = new CancellationTokenSource();
        var primary = new IOException("synthetic post-syscall pre-receipt failure");
        var armed = 0;
        var hooks = new JsonStorageBackendTestHooks
        {
            AfterPublicationSyscallBeforeReceipt = (_, staging, destination) =>
            {
                if (Volatile.Read(ref armed) == 0)
                {
                    return;
                }

                var stagingDirectory = Path.GetDirectoryName(staging)!;
                var originalCandidate = new[]
                    {
                        staging,
                        Path.Combine(stagingDirectory, "displaced"),
                    }
                    .Single(candidate =>
                        File.Exists(candidate)
                        && string.Equals(
                            PayloadString(candidate, "value"),
                            "initial",
                            StringComparison.Ordinal));
                var publishedCandidate = originalCandidate + ".published-gap";
                File.Move(destination, publishedCandidate);
                File.Move(originalCandidate, destination);
                File.Move(publishedCandidate, originalCandidate);
                cancellation.Cancel();
                throw primary;
            },
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "post-syscall-pre-receipt",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));
        Volatile.Write(ref armed, 1);

        var failure = await Assert.ThrowsAsync<IOException>(() => backend.WriteAsync(
            "post-syscall-pre-receipt",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
            new StorageExpectation(initial.Etag),
            cancellation.Token).AsTask());

        Assert.Same(primary, failure);
        Assert.True(cancellation.IsCancellationRequested);
        for (Exception? current = failure; current is not null; current = current.InnerException)
        {
            Assert.IsNotType<OperationCanceledException>(current);
        }

        var durable = await backend.ReadAsync("post-syscall-pre-receipt");
        Assert.NotNull(durable);
        Assert.Equal(initial.Etag, durable!.Etag);
        Assert.Equal("initial", durable.Payload.GetProperty("value").GetString());
        Assert.Equal("initial", PayloadString(target, "value"));
    }

    [Fact]
    public async Task Cancellation_before_final_target_freshness_preserves_the_exact_caller_token()
    {
        var target = Path.Combine(_directory, "early-target-cancel.json");
        using var cancellation = new CancellationTokenSource();
        var targetChecks = 0;
        var hooks = new JsonStorageBackendTestHooks
        {
            BeforeFreshnessValidation = (_, candidate) =>
            {
                if (SamePath(candidate, target)
                    && Interlocked.Increment(ref targetChecks) == 2)
                {
                    cancellation.Cancel();
                }
            },
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "early-target-cancel",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => backend.WriteAsync(
            "early-target-cancel",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
            new StorageExpectation(initial.Etag),
            cancellation.Token).AsTask());

        Assert.Equal(cancellation.Token, failure.CancellationToken);
        Assert.Equal(2, targetChecks);
        var durable = await backend.ReadAsync("early-target-cancel");
        Assert.NotNull(durable);
        Assert.Equal(initial.Etag, durable!.Etag);
        Assert.Equal("initial", durable.Payload.GetProperty("value").GetString());
    }

    [Fact]
    public async Task Displaced_path_freshness_mismatch_with_late_cancellation_remains_conflict()
    {
        var target = Path.Combine(_directory, "displaced-freshness.json");
        var winnerBytes = Encoding.UTF8.GetBytes("{\"version\":1,\"payload\":{\"winner\":\"displaced\"}}");
        using var cancellation = new CancellationTokenSource();
        string? displacedCandidate = null;
        var hooks = new JsonStorageBackendTestHooks
        {
            BeforeFreshnessValidation = (_, candidate) =>
            {
                if (SamePath(candidate, target) || displacedCandidate is not null)
                {
                    return;
                }

                displacedCandidate = candidate;
                cancellation.Cancel();
                WriteOwnerOnlyBytes(candidate, winnerBytes, FileMode.Truncate);
            },
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "displaced-freshness",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));

        var conflict = await Assert.ThrowsAsync<StorageException>(() => backend.WriteAsync(
            "displaced-freshness",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
            new StorageExpectation(initial.Etag),
            cancellation.Token).AsTask());

        Assert.True(cancellation.IsCancellationRequested);
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);
        for (Exception? current = conflict; current is not null; current = current.InnerException)
        {
            Assert.IsNotType<OperationCanceledException>(current);
        }
        Assert.NotNull(displacedCandidate);
        Assert.False(SamePath(target, displacedCandidate!));
        Assert.Equal(winnerBytes, await File.ReadAllBytesAsync(target));
        var durable = await backend.ReadAsync("displaced-freshness");
        Assert.NotNull(durable);
        Assert.Equal("displaced", durable!.Payload.GetProperty("winner").GetString());
    }

    [Fact]
    public async Task Target_replacement_after_final_freshness_validation_is_conflict_and_preserves_winner()
    {
        var target = Path.Combine(_directory, "final-freshness-gap.json");
        var displaced = target + ".expected";
        var winnerBytes = Encoding.UTF8.GetBytes("{\"version\":1,\"payload\":{\"winner\":\"final-gap\"}}");
        var targetValidations = 0;
        var hooks = new JsonStorageBackendTestHooks
        {
            AfterFreshnessValidation = (_, candidate) =>
            {
                if (!SamePath(candidate, target) || Interlocked.Increment(ref targetValidations) != 2)
                {
                    return;
                }

                File.Move(target, displaced);
                WriteOwnerOnlyBytes(target, winnerBytes);
            },
        };
        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            "final-freshness-gap",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));

        var conflict = await Assert.ThrowsAsync<StorageException>(() => backend.WriteAsync(
            "final-freshness-gap",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask());

        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);
        Assert.Equal(2, targetValidations);
        Assert.Equal(winnerBytes, await File.ReadAllBytesAsync(target));
        using var displacedDocument = JsonDocument.Parse(await File.ReadAllBytesAsync(displaced));
        Assert.Equal("initial", displacedDocument.RootElement
            .GetProperty("payload").GetProperty("value").GetString());
    }

    [Fact]
    public async Task Delete_waits_behind_a_blocked_write_and_removes_the_published_value()
    {
        var race = new MutationGateRace(blockWrite: true, blockDelete: false);
        await using var backend = Open(race.Hooks);
        var initial = await backend.WriteAsync(
            "delete-after-write",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));
        race.Arm();

        var write = backend.WriteAsync(
            "delete-after-write",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "published" }), string.Empty),
            new StorageExpectation(initial.Etag)).AsTask();
        Task? delete = null;
        try
        {
            await race.Blocked.WaitAsync(TimeSpan.FromSeconds(10));
            delete = backend.DeleteAsync("delete-after-write").AsTask();
            await race.Contended.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(delete.IsCompleted);
        }
        finally
        {
            race.Release();
        }

        await write.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(delete);
        await delete!.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Null(await backend.ReadAsync("delete-after-write"));
    }

    [Fact]
    public async Task Exact_etag_write_waits_behind_a_blocked_delete_and_observes_missing()
    {
        var race = new MutationGateRace(blockWrite: false, blockDelete: true);
        await using var backend = Open(race.Hooks);
        var initial = await backend.WriteAsync(
            "write-after-delete",
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "initial" }), string.Empty),
            new StorageExpectation(Etag: null));
        race.Arm();

        var delete = backend.DeleteAsync("write-after-delete").AsTask();
        Task<StorageEnvelope>? write = null;
        try
        {
            await race.Blocked.WaitAsync(TimeSpan.FromSeconds(10));
            write = backend.WriteAsync(
                "write-after-delete",
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { value = "candidate" }), string.Empty),
                new StorageExpectation(initial.Etag)).AsTask();
            await race.Contended.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(write.IsCompleted);
        }
        finally
        {
            race.Release();
        }

        await delete.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotNull(write);
        var conflict = await Assert.ThrowsAsync<StorageException>(
            () => write!.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.Equal(StorageErrorCodes.Conflict, conflict.Code);
        Assert.Null(await backend.ReadAsync("write-after-delete"));
    }

    private static async Task<MutationOutcome> ObserveAsync(Task<StorageEnvelope> mutation)
    {
        try
        {
            return new MutationOutcome(await mutation.ConfigureAwait(false), Failure: null);
        }
        catch (Exception exception)
        {
            return new MutationOutcome(Envelope: null, exception);
        }
    }

    private static async Task WriteOwnerOnlyBytesAsync(
        string path,
        byte[] bytes,
        FileMode mode = FileMode.CreateNew)
    {
        await using var stream = OwnerOnlyPath.OpenFile(
            path,
            mode,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await stream.WriteAsync(bytes);
        await stream.FlushAsync();
        stream.Flush(flushToDisk: true);
    }

    private static void WriteOwnerOnlyBytes(
        string path,
        byte[] bytes,
        FileMode mode = FileMode.CreateNew)
    {
        using var stream = OwnerOnlyPath.OpenFile(
            path,
            mode,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            FileOptions.SequentialScan);
        stream.Write(bytes);
        stream.Flush(flushToDisk: true);
    }

    private static bool SamePath(string left, string right)
        => string.Equals(
            Path.GetFullPath(left),
            Path.GetFullPath(right),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? PayloadString(string path, string property)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(path));
        return document.RootElement.GetProperty("payload").GetProperty(property).GetString();
    }

    private static string HashOf(byte[] bytes)
        => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    public enum SnapshotMutation
    {
        Replace,
        Delete,
    }

    private sealed record MutationOutcome(StorageEnvelope? Envelope, Exception? Failure);

    [Fact]
    public async Task Read_blocked_until_atomic_rename_completes_returns_new_record()
    {
        // receipt 前 writer 仍可校验或回滚目标，reader 必须等完整 mutation 区间释放。
        var key = "domain:publish-coordination";
        using var publishReached = new ManualResetEventSlim(false);
        using var releaseWriter = new ManualResetEventSlim(false);
        var armed = 0;
        var hooks = new JsonStorageBackendTestHooks
        {
            // rename syscall 已完成、receipt 未结算——这正是 identity fence
            // 窗口。只在 CAS replace 的第二次写时阻塞（armed 控制）。
            AfterPublicationSyscallBeforeReceipt = (_, _, _) =>
            {
                if (Interlocked.CompareExchange(ref armed, 0, 0) == 0)
                {
                    return;
                }

                publishReached.Set();
                Assert.True(releaseWriter.Wait(TimeSpan.FromSeconds(30)),
                    "releaseWriter 30s 内未放行——测试编排失败");
            },
        };

        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            key,
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { v = "old" }), string.Empty),
            null);
        Volatile.Write(ref armed, 1);

        // reader 对 writer 的 lease 争用只在确定性信号下捕获一次（TCS 幂等）。
        var readContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hooks2 = new JsonStorageBackendTestHooks
        {
            WriterIntervalContended = _ => readContended.TrySetResult(),
        };
        await using var backend2 = Open(hooks2);

        // 同步 hook 不能运行在控制屏障的测试线程上。
        Task<StorageEnvelope?>? readTask = null;
        Task<StorageEnvelope>? writeTask = null;
        try
        {
            writeTask = Task.Run(() => backend.WriteAsync(
                key,
                new StorageEnvelope(2, JsonSerializer.SerializeToElement(new { v = "new" }), string.Empty),
                new StorageExpectation(initial.Etag)).AsTask());

            Assert.True(publishReached.Wait(TimeSpan.FromSeconds(10)),
                "writer 未在 10s 内到达 AfterPublicationSyscallBeforeReceipt");

            readTask = Task.Run(() => backend2.ReadAsync(key).AsTask());
            await readContended.Task.WaitAsync(TimeSpan.FromSeconds(10));

            releaseWriter.Set();
            await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            var record = await readTask.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.NotNull(record);
            Assert.Equal("new", record!.Payload.GetProperty("v").GetString());
            Assert.Equal(2, record.Version);
        }
        finally
        {
            releaseWriter.Set();
            if (readTask is not null)
            {
                try { await readTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 保留主断言失败 */ }
            }

            if (writeTask is not null)
            {
                try { await writeTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 保留主断言失败 */ }
            }
        }
    }

    [Fact]
    public async Task Writer_blocked_while_reader_holds_writer_interval()
    {
        // 确定性回归（反方向）：reader 在 AfterInitialInspection（OpenFileIfExists 的
        // inspect 已完成、open 未执行——identity fence 窗口的 reader 侧）处阻塞，
        // 此时已持 .writer lease；writer 在同一 interval 上排队
        // （WriterIntervalContended 确定性信号）。协调生效时 writer 等 reader 释放，
        // reader 读到旧 record；无协调时 writer 的 rename 插进 inspect 与 open 之间，
        // reader 撞 IdentityChanged。注意 ReadAsync 同步前缀（lease 无争用时
        // OpenExclusiveLease→inspect→hook 全在调用线程执行），reader 必须放到
        // 专用线程，否则 hook 的同步 Wait 会阻塞测试主线程。
        var key = "domain:publish-coordination-reverse";
        using var inspectReached = new ManualResetEventSlim(false);
        using var releaseReader = new ManualResetEventSlim(false);
        var writeContended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 0;
        var hooks = new JsonStorageBackendTestHooks
        {
            // 只在第一个 armed 读（reader）时阻塞；writer 内部的
            // ObserveMutationAsync inspect 在 writer 已持 lease 后执行，不会
            // 先触发（writer 争用 lease 时根本到不了 inspect）。
            AfterInitialInspection = _ =>
            {
                var wasArmed = Interlocked.CompareExchange(ref armed, 0, 1);
                if (wasArmed != 1)
                {
                    return;
                }

                inspectReached.Set();
                Assert.True(releaseReader.Wait(TimeSpan.FromSeconds(30)),
                    "releaseReader 30s 内未放行——测试编排失败");
            },
            WriterIntervalContended = _ => writeContended.TrySetResult(),
        };

        await using var backend = Open(hooks);
        var initial = await backend.WriteAsync(
            key,
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { v = "old" }), string.Empty),
            null);
        Volatile.Write(ref armed, 1);

        // ReadAsync 的同步前缀（lease 无争用时 OpenExclusiveLease→inspect→hook
        // 全在调用线程执行），reader 必须放到受控专用线程，否则 hook 的同步 Wait
        // 阻塞测试主线程、writer 永远发不出。writer 的 ValueTask 同样可能同步
        // 进入 publish hook，也交给池线程。
        Task<StorageEnvelope?>? readTask = null;
        Task<StorageEnvelope>? writeTask = null;
        try
        {
            readTask = Task.Factory.StartNew(
                () => backend.ReadAsync(key).AsTask(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();

            Assert.True(inspectReached.Wait(TimeSpan.FromSeconds(10)),
                "AfterInitialInspection hook 未在 10s 内触发——read 未完成 inspect");

            writeTask = Task.Run(() => backend.WriteAsync(
                key,
                new StorageEnvelope(2, JsonSerializer.SerializeToElement(new { v = "new" }), string.Empty),
                new StorageExpectation(initial.Etag)).AsTask());

            // 主控制流有界 await writer 争用信号（协调生效的确定性证据），
            // 或 writer 直接完成（协调失效）。
            var contendedOrDone = await Task.WhenAny(
                writeContended.Task,
                writeTask).WaitAsync(TimeSpan.FromSeconds(15));
            releaseReader.Set();
            var record = await readTask.WaitAsync(TimeSpan.FromSeconds(10));
            await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(writeContended.Task, contendedOrDone);

            // reader 在 writer rename 前完成 → 读到旧 record。
            Assert.NotNull(record);
            Assert.Equal("old", record!.Payload.GetProperty("v").GetString());
            Assert.Equal(1, record.Version);
        }
        finally
        {
            releaseReader.Set();
            if (readTask is not null)
            {
                try { await readTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 保留主断言失败 */ }
            }

            if (writeTask is not null)
            {
                try { await writeTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 保留主断言失败 */ }
            }
        }
    }

    [Fact]
    public async Task Writer_interval_does_not_mask_identity_changed_from_uncooperative_replacement()
    {
        // .writer 是协调手段，不是安全边界：reader 持 lease 期间，不经过 backend
        // 的 actor 在 AfterInitialInspection（inspect 已完成、open 未执行）直接
        // 换名替换 record 文件 → OpenFileIfExists 的 inspect→open fence 仍
        // 立即 fail closed（IdentityChanged），lease 不掩盖不协作修改。
        var key = "domain:uncooperative-replace";
        var armed = 0;
        var hooks = new JsonStorageBackendTestHooks
        {
            AfterInitialInspection = path =>
            {
                // 只替换记录，不碰协调锁。
                if (Interlocked.CompareExchange(ref armed, 0, 1) != 1
                    || !path.EndsWith(".json", StringComparison.Ordinal))
                {
                    return;
                }

                // 不协作 actor：staging + rename 产生新 inode，绕过 .writer 协调。
                var staging = Path.Combine(_directory, $".uncoop-{Guid.NewGuid():N}");
                File.WriteAllBytes(staging,
                    System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { version = 2, payload = new { v = "swapped" } }));
                File.Move(staging, path, overwrite: true);
            },
        };

        await using var backend = Open(hooks);
        await backend.WriteAsync(
            key,
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { v = "old" }), string.Empty),
            null);
        Volatile.Write(ref armed, 1);

        var failure = await Assert.ThrowsAsync<LocalPathSecurityException>(
            () => backend.ReadAsync(key).AsTask());
        Assert.Equal(LocalPathSecurityFailure.IdentityChanged, failure.Failure);
    }

    [Fact]
    public async Task First_read_creates_writer_interval_and_serializes_with_first_write()
    {
        var key = "domain:first-race";
        var inspected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseReader = new ManualResetEventSlim(false);
        var armed = 1;
        await using var reader = Open(new JsonStorageBackendTestHooks
        {
            AfterInitialInspection = _ =>
            {
                if (Interlocked.Exchange(ref armed, 0) == 1)
                {
                    inspected.TrySetResult();
                    Assert.True(releaseReader.Wait(TimeSpan.FromSeconds(30)));
                }
            },
        });
        await using var writer = Open(new JsonStorageBackendTestHooks
        {
            WriterIntervalContended = _ => contended.TrySetResult(),
        });
        Task<StorageEnvelope?>? readTask = null;
        Task<StorageEnvelope>? writeTask = null;
        try
        {
            readTask = Task.Factory.StartNew(
                () => reader.ReadAsync(key).AsTask(),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default).Unwrap();
            await inspected.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(File.Exists(Path.Combine(_directory, ".writer")));
            writeTask = writer.WriteAsync(
                key,
                new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { v = "w" }), string.Empty),
                null).AsTask();
            await contended.Task.WaitAsync(TimeSpan.FromSeconds(10));
            releaseReader.Set();
            Assert.Null(await readTask.WaitAsync(TimeSpan.FromSeconds(10)));
            var written = await writeTask.WaitAsync(TimeSpan.FromSeconds(10));
            var after = await reader.ReadAsync(key);
            Assert.NotNull(after);
            Assert.Equal(written.Etag, after.Etag);
        }
        finally
        {
            releaseReader.Set();
            if (readTask is not null)
            {
                try { await readTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 保留主断言失败 */ }
            }

            if (writeTask is not null)
            {
                try { await writeTask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { /* 保留主断言失败 */ }
            }
        }
    }

    [Fact]
    public async Task Read_contention_cancellation_preserves_caller_token_and_releases_lease()
    {
        // read 在 .writer interval 上争用时，调用方 CancellationToken 精确透传
        // （OperationCanceledException 且 token 匹配，非 missing/Conflict）；
        // 取消后 lease 不泄漏——下一个写立刻拿到 interval。
        var key = "domain:read-cancel";
        var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var backend = Open(new JsonStorageBackendTestHooks
        {
            WriterIntervalContended = _ => contended.TrySetResult(),
        });
        var lockPath = Path.Combine(_directory, ".writer");
        using var heldLease = OwnerOnlyPath.OpenExclusiveLease(lockPath);

        using var cts = new CancellationTokenSource();
        var readTask = backend.ReadAsync(key, cts.Token).AsTask();
        try
        {
            await contended.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            cts.Cancel();
        }

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => readTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(cts.Token, canceled.CancellationToken);

        heldLease.Dispose();
        // lease 不泄漏：立刻能写。
        var written = await backend.WriteAsync(
            key,
            new StorageEnvelope(1, JsonSerializer.SerializeToElement(new { v = "after" }), string.Empty),
            null);
        Assert.NotNull(written.Etag);
    }

    private sealed class SnapshotReadBarrier
    {
        private readonly string _key;
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;
        private int _blocked;

        internal SnapshotReadBarrier(string key)
        {
            _key = key;
            Hooks = new JsonStorageBackendTestHooks
            {
                AfterSnapshotRead = AfterSnapshotReadAsync,
            };
        }

        internal JsonStorageBackendTestHooks Hooks { get; }

        internal Task Entered => _entered.Task;

        internal void Arm() => Volatile.Write(ref _armed, 1);

        internal void Release() => _release.TrySetResult();

        private async ValueTask AfterSnapshotReadAsync(string key, CancellationToken cancellation)
        {
            if (Volatile.Read(ref _armed) == 0
                || !string.Equals(key, _key, StringComparison.Ordinal)
                || Interlocked.Exchange(ref _blocked, 1) != 0)
            {
                return;
            }

            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private sealed class MutationGateRace
    {
        private readonly bool _blockWrite;
        private readonly bool _blockDelete;
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _contended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;
        private int _didBlock;

        internal MutationGateRace(bool blockWrite, bool blockDelete)
        {
            _blockWrite = blockWrite;
            _blockDelete = blockDelete;
            Hooks = new JsonStorageBackendTestHooks
            {
                BeforeAtomicPublication = BeforeWriteAsync,
                BeforeDelete = BeforeDeleteAsync,
                MutationGateContended = _ =>
                {
                    if (Volatile.Read(ref _armed) != 0)
                    {
                        _contended.TrySetResult();
                    }
                },
            };
        }

        internal JsonStorageBackendTestHooks Hooks { get; }

        internal Task Blocked => _blocked.Task;

        internal Task Contended => _contended.Task;

        internal void Arm() => Volatile.Write(ref _armed, 1);

        internal void Release() => _release.TrySetResult();

        private ValueTask BeforeWriteAsync(string _, CancellationToken cancellation)
            => BlockAsync(_blockWrite, cancellation);

        private ValueTask BeforeDeleteAsync(string _, CancellationToken cancellation)
            => BlockAsync(_blockDelete, cancellation);

        private async ValueTask BlockAsync(bool enabled, CancellationToken cancellation)
        {
            if (!enabled
                || Volatile.Read(ref _armed) == 0
                || Interlocked.Exchange(ref _didBlock, 1) != 0)
            {
                return;
            }

            _blocked.TrySetResult();
            await _release.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private sealed class ConcurrentPublicationRace
    {
        private readonly TaskCompletionSource _firstPublication = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;
        private int _publicationCount;

        internal ConcurrentPublicationRace()
        {
            Hooks = new JsonStorageBackendTestHooks
            {
                BeforeAtomicPublication = BeforeAtomicPublicationAsync,
                MutationGateContended = _ =>
                {
                    if (Volatile.Read(ref _armed) != 0)
                    {
                        _release.TrySetResult();
                    }
                },
            };
        }

        internal JsonStorageBackendTestHooks Hooks { get; }

        internal Task FirstPublication => _firstPublication.Task;

        internal void Arm() => Volatile.Write(ref _armed, 1);

        internal void Release() => _release.TrySetResult();

        private async ValueTask BeforeAtomicPublicationAsync(string _, CancellationToken cancellation)
        {
            if (Volatile.Read(ref _armed) == 0)
            {
                return;
            }

            var position = Interlocked.Increment(ref _publicationCount);
            if (position == 1)
            {
                _firstPublication.TrySetResult();
                await _release.Task.WaitAsync(cancellation).ConfigureAwait(false);
            }
            else
            {
                _release.TrySetResult();
            }
        }
    }

    private sealed class BlockingPublication
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _armed;

        internal BlockingPublication()
        {
            Hooks = new JsonStorageBackendTestHooks
            {
                BeforeAtomicPublication = BeforeAtomicPublicationAsync,
            };
        }

        internal JsonStorageBackendTestHooks Hooks { get; }

        internal Task Entered => _entered.Task;

        internal void Arm() => Volatile.Write(ref _armed, 1);

        internal void Release() => _release.TrySetResult();

        private async ValueTask BeforeAtomicPublicationAsync(string _, CancellationToken cancellation)
        {
            if (Volatile.Read(ref _armed) == 0)
            {
                return;
            }

            _entered.TrySetResult();
            await _release.Task.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }
}
