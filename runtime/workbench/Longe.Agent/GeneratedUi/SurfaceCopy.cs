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
    // R-111, D-140. True iff a validated surface contains at least one reachable editable control
    // (slider, field, choice, switch, select or checklist). Read-only charts/tables/stats return false.
    internal static bool HasEditableControls(string ui)
    {
        try
        {
            using var doc = JsonDocument.Parse(ui);
            if (!TryValidate(doc.RootElement, out _, out _)) return false;
            var surface = doc.RootElement.GetProperty("createSurface");
            var model = surface.TryGetProperty("dataModel", out var initial) ? Object(Read(initial, 0)) : new Row();
            return new Check(model).HasEditable(List(Read(surface.GetProperty("components"), 0)));
        }
        catch (Exception e) when (e is Invalid or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { return false; }
    }

    // R-111, D-140. Deterministically remove conversation Button components and prune empty containers
    // or unreachable orphans so the stripped surface remains valid for standalone offline packaging.
    internal static (string StrippedUi, string[] RemovedButtons) StripConversationButtons(string ui)
    {
        try
        {
            using var doc = JsonDocument.Parse(ui);
            if (!TryValidate(doc.RootElement, out _, out _)) throw new DeskError("BAD_INPUT");
            var surface = doc.RootElement.GetProperty("createSurface");
            var model = surface.TryGetProperty("dataModel", out var initial) ? Object(Read(initial, 0)) : new Row();
            var rawComponents = surface.GetProperty("components").EnumerateArray().ToArray();
            var byId = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var c in rawComponents) byId[c.GetProperty("id").GetString()!] = c;

            var removed = new HashSet<string>(StringComparer.Ordinal);
            var labels = new List<string>();
            foreach (var c in rawComponents)
            {
                if (c.GetProperty("component").GetString() != "Button") continue;
                var id = c.GetProperty("id").GetString()!;
                removed.Add(id);
                labels.Add(ButtonLabel(c, model));
            }
            if (removed.Count == 0)
            {
                if (!HasEditableControls(ui)) throw new DeskError("BAD_INPUT");
                return (ui, []);
            }

            // Propagate removals upward whenever pruning empties a required child/children/tabs slot.
            bool changed;
            do
            {
                changed = false;
                foreach (var c in rawComponents)
                {
                    var id = c.GetProperty("id").GetString()!;
                    if (removed.Contains(id)) continue;
                    var empty = false;
                    if (c.TryGetProperty("child", out var single) && single.ValueKind == JsonValueKind.String &&
                        removed.Contains(single.GetString()!))
                        empty = true;
                    else if (c.TryGetProperty("tabs", out var tabs) && tabs.ValueKind == JsonValueKind.Array &&
                             !tabs.EnumerateArray().Any(t => !removed.Contains(t.GetProperty("child").GetString()!)))
                        empty = true;
                    else if (c.TryGetProperty("children", out var children))
                    {
                        if (children.ValueKind == JsonValueKind.Array)
                            empty = !children.EnumerateArray().Any(x => !removed.Contains(x.GetString()!));
                        else if (children.ValueKind == JsonValueKind.Object &&
                                 children.TryGetProperty("componentId", out var tpl) &&
                                 removed.Contains(tpl.GetString()!))
                            empty = true;
                    }
                    if (empty)
                    {
                        removed.Add(id);
                        changed = true;
                    }
                }
            } while (changed);

            if (removed.Contains("root")) throw new DeskError("BAD_INPUT");

            // Keep only components still reachable from "root" after filtering references.
            var reachable = new HashSet<string>(StringComparer.Ordinal);
            var stack = new Stack<string>();
            stack.Push("root");
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                if (removed.Contains(id) || !reachable.Add(id) || !byId.TryGetValue(id, out var c)) continue;
                if (c.TryGetProperty("child", out var single) && single.ValueKind == JsonValueKind.String)
                    stack.Push(single.GetString()!);
                if (c.TryGetProperty("tabs", out var tabs) && tabs.ValueKind == JsonValueKind.Array)
                    foreach (var tab in tabs.EnumerateArray())
                    {
                        var childId = tab.GetProperty("child").GetString()!;
                        if (!removed.Contains(childId)) stack.Push(childId);
                    }
                if (c.TryGetProperty("children", out var children))
                {
                    if (children.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in children.EnumerateArray())
                        {
                            var childId = item.GetString()!;
                            if (!removed.Contains(childId)) stack.Push(childId);
                        }
                    }
                    else if (children.ValueKind == JsonValueKind.Object &&
                             children.TryGetProperty("componentId", out var tpl))
                    {
                        var childId = tpl.GetString()!;
                        if (!removed.Contains(childId)) stack.Push(childId);
                    }
                }
            }

            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer, new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                writer.WriteString("version", "1.0");
                writer.WriteStartObject("createSurface");
                foreach (var field in surface.EnumerateObject())
                {
                    if (!field.NameEquals("components"))
                    {
                        field.WriteTo(writer);
                        continue;
                    }
                    writer.WritePropertyName("components");
                    writer.WriteStartArray();
                    foreach (var c in rawComponents)
                    {
                        var id = c.GetProperty("id").GetString()!;
                        if (!reachable.Contains(id)) continue;
                        writer.WriteStartObject();
                        foreach (var prop in c.EnumerateObject())
                        {
                            if (prop.NameEquals("children") && prop.Value.ValueKind == JsonValueKind.Array)
                            {
                                writer.WritePropertyName("children");
                                writer.WriteStartArray();
                                foreach (var item in prop.Value.EnumerateArray())
                                    if (!removed.Contains(item.GetString()!)) item.WriteTo(writer);
                                writer.WriteEndArray();
                            }
                            else if (prop.NameEquals("tabs") && prop.Value.ValueKind == JsonValueKind.Array)
                            {
                                writer.WritePropertyName("tabs");
                                writer.WriteStartArray();
                                foreach (var tab in prop.Value.EnumerateArray())
                                    if (!removed.Contains(tab.GetProperty("child").GetString()!)) tab.WriteTo(writer);
                                writer.WriteEndArray();
                            }
                            else prop.WriteTo(writer);
                        }
                        writer.WriteEndObject();
                    }
                    writer.WriteEndArray();
                }
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            using var stripped = JsonDocument.Parse(buffer.WrittenMemory);
            if (!TryValidate(stripped.RootElement, out var canonical, out _) || !HasEditableControls(canonical))
                throw new DeskError("BAD_INPUT");
            return (canonical, labels.ToArray());
        }
        catch (DeskError) { throw; }
        catch (Exception e) when (e is Invalid or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { throw new DeskError("BAD_INPUT"); }
    }

    private static string ButtonLabel(JsonElement button, Row model)
    {
        if (button.TryGetProperty("label", out var label))
        {
            if (label.ValueKind == JsonValueKind.String && label.GetString()?.Trim() is { Length: > 0 } text)
                return text;
            if (label.ValueKind == JsonValueKind.Object && label.TryGetProperty("@path", out var pathProp) &&
                pathProp.ValueKind == JsonValueKind.String && pathProp.GetString() is { Length: > 1 } path &&
                path.StartsWith('/'))
            {
                object? cur = model;
                foreach (var segment in path[1..].Split('/'))
                {
                    if (cur is Row row && row.TryGetValue(segment, out var next)) cur = next;
                    else { cur = null; break; }
                }
                if (cur is string s && !string.IsNullOrWhiteSpace(s)) return s.Trim();
            }
        }
        // Computed or row-bound captions have no single text. Never show the internal component id.
        return "名称随内容变化的按钮";
    }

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
        private bool hasEditable;

        internal bool HasEditable(object?[] components)
        {
            hasEditable = false;
            Validate(components);
            return hasEditable;
        }

        internal void CheckChanges(object?[] components, Row changes)
        {
            writable = [];
            Validate(components);
            Compare(data, changes);
        }

        partial void MarkInputs(Row node, Row? scope)
        {
            var kind = node["component"] as string;
            if (kind is "Slider" or "NumberField" or "TextField" or "Choice" or "Switch" or "DateField" or "Select" or "Checklist")
                hasEditable = true;
            if (writable == null || scope == empty) return;
            void Mark(object? parent, string path, bool multiple)
            {
                var keys = Fields(path);
                parent = Lookup(parent, keys[..^1]);
                Require(parent is Row or object?[], "绑定无效。");
                writable[(parent!, keys[^1])] = multiple;
            }
            switch (kind)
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
