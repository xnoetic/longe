using Cordis;

namespace Longe.Storage;

/// <summary>storage 事件名。</summary>
public static class StorageEvents
{
    /// <summary>一条记录已 durable 并更新镜像后发出；args 为 <see cref="StorageChange"/>。</summary>
    public const string Changed = "storage/changed";

    /// <summary>
    /// 一条 invalid record 已被原子 quarantine 并按 missing 跳过后发出（contained 通知）；
    /// args 为 <see cref="StorageQuarantineDiagnostic"/>，只含定位信息与 cause chain。
    /// </summary>
    public const string RecordQuarantined = "storage/record-quarantined";
}

/// <summary>挂载 <see cref="IStorageHub"/> 并把变更与 quarantine 诊断桥接到 Cordis 事件总线。</summary>
public sealed class StorageHubPlugin : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var hub = new StorageHub();
        context.Effect(hub.DisposeAsync);
        var bridge = hub.Changes.Subscribe(change => context.EmitAsync(StorageEvents.Changed, change));
        context.Effect(bridge.Dispose);
        var diagnostics = hub.Diagnostics.Subscribe(diagnostic =>
            // contained 通知：quarantine 已经原子完成，listener 失败只路由到 internal/error，
            // 不得破坏已成立的 salvage 语义。
            context.Events.EmitContained(StorageEvents.RecordQuarantined, diagnostic));
        context.Effect(diagnostics.Dispose);
        context.Provide<IStorageHub>(hub);
    }
}
