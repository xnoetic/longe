using Cordis;
using Longe.Storage;

namespace Longe.Storage.Json;

/// <summary>把一个 JSON whole-file backend 注册为 named backend 的挂载行。</summary>
public sealed class JsonStoragePlugin(string backendName, JsonStorageOptions options) : Plugin
{
    /// <inheritdoc />
    protected override void Apply(Context context)
    {
        var backend = new JsonStorageBackend(options);
        var hub = context.Require<IStorageHub>();
        context.Effect(backend.DisposeAsync);
        context.Effect(hub.RegisterBackend(backendName, backend).DisposeAsync);
    }
}
