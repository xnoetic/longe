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
    // R-104, D-150. Extract concise human-readable preview lines directly from a validated surface's
    // data model without executing page code or formulas, for displaying kept cards directly on the desk.
    internal static string[] Summarize(string ui, int limit = 4)
    {
        if (limit <= 0) return [];
        try
        {
            using var doc = JsonDocument.Parse(ui);
            if (!TryValidate(doc.RootElement, out _, out _)) return [];
            var surface = doc.RootElement.GetProperty("createSurface");
            var model = surface.TryGetProperty("dataModel", out var initial) ? Object(Read(initial, 0)) : new Row();
            var components = surface.GetProperty("components").EnumerateArray();
            var lines = new List<string>(limit);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Add(string? raw)
            {
                if (lines.Count >= limit || string.IsNullOrWhiteSpace(raw)) return;
                var clean = string.Concat(raw.Trim().EnumerateRunes()
                    .Where(r => !Rune.IsControl(r)).Take(60));
                if (clean.Length > 0 && seen.Add(clean)) lines.Add(clean);
            }
            static object? LookupPath(Row root, string? path)
            {
                if (string.IsNullOrEmpty(path) || !path.StartsWith('/')) return null;
                object? cur = root;
                foreach (var segment in path[1..].Split('/'))
                {
                    if (cur is Row row && row.TryGetValue(segment, out var next)) cur = next;
                    else if (cur is object?[] arr && int.TryParse(segment, System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture, out var idx) && idx >= 0 && idx < arr.Length)
                        cur = arr[idx];
                    else return null;
                }
                return cur;
            }
            static object? ResolveProp(JsonElement node, string name, Row root)
            {
                if (!node.TryGetProperty(name, out var prop)) return null;
                if (prop.ValueKind == JsonValueKind.String) return prop.GetString();
                if (prop.ValueKind == JsonValueKind.Number) return prop.TryGetInt64(out var i) ? i : prop.GetDouble();
                if (prop.ValueKind is JsonValueKind.True or JsonValueKind.False) return prop.GetBoolean();
                if (prop.ValueKind == JsonValueKind.Object && prop.TryGetProperty("@path", out var p) &&
                    p.ValueKind == JsonValueKind.String)
                    return LookupPath(root, p.GetString());
                return null;
            }
            static string? FormatScalar(object? value) => value switch
            {
                null => null,
                string s => s.Trim() is { Length: > 0 } t ? t : null,
                bool b => b ? "是" : "否",
                long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
                int i => i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                double d => Math.Abs(d - Math.Round(d)) < 1e-9
                    ? Math.Round(d).ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    : d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture),
                _ => null
            };
            static string? TextProp(JsonElement node, string name, Row root) =>
                FormatScalar(ResolveProp(node, name, root));
            static string JoinUnit(string val, string? unit) =>
                string.IsNullOrWhiteSpace(unit) ? val :
                (unit is "%" or "‰" or "°" ? val + unit : val + " " + unit.Trim());

            foreach (var c in components)
            {
                if (lines.Count >= limit) break;
                var kind = c.TryGetProperty("component", out var k) ? k.GetString() : null;
                if (kind is null or "Button") continue;
                var label = TextProp(c, "label", model) ?? TextProp(c, "title", model);
                var unit = TextProp(c, "unit", model);
                switch (kind)
                {
                    case "Slider":
                    case "NumberField":
                    case "Stat":
                    {
                        var val = FormatScalar(ResolveProp(c, "value", model));
                        if (val != null) Add(label != null ? $"{label} {JoinUnit(val, unit)}" : JoinUnit(val, unit));
                        break;
                    }
                    case "TextField":
                    case "DateField":
                    {
                        var val = FormatScalar(ResolveProp(c, "value", model));
                        if (val != null) Add(label != null ? $"{label}：{val}" : val);
                        break;
                    }
                    case "Switch":
                    {
                        if (ResolveProp(c, "value", model) is bool on)
                            Add(label != null ? $"{label}：{(on ? "已开启" : "已关闭")}" : (on ? "已开启" : "已关闭"));
                        break;
                    }
                    case "Choice":
                    case "Select":
                    {
                        var selected = ResolveProp(c, "value", model);
                        var optionLabels = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (c.TryGetProperty("options", out var opts) && opts.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var opt in opts.EnumerateArray())
                            {
                                var ov = opt.TryGetProperty("value", out var vp) ? FormatScalar(Read(vp, 0)) : null;
                                var ol = opt.TryGetProperty("label", out var lp) && lp.ValueKind == JsonValueKind.String ? lp.GetString()?.Trim() : null;
                                if (ov != null && !string.IsNullOrEmpty(ol)) optionLabels[ov] = ol;
                            }
                        }
                        string? display = null;
                        if (selected is object?[] many)
                        {
                            var picked = many.Select(FormatScalar).Where(v => v != null)
                                .Select(v => optionLabels.GetValueOrDefault(v!, v!)).ToArray();
                            if (picked.Length > 0) display = string.Join("、", picked);
                        }
                        else if (FormatScalar(selected) is { } one)
                            display = optionLabels.GetValueOrDefault(one, one);
                        if (display != null) Add(label != null ? $"{label}：{display}" : display);
                        break;
                    }
                    case "Checklist":
                    {
                        if (c.TryGetProperty("items", out var itemsProp) && itemsProp.ValueKind == JsonValueKind.Object &&
                            itemsProp.TryGetProperty("@path", out var ip) && ip.ValueKind == JsonValueKind.String &&
                            LookupPath(model, ip.GetString()) is object?[] rows && rows.Length > 0)
                        {
                            var doneField = c.TryGetProperty("doneField", out var df) && df.ValueKind == JsonValueKind.String ? df.GetString()! : "done";
                            var textField = c.TryGetProperty("textField", out var tf) && tf.ValueKind == JsonValueKind.String ? tf.GetString()! : "text";
                            int doneCount = 0;
                            string? firstPending = null;
                            foreach (var item in rows)
                            {
                                if (item is not Row row) continue;
                                var isDone = row.TryGetValue(doneField, out var dv) && dv is true;
                                if (isDone) doneCount++;
                                else if (firstPending == null && row.TryGetValue(textField, out var tv) && tv is string ts && !string.IsNullOrWhiteSpace(ts))
                                    firstPending = ts.Trim();
                            }
                            Add(label != null ? $"{label}：已完成 {doneCount}/{rows.Length} 项" : $"已完成 {doneCount}/{rows.Length} 项");
                            if (firstPending != null && lines.Count < limit) Add($"待办：{firstPending}");
                        }
                        break;
                    }
                    case "BarChart":
                    {
                        if (c.TryGetProperty("rows", out var rowsProp) && rowsProp.ValueKind == JsonValueKind.Object &&
                            rowsProp.TryGetProperty("@path", out var rp) && rp.ValueKind == JsonValueKind.String &&
                            LookupPath(model, rp.GetString()) is object?[] rows && rows.Length > 0)
                        {
                            var lf = c.TryGetProperty("labelField", out var lfp) && lfp.ValueKind == JsonValueKind.String ? lfp.GetString()! : "label";
                            var vf = c.TryGetProperty("valueField", out var vfp) && vfp.ValueKind == JsonValueKind.String ? vfp.GetString()! : "value";
                            foreach (var item in rows)
                            {
                                if (lines.Count >= limit) break;
                                if (item is not Row row) continue;
                                var rl = row.TryGetValue(lf, out var lv) ? FormatScalar(lv) : null;
                                var rv = row.TryGetValue(vf, out var vv) ? FormatScalar(vv) : null;
                                if (rl != null && rv != null) Add($"{rl} {JoinUnit(rv, unit)}");
                            }
                        }
                        break;
                    }
                }
            }
            return lines.ToArray();
        }
        catch (Exception e) when (e is Invalid or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        { return []; }
    }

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
