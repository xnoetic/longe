using System.Text.Json;
using System.Text.Json.Nodes;
using Longe.Agent.Core;

namespace Longe.Agent;

// D-135, R-68. The model may ask for the local guide or submit one complete answer. No data bridge.
internal static class GeneratedUiTools
{
    internal const string Guide="ui_guide", Draw="draw_ui";
    internal const string Instruction="用户要拖动试算、比较、排时间或勾清单时，先单独调用 ui_guide 读白瓷画法，"+
        "再单独调用 draw_ui 交付最终回答。text 要能独立阅读，ui 是完整的 createSurface 对象消息。"+
        "不要把界面参数写进正文。按钮只能准备一段用户看得见的草稿。普通问题直接用文字回答。";
    internal const string NotDrawn="这次没能画出界面。";
    private static readonly Lazy<JsonElement> Samples=new(()=>
    {
        using var file=typeof(GeneratedUiTools).Assembly.GetManifestResourceStream("ui/samples.json")
            ?? throw new DeskError("UNAVAILABLE");
        using var examples=JsonDocument.Parse(file);
        return examples.RootElement.Clone();
    });
    private static readonly Lazy<string> GuideText=new(()=>
    {
        using var file=typeof(GeneratedUiTools).Assembly.GetManifestResourceStream("ui/guide.md")
            ?? throw new DeskError("UNAVAILABLE");
        using var reader=new StreamReader(file,Wire.Utf8);
        // Adapt the public standalone authoring instructions to this function-call channel.
        var guide=reader.ReadToEnd();
        var start=guide.IndexOf("一个例子",StringComparison.Ordinal);
        var end=guide.IndexOf("## 可直接使用的完整样例",StringComparison.Ordinal);
        if (start<0 || end<=start) throw new DeskError("UNAVAILABLE");
        return "白瓷 · 用 draw_ui 的 ui 参数提交完整对象。\n"+guide[start..end];
    });

    private static readonly Lazy<string> SampleNames=new(()=>
        string.Join("、",Samples.Value.EnumerateObject().Select(p=>p.Name)));

    internal static bool Offered(bool desktop,IModel model,Conversation s,string executor,bool write,MethodStamp? method,
        ProjectTools? project=null) => GeneratedUiPolicy.Offer(
            desktop && !s.Tutorial && !s.ReadOnly,
            executor=="longe" && method==null && model is not (PracticeModel or LocalAgent),
            model.Profile.SupportsTools && model.Profile.Dialogue &&
                model.Profile.Capabilities?.ToolCalling.Availability!=CapabilityAvailability.Unavailable,
            !write && (project?.Mode ?? s.Mode)!=AccessMode.Plan);

    internal static string Instructions(string? sample) => GuideText.Value+
        (sample==null ? "" : "\n参考样例，须换成本次数据。\n"+sample)+
        "\n请将完整消息放在 draw_ui 的 ui 参数中，另用 text 给出可独立阅读的回答。单独调用，正文不写 JSON。";

    // R-68. draw_ui (alone or mixed) always enters the exclusive single-correction handler.
    // A valid single ui_guide enters HandleUi to return the local guide; malformed or mixed
    // ui_guide calls fall through to ValidateCalls so the model can correct them without ending the turn.
    internal static bool Handles(Turn turn,Completion reply) => turn.Stage==Stage.Answer && turn.Executor=="longe" &&
        (reply.Calls.Any(c=>c.Name==Draw && TurnToolGate.IsAllowed(turn.Tools,Draw)) ||
         (reply.Calls.Length==1 && reply.Calls[0].Name==Guide && TurnToolGate.IsAllowed(turn.Tools,Guide) &&
          TryRead(reply.Calls[0],out _,out _,out _)));

    internal static JsonObject Schema(string name)
    {
        var drawing=name==Draw;
        var properties=new JsonObject();
        if (drawing)
        {
            properties["text"]=new JsonObject { ["type"]="string",["description"]="离开界面也可独立阅读的文字回答" };
            properties["ui"]=new JsonObject { ["type"]="object",["description"]="白瓷 A2UI 1.0 消息，含 version 和 createSurface" };
        }
        else
        {
            var names=new JsonArray(Samples.Value.EnumerateObject().Select(sample=>(JsonNode)JsonValue.Create(sample.Name)!).ToArray());
            properties["example"]=new JsonObject { ["type"]="string", ["enum"]=names,
                ["description"]="可选。同时取一份相近的样例，例如 loan 月供、moving 清单、compare 套餐、schedule 日程。" };
        }
        return new JsonObject
        {
            ["type"]="function",
            ["function"]=new JsonObject
            {
                ["name"]=name,
                ["description"]=drawing ? "单独提交一份白瓷界面和文字作为最终回答" : "读取本机白瓷画法、组件和示例，单独调用",
                ["parameters"]=new JsonObject
                {
                    ["type"]="object",["properties"]=properties,["additionalProperties"]=false,
                    ["required"]=drawing ? new JsonArray("text","ui") : new JsonArray()
                }
            }
        };
    }

    // A malformed surface must not discard a usable caption. Never log raw arguments or parser errors.
    internal static bool TryRead(ToolCall call,out string? text,out string? ui,out string error)
    {
        text=null;
        ui=null;
        error=call.Name==Guide
            ? $"请传空对象，或在 example 指定已登记样例：{SampleNames.Value}。"
            : "请提供文字回答和完整的白瓷界面。";
        if (call.Arguments is not {Length:>0 and <=256*1024}) return false;
        try
        {
            using var doc=JsonDocument.Parse(call.Arguments,new JsonDocumentOptions { AllowDuplicateProperties=false });
            var root=doc.RootElement;
            if (root.ValueKind!=JsonValueKind.Object) return false;
            if (call.Name==Guide)
            {
                if (!root.EnumerateObject().Any()) return true;
                if (root.EnumerateObject().Count()!=1 || !root.TryGetProperty("example",out var id) ||
                    id.ValueKind!=JsonValueKind.String || !Samples.Value.TryGetProperty(id.GetString()!,out var sample))
                    return false;
                ui=sample.GetRawText();
                return true;
            }
            if (call.Name!=Draw || !root.TryGetProperty("text",out var caption) || caption.ValueKind!=JsonValueKind.String ||
                caption.GetString()?.Trim() is not { Length:>0 and <=128*1024 } answer) return false;
            text=answer;
            if (!root.TryGetProperty("ui",out var surface)) return false;
            if (root.EnumerateObject().Count()!=2)
            {
                error="draw_ui 只接受 text 和 ui 两个参数。";
                return false;
            }
            if (!GeneratedUiValidator.TryValidate(surface,out var checkedJson,out error)) return false;
            ui=checkedJson;
            return true;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or FormatException or OverflowException)
        {
            return false;
        }
    }
}

public sealed partial class AgentDesk
{
    // R-68. The correction exists only inside one task and is never copied to a subsequent turn.
    private sealed record UiCorrection(string? Text,Line Assistant,Line Feedback);
    private sealed partial class Job
    {
        internal bool DesktopUi { get; init; }
        internal bool OffersUi=>UsesDialogue && Stage==Stage.Answer && !LeadMode && ReviewIntent==null &&
            GeneratedUiTools.Offered(DesktopUi,Model,Session,Executor,Write,Method,Project);
        internal bool UiRetried;
        internal UiCorrection? Correction;

        internal Turn ForCorrection(Turn turn)
        {
            if (Correction is not { } repair) return turn;
            if (!turn.Tools.Contains(GeneratedUiTools.Draw)) throw new DeskError("REVOKED");
            return turn with
            {
                Tools=[GeneratedUiTools.Draw],
                Messages=[..turn.Messages,repair.Assistant,repair.Feedback]
            };
        }
    }

    // A closed, canonical message can be rendered. An older or no-longer-supported payload stays text-only.
    private Entry UiForDisplay(Entry entry)
    {
        if (entry.Item.Ui is not { } ui) return entry;
        if (DesktopUi && entry.Item.Kind=="answer")
        {
            try
            {
                using var doc=JsonDocument.Parse(ui,new JsonDocumentOptions { AllowDuplicateProperties=false });
                if (GeneratedUiValidator.TryValidate(doc.RootElement,out _,out _)) return entry;
            }
            catch (Exception e) when (e is JsonException or ArgumentException) { }
        }
        return entry with { Item=entry.Item with { Ui=null } };
    }

    // R-68. No other call in the batch is dispatched. Keep only receipts in the log, never tool arguments.
    private void RecordUiCall(Job job,Turn turn,ToolCall call,bool accepted)
    {
        var name=call.Name==GeneratedUiTools.Guide ? GeneratedUiTools.Guide : GeneratedUiTools.Draw;
        var key=turn.Step+"/0/"+call.Id;
        var title=name==GeneratedUiTools.Guide ? "查阅白瓷画法" : "绘制界面";
        var failedText=name==GeneratedUiTools.Guide ? "查阅白瓷画法未完成。" : "这次没有画成界面。";
        log.Append(job.Session,new Note("tool",title,job.Id,Step:key,Code:name,Generation:binding.Generation));
        job.PendingTools.Add(key);
        if (accepted) log.Append(job.Session,new Note("toolStarted",Task:job.Id,Step:key,Generation:binding.Generation));
        log.Append(job.Session,new Note("toolResult",accepted ? title+"完成" : failedText,job.Id,Step:key,
            Code:accepted ? null : "TOOL_FAILED",Generation:binding.Generation));
        job.PendingTools.Remove(key);
    }

    // Return true only to request another step. The caller owns the ordinary step/round limits.
    // Must run under sync. No replay of the rejected surface or any mixed-in action.
    private bool HandleUi(Job job,Turn turn,ref Completion reply,bool hasStep,out string? ui)
    {
        ui=null;
        Check(job);
        var correction=job.Correction;
        job.Correction=null;
        if (reply.Calls.Length==0) return false;
        var call=reply.Calls.FirstOrDefault(c=>c.Name==GeneratedUiTools.Draw) ??
            reply.Calls.FirstOrDefault(c=>c.Name==GeneratedUiTools.Guide) ?? reply.Calls[0];
        var offered=TurnToolGate.IsAllowed(turn.Tools,call.Name);
        var valid=GeneratedUiTools.TryRead(call,out var text,out var json,out var error);
        if (reply.Calls.Length!=1)
        {
            valid=false;
            error="本次调用须单独提交，其他操作均未执行。";
        }
        if (valid && offered && call.Name==GeneratedUiTools.Guide && correction==null && job.OffersUi && hasStep)
        {
            binding.Space.RequireChange();
            var guide=GeneratedUiTools.Instructions(json);
            var request=new Line("assistant",reply.Text,[call],PrivateReasoning:reply.PrivateReasoning);
            var feedback=new Line("tool",guide,Correlation:call.Id);
            if (Fits(job,job.NextTurn([..job.Messages,request,feedback])))
            {
                RecordUiCall(job,turn,call,true);
                if (job.RepeatedCalls.Observe(turn.Step+"/0/"+call.Id,call.Name,call.Arguments,true,null,guide) is { } hit)
                    throw RepeatedCallError(hit);
                job.Messages.Add(request);
                job.Messages.Add(feedback);
                job.ToolMeta[feedback]=new(call.Name,null,false,++job.ToolSeq);
                return true;
            }
            var overflow=new Line("tool","当前上下文余量不足以加载白瓷画法，请直接用文字回答。",Correlation:call.Id);
            if (Fits(job,job.NextTurn([..job.Messages,request,overflow])))
            {
                RecordUiCall(job,turn,call,false);
                if (job.RepeatedCalls.Observe(turn.Step+"/0/"+call.Id,call.Name,call.Arguments,false,null,overflow.Content) is { } hit)
                    throw RepeatedCallError(hit);
                job.Messages.Add(request);
                job.Messages.Add(overflow);
                job.ToolMeta[overflow]=new(call.Name,null,true,++job.ToolSeq);
                return true;
            }
        }
        var draw=offered && call.Name==GeneratedUiTools.Draw;
        var canRepair=draw && hasStep && !job.UiRetried && binding.Space.AllowsAutomatic &&
            binding.Space.AllowsRequest && binding.Space.AllowsChange;
        var live=job.OffersUi && job.Session.Phase==JobState.Running && !job.Cancel.IsCancellationRequested;
        var decision=GeneratedUiPolicy.Decide(live,valid && draw,job.UiRetried,canRepair);
        if (decision==GeneratedUiDecision.Discard) throw new DeskError("REVOKED");
        if (offered) RecordUiCall(job,turn,call,decision==GeneratedUiDecision.Draw);
        if (decision==GeneratedUiDecision.Repair)
        {
            var request=new Line("assistant",text ?? "",[call with { Arguments="{}" }],PrivateReasoning:reply.PrivateReasoning);
            var feedback=new Line("tool",error+" 请仅修正一次，单独提交 draw_ui，仍无法绘制就用文字回答。",Correlation:call.Id);
            job.Correction=new(text,request,feedback);
            if (Fits(job,job.NextTurn()))
            {
                job.UiRetried=true;
                return true;
            }
            job.Correction=null;
        }
        if (decision==GeneratedUiDecision.Draw) ui=json;
        var fallbackText=text ?? correction?.Text ??
            (call.Name==GeneratedUiTools.Guide && !string.IsNullOrWhiteSpace(reply.Text) ? reply.Text.Trim() : GeneratedUiTools.NotDrawn);
        reply=reply with { Text=fallbackText,Calls=[] };
        return false;
    }
}
