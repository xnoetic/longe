using System.Globalization;
using System.Text;
using Row = System.Collections.Generic.Dictionary<string, object?>;

namespace Longe.Agent;

internal static partial class GeneratedUiValidator
{
    // R-68. Bound work for both the component graph and the rendered instances, including
    // repeated references to the same child, row templates, columns and expression evaluation.
    private sealed partial class Check(Row data)
    {
        // Only the workbench needs to track editable fields when copying the original answer.
        // The whiteboard links this validation grammar without the conversation or capture code.
        partial void MarkInputs(Row node, Row? scope);

        private readonly Dictionary<string, Row> nodes = new(StringComparer.Ordinal);
        private readonly HashSet<string> seen = new(StringComparer.Ordinal), active = new(StringComparer.Ordinal);
        private readonly Row empty = new();
        private int instances, remaining = 65536;
        private void Spend(int n = 1)
        {
            remaining -= n;
            Require(remaining >= 0, "展开或计算量过大，请减少行、列或算式。");
        }

        internal void Validate(object?[] components)
        {
            Require(components.Length is > 0 and <= 128, "请提供 1 到 128 个组件。");
            foreach (var value in components)
            {
                var node = Object(value);
                var name = StringValue(node.GetValueOrDefault("component"));
                Require(Catalog.GetProperty("components").TryGetProperty(name, out var schema), "请使用白瓷目录中的组件。");
                Shape(schema, node);
                Require(nodes.TryAdd(StringValue(node["id"]), node), "组件编号不能重复。");
            }
            Visit("root", null);
            Require(seen.Count == nodes.Count, "有组件未连接到 root。");
        }

        private void Visit(string id, Row? scope)
        {
            if (!nodes.TryGetValue(id, out var node)) throw new Invalid("缺少 root 或被引用的组件。");
            Require(active.Add(id), "组件引用不能成环。");
            Require(active.Count <= 30 && ++instances <= 512, "界面展开后组件太多或嵌套太深。");
            seen.Add(id);
            CheckNode(Object(Resolve(node, scope)), scope);
            MarkInputs(node, scope);
            if (node.TryGetValue("child", out var child)) Visit(StringValue(child), scope);
            if (node.TryGetValue("tabs", out var tabs))
                foreach (var item in List(tabs)) Visit(StringValue(Object(item)["child"]), scope);
            if (node.TryGetValue("children", out var children))
            {
                if (children is object?[] ids)
                    foreach (var key in ids) Visit(StringValue(key), scope);
                else
                {
                    var template = Object(children);
                    var values = List(Path(StringValue(template["path"]), scope));
                    var target = StringValue(template["componentId"]);
                    if (values.Length == 0) Visit(target, empty);
                    else foreach (var value in values) Visit(target, Object(value));
                }
            }
            active.Remove(id);
        }

        private object? Lookup(object? source, string[] keys, bool column = false)
        {
            foreach (var key in keys)
            {
                Spend();
                if (source is Row row && row.TryGetValue(key, out var field)) source = field;
                else if (source is object?[] list)
                {
                    if (int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out int i) && i >= 0 &&
                        i < list.Length && i.ToString(CultureInfo.InvariantCulture) == key) source = list[i];
                    else if (column && !key.All(char.IsAsciiDigit)) source = list.Select(r => Lookup(r, [key])).ToArray();
                    else throw new Invalid("请检查列表的下标或字段名。");
                }
                else throw new Invalid("找不到绑定的数据，请逐行核对路径和字段名。");
            }
            return source;
        }

        private static string[] Fields(string path)
        {
            var keys = path.Split('/');
            Require(Filled(path) && !path.Contains('~') && !keys.Contains("") && !keys.Contains("__proto__"), "请使用有效的数据路径。");
            return keys;
        }
        private object? Path(string path, Row? scope)
        {
            if (path.StartsWith('/')) return Lookup(data, Fields(path[1..]));
            var keys = Fields(path);
            Require(scope != null, "行模板外请使用以 / 开头的绝对路径。");
            return scope == empty ? null : Lookup(scope, keys);
        }

        private object? Resolve(object? value, Row? scope)
        {
            Spend();
            if (value is object?[] list) return list.Select(x => Resolve(x, scope)).ToArray();
            if (value is not Row obj) return value;
            if (obj.TryGetValue("@path", out var path))
            {
                Keys(obj, ["@path"]);
                return Path(StringValue(path), scope);
            }
            if (!obj.TryGetValue("@call", out var call))
                return obj.ToDictionary(x => x.Key, x => Resolve(x.Value, scope), StringComparer.Ordinal);
            Common("DynamicValue", obj);
            var args = Object(Resolve(obj["args"], scope));
            object? Compute(string expr) => new Expression(expr, key =>
            {
                var keys = key.Split('.');
                var vars = args.GetValueOrDefault("vars") as Row;
                var source = vars?.ContainsKey(keys[0]) == true ? vars : scope?.ContainsKey(keys[0]) == true ? scope : data;
                if (scope == empty && !source.ContainsKey(keys[0])) return null;
                return Lookup(source, keys, true);
            }, () => Spend()).Evaluate();
            var input = args.GetValueOrDefault("value");
            switch (call)
            {
                case "calc": return Compute(StringValue(args["expr"]));
                case "required": return input is object?[] many ? many.Length > 0 : input is not (null or "" or false);
                case "length":
                    var count = AsText(input).Length;
                    return count >= (args.GetValueOrDefault("min") as double? ?? 0) && count <= (args.GetValueOrDefault("max") as double? ?? double.MaxValue);
                case "formatString":
                    var text = StringValue(input);
                    var output = new StringBuilder();
                    int offset = 0;
                    while (text.IndexOf("$" + "{", offset, StringComparison.Ordinal) is var begin && begin >= 0)
                    {
                        int end = text.IndexOf('}', begin + 2);
                        Require(end >= 0, "插值缺少结束括号。");
                        string key = text[(begin + 2)..end].Trim();
                        var result = key.StartsWith('/') ? Path(key, scope) : Compute(key);
                        Require(Scalar(result), "插值需要单个值。");
                        var inserted = AsText(result);
                        Spend(inserted.Length);
                        output.Append(text, offset, begin - offset).Append(inserted);
                        offset = end + 1;
                    }
                    return output.Append(text, offset, text.Length - offset).ToString();
                default: throw new Invalid("目录中没有这个函数。");
            }
        }

        private static bool Date(object? value) => value is string date && DateOnly.TryParseExact(date, "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
        private static int Time(object? value)
        {
            if (value is string clock && TimeOnly.TryParseExact(clock.Replace('：', ':'), ["H:mm", "HH:mm"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) return time.Hour * 60 + time.Minute;
            return -1;
        }

        private void CheckRows(Row node, object? source)
        {
            var kind = node.GetValueOrDefault("component") as string;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var field in new[] {"labelField","valueField","textField","groupField","capField","startField","endField","laneField","doneField"})
                if (node.TryGetValue(field, out var k)) keys.Add(StringValue(k));
            if (node.GetValueOrDefault("sort") is Row sort) keys.Add(StringValue(sort["field"]));
            foreach (var name in new[] {"columns","where"})
                if (node.TryGetValue(name, out var list)) foreach (var entry in List(list)) keys.Add(StringValue(Object(entry)["field"]));
            var fields = keys.ToDictionary(k => k, Fields);
            bool? dates = null;
            foreach (var v in List(source))
            {
                var row = Object(v);
                Spend();
                foreach (var path in fields.Values) Require(Scalar(Lookup(row, path)), "行字段需要单个值。");
                object? Cell(string key) => Lookup(row, fields[StringValue(node[key])]);
                switch (kind)
                {
                    case "Steps":
                        Require(Filled(row.GetValueOrDefault("title")) &&
                            Scalar(row.GetValueOrDefault("time")) &&
                            Scalar(row.GetValueOrDefault("text")) &&
                            row.GetValueOrDefault("state") is null or "done" or "now" or "todo",
                            "请核对步骤标题、时间和状态。");
                        break;
                    case "Checklist": Require(Cell("doneField") is bool, "勾选状态必须是布尔值。"); break;
                    case "Timeline":
                        var start = Cell("startField");
                        var end = Cell("endField");
                        bool day = Date(start) && Date(end);
                        Require((dates == null || day == dates) && (day ? string.CompareOrdinal((string?)end, (string?)start) >= 0 :
                            Time(start) >= 0 && Time(end) >= 0 && Time(start) != Time(end)), "请核对时间段，勿混用钟点和日期。");
                        dates = day;
                        break;
                    case "Share": case "BarChart": case "LineChart":
                        foreach (var k in new[] {"valueField","capField"})
                            if (node.ContainsKey(k) && Cell(k) is { } number)
                                Require(number is double n && (kind == "LineChart" || n >= 0), "请核对图表数值，缺数用 null，负数用折线图。");
                        break;
                }
            }
        }

        private void CheckNode(Row c, Row? scope)
        {
            var value = c.GetValueOrDefault("value");
            var kind = StringValue(c["component"]);
            foreach (var field in new[] {"label","text","title","note"})
                if (c.TryGetValue(field, out var val))
                    Require(Scalar(val) && (field is not ("label" or "text") || val is not string || Filled(val)), "显示文字须为单个值，不能是空文字。");
            if (c.TryGetValue("@checks", out var rules))
                foreach (var item in List(rules))
                {
                    var condition = Object(item)["condition"];
                    Require(condition is bool || condition is Row result && result.GetValueOrDefault("valid") is bool, "校验条件必须返回布尔值。");
                }
            if (c.TryGetValue("rows", out var rows) && (rows != null || scope != empty)) CheckRows(c, rows);
            if (c.GetValueOrDefault("line") is Row line && line.GetValueOrDefault("value") is { } target)
                Require(target is double n && (kind != "BarChart" || n >= 0), "目标线需要有效数值。");
            var max = c.GetValueOrDefault("max");
            switch (kind)
            {
                case "Stat": Require(Scalar(value), "统计量需要单个值。"); break;
                case "Fields":
                    foreach (var item in List(c["items"]).Select(Object))
                        Require(Scalar(item["label"]) && Scalar(item["value"]), "每个字段需要单个名称和值。");
                    break;
                case "Tabs":
                    foreach (var tab in List(c["tabs"]))
                    {
                        var title = Object(tab)["title"];
                        Require(Filled(title) || (title is null && scope == empty), "请填写页签标题。");
                    }
                    break;
                case "Steps": case "Checklist":
                    if (c["items"] != null || scope != empty) CheckRows(c, c["items"]);
                    break;
                case "Button":
                    var e = Object(Object(c["action"])["event"]);
                    Require(Filled(e["name"]) && (Filled(e["userMessage"]) || (e["userMessage"] is null && scope == empty)), "按钮必须有事件名和非空 userMessage。");
                    break;
                case "NumberField": case "Slider":
                    var lower = c.GetValueOrDefault("min") as double?;
                    var upper = max as double?;
                    var step = c.GetValueOrDefault("step") as double?;
                    Require(!(lower >= upper) && !(step <= 0), "最大值须大于最小值，步长须为正数。");
                    Require(kind != "Slider" || value != null || scope == empty, "滑块必须有初始值。");
                    if (value is null) break;
                    Require(value is double number && !(number < lower || number > upper), "初始值必须是范围内的数字。");
                    if (step.HasValue)
                    {
                        var count = ((double)value - (lower ?? 0)) / step.Value;
                        Require(double.IsFinite(count) && Math.Abs(count - Math.Round(count)) <= 1e-8, "初始值与步长不符。");
                    }
                    break;
                case "Switch": Require(value is null or bool, "开关需要布尔值。"); break;
                case "TextField": Require(value is null or string, "文本框需要文字。"); break;
                case "DateField": Require(value is null or "" || Date(value), "日期无效。"); break;
                case "Progress":
                    Require((value is null or double and >= 0) && (max is null or double and > 0), "进度应为非负数，总数应为正数。");
                    break;
                case "Choice": case "Select":
                    var options = c["options"];
                    IEnumerable<object?> values;
                    if (options is Row option)
                    {
                        var rawChoices = Path(StringValue(option["path"]), scope);
                        if (rawChoices is null && scope == empty) break;
                        var choices = List(rawChoices);
                        CheckRows(option, choices);
                        var field = Fields(StringValue(option["valueField"]));
                        values = choices.Select(x => Lookup(x, field));
                    }
                    else
                    {
                        var literal = List(options).Select(Object).ToArray();
                        foreach (var item in literal) Require(Filled(item["label"]), "请填写选项名称。");
                        values = literal.Select(x => x["value"]);
                    }
                    var allowed = new HashSet<object?>();
                    foreach (var x in values) Require(Scalar(x) && allowed.Add(x), "选项值必须是互不相同的单个值。");
                    if (value != null) Require(c.GetValueOrDefault("multiple") is true ? List(value).All(allowed.Contains) : allowed.Contains(value),
                        "初始值不在选项中。");
                    break;
            }
        }
    }
}
