using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Longe.Whiteboard.Worker;

/// <summary>One thing on a board as text. The first line of the body says what it is and what it is called.</summary>
internal sealed record BoardItem(string Id, bool Section, bool Inside, string Title, string Body, int? SectionTextLength = null);

/// <summary>Whiteboard R-10, R-11. Turns a board into sentences: for the Agent, and for the copy a person can read.</summary>
internal static partial class BoardText
{
    private static readonly Dictionary<string, string> Kinds = new()
    {
        ["card"] = "卡片", ["note"] = "便签", ["text"] = "标题", ["flow"] = "流程节点", ["table"] = "表格", ["todo"] = "待办清单",
        ["timeline"] = "时间线", ["gantt"] = "甘特图", ["image"] = "图片", ["file"] = "文件", ["surface"] = "交互卡片"
    };
    private static readonly Dictionary<string, string> Statuses = new()
    {
        ["idea"] = "想法", ["open"] = "待确认", ["discussing"] = "讨论中", ["confirmed"] = "已确认"
    };
    private static readonly Dictionary<string, string> Shapes = new()
    {
        ["start"] = "起止", ["step"] = "步骤", ["decision"] = "判断", ["exception"] = "异常"
    };
    private static readonly Dictionary<string, string> Progress = new()
    {
        ["todo"] = "未开始", ["doing"] = "进行中", ["done"] = "已完成", ["risk"] = "有风险"
    };

    private sealed record Box(string Id, double X, double Y, double W, double H, JsonElement Data)
    {
        internal string Name = "";
        internal bool Holds(Box other) => other.X + other.W / 2 is var x && other.Y + other.H / 2 is var y &&
            x >= X && x <= X + W && y >= Y && y <= Y + H;
    }

    internal static List<BoardItem> Items(ReadOnlyMemory<byte> content, bool forAgent = false)
    {
        using var document = JsonDocument.Parse(content);
        var sections = Boxes(document.RootElement, "frames");
        var cards = Boxes(document.RootElement, "cards");
        // R-14. Remove independent surfaces before building names, links, summaries or search hits.
        if (forAgent) cards.RemoveAll(card => Text(card.Data, "kind") == "surface");
        foreach (var section in sections) section.Name = Line(section.Data, "title") is { Length: > 0 } title ? Short(title) : "没有题目的分区";
        foreach (var card in cards) card.Name = Name(card.Data);
        var byId = cards.ToDictionary(card => card.Id);
        // Its middle decides, and the smallest one when several lie on top of each other.
        var home = cards.ToDictionary(card => card.Id, card => sections.Where(section => section.Holds(card)).MinBy(section => section.W * section.H));
        var links = Links(document.RootElement, byId);
        var items = new List<BoardItem>(sections.Count + cards.Count);

        foreach (var section in InReadingOrder(sections))
        {
            var inside = InTreeOrder(cards.Where(card => home[card.Id] == section).ToList());
            var body = new StringBuilder("分区：").AppendLine(section.Name);
            Paragraph(body, Rest(section));
            Paragraph(body, Text(section.Data, "note"));
            var sectionTextLength = body.Length;
            if (inside.Count > 0) Paragraph(body, "里面有：\n" + string.Join('\n', inside.Select(card => $"- {Label(card)}：{card.Name}")));
            items.Add(new(section.Id, true, false, section.Name, body.ToString().TrimEnd(), inside.Count > 0 ? sectionTextLength : null));
            items.AddRange(inside.Select(Item));
        }
        items.AddRange(InTreeOrder(cards.Where(card => home[card.Id] == null).ToList()).Select(Item));
        return items;

        BoardItem Item(Box card) => new(card.Id, false, home[card.Id] != null, card.Name, Describe(card, home[card.Id], byId, links[card.Id]));
    }

    internal static string Markdown(string name, List<BoardItem> items)
    {
        var text = new StringBuilder("# ").AppendLine(name);
        var sections = items.Any(item => item.Section);
        var loose = false;
        foreach (var item in items)
        {
            if (sections && !loose && !item.Section && !item.Inside)
            {
                loose = true;
                text.AppendLine().AppendLine("## 不在分区里的");
            }
            // R-11. Omit only the list we generated, even when the note itself contains its heading.
            var body = item.SectionTextLength is int length ? item.Body[..length] : item.Body;
            var rest = body.IndexOf('\n') is var end and >= 0 ? body[(end + 1)..].Trim() : "";
            text.AppendLine().Append(item.Section || !sections ? "## " : "### ").AppendLine(item.Title);
            if (rest.Length > 0) text.AppendLine().AppendLine(rest);
        }
        return text.ToString();
    }

    private static string Describe(Box card, Box? section, Dictionary<string, Box> cards, List<string> links)
    {
        var data = card.Data;
        var body = new StringBuilder(Label(card)).Append('：').AppendLine(card.Name);
        Fact(body, "分区", section?.Name);
        if (cards.TryGetValue(Line(data, "parentId"), out var parent)) Fact(body, "上级", parent.Name);
        Fact(body, "状态", Statuses.GetValueOrDefault(Line(data, "status")));
        Fact(body, "负责人", Line(data, "owner"));
        if (data.TryGetProperty("decision", out var decision) && decision.ValueKind == JsonValueKind.Object && Line(decision, "text") is { Length: > 0 } decided)
            Fact(body, "结论", decided + Aside(Line(decision, "by"), Line(decision, "at"), Flag(decision, "reopened") ? "重新讨论中" : ""));

        Paragraph(body, Rest(card));
        var written = Text(data, "body");
        // A name that was taken from the first line is already there.
        Paragraph(body, Line(data, "title").Length == 0 && written.Trim() == card.Name ? "" : written);
        Paragraph(body, Line(data, "kind") switch
        {
            "table" => Table(data),
            "todo" => Lines(data, "items", Task),
            "timeline" => Lines(data, "items", Milestone),
            "gantt" => Lines(data, "items", Bar),
            "image" or "file" when Line(data, "name") is { Length: > 0 } file => "文件名：" + file,
            _ => ""
        });
        Paragraph(body, string.Join('\n', links));
        return body.ToString().TrimEnd();
    }

    // The page leaves out the same marks (plainLine in board.js).
    [GeneratedRegex(@"^\s*(?:#{1,6}|[-*+>]|\d+[.)])\s+(?:\[[ xX]\]\s+)?|[*_~`=]{2,}|`")]
    private static partial Regex Marks();

    private static string Label(Box card)
    {
        var kind = Kinds.GetValueOrDefault(Line(card.Data, "kind"), "内容");
        return Line(card.Data, "kind") == "flow" && Shapes.TryGetValue(Line(card.Data, "shape"), out var shape) ? $"{kind}（{shape}）" : kind;
    }

    private static string Name(JsonElement data)
    {
        var line = Line(data, "title");
        if (line.Length == 0) line = Text(data, "body").Split('\n').Select(part => Marks().Replace(part, "").Trim()).FirstOrDefault(part => part.Length > 0) ?? "";
        if (line.Length == 0) line = Line(data, "name");
        return line.Length == 0 ? "没有题目" : Short(line);
    }

    // A name stands in lists, in links and in search hits. What does not fit is in the text of the item itself.
    private static string Short(string line) => line.EnumerateRunes().Skip(80).Any() ? string.Concat(line.EnumerateRunes().Take(80)) + "…" : line;

    private static string Rest(Box item) => Line(item.Data, "title") is var title && title != Short(title) ? title : "";

    private static string Table(JsonElement data)
    {
        if (!data.TryGetProperty("cols", out var cols) || cols.ValueKind != JsonValueKind.Array || cols.GetArrayLength() == 0) return "";
        var width = cols.GetArrayLength();
        var text = new StringBuilder(Row(cols, width)).AppendLine().Append('|');
        for (var at = 0; at < width; at++) text.Append(" --- |");
        if (data.TryGetProperty("rows", out var rows) && rows.ValueKind == JsonValueKind.Array)
            foreach (var row in rows.EnumerateArray().Where(row => row.ValueKind == JsonValueKind.Array)) text.AppendLine().Append(Row(row, width));
        return text.ToString();
    }

    private static string Row(JsonElement cells, int width)
    {
        var texts = cells.EnumerateArray().Take(width).Select(cell => cell.ValueKind == JsonValueKind.String ? cell.GetString()! : "")
            .Select(cell => cell.Replace("|", "\\|", StringComparison.Ordinal).ReplaceLineEndings("<br>").Trim()).ToList();
        while (texts.Count < width) texts.Add("");
        return $"| {string.Join(" | ", texts)} |";
    }

    private static string Task(JsonElement item) => (Flag(item, "done") ? "- [x] " : "- [ ] ") + Or(Line(item, "text"), "没写") +
        Aside(Line(item, "priority"), Named("负责人", Line(item, "owner")), Named("截止", Line(item, "due"))) + After(Line(item, "note"));

    private static string Milestone(JsonElement item) => "- " + (Line(item, "date") is { Length: > 0 } date ? date + "：" : "") + Or(Line(item, "title"), "没写") +
        Aside(Progress.GetValueOrDefault(Line(item, "status"), ""), Named("负责人", Line(item, "owner"))) + After(Line(item, "note"));

    private static string Bar(JsonElement item) => $"- {Or(Line(item, "title"), "没写")}：{Line(item, "start")} 至 {Line(item, "end")}" +
        Aside(Progress.GetValueOrDefault(Line(item, "status"), ""), Number(item, "percent") is var percent and > 0 ? $"完成 {percent.ToString("0", CultureInfo.InvariantCulture)}%" : "",
            Named("负责人", Line(item, "owner")));

    private static string Lines(JsonElement data, string list, Func<JsonElement, string> line) =>
        data.TryGetProperty(list, out var items) && items.ValueKind == JsonValueKind.Array
            ? string.Join('\n', items.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.Object).Select(line)) : "";

    private static Dictionary<string, List<string>> Links(JsonElement board, Dictionary<string, Box> cards)
    {
        var links = cards.Keys.ToDictionary(id => id, _ => new List<string>());
        if (!board.TryGetProperty("edges", out var edges) || edges.ValueKind != JsonValueKind.Array) return links;
        foreach (var edge in edges.EnumerateArray().Where(edge => edge.ValueKind == JsonValueKind.Object))
        {
            if (!cards.TryGetValue(Line(edge, "from"), out var from) || !cards.TryGetValue(Line(edge, "to"), out var to)) continue;
            links[from.Id].Add($"连到：{to.Name}{Aside(Line(edge, "label"))}");
            links[to.Id].Add($"连自：{from.Name}{Aside(Line(edge, "label"))}");
        }
        return links;
    }

    // ---- Order ----

    /// <summary>Row by row, from left to right. What starts in the upper half of the first one belongs to its row.</summary>
    private static List<Box> InReadingOrder(List<Box> boxes)
    {
        var order = new List<Box>(boxes.Count);
        var rest = new Queue<Box>(boxes.OrderBy(box => box.Y).ThenBy(box => box.X));
        while (rest.TryPeek(out var first))
        {
            var row = new List<Box> { rest.Dequeue() };
            while (rest.TryPeek(out var next) && next.Y < first.Y + first.H / 2 + 1) row.Add(rest.Dequeue());
            order.AddRange(row.OrderBy(box => box.X));
        }
        return order;
    }

    /// <summary>In reading order, with everything that hangs under a card right after it.</summary>
    private static List<Box> InTreeOrder(List<Box> cards)
    {
        var here = cards.ToDictionary(card => card.Id);
        var under = cards.Where(card => here.ContainsKey(Line(card.Data, "parentId"))).ToLookup(card => Line(card.Data, "parentId"));
        var order = new List<Box>(cards.Count);
        var seen = new HashSet<string>();
        foreach (var card in InReadingOrder(cards.Where(card => !here.ContainsKey(Line(card.Data, "parentId"))).ToList())) Add(card);
        // Cards that hang under each other in a circle have no first one.
        foreach (var card in cards) Add(card);
        return order;

        void Add(Box first)
        {
            var open = new Stack<Box>([first]);
            while (open.TryPop(out var card))
            {
                if (!seen.Add(card.Id)) continue;
                order.Add(card);
                foreach (var child in under[card.Id].OrderByDescending(child => child.Y)) open.Push(child);
            }
        }
    }

    // ---- Reading values: a board may hold anything ----

    private static List<Box> Boxes(JsonElement board, string list) =>
        board.TryGetProperty(list, out var all) && all.ValueKind == JsonValueKind.Array
            ? all.EnumerateArray().Where(one => one.ValueKind == JsonValueKind.Object && BoardFiles.ValidId(Line(one, "id"))).DistinctBy(one => Line(one, "id"))
                .Select(one => new Box(Line(one, "id"), Number(one, "x"), Number(one, "y"), Number(one, "w"), Number(one, "h"), one)).ToList() : [];

    internal static string Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string Line(JsonElement data, string name) => string.Join(' ', Text(data, name).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static double Number(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) ? number : 0;

    private static bool Flag(JsonElement data, string name) => data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static string Or(string text, string otherwise) => text.Length > 0 ? text : otherwise;

    private static string Named(string name, string value) => value.Length > 0 ? $"{name} {value}" : "";

    private static string After(string note) => note.Length > 0 ? "，" + note : "";

    private static string Aside(params string[] parts) => parts.Where(part => part.Length > 0).ToList() is { Count: > 0 } some ? $"（{string.Join("，", some)}）" : "";

    private static void Fact(StringBuilder body, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value)) body.Append(name).Append('：').AppendLine(value);
    }

    private static void Paragraph(StringBuilder body, string text)
    {
        if (text.Trim().Length > 0) body.AppendLine().AppendLine(text.Trim());
    }
}
