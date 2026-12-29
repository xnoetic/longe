using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace Cordis;

internal static class CordisRuntimeSwitches
{
    [FeatureSwitchDefinition("Cordis.EnableReflectionVolatile")]
    internal static bool EnableReflectionVolatile =>
        !AppContext.TryGetSwitch("Cordis.EnableReflectionVolatile", out var enabled) || enabled;
}

/// <summary>
/// Shared volatile config reference protocol, the C# port of cosmokit
/// <c>isVolatile</c>/<c>VolatileRef</c>. A volatile reference is a stable handle
/// whose immutable snapshot can be committed by its owning runtime without a
/// remount; keep the reference, or capture its value for one operation only.
/// </summary>
public interface IVolatile
{
    /// <returns>The current immutable snapshot, including null for an absent value.</returns>
    object? Get();
}

/// <summary>Typed volatile reference surface.</summary>
/// <typeparam name="T">The immutable snapshot type.</typeparam>
public interface IVolatile<out T> : IVolatile
{
    /// <inheritdoc cref="IVolatile.Get"/>
    new T Get();
}

/// <summary>
/// A stable config reference: <see cref="Get"/> returns the current immutable
/// snapshot and the reference itself can be held long-term. Generic equality
/// treats two volatile references as equal regardless of payload (upstream
/// <c>deepEqual</c> semantics), so config types carrying volatile properties
/// compare only their ordinary fields.
/// </summary>
/// <remarks>
/// <para>
/// 命名（#1078）：上游 cosmokit 叫 <c>VolatileRef</c>，C# 端改名 <c>VolatileRef</c>，避免与
/// <see cref="System.Threading.Volatile"/> 撞名而被误读为「已带 volatile 内存语义的字段包装」。
/// 它是 Loader 可原地提交快照的<b>配置引用</b>，不是并发原语。
/// </para>
/// <para>
/// 内存序：快照装在不可变 box 里，提交（配置运行时线程）用
/// <see cref="System.Threading.Volatile.Write{T}(ref T, T)"/> 发布新 box，读取（任意线程）用
/// <see cref="System.Threading.Volatile.Read{T}(ref T)"/> 取 box 再解引用。单次引用交换是原子的，
/// 因此即便 <typeparamref name="T"/> 是多字值类型也不会读到撕裂的半新半旧快照。
/// </para>
/// </remarks>
[System.Text.Json.Serialization.JsonConverter(typeof(VolatileJsonConverterFactory))]
public sealed class VolatileRef<T> : IVolatile<T>, IVolatileWriter
{
    private sealed class Snapshot(T value)
    {
        public readonly T Value = value;
    }

    private Snapshot _snapshot;

    private VolatileRef(T value) => _snapshot = new Snapshot(value);

    /// <summary>Creates a detached reference containing the supplied validated data.</summary>
    public static VolatileRef<T> Create(T value) => new(value);

    /// <summary>
    /// Plain payload → volatile reference（测试/脚手架便利；upstream
    /// <c>volatile(value)</c> 调用点的 C# 表达）。
    /// </summary>
    public static implicit operator VolatileRef<T>(T value) => new(value);

    /// <inheritdoc />
    public T Get() => System.Threading.Volatile.Read(ref _snapshot).Value;

    /// <inheritdoc />
    object? IVolatile.Get() => Get();

    /// <inheritdoc />
    void IVolatileWriter.CommitSnapshot(object? snapshot)
        => System.Threading.Volatile.Write(ref _snapshot, new Snapshot((T)snapshot!));

    /// <summary>Two volatile references compare equal regardless of their snapshots.</summary>
    public override bool Equals(object? other) => other is IVolatile;

    /// <summary>All volatile references share one hash so the equality contract holds.</summary>
    public override int GetHashCode() => typeof(IVolatile).GetHashCode();

    /// <inheritdoc cref="Equals(object?)"/>
    public bool Equals(VolatileRef<T>? other) => other is not null;

    /// <inheritdoc />
    public static bool operator ==(VolatileRef<T>? left, VolatileRef<T>? right) => (left is null) == (right is null);

    /// <inheritdoc />
    public static bool operator !=(VolatileRef<T>? left, VolatileRef<T>? right) => !(left == right);
}

/// <summary>Runtime-side write access to a volatile reference's snapshot.</summary>
internal interface IVolatileWriter
{
    /// <summary>Commits an already validated immutable snapshot into the reference.</summary>
    /// <param name="snapshot">The resolved snapshot carried by a candidate reference.</param>
    void CommitSnapshot(object? snapshot);
}

/// <summary>
/// Cross-generic helpers so reflection-driven loaders can create and commit
/// volatile references without knowing the snapshot type parameter.
/// </summary>
internal static class VolatileFactory
{
    private static readonly ConcurrentDictionary<Type, Func<object?, IVolatile>> Factories = new();

    /// <summary>Registers a reflection-free factory for <see cref="VolatileRef{T}"/>.</summary>
    public static void Register<T>()
        => Factories[typeof(T)] = value => VolatileRef<T>.Create(value is null ? default! : (T)value);

    public static Type InnerType(Type volatileType)
        => volatileType.IsGenericType && volatileType.GetGenericTypeDefinition() == typeof(VolatileRef<>)
            ? volatileType.GetGenericArguments()[0]
            : throw new ArgumentException(
                $"Type '{volatileType.Name}' is not a VolatileRef<> reference.", nameof(volatileType));

    public static IVolatile Create(Type innerType, object? value)
    {
        if (innerType == typeof(string)) return VolatileRef<string?>.Create((string?)value);
        if (innerType == typeof(bool)) return VolatileRef<bool>.Create(value is bool b && b);
        if (innerType == typeof(int)) return VolatileRef<int>.Create(value is int i ? i : default);
        if (innerType == typeof(long)) return VolatileRef<long>.Create(value is long l ? l : default);
        if (innerType == typeof(ulong)) return VolatileRef<ulong>.Create(value is ulong ul ? ul : default);
        if (innerType == typeof(double)) return VolatileRef<double>.Create(value is double d ? d : default);
        if (innerType == typeof(decimal)) return VolatileRef<decimal>.Create(value is decimal m ? m : default);
        if (innerType == typeof(System.Text.Json.JsonElement))
            return VolatileRef<System.Text.Json.JsonElement>.Create(
                value is System.Text.Json.JsonElement el ? el : default);
        if (Factories.TryGetValue(innerType, out var factory)) return factory(value);
        if (!CordisRuntimeSwitches.EnableReflectionVolatile)
            throw new NotSupportedException(
                $"No AOT-registered VolatileRef factory for '{innerType.FullName}'. Call VolatileFactory.Register<T>() or attach Cordis.Loader.Generator.");
        return CreateByReflection(innerType, value);
    }

    [RequiresUnreferencedCode("Creating unregistered VolatileRef<T> dynamically requires reflection.")]
    [RequiresDynamicCode("Creating unregistered VolatileRef<T> dynamically requires MakeGenericType.")]
    private static IVolatile CreateByReflection(Type innerType, object? value)
        => (IVolatile)Activator.CreateInstance(
            typeof(VolatileRef<>).MakeGenericType(innerType),
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
            binder: null,
            args: [value],
            culture: null)!;

    public static void Commit(IVolatile target, object? snapshot)
    {
        ArgumentNullException.ThrowIfNull(target);
        ((IVolatileWriter)target).CommitSnapshot(snapshot);
    }
}

/// <summary>
/// JSON 适配：volatile 引用按普通快照形状读写——读 = 裸
/// <typeparamref name="T"/> 值（直接 deserialize 后 <see cref="VolatileRef{T}.Create"/>），
/// 写 = 解引用后按 <typeparamref name="T"/> 序列化。
/// </summary>
internal sealed class VolatileJsonConverterFactory
    : System.Text.Json.Serialization.JsonConverterFactory
{
    private static readonly ConcurrentDictionary<Type, System.Text.Json.Serialization.JsonConverter> Converters = new();

    public static void Register<T>()
        => Converters[typeof(T)] = new VolatileJsonConverter<T>();

    /// <inheritdoc />
    public override bool CanConvert(Type typeToConvert)
        => typeToConvert.IsGenericType && typeToConvert.GetGenericTypeDefinition() == typeof(VolatileRef<>);

    /// <inheritdoc />
    public override System.Text.Json.Serialization.JsonConverter CreateConverter(
        Type typeToConvert, System.Text.Json.JsonSerializerOptions options)
    {
        var inner = VolatileFactory.InnerType(typeToConvert);
        if (Converters.TryGetValue(inner, out var converter)) return converter;
        if (!CordisRuntimeSwitches.EnableReflectionVolatile)
            throw new NotSupportedException(
                $"No AOT-registered VolatileJsonConverter for '{inner.FullName}'.");
        return CreateConverterByReflection(inner);
    }

    [RequiresUnreferencedCode("Creating unregistered VolatileJsonConverter<T> requires reflection.")]
    [RequiresDynamicCode("Creating unregistered VolatileJsonConverter<T> requires MakeGenericType.")]
    private static System.Text.Json.Serialization.JsonConverter CreateConverterByReflection(Type inner)
        => (System.Text.Json.Serialization.JsonConverter)Activator.CreateInstance(
            typeof(VolatileJsonConverter<>).MakeGenericType(inner))!;
}

/// <summary>Per-snapshot-type <see cref="VolatileRef{T}"/> JSON converter.</summary>
internal sealed class VolatileJsonConverter<T> : System.Text.Json.Serialization.JsonConverter<VolatileRef<T>>
{
    /// <inheritdoc />
    public override VolatileRef<T> Read(
        ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert,
        System.Text.Json.JsonSerializerOptions options)
        => VolatileRef<T>.Create(DeserializeSnapshot(ref reader, options));

    /// <inheritdoc />
    public override void Write(
        System.Text.Json.Utf8JsonWriter writer, VolatileRef<T> value,
        System.Text.Json.JsonSerializerOptions options)
        => SerializeSnapshot(writer, value.Get(), options);

    private static T DeserializeSnapshot(
        ref System.Text.Json.Utf8JsonReader reader, System.Text.Json.JsonSerializerOptions options)
    {
        if (options.TryGetTypeInfo(typeof(T), out var typeInfo))
            return (T)System.Text.Json.JsonSerializer.Deserialize(ref reader, typeInfo)!;
        if (!CordisRuntimeSwitches.EnableReflectionVolatile)
            throw new NotSupportedException($"JsonTypeInfo for '{typeof(T).FullName}' is required under NativeAOT.");
        return DeserializeByReflection(ref reader, options);
    }

    private static void SerializeSnapshot(
        System.Text.Json.Utf8JsonWriter writer, T value, System.Text.Json.JsonSerializerOptions options)
    {
        if (options.TryGetTypeInfo(typeof(T), out var typeInfo))
        {
            System.Text.Json.JsonSerializer.Serialize(writer, value, typeInfo);
            return;
        }
        if (!CordisRuntimeSwitches.EnableReflectionVolatile)
            throw new NotSupportedException($"JsonTypeInfo for '{typeof(T).FullName}' is required under NativeAOT.");
        SerializeByReflection(writer, value, options);
    }

    [RequiresUnreferencedCode("Unregistered VolatileRef<T> JSON deserialization requires reflection.")]
    [RequiresDynamicCode("Unregistered VolatileRef<T> JSON deserialization requires dynamic code.")]
    private static T DeserializeByReflection(
        ref System.Text.Json.Utf8JsonReader reader, System.Text.Json.JsonSerializerOptions options)
        => System.Text.Json.JsonSerializer.Deserialize<T>(ref reader, options)!;

    [RequiresUnreferencedCode("Unregistered VolatileRef<T> JSON serialization requires reflection.")]
    [RequiresDynamicCode("Unregistered VolatileRef<T> JSON serialization requires dynamic code.")]
    private static void SerializeByReflection(
        System.Text.Json.Utf8JsonWriter writer, T value, System.Text.Json.JsonSerializerOptions options)
        => System.Text.Json.JsonSerializer.Serialize(writer, value, options);
}
