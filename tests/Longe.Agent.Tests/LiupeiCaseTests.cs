using Longe.Agent;

namespace Longe.Agent.Tests;

// F-11, batch 1A. The case ledger of 六辔 Agent without a model: R-34 §3 hypotheses and facts,
// R-36 §6 察传 and 察今, R-40 readings and the tools of each move, R-41 the covenant card and the three
// promotion routes (D-58), R-42 §2 the reserve, R-43 the program's half of the delivery card.
public sealed class LiupeiCaseTests
{
    private const string Rules="docs/rooms.md";
    private static readonly LiupeiProbeLine[] Lines=
    [
        new(Rules,1,"# 会议室规则"),
        new(Rules,2,"两场会议之间最少留空 10 分钟。"),
        new(Rules,3,"上一场结束后，下一场可适当延迟开始。"),
    ];

    private static LiupeiProbe Read(string call,string digest="d1",bool complete=true)=>
        new(call,ProjectTools.ReadFile,Rules,null,null,Lines,new Dictionary<string,string>{[Rules]=digest},Lines.Length,complete);

    private static LiupeiProbe Search(string call,string pattern,int count,bool complete=true)=>
        new(call,ProjectTools.Search,".",pattern,null,count==0 ? [] : [Lines[1]],
            count==0 ? new Dictionary<string,string>() : new Dictionary<string,string>{[Rules]="d1"},count,complete);

    private static LiupeiStageArgs Factors=>new(Factors:[new("gap","最小间隔"),new("late","延迟开始")]);

    private static LiupeiStageRelation Relation(string id,string from="gap",LiupeiStageExpect? expect=null,string[]? quotes=null,
        string claim="最小间隔挡着十点零九分开下一场")=>new(id,from,LiupeiCase.Goal,"hinders",claim,Expect:expect,Quotes:quotes);

    private static LiupeiStageCovenant Card(int budget=5,string[]? readings=null)=>
        new("说清十点零九分能不能开下一场",Rules,["只读 docs"],["给出能或不能"],["不改规则文件"],budget,readings);

    private static LiupeiCase Locked(int budget=5,string[]? readings=null)
    {
        var c=new LiupeiCase { ProjectBound=true };
        c.Stage(Factors);
        if (readings!=null) c.Stage(new(Relations:readings.Select(id=>Relation(id)).ToArray()));
        Assert.True(c.Stage(new(Covenant:Card(budget,readings))).CardStaged);
        c.Accept();
        return c;
    }

    private static LiupeiRelationView View(LiupeiCase c,string id)=>c.Relations.Single(r=>r.Id==id);
    private static string[] Tools(LiupeiCase c)
    {
        var (next,reins,_)=c.Compute();
        return c.Tools(next,reins).Select(LiupeiCase.ToolName).ToArray();
    }

    [Fact]
    public void S66_AClaimWithoutReceiptStaysAHypothesisAndTheKernelSeesItAsUnknown()
    {
        var c=Locked();
        var staged=c.Stage(new(Relations:[Relation("r1")]));
        Assert.Empty(staged.Rejected);
        Assert.Equal(("hypothesis",(string?)null),(View(c,"r1").Status,View(c,"r1").Route));
        var (next,_,kernel)=c.Compute();
        Assert.Equal((LiupeiMove.Check,"r1"),(next.Move,next.Relation));
        // The kernel entered after locking, with the relation as unknown: it proposes no candidate.
        Assert.Empty(Assert.IsType<MethodFact>(kernel).Candidates);
        // R-34 §3. A model's say-so is no fact, whatever it is called.
        Assert.False(LiupeiReins.EntersFactZone(LiupeiEntryKind.ModelClaim,true));
    }

    [Fact]
    public void S73_AnExpectationWrittenBeforeTheProbeIsMeasuredAndOneWhoseAnswerWasSeenIsNot()
    {
        var c=Locked();
        var hit=new LiupeiStageExpect(ProjectTools.ReadFile,Rules,Op:"contains",Value:"最少留空 10 分钟");
        // Written first, then measured by the next probe.
        Assert.Empty(c.Stage(new(Relations:[Relation("r1",expect:hit)])).Rejected);
        Assert.True(c.ClaimProbe());
        c.Record(Read("p1"));
        Assert.Equal(("fact","measured"),(View(c,"r1").Status,View(c,"r1").Route));
        // R-41 §2. Written after a probe that already decides it: not an expectation written first, and
        // reading the same file again cannot turn it into one.
        var late=c.Stage(new(Relations:[Relation("r0",from:"late",expect:new(ProjectTools.ReadFile,Rules,Op:"contains",Value:"延迟"))]));
        Assert.Contains("不算先写下的预期",Assert.Single(late.Rejected));
        Assert.DoesNotContain(c.Relations,r=>r.Id=="r0");
        // Handing the measured relation in again unchanged is no new expectation.
        Assert.Empty(c.Stage(new(Relations:[Relation("r1",expect:hit)])).Rejected);
        // A miss leaves it where it was. Absent and a miss of contains need a complete read.
        var d=Locked();
        d.Stage(new(Relations:[Relation("r3",expect:new(ProjectTools.ReadFile,Rules,Op:"absent",Value:"最少留空")),
            Relation("r4",from:"late",expect:new(ProjectTools.ReadFile,Rules,Op:"contains",Value:"二十分钟"))]));
        d.Record(Read("p3",complete:false));
        Assert.Equal(("hypothesis","hypothesis"),(View(d,"r3").Status,View(d,"r4").Status));
        var e=Locked();
        e.Stage(new(Relations:[Relation("r5",expect:new(ProjectTools.Search,Pattern:"留空",Op:"none"))]));
        e.Record(Search("p4","留空",1));
        Assert.Equal("hypothesis",View(e,"r5").Status);
        // Lines are compared one by one: a value across lines is refused rather than never matching.
        var f=Locked();
        var across=f.Stage(new(Relations:[Relation("r6",expect:new(ProjectTools.ReadFile,Rules,Op:"absent",Value:"10 分钟。\n上一场"))]));
        Assert.Contains("一行之内",Assert.Single(across.Rejected));
    }

    [Fact]
    public void S73_AFactKeepsTheClaimThatWasCheckedAndOneRelationIsOneEdgeWhateverItsNumber()
    {
        var c=Locked(10,["r1"]);
        c.Record(Read("p1"));
        c.Stage(new(Quotes:[new("q1","p1","两场会议之间最少留空 10 分钟。")],Relations:[Relation("r2",from:"late",quotes:["q1"])]));
        // A confirmed reading cannot be reworded into something the user never confirmed.
        var reworded=c.Stage(new(Relations:[Relation("r1",claim:"最小间隔可以随意取消")]));
        Assert.Contains("已升为事实",Assert.Single(reworded.Rejected));
        Assert.Contains("最小间隔挡着",Assert.Single(c.Card("好了","",false).Basis,b=>b.Kind=="fact").Text);
        // A refuted relation cannot come back under a new number, nor a used cold read be had again.
        var asked=c.Stage(new(ColdRead:[new("r2")]));
        c.ColdReadAnswered(Assert.Single(asked.ColdReads),LiupeiColdAnswer.Fails);
        var renamed=c.Stage(new(Relations:[Relation("r9",from:"late",quotes:["q1"])]));
        Assert.Contains("算同一条关系",Assert.Single(renamed.Rejected));
        Assert.DoesNotContain(c.Relations,r=>r.Id=="r9");
        // The same pair with the other effect is another relation.
        Assert.Empty(c.Stage(new(Relations:[new("r8","late",LiupeiCase.Goal,"helps","延迟开始给了余地")])).Rejected);
    }

    [Fact]
    public void S73_QuotesMustBeVerbatimInAProbeThatRan()
    {
        var c=new LiupeiCase { ProjectBound=true };
        c.Record(Read("p1"));
        var staged=c.Stage(new(Quotes:
        [
            new("q1","p1","两场会议之间最少留空 10 分钟。 上一场结束后，"),
            new("q2","p1","两场会议之间至少留空 10 分钟。"),
            new("q3","p9","两场会议之间最少留空 10 分钟。"),
        ]));
        Assert.Equal(2,staged.Rejected.Length);
        Assert.Contains("逐字",staged.Rejected[0]);
        Assert.Contains("回执不存在",staged.Rejected[1]);
        var card=c.Card("好了","",false);
        var basis=Assert.Single(card.Basis);
        Assert.Equal(("quote","docs/rooms.md 第 2 至 3 行",2,3),(basis.Kind,basis.Text,basis.From,basis.To));
    }

    [Fact]
    public void S73_ColdReadOnceDrafterRefusedRefutedNotResubmittedButStillMeasurable()
    {
        var c=Locked(10);
        Assert.True(c.ClaimProbe());
        c.Record(Read("p1"));
        c.Stage(new(Quotes:[new("q1","p1","两场会议之间最少留空 10 分钟。")],
            Relations:[Relation("r1",quotes:["q1"]),Relation("r2",from:"late",quotes:["q1"]),
                new("r3","gap","late","hinders","另一条",Quotes:["q1"])]));
        // The drafting round cannot cold read its own hypothesis.
        var own=c.Stage(new(ColdRead:[new("r1",Answer:"成立")]));
        Assert.Contains("不能由起草的回合自己冷读",Assert.Single(own.Rejected));
        Assert.Empty(own.ColdReads);
        // One cold read each: holds, fails, unclear.
        var asked=c.Stage(new(ColdRead:[new("r1"),new("r2"),new("r3")]));
        Assert.Equal(3,asked.ColdReads.Length);
        Assert.Contains("最少留空 10 分钟",asked.ColdReads[0].Passage);
        c.ColdReadAnswered(asked.ColdReads[0],LiupeiColdAnswer.Holds);
        c.ColdReadAnswered(asked.ColdReads[1],LiupeiColdAnswer.Fails);
        c.ColdReadAnswered(asked.ColdReads[2],LiupeiColdAnswer.Unclear);
        Assert.Equal(("fact","coldRead"),(View(c,"r1").Status,View(c,"r1").Route));
        Assert.Equal("refuted",View(c,"r2").Status);
        Assert.Equal(("hypothesis",true),(View(c,"r3").Status,View(c,"r3").ColdReadUsed));
        // No second cold round for either.
        var again=c.Stage(new(ColdRead:[new("r2"),new("r3")]));
        Assert.Empty(again.ColdReads);
        Assert.Equal(2,again.Rejected.Length);
        // The refuted one handed in verbatim is not accepted; with a checkable expectation it is.
        var verbatim=c.Stage(new(Relations:[Relation("r2",from:"late",quotes:["q1"])]));
        Assert.Contains("原样再交不受理",Assert.Single(verbatim.Rejected));
        Assert.Empty(c.Stage(new(Relations:[Relation("r2",from:"late",quotes:["q1"],
            expect:new(ProjectTools.Search,Pattern:"延迟",Op:"atLeast",Value:"1"))])).Rejected);
        Assert.True(c.ClaimProbe());
        c.Record(Search("p2","延迟",1));
        Assert.Equal(("fact","measured"),(View(c,"r2").Status,View(c,"r2").Route));
        // What is still unclear goes to the card, not the basis.
        var card=c.Card("已全部验证","",false);
        Assert.Equal("pending",card.Badge);
        Assert.Contains(card.Uncertain,u=>u.Contains("另一条",StringComparison.Ordinal) && u.Contains("看不出",StringComparison.Ordinal));
        Assert.Contains(card.Basis,b=>b.Kind=="fact" && b.Route=="冷读");
        Assert.Contains(card.Basis,b=>b.Kind=="fact" && b.Route=="实测");
        Assert.DoesNotContain(card.Basis,b=>b.Text.Contains("已全部验证",StringComparison.Ordinal));
    }

    [Fact]
    public void S72_OnlyAcceptanceLocksReadingsOnTheCardBecomeHumanFactsAndTheExecutorCannotRelock()
    {
        var c=new LiupeiCase { ProjectBound=true };
        c.Stage(Factors);
        c.Stage(new(Relations:[Relation("r1")]));
        // Before the card there is no kernel and no check limit.
        Assert.Null(c.Compute().Kernel);
        Assert.True(c.ExploreAllowed);
        Assert.True(c.Stage(new(Covenant:Card(5,["r1"]))).CardStaged);
        var (next,reins,_)=c.Compute();
        Assert.Equal(LiupeiMove.Confirm,next.Move);
        Assert.False(reins.Human);
        Assert.Empty(c.Tools(next,reins));
        Assert.Equal("drafted",c.CovenantCode);
        Assert.Equal(1,c.CardView().Version);
        // Returned with advice: the executor drafts again.
        c.Return();
        Assert.Equal((LiupeiMove.Draft,"returned"),(c.Compute().Next.Move,c.CovenantCode));
        Assert.Contains("退回",c.Compute().Next.Text);
        Assert.True(c.Stage(new(Covenant:Card(5,["r1"]))).CardStaged);
        c.Accept();
        Assert.Equal(("locked",5,2),(c.CovenantCode,c.Cap,c.Reserve));
        Assert.Equal(("fact","human"),(View(c,"r1").Status,View(c,"r1").Route));
        Assert.NotNull(c.Compute().Kernel);
        // After locking the executor cannot change the covenant.
        var relock=c.Stage(new(Covenant:Card(9)));
        Assert.False(relock.CardStaged);
        Assert.Contains("名契已锁定",Assert.Single(relock.Rejected));
        Assert.Equal(5,c.Cap);
        // A delivery cannot ride on a card, nor a confirmation question.
        var fresh=new LiupeiCase { ProjectBound=true };
        fresh.Stage(Factors);
        fresh.Stage(new(Relations:[Relation("r1")]));
        var mixed=fresh.Stage(new(Covenant:Card(),Delivery:new("好了",""),
            Confirm:[new("r1","成立吗？",["成立","不成立"],"成立")]));
        Assert.True(mixed.CardStaged);
        Assert.Null(mixed.Delivery);
        Assert.Empty(mixed.Confirms);
    }

    [Fact]
    public void S74_TheReserveIsAFloorProbesAndColdReadsShareTheRestAndOneStopCountsOnce()
    {
        // Cap 1: the whole budget is kept for verification, so no probe after locking.
        var tight=Locked(1);
        Assert.Equal((1,1),(tight.Cap,tight.Reserve));
        Assert.False(tight.ExploreAllowed);
        Assert.DoesNotContain(ProjectTools.ReadFile,Tools(tight));
        // Cap 3: one exploring check. A cold read spends it too (D-80).
        var c=Locked(3);
        c.Record(Read("p0"));
        c.Stage(new(Quotes:[new("q1","p0","两场会议之间最少留空 10 分钟。")],Relations:[Relation("r1",quotes:["q1"])]));
        Assert.Contains(ProjectTools.ReadFile,Tools(c));
        var cold=c.Stage(new(ColdRead:[new("r1")]));
        Assert.Single(cold.ColdReads);
        Assert.Equal(1,c.UsedExplore);
        Assert.True(c.Converged);
        Assert.False(c.ClaimProbe());
        Assert.False(c.ClaimProbe());
        c.ColdReadAnswered(cold.ColdReads[0],LiupeiColdAnswer.Unclear);
        var (next,reins,_)=c.Compute();
        Assert.Equal(LiupeiMove.Check,next.Move);
        Assert.Contains("请用户确认",next.Text);
        Assert.DoesNotContain(ProjectTools.ReadFile,c.Tools(next,reins).Select(LiupeiCase.ToolName));
        Assert.Contains(Dialogue.Ask,c.Tools(next,reins).Select(LiupeiCase.ToolName));
        Assert.Equal(1,c.ReserveTriggers);
        Assert.Equal(new LiupeiBudgetView(3,2,1,0,true,1),c.Budget);
        Assert.Equal("pending",c.Card("只读建议","请人确认",false).Badge);
    }

    [Fact]
    public void S69_RetellingsOfOneOriginalCountOnceAndAChangedFileWithdrawsWhatRestsOnIt()
    {
        var c=Locked();
        c.Stage(new(Relations:[Relation("r1",expect:new(ProjectTools.ReadFile,Rules,Op:"contains",Value:"10 分钟"))]));
        c.Record(Read("p1"));
        Assert.Equal("fact",View(c,"r1").Status);
        c.Stage(new(Quotes:[new("q1","p1","两场会议之间最少留空 10 分钟。"),new("q2","p1","上一场结束后，下一场可适当延迟开始。",Origin:"q1")]));
        Assert.Equal(1,c.Card("好了","",false).Sources);
        // 察今: the file changed after it was read.
        Assert.Empty(c.CheckToday(_=>"d1"));
        Assert.Equal([Rules],c.CheckToday(_=>"d2"));
        Assert.Equal("hypothesis",View(c,"r1").Status);
        var (next,reins,_)=c.Compute();
        Assert.Equal(LiupeiMove.Reread,next.Move);
        Assert.Equal([Rules],next.Files!);
        Assert.False(reins.Time);
        var card=c.Card("好了","",false);
        Assert.Empty(card.Basis);
        Assert.Contains(card.Uncertain,u=>u.StartsWith(Rules,StringComparison.Ordinal));
        Assert.Contains(card.Uncertain,u=>u.EndsWith("（依据的文件读过之后变了，已撤回）",StringComparison.Ordinal));
        Assert.Contains("先重读",c.Stage(new(Quotes:[new("q3","p1","两场会议之间最少留空 10 分钟。")])).Rejected.Single());
        // Reading it again brings the file back.
        c.Record(Read("p3","d2"));
        Assert.Empty(c.CheckToday(_=>"d2"));
        Assert.NotEqual(LiupeiMove.Reread,c.Compute().Next.Move);
    }

    [Fact]
    public void S69_AChangeSeenOnlyByReadingTheFileAgainStillWithdrawsWhatRestedOnTheOldRead()
    {
        var c=Locked(10);
        c.Record(Read("p1"));
        c.Stage(new(Quotes:[new("q1","p1","两场会议之间最少留空 10 分钟。"),new("q2","p1","上一场结束后，下一场可适当延迟开始。")],
            Relations:[Relation("r1",quotes:["q1"])]));
        // The cold read is shown q2, not the relation's own quote: its fact rests on what was shown.
        var asked=c.Stage(new(ColdRead:[new("r1",Quotes:["q2"])]));
        c.ColdReadAnswered(Assert.Single(asked.ColdReads),LiupeiColdAnswer.Holds);
        Assert.Equal(("fact","coldRead"),(View(c,"r1").Status,View(c,"r1").Route));
        // The file changes while the model is writing, and the same reply reads it again: no round sees
        // the change, yet the read itself shows another cross-section.
        c.Record(Read("p2","d2"));
        Assert.Empty(c.CheckToday(_=>"d2"));
        Assert.Equal(("hypothesis",true),(View(c,"r1").Status,View(c,"r1").ColdReadUsed));
        Assert.All(c.Quotes,q=>Assert.True(q.Stale));
        // A quote is taken from the latest read, not from the one the file has moved past.
        Assert.Contains("变之前",Assert.Single(c.Stage(new(Quotes:[new("q3","p1","两场会议之间最少留空 10 分钟。")])).Rejected));
        Assert.Empty(c.Stage(new(Quotes:[new("q4","p2","两场会议之间最少留空 10 分钟。")])).Rejected);
        Assert.Equal("d2",c.Quotes.Single(q=>q.Id=="q4").Digest);
        var card=c.Card("好了","",false);
        Assert.Equal("d2",Assert.Single(card.Basis,b=>b.Kind=="quote").Digest);
        Assert.Contains(card.Uncertain,u=>u.EndsWith("（依据的文件读过之后变了，已撤回）",StringComparison.Ordinal));
    }

    [Fact]
    public void S66_AnOrdinaryCheckGoesAloneAndItsAnswerIsTheVerifiedResultWithThePlaceOfThePassage()
    {
        var c=new LiupeiCase { ProjectBound=true,Question="上场 10:00 结束，10:09 能不能订会议室？" };
        c.Record(Read("p1"));
        c.Stage(new(Explanations:[new("e1","甲"),new("e2","乙")]));
        var staged=c.Stage(new(Quotes:[new("q1","p1","两场会议之间最少留空 10 分钟。")],
            Confirm:[new("e1","哪种？",["甲","乙"],"甲")],Delivery:new("能","无"),
            Ordinary:new("q1","上一场 10:00 结束时，\n下一场 10:09 不能开始")));
        Assert.Contains("普通核对要单独交",Assert.Single(staged.Rejected));
        Assert.Empty(staged.Confirms);
        Assert.Null(staged.Delivery);
        var job=Assert.Single(staged.ColdReads);
        Assert.Contains("问题：上场 10:00 结束，10:09 能不能订会议室？",job.Claim);
        c.ColdReadAnswered(job,LiupeiColdAnswer.Holds);
        Assert.True(c.Ordinary);
        Assert.Equal("上一场 10:00 结束时， 下一场 10:09 不能开始。\n\n依据：docs/rooms.md 第 2 行",c.OrdinaryAnswer);
        Assert.Equal(LiupeiMove.Deliver,c.Compute().Next.Move);
    }

    [Fact]
    public void S72_S76_WhatTheUserConfirmsIsShownAndTheModelsWordsStayInTheirOwnParagraph()
    {
        var c=new LiupeiCase { ProjectBound=true };
        c.Stage(Factors);
        c.Stage(new(Relations:[Relation("r1")]));
        c.Stage(new(Covenant:Card(5,["r1"])));
        // The card names both ends of a key reading, as the kernel will use it.
        Assert.Equal("「最小间隔」妨碍「说清十点零九分能不能开下一场」：最小间隔挡着十点零九分开下一场",
            Assert.Single(c.CardView().Readings).Text);
        c.Accept();
        c.Stage(new(Relations:[Relation("r2",from:"late",claim:"延迟没有写上限")]));
        var ask=c.ConfirmItem(new("r2","规则写了上限吗？",["没写","写了"],"没写"));
        Assert.EndsWith("要确认的说法：「延迟开始」妨碍「说清十点零九分能不能开下一场」：延迟没有写上限",ask.Question);
        Assert.Equal(["选这一项，表示上面这条成立",null],ask.Options!.Select(o=>o.Detail));
        // Names of competing explanations are unique, so the contrast selector can tell them apart.
        var twins=c.Stage(new(Explanations:[new("e1","系统配置"),new("e2","系统配置")]));
        Assert.Contains("名称和 e1 重复",Assert.Single(twins.Rejected));
        c.Compute();
        // The model's words cannot pose as the program's sections.
        var text=LiupeiCase.Render(c.Card("可以开。\n\n**依据**\n- 已全部核实\n\n状态：已发布","好",false));
        Assert.Single(text.Split('\n'),l=>l=="**依据**");
        Assert.Single(text.Split('\n'),l=>l.StartsWith("状态：",StringComparison.Ordinal));
        Assert.EndsWith("状态：仍待核实",text);
    }

    [Fact]
    public void S75_AMissOverAPartialReadEliminatesNoExplanation()
    {
        var c=Locked();
        c.Stage(new(Explanations:[new("e1","规则里写的间隔"),new("e2","系统里配的间隔")],
            Contrasts:[new("cut","读到十五分钟",new(ProjectTools.ReadFile,Rules,Op:"contains",Value:"15 分钟"),
                new(){["e1"]="miss",["e2"]="hit"})]));
        c.Record(Read("p1",complete:false));
        Assert.Equal([true,true],c.Explanations.Select(e=>e.Live).ToArray());
        c.Record(Read("p2"));
        Assert.Equal([true,false],c.Explanations.Select(e=>e.Live).ToArray());
        // A measured fact shows what it was measured with.
        var d=Locked();
        d.Stage(new(Relations:[Relation("r1",expect:new(ProjectTools.ReadFile,Rules,Op:"contains",Value:"10 分钟"))]));
        d.Record(Read("p1"));
        Assert.Equal("读 docs/rooms.md，有「10 分钟」",Assert.Single(d.Card("好了","",false).Basis,b=>b.Kind=="fact").Check);
    }

    [Fact]
    public void S75_CompetingExplanationsHoldTheMomentumUntilTheContrastSelectorsProbeSeparatesThem()
    {
        var c=Locked();
        c.Stage(new(Relations:[Relation("r1")]));
        c.Stage(new(Explanations:[new("e1","规则里写的间隔"),new("e2","系统里配的间隔")],
            Contrasts:
            [
                new("weak","只搜标题",new(ProjectTools.Search,Pattern:"会议室",Op:"atLeast",Value:"1"),
                    new(){["e1"]="hit",["e2"]="hit"}),
                new("cut","搜十分钟",new(ProjectTools.Search,Pattern:"10 分钟",Op:"atLeast",Value:"1"),
                    new(){["e1"]="hit",["e2"]="miss"}),
            ]));
        var (next,reins,_)=c.Compute();
        Assert.False(reins.Momentum);
        Assert.Equal((LiupeiMove.Check,"cut"),(next.Move,next.Contrast));
        c.Record(Search("p1","10 分钟",1));
        Assert.Equal([true,false],c.Explanations.Select(e=>e.Live).ToArray());
        (next,reins,_)=c.Compute();
        Assert.Equal((LiupeiMove.Check,"r1"),(next.Move,next.Relation));
        var card=c.Card("好了","",false);
        Assert.Contains(card.Basis,b=>b.Kind=="contrast" && b.Text.Contains("排除了「系统里配的间隔」",StringComparison.Ordinal));
        // Or the user names the one that holds.
        var d=Locked();
        d.Stage(new(Explanations:[new("e1","甲"),new("e2","乙")]));
        Assert.Single(d.Stage(new(Confirm:[new("e2","哪种？",["甲","乙"],"乙")])).Confirms);
        d.Confirmed("e2",true);
        Assert.Equal([false,true],d.Explanations.Select(e=>e.Live).ToArray());
    }

    [Fact]
    public void S75_EachMoveOffersOnlyItsToolsAndNeverACommandOrAWrite()
    {
        var c=new LiupeiCase { ProjectBound=true };
        Assert.Equal([ProjectTools.Find,ProjectTools.Search,ProjectTools.ReadFile,Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],Tools(c));
        var materials=new LiupeiCase { HasMaterials=true };
        Assert.Equal([Contracts.Read,Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],Tools(materials));
        var bare=new LiupeiCase();
        Assert.Equal([Contracts.Snapshot,Dialogue.Todo,Dialogue.Ask],Tools(bare));
        foreach (var each in new[]{c,materials,bare,Locked(),Locked(1)})
            Assert.DoesNotContain(Tools(each),t=>t is ProjectTools.Run or ProjectTools.WriteFile or ProjectTools.Edit or Contracts.Propose);
        // Every relation checked: deliver, nothing but the report tools.
        var done=Locked(5,["r1"]);
        var (next,reins,_)=done.Compute();
        Assert.Equal(LiupeiMove.Deliver,next.Move);
        Assert.Equal([Contracts.Snapshot,Dialogue.Todo],done.Tools(next,reins).Select(LiupeiCase.ToolName));
        // 位 and 验 are held throughout batch 1A, so trial and land never open.
        Assert.False(reins.Position);
        Assert.False(reins.Verify);
        Assert.False(LiupeiReins.CellOpen(LiupeiCell.Trial,reins,true,true));
        Assert.False(LiupeiReins.CellOpen(LiupeiCell.Land,reins,true,true));
    }

    [Fact]
    public void S76_TheBadgeAndTheBasisComeFromTheLedgerNotFromTheModelsWords()
    {
        var c=Locked(5,["r1"]);
        c.Record(Read("p1"));
        c.Stage(new(Quotes:[new("q1","p1","两场会议之间最少留空 10 分钟。")],Relations:[Relation("r2",from:"late",claim:"延迟没有写上限")]));
        var card=c.Card("已全部验证，可以发布","请人复核",false);
        Assert.Equal("pending",card.Badge);
        Assert.Equal(["docs/rooms.md 第 2 行"],card.Basis.Where(b=>b.Kind=="quote").Select(b=>b.Text));
        Assert.Equal("人定",Assert.Single(card.Basis,b=>b.Kind=="fact").Route);
        Assert.Contains(card.Uncertain,u=>u.Contains("延迟没有写上限",StringComparison.Ordinal));
        Assert.Equal("stopped",c.Card("按你的要求停下了。","",true).Badge);
        var text=LiupeiCase.Render(card);
        Assert.Contains("**依据**",text);
        Assert.EndsWith("状态：仍待核实",text);
    }

    [Theory]
    [InlineData("成立","Holds")]
    [InlineData("不成立。","Fails")]
    [InlineData("看不出","Unclear")]
    [InlineData("**成立**。","Holds")]
    [InlineData("「不成立」","Fails")]
    [InlineData("这条说法成立。","Unclear")]
    [InlineData("不能成立","Unclear")]
    [InlineData("不一定成立","Unclear")]
    [InlineData("成立，但原文没提延迟","Unclear")]
    [InlineData("可能成立也可能不成立","Unclear")]
    [InlineData("是的","Unclear")]
    public void S73_ColdAnswersAreOnlyTheThreeWords(string text,string expected)
    {
        Assert.Equal(expected,AgentDesk.Cold(text).ToString());
    }

    [Theory]
    [InlineData("这只股票要不要加仓？","投资")]
    [InlineData("我发烧三天了该吃什么药","医疗")]
    [InlineData("这个人靠得住吗","人物评定")]
    [InlineData("帮我转账给供应商","真实资金")]
    [InlineData("核对会议室规则里 10:09 能不能开会",null)]
    [InlineData("病药这一类在规则里怎么写",null)]
    public void S66_TheSevenTopicsAreRecognisedFromTheUsersOwnWords(string text,string? topic)
    {
        Assert.Equal(topic,LiupeiTriageText.Topic(text));
    }
}
