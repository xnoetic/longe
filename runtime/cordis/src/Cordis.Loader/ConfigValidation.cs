using System.ComponentModel.DataAnnotations;
using System.Diagnostics.CodeAnalysis;

namespace Cordis.Loader;

/// <summary>
/// config 实例的 DataAnnotations 校验：优先走编译期源生成的 <see cref="IConfigAdapter"/>
/// （零反射），JIT 场景下对未注册类型回退到反射路径。
/// </summary>
internal static class ConfigValidation
{
    public static bool Validate(object instance, List<ValidationResult> results)
    {
        if (ConfigAdapterRegistry.TryGet(instance.GetType(), out var adapter))
            return adapter.Validate(instance, results);
        if (!LoaderRuntimeSwitches.EnableReflectionConfig)
            throw new NotSupportedException(
                $"No compile-time generated config validator registered for '{instance.GetType().FullName}'.");
        return ValidateByReflection(instance, results);
    }

    [RequiresUnreferencedCode("Dynamic DataAnnotations validation uses reflection.")]
    private static bool ValidateByReflection(object instance, List<ValidationResult> results)
    {
        static void ValidateAttributes(object? value, IEnumerable<ValidationAttribute> attributes,
            ValidationContext context, List<ValidationResult> failures)
        {
            var ordered = attributes.OrderByDescending(attribute => attribute is RequiredAttribute);
            foreach (var attribute in ordered)
            {
                var result = attribute.GetValidationResult(value, context);
                if (result is null) continue;
                failures.Add(result);
                if (attribute is RequiredAttribute) break;
            }
        }

        var type = instance.GetType();
        foreach (var property in type.GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (!property.CanRead || property.GetIndexParameters().Length != 0) continue;
            // PropertyInfo 的 inherit 参数不遍历 override 链；Attribute API 按
            // AttributeUsage.Inherited / AllowMultiple 处理继承和覆盖，且不建立全局 Type 缓存。
            var attributes = Attribute.GetCustomAttributes(property, typeof(ValidationAttribute), inherit: true)
                .Cast<ValidationAttribute>().ToArray();
            if (attributes.Length == 0) continue;
            var context = new ValidationContext(instance)
            {
                MemberName = property.Name,
                DisplayName = Attribute.GetCustomAttributes(property, typeof(DisplayAttribute), inherit: true)
                    .Cast<DisplayAttribute>().FirstOrDefault()?.GetName() ?? property.Name,
            };
            var value = property.GetValue(instance);
            if (value is IVolatile reference)
            {
                value = reference.Get();
            }
            ValidateAttributes(value, attributes, context, results);
        }
        if (results.Count != 0) return false;
        var typeContext = new ValidationContext(instance)
        {
            DisplayName = type.GetCustomAttributes(typeof(DisplayAttribute), true)
                .Cast<DisplayAttribute>().FirstOrDefault()?.GetName() ?? type.Name,
        };
        ValidateAttributes(instance, type.GetCustomAttributes(true).OfType<ValidationAttribute>(), typeContext, results);
        if (results.Count == 0 && instance is IValidatableObject validatable)
            results.AddRange(validatable.Validate(typeContext).Where(result => result is not null));
        return results.Count == 0;
    }
}
