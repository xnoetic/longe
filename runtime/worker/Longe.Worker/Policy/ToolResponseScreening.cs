using System.Text;
using System.Text.Json;
using Longe.Agent.Core.Ports;
using Longe.Agent.Core.Security;

namespace Longe.Worker.Policy;

/// <summary>R-14. Inspect both wire text and the fields displayed by a structured result.</summary>
internal static class ToolResponseScreening
{
    internal static ScreeningResult Check(
        string? raw,
        string? rendered = null,
        IReadOnlyList<VerifiableObjectRef>? references = null,
        bool checkSecrets = false)
    {
        var result = ScreeningResult.Clean;
        void Inspect(string? value)
        {
            if (string.IsNullOrWhiteSpace(value) || result.IsBlocked) return;
            var finding = checkSecrets ? CredentialPhishingScreener.ScreenOutboundShapes(value) : ScreeningResult.Clean;
            if (!finding.IsBlocked) finding = CredentialPhishingScreener.ScreenInbound(value);
            if (finding.Severity > result.Severity) result = finding;
        }

        void InspectText(string? text)
        {
            Inspect(text);
            if (result.IsBlocked || text is null || !text.Contains('\\')) return;
            // Keep the wire representation intact. Inspect escaped property names and values too.
            try
            {
                using var document = JsonDocument.Parse(text);
                var decoded = new StringBuilder();
                Collect(document.RootElement, decoded);
                Inspect(decoded.ToString());
            }
            catch (JsonException) { } // Plain text with backslashes.
        }

        InspectText(raw);
        if (!string.Equals(rendered, raw, StringComparison.Ordinal)) InspectText(rendered);
        if (references is not null)
        {
            foreach (var reference in references)
            {
                if (result.IsBlocked) break;
                if (reference is null) continue;
                InspectText(reference.System);
                InspectText(reference.ObjectType);
                InspectText(reference.ObjectId);
                InspectText(reference.Version);
                InspectText(reference.DisplayLabel);
            }
        }
        return result;
    }

    // R-10. A remote diagnostic field can contain arbitrary business text. It is not an audit code.
    internal static string? ErrorCode(string? code) =>
        code is null || (code.Length is > 0 and <= 128 &&
            code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') &&
            !CredentialPhishingScreener.ScreenOutboundShapes(code).IsBlocked)
            ? code : "ENTERPRISE_TOOL_ERROR";

    private static void Collect(JsonElement item, StringBuilder output)
    {
        switch (item.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in item.EnumerateObject())
                {
                    // Skip only an undecodable field. Other keys and values remain visible
                    // to the receiver and still need screening in their original order.
                    try { output.AppendLine(property.Name); }
                    catch (InvalidOperationException) { output.AppendLine(); }
                    Collect(property.Value, output);
                }
                break;
            case JsonValueKind.Array:
                foreach (var child in item.EnumerateArray()) Collect(child, output);
                break;
            case JsonValueKind.String:
                try { output.AppendLine(item.GetString()); }
                catch (InvalidOperationException) { output.AppendLine(); }
                break;
        }
    }
}
