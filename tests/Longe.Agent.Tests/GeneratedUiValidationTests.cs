using Longe.Agent;
using System.Text;
using System.Text.Json;

namespace Longe.Agent.Tests;

// R-68, S-100..S-102. Synthetic xnoetic/longe-ui/examples (MIT), copied for offline checks.
// License in runtime/workbench/Longe.Agent/GeneratedUi/LICENSE.
public sealed class GeneratedUiValidationTests
{
    private const string Catalog = "https://raw.githubusercontent.com/xnoetic/longe-ui/main/catalog/catalog.json";
    private static string Envelope(string nodes, string data = "{}") =>
        "{\"version\":\"1.0\",\"createSurface\":{\"surfaceId\":\"demo\",\"catalogId\":\"" + Catalog +
        "\",\"dataModel\":" + data + ",\"components\":[" + nodes + "]}}";
    private static string Card(string node, string data = "{}") => Envelope("{\"id\":\"root\"," + node[1..], data);
    private static string Text(string text) => Card("{\"component\":\"Text\",\"text\":\"" + text + "\"}");

    private static void Reject(string input)
    {
        using var doc = JsonDocument.Parse(input);
        Assert.False(GeneratedUiValidator.TryValidate(doc.RootElement, out var description, out var error));
        Assert.Empty(description);
        Assert.False(string.IsNullOrWhiteSpace(error));
        Assert.DoesNotContain("PRIVATE_VALUE", error);
    }
    private static void Accept(string input)
    {
        using var doc = JsonDocument.Parse(input);
        Assert.True(GeneratedUiValidator.TryValidate(doc.RootElement, out var result, out var error), error);
        Assert.Empty(error);
        Assert.DoesNotContain('\n', result);
        using var restored = JsonDocument.Parse(result);
        Assert.True(JsonElement.DeepEquals(doc.RootElement, restored.RootElement));
        Assert.True(GeneratedUiValidator.TryValidate(restored.RootElement, out var again, out _));
        Assert.Equal(result, again);
    }

    [Theory]
    [InlineData("budget")]
    [InlineData("compare")]
    [InlineData("itinerary")]
    [InlineData("loan")]
    [InlineData("moving")]
    [InlineData("progress")]
    [InlineData("schedule")]
    [InlineData("signup")]
    [InlineData("sleep")]
    [InlineData("weight")]
    public void S100_PublicExamplesRoundTrip(string name)
    {
        var request=new ToolCall("guide",GeneratedUiTools.Guide,"{\"example\":\""+name+"\"}");
        Assert.True(GeneratedUiTools.TryRead(request,out var text,out var json,out var error), error);
        Assert.Null(text);
        Assert.NotNull(json);
        Assert.Contains(json,GeneratedUiTools.Instructions(json));
        Accept(json);
    }

    [Fact]
    public void S100_EveryOfferedSampleResolvesToAValidatedSurface()
    {
        var schema=GeneratedUiTools.Schema(GeneratedUiTools.Guide);
        var names=schema["function"]!["parameters"]!["properties"]!["example"]!["enum"]!.AsArray();
        Assert.NotEmpty(names);
        foreach (var name in names)
        {
            var request=new ToolCall("guide",GeneratedUiTools.Guide,"{\"example\":"+name!.ToJsonString()+"}");
            Assert.True(GeneratedUiTools.TryRead(request,out _,out var json,out var error),error);
            Assert.NotNull(json);
            using var message=JsonDocument.Parse(json);
            Assert.Equal(name.GetValue<string>(),message.RootElement.GetProperty("createSurface").GetProperty("surfaceId").GetString());
            Accept(json);
        }
    }

    [Fact]
    public void S100_OnlyNamedLocalSamplesCanBeRequested()
    {
        var request=new ToolCall("guide",GeneratedUiTools.Guide,"{\"example\":\"missing\"}");
        Assert.False(GeneratedUiTools.TryRead(request,out _,out var sample,out _));
        Assert.Null(sample);
        Assert.DoesNotContain("../examples/",GeneratedUiTools.Instructions(null));
    }

    [Fact]
    public void S101_MissingOrExtraEnvelopeFieldsCannotChangeTheCatalogOrStartSync()
    {
        var original = Text("图例");
        Reject("{}");
        Reject(original.Replace("1.0", "1.1"));
        Reject(original.Replace(Catalog, "https://example.org/PRIVATE_VALUE"));
        Reject(original.Replace("demo", "  "));
        Reject(original.Replace("\"dataModel\"", "\"sendDataModel\":true,\"dataModel\""));
        Reject(original.Replace("\"dataModel\"", "\"dataModel\":{},\"dataModel\""));
        Reject(original.Replace("\"root\"", "\"other\""));
        Reject(original.Replace("\"dataModel\":{}", "\"dataModel\":{\"n\":1e500}"));
        Reject(Envelope(""));
    }

    [Fact]
    public void S101_BytesAreMeasuredAsUtf8AndGraphExpansionIsBounded()
    {
        int space = 32768 - Encoding.UTF8.GetByteCount(Text(""));
        var exact = new string('瓷', space / 3) + new string('x', space % 3);
        Accept(Text(exact));
        Reject(Text(exact + "x"));
        var nodes = Enumerable.Range(0, 11).Select(i =>
            "{\"id\":\"" + (i == 0 ? "root" : "x" + i) + "\",\"component\":\"Column\",\"children\":[\"x" + (i + 1) + "\",\"x" + (i + 1) + "\"]}");
        Reject(Envelope(string.Join(',', nodes) + """,{"id":"x11","component":"Divider"}"""));
        Reject(Card("{\"component\":\"Stat\",\"label\":\"数\",\"value\":{\"@call\":\"calc\",\"args\":{\"expr\":\"" +
            new string('(', 500) + "3" + new string(')', 500) + "\"}}}"));
    }

    [Fact]
    public void S101_InvalidGraphAndHiddenOrExternalActionsAreRefused()
    {
        Accept(Text("<b>只当作文字</b>"));
        Reject(Envelope("""{"id":"root","component":"Divider"},{"id":"root","component":"Divider"}"""));
        Reject(Envelope("""{"id":"root","component":"Divider"},{"id":"x","component":"Divider"}"""));
        Reject(Envelope("""{"id":"root","component":"Tabs","tabs":[{"title":"页","child":"a"}]},{"id":"a","component":"Card","child":"root"}"""));
        Reject(Card("""{"component":"Card","child":"PRIVATE_VALUE"}"""));
        Reject(Card("""{"component":"Column","children":[]}"""));
        Reject(Card("""{"component":"Html","html":"PRIVATE_VALUE"}"""));
        Reject(Card("""{"component":"Image","url":"https://example.org/PRIVATE_VALUE"}"""));
        Reject(Card("""{"component":"Text","text":"x","style":"PRIVATE_VALUE"}"""));
        Reject(Card("""{"component":"Button","label":"继续","action":{"functionCall":{"@call":"calc","args":{"expr":"2"}}}}"""));
        Reject(Card("""{"component":"Button","label":"继续","action":{"event":{"name":"go"}}}"""));
        Reject(Card("""{"component":"Button","label":"继续","action":{"event":{"name":"go","userMessage":"  "}}}"""));
        Reject(Card("""{"component":"Button","label":"继续","action":{"event":{"name":"go","userMessage":"继续","context":{"text":{"@path":"/PRIVATE_VALUE"}}}}}"""));
    }

    [Theory]
    [InlineData("unknown(2)")]
    [InlineData("sum(rows.PRIVATE_VALUE)")]
    [InlineData("(1+2")]
    [InlineData("2 # 3")]
    [InlineData("true ? 1 : unknown(2)")]
    [InlineData("2 3")]
    [InlineData("sqrt()")]
    [InlineData("round(1,2,3)")]
    [InlineData("rows.n")]
    public void S101_BadFormulaOrColumnInsteadOfScalarIsRefused(string expr) =>
        Reject(Card("{\"component\":\"Stat\",\"label\":\"统计\",\"value\":{\"@call\":\"calc\",\"args\":{\"expr\":\"" + expr + "\"}}}",
            """{"rows":[{"n":3}]}"""));

    [Fact]
    public void S101_RowBindingIsCheckedForEveryRowAndEveryTemplateInstance()
    {
        const string nodes = """
            {"id":"root","component":"Row","children":["a","b"]},
            {"id":"a","component":"Grid","children":{"componentId":"label","path":"/first"}},
            {"id":"b","component":"Column","children":{"componentId":"label","path":"/second"}},
            {"id":"label","component":"Text","text":{"@path":"name"}}
            """;
        Accept(Envelope(nodes,"""{"first":[{"name":"甲"}],"second":[{"name":"乙"}]}"""));
        Reject(Envelope(nodes,"""{"first":[{"name":"甲"}],"second":[{"name":"乙"},{}]}"""));
        Reject(Envelope(nodes.Replace("\"name\"","\"/PRIVATE_VALUE\""),"""{"first":[],"second":[]}"""));
        Reject(Card("""{"component":"Text","text":{"@path":"/toString"}}"""));
        Reject(Card("""{"component":"Text","text":{"@path":"relative"}}"""));
        Reject(Card("""{"component":"Text","text":{"@call":"formatString","args":{"value":"未结束 ${x"}}}""", """{"x":2}"""));
        Reject(Card("""{"component":"Text","text":{"@call":"PRIVATE_VALUE","args":{}}}"""));
    }

    [Theory]
    [InlineData("""{"component":"Slider","label":"数","value":{"@path":"/n"},"min":0,"max":4,"step":2}""")]
    [InlineData("""{"component":"NumberField","label":"数","value":{"@path":"/n"},"min":2,"max":2}""")]
    [InlineData("""{"component":"TextField","label":"名","value":{"@path":"/n"}}""")]
    [InlineData("""{"component":"Switch","label":"开","value":{"@path":"/n"}}""")]
    [InlineData("""{"component":"Table","rows":{"@path":"/rows"},"columns":[{"field":"a","title":"甲","custom":1}]}""")]
    [InlineData("""{"component":"Table","rows":{"@path":"/rows"},"columns":[{"field":"a","title":"甲"}],"where":[{"field":"v","op":"eq","value":1}]}""")]
    [InlineData("""{"component":"Choice","label":"选","value":{"@path":"/n"},"options":[{"label":"甲","value":1},{"label":"乙","value":1}]}""")]
    [InlineData("""{"component":"Choice","label":"选","value":{"@path":"/n"},"options":[{"label":"  ","value":1}]}""")]
    [InlineData("""{"component":"Checklist","items":{"@path":"/rows"},"textField":"a","doneField":"v"}""")]
    [InlineData("""{"component":"Steps","items":{"@path":"/badSteps"}}""")]
    [InlineData("""{"component":"Button","label":"试算","action":{"event":{"name":"pick","userMessage":"我选它"}},"@checks":[{"condition":{"@path":"/n"}}]}""")]
    [InlineData("""{"component":"DateField","label":"日期","value":{"@path":"/day"}}""")]
    [InlineData("""{"component":"BarChart","rows":{"@path":"/rows"},"labelField":"a","valueField":"v"}""")]
    public void S101_RejectsMismatchedControlValuesChecksAndNestedFields(string node) =>
        Reject(Card(node, """{"n":1,"rows":[{"a":"甲","v":1},{"a":"乙"}],"badSteps":[{"title":"第一步","time":{"bad":1}}],"day":"2027-02-29"}"""));

    [Fact]
    public void S100_DynamicValueAcceptsNullLiteralWhileDynamicStringAndProtoKeysStayBlocked()
    {
        Accept(Card("""{"component":"Stat","label":"待补","value":null,"unit":"元"}"""));
        Accept(Card("""{"component":"Fields","items":[{"label":"电话","value":null}]}"""));
        Accept(Card("""{"component":"Progress","label":"进度","value":null,"max":10}"""));
        Reject(Card("""{"component":"Text","text":null}"""));
        Reject(Card("""{"component":"Button","label":"确认","action":{"event":{"name":"go","userMessage":null}}}"""));
        Reject(Card("""{"component":"Text","text":"安全"}""", """{"__proto__":{"polluted":true}}"""));
        Reject(Card("""{"component":"Text","text":{"@path":"/__proto__/x"}}""", """{"a":1}"""));

        // Empty row templates still validate component structure and literal fields without failing on relative paths.
        const string emptyBtn = """
            {"id":"root","component":"Column","children":{"componentId":"btn","path":"/rows"}},
            {"id":"btn","component":"Button","label":"选它","action":{"event":{"name":"pick","userMessage":{"@path":"msg"}}}}
            """;
        Accept(Envelope(emptyBtn, """{"rows":[]}"""));
        Reject(Envelope(emptyBtn.Replace("""{"@path":"msg"}""", "\"  \""), """{"rows":[]}"""));

        var extra = new ToolCall("draw", GeneratedUiTools.Draw,
            "{\"text\":\"说明\",\"ui\":" + Text("有效") + ",\"extra\":1}");
        Assert.False(GeneratedUiTools.TryRead(extra, out var keptText, out var keptUi, out var err));
        Assert.Equal("说明", keptText);
        Assert.Null(keptUi);
        Assert.Contains("text 和 ui", err);
    }
}
