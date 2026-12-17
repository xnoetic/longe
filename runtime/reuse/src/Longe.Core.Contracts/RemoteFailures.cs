using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
namespace Longe.Core;

/// <summary>结构化失败值：code/message/details 三元组。</summary>
/// <param name="Code">命名空间码。</param>
/// <param name="Message">人类可读消息（不含堆栈）。</param>
/// <param name="Details">按码收窄的 details；空表示 <c>{}</c>。</param>
public sealed record RemoteFailure(string Code, string Message, JsonObject? Details);

/// <summary>域异常实现本接口即可被 carrier 结构化识别，无需类型白名单。</summary>
/// <remarks>
/// 实现只声明形状：非空 <see cref="RemoteCode"/> 字符串即判别成立；
/// 跨 collectible ALC 加载的副本同样可识别（见 <see cref="RemoteFailures"/> 的形状回退）。
/// </remarks>
public interface IRemoteMarkedFailure
{
    /// <summary>完整 <c>&lt;domain&gt;/&lt;kebab-code&gt;</c> wire 码。</summary>
    string RemoteCode { get; }

    /// <summary>按码收窄的 details。</summary>
    JsonObject? RemoteDetails { get; }
}

/// <summary>
/// 结构化 Remote failure 判别（#137/#152 同一条规则）：先测 <see cref="RemoteError"/>
/// 与 <see cref="IRemoteMarkedFailure"/> 标记，再用反射形状回退（字符串类型的
/// RemoteCode 属性 + 可选 RemoteDetails），使跨 collectible ALC 的契约副本抛出的
/// 失败仍可识别。基础设施异常返回 false，由调用方折成 <c>gateway/internal</c>。
/// </summary>
public static class RemoteFailures
{
    // ConditionalWeakTable：以 Type 为弱键——collectible ALC 卸载后类型可被整体回收，
    // 形状缓存不把任何程序集钉死在进程里（对照 AGENTS.md 已知风险 1）。
    private static readonly ConditionalWeakTable<Type, ShapeProbe> Probes = new();

    /// <summary>尝试把一个异常识别为 Remote failure。</summary>
    /// <param name="value">待判别的异常（可为 null）。</param>
    /// <param name="failure">识别出的结构化失败。</param>
    /// <returns>是业务 Remote failure 时返回 true。</returns>
    public static bool TryGetRemoteFailure(object? value, out RemoteFailure failure)
    {
        var probed = Probe(value);
        failure = probed!;
        return probed is not null;
    }

    /// <summary>把 SCREAMING_SNAKE 域码转成 kebab（保留已含 <c>/</c> 的前缀原样）。</summary>
    public static string Kebab(string code)
    {
        ArgumentException.ThrowIfNullOrEmpty(code);
        var builder = new System.Text.StringBuilder(code.Length + 8);
        foreach (var c in code)
        {
            if (c is >= 'A' and <= 'Z')
            {
                builder.Append(char.ToLowerInvariant(c));
            }
            else if (c == '_')
            {
                builder.Append('-');
            }
            else
            {
                builder.Append(c);
            }
        }

        return builder.ToString();
    }

    private static RemoteFailure? Probe(object? value)
    {
        try
        {
            switch (value)
            {
                case null:
                    return null;
                // 只接受 Exception 实现者：判别的目标就是可抛出的失败，
                // 非 Exception 的标记实现按不可识别处理而不是 InvalidCastException。
                case Exception { } exception and IRemoteMarkedFailure marked
                    when !string.IsNullOrEmpty(marked.RemoteCode):
                    return new RemoteFailure(marked.RemoteCode, exception.Message, marked.RemoteDetails);
            }

            if (value is not Exception failure)
            {
                return null;
            }

            var probe = Probes.GetValue(value.GetType(), static type => new ShapeProbe(type));
            return probe.Read(failure);
        }
        catch
        {
            // 判别自身永不抛出：getter 异常、AmbiguousMatchException 等一律视作
            // 未标记，交由调用方折成 gateway/internal——不能复活 raw 500 出口。
            return null;
        }
    }

    private sealed class ShapeProbe
    {
        private readonly Func<object, string?>? _code;
        private readonly Func<object, JsonObject?>? _details;

        public ShapeProbe(Type type)
        {
            // GetProperty 看不到显式接口实现，而跨 ALC 契约副本恰恰常以显式实现
            // 落地：把接口映射表里的同名属性一并纳入候选。
            var code = FindProperty(type, "RemoteCode");
            var details = FindProperty(type, "RemoteDetails");
            if (code?.PropertyType == typeof(string) && code.GetIndexParameters().Length == 0)
            {
                _code = instance => code.GetValue(instance) as string;
            }

            if (details?.PropertyType == typeof(JsonObject) && details.GetIndexParameters().Length == 0)
            {
                _details = instance => details.GetValue(instance) as JsonObject;
            }
        }

        public RemoteFailure? Read(Exception failure)
        {
            if (_code?.Invoke(failure) is not { Length: > 0 } code)
            {
                return null;
            }

            return new RemoteFailure(code, failure.Message, _details?.Invoke(failure));
        }

        private static PropertyInfo? FindProperty(Type type, string name)
            => type.GetProperty(name)
                ?? type.GetInterfaces()
                    .Select(@interface => @interface.GetProperty(name))
                    .FirstOrDefault(property => property is not null);
    }
}
