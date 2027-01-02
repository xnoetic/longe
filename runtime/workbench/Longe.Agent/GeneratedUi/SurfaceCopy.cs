using System.Buffers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace Longe.Agent;

// R-104. Never offer a copy operation through the Agent tool or service catalog. Only the
// trusted desktop route borrows the running desk and reads a completed answer by sequence.
public sealed partial class AgentDesk
{
    internal (string Identity, long Generation, bool Incognito, string Ui) SurfaceAnswer(string session, long answerSeq)
    {
        if (!Wire.ValidId(session) || answerSeq <= 0) throw new DeskError("BAD_INPUT");
        lock (sync)
        {
            if (closed || !DesktopUi) throw new DeskError("DENIED");
            var source = log.Read(session);
            var entry = source.Events.FirstOrDefault(e => e.Seq == answerSeq && e.Item.Kind == "answer");
            if (entry == null || UiForDisplay(entry).Item.Ui is not { } ui) throw new DeskError("STALE");
            return (binding.Identity, binding.Generation, source.Incognito, ui);
        }
    }
}

internal static partial class GeneratedUiValidator
{
    // S-109..S-111. Compare the complete structured state with the original model. We mark
    // fields by the identity of their containing row, never by a field name shared by other rows.
    internal static string CopyWithValues(string original, string state)
    {
        try
        {
            Require(Encoding.UTF8.GetByteCount(state) <= MaxBytes, "界面数据过大。");
            using var source = JsonDocument.Parse(original);
            using var changed = JsonDocument.Parse(state, new JsonDocumentOptions { AllowDuplicateProperties = false, MaxDepth = 32 });
            Require(TryValidate(source.RootElement, out _, out _), "不能读取原界面。");
            var surface = source.RootElement.GetProperty("createSurface");
            var model = surface.TryGetProperty("dataModel", out var initial) ? Object(Read(initial, 0)) : new Row();
            var check = new Check(model);
            check.CheckChanges(List(Read(surface.GetProperty("components"), 0)), Object(Read(changed.RootElement, 0)));
            // Preserve the descriptor itself byte for byte at the value level. The page cannot
            // submit replacement components, formulas, event metadata or a different catalog.
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteString("version", "1.0");
                writer.WriteStartObject("createSurface");
                foreach (var field in surface.EnumerateObject())
                {
                    if (field.NameEquals("dataModel"))
                    {
                        writer.WritePropertyName("dataModel");
                        changed.RootElement.WriteTo(writer);
                    }
                    else field.WriteTo(writer);
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }
            using var updated = JsonDocument.Parse(buffer.WrittenMemory);
            if (!TryValidate(updated.RootElement, out var copy, out _)) throw new DeskError("BAD_INPUT");
            return copy;
        }
        catch (Exception e) when (e is Invalid or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { throw new DeskError("BAD_INPUT"); }
    }

    private sealed partial class Check
    {
        private Dictionary<(object Parent, string Key), bool>? writable;

        internal void CheckChanges(object?[] components, Row changes)
        {
            writable = [];
            Validate(components);
            Compare(data, changes);
        }

        partial void MarkInputs(Row node, Row? scope)
        {
            if (writable == null || scope == empty) return;
            void Mark(object? parent, string path, bool multiple)
            {
                var keys = Fields(path);
                parent = Lookup(parent, keys[..^1]);
                Require(parent is Row or object?[], "绑定无效。");
                writable[(parent!, keys[^1])] = multiple;
            }
            switch (node["component"])
            {
                case "Slider": case "NumberField": case "TextField": case "Choice": case "Switch": case "DateField": case "Select":
                    var key = StringValue(Object(node["value"])["@path"]);
                    var absolute = key.StartsWith('/');
                    Mark(absolute ? data : scope, absolute ? key[1..] : key, node.GetValueOrDefault("multiple") is true);
                    break;
                case "Checklist":
                    var path = StringValue(Object(node["items"])["@path"]);
                    foreach (var row in List(Path(path, scope))) Mark(row, StringValue(node["doneField"]), false);
                    break;
            }
        }

        private void Compare(object? original, object? changed)
        {
            void Cell(object parent, string key, object? before, object? after)
            {
                if (writable!.TryGetValue((parent, key), out bool multiple))
                {
                    Require(Scalar(after) || multiple && after is object?[] options && options.All(Scalar), "控件值无效。");
                    return; // The second full validation checks the declared type, bounds and available choices.
                }
                Compare(before, after);
            }
            if (original is Row row && changed is Row patch && row.Count == patch.Count)
            {
                foreach (var (key, value) in row)
                {
                    Require(patch.TryGetValue(key, out var next), "缺少字段。");
                    Cell(row, key, value, next);
                }
            }
            else if (original is object?[] a && changed is object?[] b && a.Length == b.Length)
            {
                for (int i = 0; i < a.Length; i++) Cell(a, i.ToString(System.Globalization.CultureInfo.InvariantCulture), a[i], b[i]);
            }
            else Require(Equals(original, changed), "只读值不能修改。");
        }
    }
}
