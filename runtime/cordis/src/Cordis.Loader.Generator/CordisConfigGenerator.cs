using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Cordis.Loader.Generator;

/// <summary>
/// Incremental source generator emitting reflection-free <c>IConfigAdapter</c> implementations
/// for plugin config types annotated with <c>[CordisConfig]</c> or passed as <c>TConfig</c> to
/// <c>PluginCatalog.Register&lt;TConfig&gt;</c> / <c>RegisterExternal&lt;TConfig&gt;</c>.
/// Eliminates runtime reflection and <c>YamlDotNet.Serialization.DeserializerBuilder</c>.
/// </summary>
[Generator(LanguageNames.CSharp)]
public sealed class CordisConfigGenerator : IIncrementalGenerator
{
    private static readonly SymbolDisplayFormat FqFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMiscellaneousOptions(
            SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions
            | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static string Fq(ITypeSymbol type)
        => type.ToDisplayString(FqFormat);

    private static string FqNonNull(ITypeSymbol type)
        => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(FqFormat);

    private const string CordisConfigAttr = "Cordis.Loader.CordisConfigAttribute";
    private const string PluginCatalogType = "Cordis.Loader.PluginCatalog";
    private const string VolatileRefType = "Cordis.VolatileRef";
    private const string YamlMemberAttr = "YamlDotNet.Serialization.YamlMemberAttribute";
    private const string ConfigSecretAttr = "Cordis.ConfigSecretAttribute";

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var fromAttrs = context.SyntaxProvider.ForAttributeWithMetadataName(
            CordisConfigAttr,
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => ctx.TargetSymbol as INamedTypeSymbol);

        var fromCalls = context.SyntaxProvider.CreateSyntaxProvider(
            static (node, _) => node is InvocationExpressionSyntax inv
                && inv.Expression is MemberAccessExpressionSyntax ma
                && ma.Name is GenericNameSyntax gn
                && gn.Identifier.ValueText is "Register" or "RegisterExternal"
                && gn.TypeArgumentList.Arguments.Count == 1,
            static (ctx, ct) => ExtractRegisteredConfigType(ctx, ct));

        var combined = fromAttrs.Collect().Combine(fromCalls.Collect());
        context.RegisterSourceOutput(combined, static (spc, pair) => Emit(spc, pair.Left, pair.Right));
    }

    private static INamedTypeSymbol? ExtractRegisteredConfigType(
        GeneratorSyntaxContext ctx, System.Threading.CancellationToken ct)
    {
        if (ctx.Node is not InvocationExpressionSyntax inv) return null;
        if (ctx.SemanticModel.GetSymbolInfo(inv, ct).Symbol is not IMethodSymbol method) return null;
        if (method.ContainingType?.ToDisplayString() != PluginCatalogType) return null;
        if (method.TypeArguments.Length != 1) return null;
        return method.TypeArguments[0] as INamedTypeSymbol;
    }

    private static void Emit(
        SourceProductionContext spc,
        ImmutableArray<INamedTypeSymbol?> attrTypes,
        ImmutableArray<INamedTypeSymbol?> callTypes)
    {
        var seen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var roots = new List<INamedTypeSymbol>();
        foreach (var symbol in attrTypes.Concat(callTypes))
        {
            if (symbol is null || symbol.IsAbstract || symbol.IsStatic || symbol.TypeKind != TypeKind.Class)
                continue;
            if (symbol.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                continue;
            if (symbol.ContainingType is { DeclaredAccessibility: not (Accessibility.Public or Accessibility.Internal) })
                continue;
            if (!symbol.InstanceConstructors.Any(c => c.Parameters.Length == 0
                    && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal))
                continue;
            // Skip types with properties whose shapes require dynamic handling (lists/dicts/custom types)
            // unless explicitly marked with [CordisConfig].
            var explicitAttr = attrTypes.Contains(symbol, SymbolEqualityComparer.Default);
            if (!explicitAttr && !AllPropertiesSupported(symbol, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default)))
                continue;
            if (seen.Add(symbol)) roots.Add(symbol);
        }

        if (roots.Count == 0) return;

        // Also include reachable nested plain config object types.
        var ordered = new List<INamedTypeSymbol>();
        var allSeen = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        void CollectNested(INamedTypeSymbol type)
        {
            if (!allSeen.Add(type)) return;
            ordered.Add(type);
            foreach (var prop in BindableProperties(type))
            {
                var pt = UnwrapVolatile(UnwrapNullable(prop.Type), out _);
                if (IsNestedObject(pt) && pt is INamedTypeSymbol nested
                    && nested.InstanceConstructors.Any(c => c.Parameters.Length == 0
                        && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal))
                {
                    CollectNested((INamedTypeSymbol)nested.WithNullableAnnotation(NullableAnnotation.NotAnnotated));
                }
            }
        }
        foreach (var r in roots) CollectNested(r.WithNullableAnnotation(NullableAnnotation.NotAnnotated) is INamedTypeSymbol nr ? nr : r);

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Collections.Generic;");
        sb.AppendLine("using System.ComponentModel.DataAnnotations;");
        sb.AppendLine("using System.Runtime.CompilerServices;");
        sb.AppendLine("using System.Text.Json;");
        sb.AppendLine("using System.Text.Json.Nodes;");
        sb.AppendLine("using Cordis;");
        sb.AppendLine("using Cordis.Loader;");
        sb.AppendLine("using YamlDotNet.Core;");
        sb.AppendLine("using YamlDotNet.RepresentationModel;");
        sb.AppendLine();
        sb.AppendLine("namespace Cordis.Loader.Generated;");
        sb.AppendLine();

        for (var i = 0; i < ordered.Count; i++)
        {
            EmitAdapter(sb, ordered[i], i, ordered);
        }

        sb.AppendLine("internal static class GeneratedConfigRegistration");
        sb.AppendLine("{");
        sb.AppendLine("    [ModuleInitializer]");
        sb.AppendLine("    internal static void Register()");
        sb.AppendLine("    {");
        for (var i = 0; i < ordered.Count; i++)
        {
            var typeName = FqNonNull(ordered[i]);
            sb.AppendLine($"        ConfigAdapterRegistry.Register<{typeName}>(new Adapter_{i}());");
        }
        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("CordisConfigAdapters.g.cs", SourceText.From(sb.ToString(), Encoding.UTF8));
    }

    private static void EmitAdapter(
        StringBuilder sb,
        INamedTypeSymbol type,
        int index,
        List<INamedTypeSymbol> all)
    {
        var fq = FqNonNull(type);
        var props = BindableProperties(type);
        var volatilePaths = new List<string[]>();
        var secretPaths = new List<string[]>();
        CollectPaths(type, [], volatilePaths, secretPaths, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default), blocked: false);

        sb.AppendLine($"file sealed class Adapter_{index} : IConfigAdapter");
        sb.AppendLine("{");
        sb.AppendLine($"    public static readonly Adapter_{index} Instance = new();");
        sb.AppendLine($"    public object CreateDefault() => new {fq}();");
        sb.AppendLine($"    public IReadOnlyList<string[]> VolatilePaths {{ get; }} = [{string.Join(", ", volatilePaths.Select(p => "new[] { " + string.Join(", ", p.Select(Quote)) + " }"))}];");
        sb.AppendLine($"    public IReadOnlyList<string[]> SecretPaths {{ get; }} = [{string.Join(", ", secretPaths.Select(p => "new[] { " + string.Join(", ", p.Select(Quote)) + " }"))}];");
        sb.AppendLine();

        // BindJson
        sb.AppendLine("    public object? BindJson(JsonElement config)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (config.ValueKind == JsonValueKind.Null) return null;");
        sb.AppendLine($"        if (config.ValueKind != JsonValueKind.Object) throw new YamlException({Quote($"Expected object for {type.Name}.")});");
        sb.AppendLine($"        var instance = new {fq}();");
        sb.AppendLine("        foreach (var entry in config.EnumerateObject())");
        sb.AppendLine("        {");
        sb.AppendLine("            switch (entry.Name.ToLowerInvariant())");
        sb.AppendLine("            {");
        foreach (var prop in props)
        {
            var alias = GetYamlAlias(prop) ?? prop.Name;
            sb.AppendLine($"                case {Quote(alias.ToLowerInvariant())}:");
            if (EmitJsonPropertyAssign(sb, prop, all, "instance", "entry.Value", Quote(alias)))
                sb.AppendLine("                    break;");
        }
        sb.AppendLine("                default:");
        sb.AppendLine($"                    throw YamlValueReader.UnknownProperty({Quote(type.Name)}, entry.Name);");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("        return instance;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // BindYaml
        sb.AppendLine("    public object? BindYaml(string yaml)");
        sb.AppendLine("    {");
        sb.AppendLine("        var root = YamlValueReader.ParseRoot(yaml);");
        sb.AppendLine("        if (root is null) return null;");
        sb.AppendLine("        return BindYamlNode(root);");
        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    internal static object? BindYamlNode(YamlNode node)");
        sb.AppendLine("    {");
        sb.AppendLine("        if (YamlValueReader.IsNullScalar(node)) return null;");
        sb.AppendLine($"        if (node is not YamlMappingNode map) throw new YamlException({Quote($"Expected mapping for {type.Name}.")});");
        sb.AppendLine($"        var instance = new {fq}();");
        sb.AppendLine("        foreach (var pair in map.Children)");
        sb.AppendLine("        {");
        sb.AppendLine("            var key = pair.Key is YamlScalarNode ks ? ks.Value ?? string.Empty : pair.Key.ToString() ?? string.Empty;");
        sb.AppendLine("            switch (key.ToLowerInvariant())");
        sb.AppendLine("            {");
        foreach (var prop in props)
        {
            var alias = GetYamlAlias(prop) ?? prop.Name;
            sb.AppendLine($"                case {Quote(alias.ToLowerInvariant())}:");
            if (EmitYamlPropertyAssign(sb, prop, all, "instance", "pair.Value", Quote(alias)))
                sb.AppendLine("                    break;");
        }
        sb.AppendLine("                default:");
        sb.AppendLine($"                    throw YamlValueReader.UnknownProperty({Quote(type.Name)}, key);");
        sb.AppendLine("            }");
        sb.AppendLine("        }");
        sb.AppendLine("        return instance;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // MaterializeVolatile
        sb.AppendLine("    public void MaterializeVolatile(object instance)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var typed = ({fq})instance;");
        foreach (var prop in props)
        {
            var inner = UnwrapVolatile(prop.Type, out var isVolatile);
            if (isVolatile)
            {
                var innerFq = Fq(inner);
                var defaultVal = inner.IsValueType ? $"default({innerFq})" : "null!";
                sb.AppendLine($"        if (typed.{prop.Name} is null) typed.{prop.Name} = VolatileRef<{innerFq}>.Create({defaultVal});");
            }
            else if (all.IndexOf((prop.Type as INamedTypeSymbol)!) is >= 0 and var nestedIdx)
            {
                sb.AppendLine($"        if (typed.{prop.Name} is not null) Adapter_{nestedIdx}.Instance.MaterializeVolatile(typed.{prop.Name});");
            }
        }
        sb.AppendLine("    }");
        sb.AppendLine();

        // Validate (zero ValidationContext reflection!)
        sb.AppendLine("    public bool Validate(object instance, List<ValidationResult> results)");
        sb.AppendLine("    {");
        sb.AppendLine($"        var typed = ({fq})instance;");
        foreach (var prop in props)
        {
            var isVolatile = false;
            UnwrapVolatile(prop.Type, out isVolatile);
            var expr = isVolatile ? $"(typed.{prop.Name} is null ? null : typed.{prop.Name}.Get())" : $"(object?)typed.{prop.Name}";
            var attrs = prop.GetAttributes().Where(IsValidationAttribute).ToList();
            // RequiredAttribute runs first, short-circuiting the property.
            attrs.Sort((a, b) => (IsRequired(b) ? 1 : 0) - (IsRequired(a) ? 1 : 0));
            if (attrs.Count == 0) continue;
            var propVar = $"val_{prop.Name}";
            sb.AppendLine($"        object? {propVar} = {expr};");
            var label = Quote(prop.Name);
            var hasRequired = attrs.Any(IsRequired);
            foreach (var attr in attrs)
            {
                var attrExpr = EmitAttributeCtor(attr);
                if (attrExpr is null) continue;
                sb.AppendLine("        {");
                sb.AppendLine($"            var a = {attrExpr};");
                sb.AppendLine($"            if (!a.IsValid({propVar}))");
                sb.AppendLine("            {");
                sb.AppendLine($"                results.Add(new ValidationResult(a.FormatErrorMessage({label}), new[] {{ {label} }}));");
                if (IsRequired(attr))
                    sb.AppendLine($"                goto done_{prop.Name};");
                sb.AppendLine("            }");
                sb.AppendLine("        }");
            }
            if (hasRequired)
                sb.AppendLine($"        done_{prop.Name}: ;");
        }
        foreach (var prop in props)
        {
            if (all.IndexOf((prop.Type as INamedTypeSymbol)!) is >= 0 and var nestedIdx)
            {
                sb.AppendLine($"        if (typed.{prop.Name} is not null) Adapter_{nestedIdx}.Instance.Validate(typed.{prop.Name}, results);");
            }
        }
        sb.AppendLine("        return results.Count == 0;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // ExportDefaults
        sb.AppendLine("    public JsonNode? ExportDefaults()");
        sb.AppendLine("    {");
        sb.AppendLine($"        var d = new {fq}();");
        sb.AppendLine("        var obj = new JsonObject();");
        foreach (var prop in props)
        {
            sb.AppendLine($"        obj[{Quote(prop.Name)}] = {EmitDefaultValueExpr(prop, all, "d")};");
        }
        sb.AppendLine("        return obj;");
        sb.AppendLine("    }");
        sb.AppendLine();

        // ExportSchema
        sb.AppendLine("    public JsonObject ExportSchema()");
        sb.AppendLine("    {");
        sb.AppendLine("        var properties = new JsonObject();");
        sb.AppendLine("        var required = new JsonArray();");
        foreach (var prop in props)
        {
            var schemaType = SchemaTypeFor(UnwrapVolatile(UnwrapNullable(prop.Type), out _));
            sb.AppendLine($"        properties[{Quote(prop.Name)}] = new JsonObject {{ [\"type\"] = {Quote(schemaType)} }};");
            if (prop.GetAttributes().Any(IsRequired))
                sb.AppendLine($"        required.Add((JsonNode)JsonValue.Create({Quote(prop.Name)})!);");
        }
        sb.AppendLine("        var schema = new JsonObject { [\"type\"] = \"object\", [\"properties\"] = properties };");
        sb.AppendLine("        if (required.Count > 0) schema[\"required\"] = required;");
        sb.AppendLine("        return schema;");
        sb.AppendLine("    }");
        sb.AppendLine("}");
        sb.AppendLine();
    }

    private static bool EmitJsonPropertyAssign(
        StringBuilder sb, IPropertySymbol prop, List<INamedTypeSymbol> all,
        string target, string valueExpr, string propLabel)
    {
        var inner = UnwrapVolatile(prop.Type, out var isVolatile);
        var expr = EmitJsonReadExpr(inner, all, valueExpr, propLabel);
        if (expr is null)
        {
            sb.AppendLine($"                    throw new YamlException(\"Unsupported property type for {prop.Name}.\");");
            return false;
        }
        if (isVolatile)
        {
            var innerFq = Fq(inner);
            sb.AppendLine($"                    {target}.{prop.Name} = VolatileRef<{innerFq}>.Create({expr});");
        }
        else
        {
            sb.AppendLine($"                    {target}.{prop.Name} = {expr};");
        }
        return true;
    }

    private static string? EmitJsonReadExpr(ITypeSymbol type, List<INamedTypeSymbol> all, string el, string label)
    {
        var isNullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        var core = UnwrapNullable(type);
        if (core.ToDisplayString() == "System.Text.Json.JsonElement")
            return $"{el}.Clone()";
        if (core.SpecialType == SpecialType.System_String)
            return $"({el}.ValueKind == JsonValueKind.Null ? null! : YamlValueReader.ReadJsonString({el}, {label}))";
        if (core.SpecialType == SpecialType.System_Boolean)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (bool?)null : YamlValueReader.ReadJsonBool({el}, {label}))"
                : $"YamlValueReader.ReadJsonBool({el}, {label})";
        if (core.SpecialType == SpecialType.System_Int32)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (int?)null : YamlValueReader.ReadJsonInt32({el}, {label}))"
                : $"YamlValueReader.ReadJsonInt32({el}, {label})";
        if (core.SpecialType == SpecialType.System_Int64)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (long?)null : YamlValueReader.ReadJsonInt64({el}, {label}))"
                : $"YamlValueReader.ReadJsonInt64({el}, {label})";
        if (core.SpecialType == SpecialType.System_UInt64)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (ulong?)null : YamlValueReader.ReadJsonUInt64({el}, {label}))"
                : $"YamlValueReader.ReadJsonUInt64({el}, {label})";
        if (core.SpecialType == SpecialType.System_Double)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (double?)null : YamlValueReader.ReadJsonDouble({el}, {label}))"
                : $"YamlValueReader.ReadJsonDouble({el}, {label})";
        if (core.SpecialType == SpecialType.System_Single)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (float?)null : YamlValueReader.ReadJsonSingle({el}, {label}))"
                : $"YamlValueReader.ReadJsonSingle({el}, {label})";
        if (core.SpecialType == SpecialType.System_Decimal)
            return isNullable
                ? $"({el}.ValueKind == JsonValueKind.Null ? (decimal?)null : YamlValueReader.ReadJsonDecimal({el}, {label}))"
                : $"YamlValueReader.ReadJsonDecimal({el}, {label})";
        if (core is INamedTypeSymbol named && all.IndexOf(named) is >= 0 and var idx)
        {
            var fq = FqNonNull(named);
            return $"({fq}?)Adapter_{idx}.Instance.BindJson({el})!";
        }
        return null;
    }

    private static bool EmitYamlPropertyAssign(
        StringBuilder sb, IPropertySymbol prop, List<INamedTypeSymbol> all,
        string target, string nodeExpr, string propLabel)
    {
        var inner = UnwrapVolatile(prop.Type, out var isVolatile);
        var expr = EmitYamlReadExpr(inner, all, nodeExpr, propLabel);
        if (expr is null)
        {
            sb.AppendLine($"                    throw new YamlException(\"Unsupported property type for {prop.Name}.\");");
            return false;
        }
        if (isVolatile)
        {
            var innerFq = Fq(inner);
            sb.AppendLine($"                    {target}.{prop.Name} = VolatileRef<{innerFq}>.Create({expr});");
        }
        else
        {
            sb.AppendLine($"                    {target}.{prop.Name} = {expr};");
        }
        return true;
    }

    private static string? EmitYamlReadExpr(ITypeSymbol type, List<INamedTypeSymbol> all, string node, string label)
    {
        var isNullable = type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
        var core = UnwrapNullable(type);
        if (core.ToDisplayString() == "System.Text.Json.JsonElement")
            return $"YamlValueReader.ToJsonElement({node})";
        if (core.SpecialType == SpecialType.System_String)
            return $"(YamlValueReader.IsNullScalar({node}) ? null! : YamlValueReader.ReadString({node}, {label}))";
        if (core.SpecialType == SpecialType.System_Boolean)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (bool?)null : YamlValueReader.ReadBool({node}, {label}))"
                : $"YamlValueReader.ReadBool({node}, {label})";
        if (core.SpecialType == SpecialType.System_Int32)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (int?)null : YamlValueReader.ReadInt32({node}, {label}))"
                : $"YamlValueReader.ReadInt32({node}, {label})";
        if (core.SpecialType == SpecialType.System_Int64)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (long?)null : YamlValueReader.ReadInt64({node}, {label}))"
                : $"YamlValueReader.ReadInt64({node}, {label})";
        if (core.SpecialType == SpecialType.System_UInt64)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (ulong?)null : YamlValueReader.ReadUInt64({node}, {label}))"
                : $"YamlValueReader.ReadUInt64({node}, {label})";
        if (core.SpecialType == SpecialType.System_Double)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (double?)null : YamlValueReader.ReadDouble({node}, {label}))"
                : $"YamlValueReader.ReadDouble({node}, {label})";
        if (core.SpecialType == SpecialType.System_Single)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (float?)null : YamlValueReader.ReadSingle({node}, {label}))"
                : $"YamlValueReader.ReadSingle({node}, {label})";
        if (core.SpecialType == SpecialType.System_Decimal)
            return isNullable
                ? $"(YamlValueReader.IsNullScalar({node}) ? (decimal?)null : YamlValueReader.ReadDecimal({node}, {label}))"
                : $"YamlValueReader.ReadDecimal({node}, {label})";
        if (core is INamedTypeSymbol named && all.IndexOf(named) is >= 0 and var idx)
        {
            var fq = FqNonNull(named);
            return $"({fq}?)Adapter_{idx}.BindYamlNode({node})!";
        }
        return null;
    }

    private static string EmitDefaultValueExpr(IPropertySymbol prop, List<INamedTypeSymbol> all, string instance)
    {
        var inner = UnwrapVolatile(prop.Type, out var isVolatile);
        var core = UnwrapNullable(inner);
        var val = isVolatile
            ? (inner.IsValueType
                ? $"({instance}.{prop.Name} is null ? default({Fq(inner)}) : {instance}.{prop.Name}.Get())"
                : $"({instance}.{prop.Name} is null ? null : {instance}.{prop.Name}.Get())")
            : $"{instance}.{prop.Name}";
        if (core.SpecialType == SpecialType.System_String) return $"({val} is null ? null : (JsonNode?)JsonValue.Create({val}))";
        if (core.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32 or SpecialType.System_Int64
            or SpecialType.System_UInt64 or SpecialType.System_Double or SpecialType.System_Single
            or SpecialType.System_Decimal)
            return $"(JsonNode?)JsonValue.Create({val})";
        if (core.ToDisplayString() == "System.Text.Json.JsonElement")
            return $"({val}.ValueKind == JsonValueKind.Undefined ? null : JsonNode.Parse({val}.GetRawText()))";
        if (core is INamedTypeSymbol named && all.IndexOf(named) is >= 0 and var idx)
            return $"Adapter_{idx}.Instance.ExportDefaults()";
        return "null";
    }

    private static string SchemaTypeFor(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Boolean => "boolean",
        SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt64 => "integer",
        SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal => "number",
        SpecialType.System_String => "string",
        _ => "object",
    };

    private static IEnumerable<IPropertySymbol> BindableProperties(INamedTypeSymbol type)
        => type.GetMembers().OfType<IPropertySymbol>()
            .Where(p => !p.IsStatic && p.DeclaredAccessibility == Accessibility.Public
                && p.GetMethod is { DeclaredAccessibility: Accessibility.Public }
                && p.SetMethod is { DeclaredAccessibility: Accessibility.Public }
                && p.Parameters.Length == 0);

    private static ITypeSymbol UnwrapNullable(ITypeSymbol type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments.Length: 1 } n
            ? n.TypeArguments[0] : type;

    private static ITypeSymbol UnwrapVolatile(ITypeSymbol type, out bool isVolatile)
    {
        if (type is INamedTypeSymbol n && n.IsGenericType
            && n.ConstructedFrom.ToDisplayString().StartsWith(VolatileRefType + "<", StringComparison.Ordinal))
        {
            isVolatile = true;
            return n.TypeArguments[0];
        }
        isVolatile = false;
        return type;
    }

    private static bool IsNestedObject(ITypeSymbol type)
        => type.TypeKind == TypeKind.Class
            && type.SpecialType == SpecialType.None
            && type.ToDisplayString() != "System.Text.Json.JsonElement"
            && type.ToDisplayString() != "System.String"
            && !type.AllInterfaces.Any(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_IEnumerable);

    private static void CollectPaths(
        ITypeSymbol type, string[] prefix,
        List<string[]> volatilePaths, List<string[]> secretPaths,
        HashSet<ITypeSymbol> visiting, bool blocked)
    {
        if (type is not INamedTypeSymbol named || !visiting.Add(named)) return;
        try
        {
            foreach (var prop in BindableProperties(named))
            {
                var next = prefix.Concat([prop.Name]).ToArray();
                if (prop.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == ConfigSecretAttr))
                    secretPaths.Add(next);
                var inner = UnwrapVolatile(UnwrapNullable(prop.Type), out var isVolatile);
                if (isVolatile)
                {
                    if (!blocked) volatilePaths.Add(next);
                    CollectPaths(inner, next, volatilePaths, secretPaths, visiting, blocked: true);
                }
                else if (IsNestedObject(inner))
                {
                    CollectPaths(inner, next, volatilePaths, secretPaths, visiting, blocked);
                }
            }
        }
        finally { visiting.Remove(named); }
    }

    private static string? GetYamlAlias(IPropertySymbol prop)
    {
        var attr = prop.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == YamlMemberAttr);
        if (attr is null) return null;
        foreach (var named in attr.NamedArguments)
            if (named.Key == "Alias" && named.Value.Value is string alias) return alias;
        return null;
    }

    private static bool IsValidationAttribute(AttributeData attr)
    {
        for (var cur = attr.AttributeClass; cur is not null; cur = cur.BaseType)
            if (cur.ToDisplayString() == "System.ComponentModel.DataAnnotations.ValidationAttribute") return true;
        return false;
    }

    private static bool IsRequired(AttributeData attr)
        => attr.AttributeClass?.ToDisplayString() == "System.ComponentModel.DataAnnotations.RequiredAttribute";

    private static string? EmitAttributeCtor(AttributeData attr)
    {
        if (attr.AttributeClass is null) return null;
        var fq = attr.AttributeClass.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var args = string.Join(", ", attr.ConstructorArguments.Select(FormatTypedConstant));
        var props = attr.NamedArguments.Select(na => $"{na.Key} = {FormatTypedConstant(na.Value)}").ToList();
        return props.Count == 0
            ? $"new {fq}({args})"
            : $"new {fq}({args}) {{ {string.Join(", ", props)} }}";
    }

    private static string FormatTypedConstant(TypedConstant c) => c.Kind switch
    {
        TypedConstantKind.Primitive => c.Value switch
        {
            null => "null",
            string s => Quote(s),
            bool b => b ? "true" : "false",
            double d => d.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "d",
            float f => f.ToString("R", System.Globalization.CultureInfo.InvariantCulture) + "f",
            _ => Convert.ToString(c.Value, System.Globalization.CultureInfo.InvariantCulture) ?? "0",
        },
        TypedConstantKind.Type when c.Value is ITypeSymbol ts => $"typeof({ts.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)})",
        _ => "null",
    };

    private static bool AllPropertiesSupported(INamedTypeSymbol type, HashSet<ITypeSymbol> visiting)
    {
        if (!visiting.Add(type)) return true;
        foreach (var prop in BindableProperties(type))
        {
            var inner = UnwrapNullable(UnwrapVolatile(prop.Type, out _));
            if (inner.SpecialType is SpecialType.System_String or SpecialType.System_Boolean
                or SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_UInt64
                or SpecialType.System_Double or SpecialType.System_Single or SpecialType.System_Decimal)
                continue;
            if (inner.ToDisplayString() == "System.Text.Json.JsonElement")
                continue;
            if (IsNestedObject(inner) && inner is INamedTypeSymbol nested
                && nested.InstanceConstructors.Any(c => c.Parameters.Length == 0
                    && c.DeclaredAccessibility is Accessibility.Public or Accessibility.Internal)
                && AllPropertiesSupported(nested, visiting))
                continue;
            return false;
        }
        return true;
    }

    private static string Quote(string value) => SymbolDisplay.FormatLiteral(value, quote: true);
}
