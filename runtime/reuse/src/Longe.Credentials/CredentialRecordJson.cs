using System.Text.Json;

namespace Longe.Credentials;

/// <summary>Credential record 的严格 JSON codec：未知 tag/字段与非 JSON payload 一律拒绝。</summary>
public static class CredentialRecordJson
{
    /// <summary>把 record 写成 <c>{ "type": ..., ... }</c> 判别对象。</summary>
    public static void Write(Utf8JsonWriter writer, CredentialRecord record)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(record);
        switch (record)
        {
            case CredentialRecord.ApiKey apiKey:
                writer.WriteStartObject();
                writer.WriteString("type", "api-key");
                if (apiKey.Key is { } key)
                {
                    writer.WriteString("key", key);
                }

                if (apiKey.EnvironmentName is { } environmentName)
                {
                    writer.WriteString("environmentName", environmentName);
                }

                writer.WriteEndObject();
                break;
            case CredentialRecord.Grant grant:
                writer.WriteStartObject();
                writer.WriteString("type", "grant");
                writer.WritePropertyName("payload");
                grant.Payload.WriteTo(writer);
                writer.WriteEndObject();
                break;
            default:
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    $"unknown credential record kind \"{record.GetType().Name}\"");
        }
    }

    /// <summary>从判别对象读取 record；诊断只携带 key/位置，不回显 value。</summary>
    public static CredentialRecord Read(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new CredentialException(
                CredentialRecordErrorCodes.BadRecord,
                "a credential record must be a JSON object");
        }

        if (!element.TryGetProperty("type", out var type)
            || type.ValueKind != JsonValueKind.String)
        {
            throw new CredentialException(
                CredentialRecordErrorCodes.BadRecord,
                "a credential record requires a string \"type\"");
        }

        switch (type.GetString())
        {
            case "api-key":
                {
                    RequireExact(element, ["type", "key", "environmentName"]);
                    var key = ReadOptionalString(element, "key");
                    var environmentName = ReadOptionalString(element, "environmentName");
                    if (key is { Length: 0 })
                    {
                        throw new CredentialException(
                            CredentialRecordErrorCodes.BadRecord,
                            "an api-key record cannot carry an empty key");
                    }

                    return new CredentialRecord.ApiKey(key, environmentName);
                }

            case "grant":
                {
                    RequireExact(element, ["type", "payload"]);
                    if (!element.TryGetProperty("payload", out var payload))
                    {
                        throw new CredentialException(
                            CredentialRecordErrorCodes.BadRecord,
                            "a grant record requires a \"payload\"");
                    }

                    return new CredentialRecord.Grant(payload);
                }

            default:
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    $"unknown credential record tag \"{type.GetString()}\"");
        }
    }

    private static void RequireExact(JsonElement element, string[] allowed)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal))
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    $"unknown credential record field \"{property.Name}\"");
            }

            if (!seen.Add(property.Name))
            {
                throw new CredentialException(
                    CredentialRecordErrorCodes.BadRecord,
                    $"duplicated credential record field \"{property.Name}\"");
            }
        }
    }

    private static string? ReadOptionalString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw new CredentialException(
                CredentialRecordErrorCodes.BadRecord,
                $"credential record field \"{name}\" must be a string");
        }

        return value.GetString();
    }
}
