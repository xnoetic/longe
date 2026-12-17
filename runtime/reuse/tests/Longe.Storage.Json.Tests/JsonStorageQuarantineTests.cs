using System.Text.Json;
using Longe.LocalStorage;
using Longe.Storage;
using Longe.Storage.Json;

namespace Longe.Storage.Json.Tests;

/// <summary>
/// 真实 JSON 介质的 record quarantine（#183）：exact invalid record 原子移入随机
/// no-replace quarantine 名称，bytes 与 owner-only 边界原样保留；sibling 不受影响；
/// 同 key 可重建；线性化点前观察到的 replacement/identity 变化 fail closed；
/// cancellation 在 rename 前取消则记录留在原地；move 后失败可见。
/// </summary>
public class JsonStorageQuarantineTests : IDisposable
{
    private readonly string _directory;

    public JsonStorageQuarantineTests()
    {
        _directory = OwnerOnlyTempDirectory.Create("longe-storage-quarantine-");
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

    private static StorageEnvelope Envelope(string name, int version = 1)
        => new(version, JsonSerializer.SerializeToElement(new { name }), $"etag-{name}");

    private string RecordPath(string key) => Path.Combine(_directory, $"{key}.json");

    [Fact]
    public async Task Exact_invalid_record_moves_to_a_random_quarantine_name_with_bytes_intact()
    {
        await using (var backend = Open())
        {
            await backend.WriteAsync("bad", Envelope("bad"), null);
            var before = await File.ReadAllBytesAsync(RecordPath("bad"));
            var read = await backend.ReadAsync("bad");
            Assert.NotNull(read);

            var locator = await backend.QuarantineRecordAsync("bad", read.Etag);

            // 记录离开 normal namespace：读为 missing，list 不再包含。
            Assert.Null(await backend.ReadAsync("bad"));
            Assert.DoesNotContain("bad", await backend.ListAsync());
            // 随机 no-replace 目标：quarantine 前缀、无 .json 后缀（对后续读取不可见）。
            var quarantined = new FileInfo(locator);
            Assert.True(quarantined.Exists, $"quarantine artifact must exist at '{locator}'");
            Assert.StartsWith(".longe-quarantine-", quarantined.Name, StringComparison.Ordinal);
            Assert.False(quarantined.Name.EndsWith(".json", StringComparison.Ordinal));
            Assert.Equal(_directory, Path.GetFullPath(quarantined.DirectoryName!));
            // bytes 原样保留。
            Assert.Equal(before, await File.ReadAllBytesAsync(locator));
        }
    }

    [Fact]
    public async Task Sibling_records_stay_put_and_the_same_key_can_be_rebuilt()
    {
        await using (var backend = Open())
        {
            await backend.WriteAsync("keep-a", Envelope("keep-a"), null);
            await backend.WriteAsync("bad", Envelope("bad"), null);
            await backend.WriteAsync("keep-b", Envelope("keep-b"), null);
            var read = await backend.ReadAsync("bad");

            await backend.QuarantineRecordAsync("bad", read!.Etag);

            Assert.NotNull(await backend.ReadAsync("keep-a"));
            Assert.NotNull(await backend.ReadAsync("keep-b"));
            Assert.Equal(["keep-a", "keep-b"], (await backend.ListAsync()).OrderBy(key => key, StringComparer.Ordinal).ToArray());

            // 同 key 重建：create-only expectation 应当成功（normal namespace 中已 missing）。
            await backend.WriteAsync("bad", Envelope("rebuilt"), new StorageExpectation(Etag: null));
            var rebuilt = await backend.ReadAsync("bad");
            Assert.Equal("rebuilt", rebuilt!.Payload.GetProperty("name").GetString());
        }
    }

    [Fact]
    public async Task Two_quarantines_never_collide_on_the_random_destination()
    {
        await using (var backend = Open())
        {
            await backend.WriteAsync("one", Envelope("one"), null);
            await backend.WriteAsync("two", Envelope("two"), null);
            var one = await backend.ReadAsync("one");
            var two = await backend.ReadAsync("two");

            var first = await backend.QuarantineRecordAsync("one", one!.Etag);
            var second = await backend.QuarantineRecordAsync("two", two!.Etag);

            Assert.NotEqual(first, second);
            Assert.True(File.Exists(first));
            Assert.True(File.Exists(second));
            Assert.False(File.Exists(RecordPath("one")));
            Assert.False(File.Exists(RecordPath("two")));
        }
    }

    [Fact]
    public async Task POSIX_quarantined_artifact_keeps_owner_only_mode()
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows owner/DACL 断言由 Windows 平台门禁执行；本机为 macOS，如实跳过。
            return;
        }

        await using (var backend = Open())
        {
            await backend.WriteAsync("bad", Envelope("bad"), null);
            var read = await backend.ReadAsync("bad");
            var locator = await backend.QuarantineRecordAsync("bad", read!.Etag);

            var mode = File.GetUnixFileMode(locator);
            Assert.True(
                mode.HasFlag(UnixFileMode.UserRead) && mode.HasFlag(UnixFileMode.UserWrite),
                $"quarantined record must stay owner-writable, saw {mode}");
            Assert.False(
                (mode & (UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute)) != 0,
                $"quarantined record must be exactly owner-only (0600), saw {mode}");
        }
    }

    [Fact]
    public async Task Cancellation_before_the_rename_leaves_the_record_in_place()
    {
        var cancelled = new CancellationTokenSource();
        await using (var backend = Open())
        {
            await backend.WriteAsync("bad", Envelope("bad"), null);
            var read = await backend.ReadAsync("bad");
            await cancelled.CancelAsync();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => backend.QuarantineRecordAsync("bad", read!.Etag, cancelled.Token).AsTask());

            // 记录留在 normal namespace：move 未发生。
            Assert.NotNull(await backend.ReadAsync("bad"));
            Assert.True(File.Exists(RecordPath("bad")));
            Assert.Empty(Directory.EnumerateFiles(_directory, ".longe-quarantine-*"));
        }
    }

    [Fact]
    public async Task Etag_mismatch_fails_closed_and_keeps_the_current_record()
    {
        await using (var backend = Open())
        {
            await backend.WriteAsync("bad", Envelope("bad"), null);

            var failure = await Assert.ThrowsAsync<StorageException>(
                () => backend.QuarantineRecordAsync("bad", "etag-of-something-else").AsTask());
            Assert.Equal(StorageErrorCodes.QuarantineFailure, failure.Code);
            Assert.NotNull(await backend.ReadAsync("bad"));
        }
    }

    [Fact]
    public async Task Missing_record_is_a_visible_quarantine_failure()
    {
        await using (var backend = Open())
        {
            var failure = await Assert.ThrowsAsync<StorageException>(
                () => backend.QuarantineRecordAsync("never-written", "any").AsTask());
            Assert.Equal(StorageErrorCodes.QuarantineFailure, failure.Code);
        }
    }

    [Fact]
    public async Task Replacement_between_snapshot_and_rename_fails_closed_without_moving_the_winner()
    {
        // 在快照读取之后、rename 之前替换记录文件对象（staging + rename，产生新 inode）：
        // identity 失效，绝不移动别人的记录。in-place 改写保留同一文件对象，不构成 replacement。
        JsonStorageBackendTestHooks hooks = new()
        {
            BeforeQuarantineRename = async (key, cancellation) =>
            {
                // 与 backend 相同的 on-disk envelope 形态（小写 version/payload），
                // 经 staging + rename 落到 key 上，产生新的文件对象（新 inode）。
                using var buffer = new MemoryStream();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("version", 1);
                    writer.WritePropertyName("payload");
                    JsonSerializer.SerializeToElement(new { name = "replacement" }).WriteTo(writer);
                    writer.WriteEndObject();
                }

                var staging = Path.Combine(_directory, $".replacement-{Guid.NewGuid():N}");
                await File.WriteAllBytesAsync(staging, buffer.ToArray(), cancellation);
                File.Move(staging, RecordPath(key), overwrite: true);
            },
        };
        await using (var backend = Open(hooks))
        {
            await backend.WriteAsync("bad", Envelope("bad"), null);
            var read = await backend.ReadAsync("bad");

            await Assert.ThrowsAnyAsync<Exception>(
                () => backend.QuarantineRecordAsync("bad", read!.Etag).AsTask());

            // replacement 是当前 winner：留在原地，未被隔离。
            var current = await backend.ReadAsync("bad");
            Assert.Equal("replacement", current!.Payload.GetProperty("name").GetString());
            Assert.Empty(Directory.EnumerateFiles(_directory, ".longe-quarantine-*"));
        }
    }

    [Fact]
    public async Task Successful_move_is_visible_to_the_next_reader_of_the_key()
    {
        await using (var backend = Open())
        {
            await backend.WriteAsync("bad", Envelope("bad"), null);
            var read = await backend.ReadAsync("bad");
            await backend.QuarantineRecordAsync("bad", read!.Etag);

            // move 后失败可见：读者看到 missing（而非 stale 记录），重建路径由此接手。
            Assert.Null(await backend.ReadAsync("bad"));
        }
    }
}
