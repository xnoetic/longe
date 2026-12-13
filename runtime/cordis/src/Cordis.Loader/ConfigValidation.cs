using System.ComponentModel.DataAnnotations;

namespace Cordis.Loader;

/// <summary>
/// config 实例的 DataAnnotations 校验：统一走无进程级 Type 缓存的反射路径
/// （collectible 外部包 config 不依赖宿主缓存），保留 DataAnnotations 的
/// property → type → IValidatableObject 短路顺序。volatile 属性按快照值校验
/// （<see cref="IVolatile.Get"/>），约束属性描述的是快照而不是引用本身。
/// </summary>
internal static class ConfigValidation
{
    public static bool Validate(object instance, List<ValidationResult> results)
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
