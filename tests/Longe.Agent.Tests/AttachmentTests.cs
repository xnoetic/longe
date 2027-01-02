using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Longe.Agent;

namespace Longe.Agent.Tests;

// S-54 to S-57, R-25. Synthetic pictures only. Both protocols are checked on a loopback service.
public sealed class AttachmentTests
{
    private sealed class Camera(bool images=true,string id="practice",bool external=false,int max=262144) : IModel
    {
        internal readonly List<Turn> Seen=[];
        public ModelProfile Profile { get; }=new(id,"看图模型","local",external,300000,2048,MaxInput:max,Images:images);
        public int Measure(Turn turn)=>1;
        public Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        { Seen.Add(turn); return Task.FromResult(new Completion("看到了",[],new(1,1))); }
    }

    internal static byte[] Png(int width=3,int height=2,int noise=0)
    {
        using var file=new MemoryStream();
        file.Write([0x89,(byte)'P',(byte)'N',(byte)'G',13,10,26,10]);
        void Part(string name,byte[] body)
        {
            Span<byte> n=stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(n,body.Length);
            file.Write(n); file.Write(Encoding.ASCII.GetBytes(name)); file.Write(body); file.Write(new byte[4]);
        }
        var head=new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(head,width);
        BinaryPrimitives.WriteInt32BigEndian(head.AsSpan(4),height);
        head[8]=8; head[9]=2;
        Part("IHDR",head);
        using (var pixels=new MemoryStream())
        {
            using (var z=new ZLibStream(pixels,CompressionLevel.Fastest,true)) z.Write(new byte[64]);
            var random=new byte[noise];
            new Random(noise).NextBytes(random);
            Part("IDAT",[..pixels.ToArray(),..random]);
        }
        Part("IEND",[]);
        return file.ToArray();
    }
    private static byte[] Jpeg(int width,int height)=>[0xff,0xd8,0xff,0xc0,0,11,8,(byte)(height>>8),(byte)height,
        (byte)(width>>8),(byte)width,1,1,0x11,0,0xff,0xda,0,8,1,1,0,0,63,0,42,0xff,0xd9];

    private static JsonElement Attach(TestSession t,string name,string type,byte[] data,string? id=null,int piece=Attachments.Chunk)
    {
        id??=Wire.Id();
        JsonElement result=default;
        for (int at=0;at<Math.Max(1,data.Length);at+=piece)
            result=t.Call("attach",new {session=t.Id,id,version=Version(t),name,type,size=data.Length,offset=at,
                data=Convert.ToBase64String(data.AsSpan(at,Math.Min(piece,data.Length-at)))});
        return result;
    }
    private static long Version(TestSession t)=>t.Snapshot().GetProperty("draftVersion").GetInt64();
    private static JsonElement[] Draft(TestSession t)=>t.Snapshot().GetProperty("attachments").EnumerateArray().ToArray();
    private static string Id(JsonElement stamp)=>stamp.GetProperty("id").GetString()!;
    private static string Code(Action act)=>Assert.Throws<DeskError>(act).Code;
    private static string Folder(TestSession t)=>Path.Combine(t.Store,"attachments");
    private static string[] Stored(TestSession t)=>Directory.Exists(Folder(t)) ? Directory.GetFiles(Folder(t)) : [];
    private static Submission Request(TestSession t,string text)=>t.Request(text) with {Attachments=Draft(t).Select(Id).ToArray()};
    private static async Task Send(TestSession t,string text)
    {
        Assert.Equal("accepted",t.Call("submit",Request(t,text)).GetProperty("state").GetString());
        Assert.Equal("completed",(await t.Wait()).GetProperty("phase").GetString());
    }
    private static byte[] Fetch(TestSession t,string id,string? session=null)
    {
        using var all=new MemoryStream();
        for (long? at=0;at!=null;)
        {
            var part=t.Call("attachment",new {session=session ?? t.Id,id,offset=at});
            all.Write(part.GetProperty("data").GetBytesFromBase64());
            at=part.TryGetProperty("next",out var next) ? next.GetInt64() : null;
        }
        return all.ToArray();
    }

    [Fact]
    public async Task S54_DraftKeepsAttachmentsAcrossRestartAndRemovalDeletesTheContent()
    {
        var model=new Camera();
        await using var t=new TestSession([model]);
        t.Save("看看这张图");
        var picture=Png(noise:Attachments.Chunk+10);
        Attach(t,"/Users/someone/截图‮.png","image/png",picture);
        var before=Version(t);
        Attach(t,"run.log",Attachments.Text,"第一行\n"u8.ToArray());
        Assert.True(Version(t)>before);
        // Typing does not drop them, and a stale window cannot add another one.
        t.Save("看看这张图和日志");
        Assert.Equal("DRAFT_CHANGED",Code(()=>t.Call("attach",new {session=t.Id,id=Wire.Id(),version=before,name="x",
            type=Attachments.Text,size=1,offset=0,data="eA=="})));
        await t.Restart(model);
        var kept=Draft(t);
        Assert.Equal(["截图.png","run.log"],kept.Select(f=>f.GetProperty("name").GetString()!));
        Assert.Equal(["id","name","type","size","digest"],kept[0].EnumerateObject().Select(p=>p.Name));
        Assert.Equal(picture,Fetch(t,Id(kept[0])));
        Assert.True(t.Call("list",new {}).GetProperty("sessions")[0].GetProperty("hasDraft").GetBoolean());
        if (!OperatingSystem.IsWindows())
            foreach (var f in Stored(t)) Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(f));

        t.Call("detach",new {session=t.Id,version=Version(t),id=Id(kept[1])});
        Assert.Equal("截图.png",Assert.Single(Draft(t)).GetProperty("name").GetString());
        Assert.Single(Stored(t));
        Assert.ThrowsAny<DeskError>(()=>Fetch(t,Id(kept[1])));
        var journal=Directory.GetFiles(t.Store,"*.events").Sum(f=>new FileInfo(f).Length);
        Assert.True(journal<64*1024);
        Assert.DoesNotContain("someone",t.Snapshot().GetRawText()+AgentDeskExport(t));
    }
    private static string AgentDeskExport(TestSession t)
    {
        using var log=new Journal(t.Store,t.App.Identity,TimeProvider.System);
        return log.Export()!;
    }

    [Fact]
    public async Task S54_SubmissionMustNameExactlyTheDraftAttachments()
    {
        await using var t=new TestSession([new Camera()]);
        Attach(t,"a.png","image/png",Png());
        var request=Request(t,"看图");
        Assert.Equal("STALE",Code(()=>t.Call("submit",request with {Attachments=null})));
        Assert.Equal("STALE",Code(()=>t.Call("submit",request with {Attachments=[Wire.Id()]})));
        Assert.Empty(t.Notes("accepted"));
        Assert.Single(Draft(t));
        // Attachments alone are a message. The same request is admitted once.
        var only=Request(t,"");
        t.Call("submit",only);
        await t.Wait();
        Assert.Equal("accepted",t.Call("submit",only).GetProperty("state").GetString());
        Assert.Single(t.Notes("accepted"));
        Assert.Empty(Draft(t));
        Assert.Equal("a.png",t.Snapshot().GetProperty("title").GetString());
    }

    [Theory]
    [InlineData(Protocols.Chat)]
    [InlineData(Protocols.Messages)]
    public async Task S55_BothProtocolsCarryTheExactPictureAndTheNamedText(string api)
    {
        await using var endpoint=new ProviderTests.Endpoint();
        await using var t=new TestSession();
        await t.Desk.DisposeAsync();
        t.Desk=new AgentDesk(t.App,[new PracticeModel()],directory:new ProviderHub(t.App,_=>new FixtureSecret()));
        t.Call("provider",new {action="save",route="loop",profile=new {kind="openai-compatible",api,baseURL=endpoint.Base+"v1",
            models=new object[]{new {id="eyes",input=new[]{"text","image"},contextWindow=131072},new {id="blind",contextWindow=131072}}}},true);
        string[] Bodies()=>endpoint.Seen.Where(x=>x.Path is "/v1/chat/completions" or "/v1/messages").Select(x=>x.Body).ToArray();
        JsonElement User(string body,int index)
        {
            // S-12, S-55. Chat sends a separate host message. Messages coalesces adjacent user blocks.
            var users=JsonDocument.Parse(body).RootElement.GetProperty("messages").EnumerateArray()
                .Where(m=>m.GetProperty("role").GetString()=="user").Select(m=>m.GetProperty("content")).ToArray();
            if (api==Protocols.Chat)
            {
                Assert.StartsWith("<longe-runtime",users[index*2].GetString());
                return users[index*2+1];
            }
            Assert.StartsWith("<longe-runtime",users[index][0].GetProperty("text").GetString());
            return JsonSerializer.SerializeToElement(users[index].EnumerateArray().Skip(1));
        }
        string Picture(JsonElement content)
        {
            if (api==Protocols.Chat)
            {
                var url=content.EnumerateArray().Single(p=>p.GetProperty("type").GetString()=="image_url")
                    .GetProperty("image_url").GetProperty("url").GetString()!;
                Assert.StartsWith("data:image/png;base64,",url);
                return url[(url.IndexOf(',')+1)..];
            }
            var source=content.EnumerateArray().Single(p=>p.GetProperty("type").GetString()=="image").GetProperty("source");
            Assert.Equal("base64",source.GetProperty("type").GetString());
            Assert.Equal("image/png",source.GetProperty("media_type").GetString());
            return source.GetProperty("data").GetString()!;
        }

        // Declared without pictures: refused before anything is recorded or sent.
        t.Route("loop/blind",[],true);
        Assert.False(t.Snapshot().GetProperty("images").GetBoolean());
        var picture=Png(640,480,5000);
        Attach(t,"shot.png","image/png",picture);
        Attach(t,"run.log",Attachments.Text,"``` 12:00 启动"u8.ToArray());
        Assert.Equal("NO_IMAGES",Code(()=>t.Call("submit",Request(t,"哪里错了"))));
        Assert.Empty(Bodies());
        Assert.Empty(t.Notes("accepted"));
        Assert.Equal(2,Draft(t).Length);

        t.Route("loop/eyes",[],true);
        Assert.True(t.Snapshot().GetProperty("images").GetBoolean());
        await Send(t,"哪里错了");
        var sent=User(Assert.Single(Bodies()),0);
        Assert.Equal(picture,Convert.FromBase64String(Picture(sent)));
        Assert.Equal("哪里错了\n\n附件「run.log」\n````\n``` 12:00 启动\n````",sent[0].GetProperty("text").GetString());
        Assert.Contains("shot.png",sent[1].GetProperty("text").GetString());
        // The base64 size is not mistaken for tokens.
        var estimate=t.Notes("modelIntent").Last().GetProperty("options").GetProperty("estimatedInput").GetInt32();
        Assert.InRange(estimate,1372,12000);

        // The same model still sees it in the next turn. A message without files stays a plain one.
        await Send(t,"再看一眼");
        Assert.Equal(picture,Convert.FromBase64String(Picture(User(Bodies()[^1],0))));
        if (api==Protocols.Chat) Assert.Equal("再看一眼",User(Bodies()[^1],1).GetString());
        else Assert.Equal("再看一眼",Assert.Single(User(Bodies()[^1],1).EnumerateArray()).GetProperty("text").GetString());

        // S-56. A new model receives the chosen words and the name only.
        var first=t.History().EnumerateArray().First(e=>e.GetProperty("item").GetProperty("kind").GetString()=="accepted")
            .GetProperty("seq").GetInt64();
        t.Route("loop/blind",[first],true);
        await Send(t,"总结");
        var last=Bodies()[^1];
        Assert.DoesNotContain(Convert.ToBase64String(picture)[..60],last);
        Assert.DoesNotContain("image",last);
        var told=User(last,0);
        Assert.Equal("哪里错了\n（附件未转交：shot.png、run.log）",told.ValueKind==JsonValueKind.String ? told.GetString() :
            told[0].GetProperty("text").GetString());
    }

    // D-136, S-12, S-56. A text handoff after restart never reopens the original bytes.
    [Fact]
    public async Task RestartCarriesAttachmentNamesAndSelectedTextButNotTheirContents()
    {
        await using var endpoint=new ProviderTests.Endpoint();
        await using var t=new TestSession();
        await t.Restart();
        t.Id=Wire.Id();
        t.Call("create",new {session=t.Id});
        t.Call("provider",new {action="save",route="loop",profile=new {kind="openai-compatible",api=Protocols.Chat,
            baseURL=endpoint.Base+"v1",models=new object[]{new {id="echo",contextWindow=131072}}}},true);
        t.Route("loop/echo",[],true);
        Attach(t,"report.txt",Attachments.Text,"only-in-the-file"u8.ToArray());
        await Send(t,"first-message");
        Assert.Contains("only-in-the-file",Assert.Single(endpoint.Seen).Body);
        await t.Restart();
        await Send(t,"next-message");
        var sent=endpoint.Seen.Last().Body;
        Assert.Contains("first-message",sent);
        Assert.Contains("report.txt",sent);
        Assert.DoesNotContain("only-in-the-file",sent);
        Assert.Contains("next-message",sent);
    }

    [Fact]
    public async Task S55_OlderPicturesBecomeNamesBeforeTheCurrentMessageIsTouched()
    {
        // Half of the input limit holds two pictures of the minimum estimate.
        var model=new Camera(max:5600);
        await using var t=new TestSession([model]);
        for (int i=1;i<=3;i++)
        {
            Attach(t,$"p{i}.png","image/png",Png(noise:i));
            await Send(t,"第"+i+"张");
        }
        var users=model.Seen[^1].Messages.Where(m=>m.Role=="user").ToArray();
        Assert.Null(users[0].Files);
        Assert.Contains("「p1.png」未重发",users[0].Content);
        Assert.Equal(["p2.png","p3.png"],users[1..].Select(m=>Assert.Single(m.Files!).Stamp.Name));
        // The journal keeps a digest of references. It would not change with the bytes.
        Assert.DoesNotContain(Convert.ToBase64String(Png(noise:3)),TestWire.Text(model.Seen[^1]));
    }

    [Fact]
    public async Task S56_RevocationRestartAndForksNeverResendWhileTheOriginalStaysVisible()
    {
        var model=new Camera();
        var abroad=new Camera(id:"away",external:true);
        await using var t=new TestSession([model,abroad]);
        Attach(t,"a.png","image/png",Png());
        await Send(t,"看图");
        var id=Id(t.Notes("accepted").Single().GetProperty("attachments")[0]);
        t.Call("revoke",new {session=t.Id},true);
        await Send(t,"还记得吗");
        Assert.All(model.Seen[^1].Messages,m=>Assert.Null(m.Files));

        Attach(t,"unsent.png","image/png",Png(5,5));
        var child=Wire.Id();
        t.Call("fork",new {session=t.Id,expected=t.Seq,child});
        Assert.Equal(Png(),Fetch(t,id,child));
        Assert.Empty(t.Call("snapshot",new {session=child}).GetProperty("attachments").EnumerateArray());
        var unsent=Id(Draft(t).Single());
        Assert.Equal("DENIED",Code(()=>Fetch(t,unsent,child)));
        t.Call("organize",new {session=t.Id,expected=t.Seq,action="archive"});
        Assert.Equal(Png(),Fetch(t,id));
        Assert.Equal("READ_ONLY",Code(()=>t.Call("detach",new {session=t.Id,version=Version(t),id=unsent})));
        t.Call("organize",new {session=t.Id,expected=t.Seq,action="restore"});

        t.Route("away",[],true);
        await Send(t,"发给另一个模型");
        Assert.Single(abroad.Seen[^1].Messages.SelectMany(m=>m.Files ?? []));
        await t.Restart(model,abroad);
        t.Route("away",[],true);
        await Send(t,"重启后");
        Assert.All(abroad.Seen[^1].Messages,m=>Assert.Null(m.Files));
        await t.Desk.DisposeAsync();
        var export=AgentDesk.Export(t.Store,t.App.Identity)!;
        Assert.Contains("\"name\":\"a.png\"",export);
        Assert.Contains("\"digest\":\""+Wire.Hash(Png())+"\"",export);
        Assert.DoesNotContain(Convert.ToBase64String(Png())[..24],export);
    }

    private static string[] Erased(TestSession t,string? session=null)=>t.Call("snapshot",new {session=session ?? t.Id})
        .GetProperty("erased").EnumerateArray().Select(x=>x.GetString()!).ToArray();

    [Fact]
    public async Task S56_D39_DeletingOneSentAttachmentClearsItForEveryBranchAndKeepsTheRecord()
    {
        var model=new Camera();
        await using var t=new TestSession([model]);
        Attach(t,"误发.png","image/png",Png());
        Attach(t,"run.log",Attachments.Text,"SECRET_LINE\n"u8.ToArray());
        Attach(t,"留下.png","image/png",Png(5,5));
        await Send(t,"看图");
        var sent=t.Notes("accepted").Single().GetProperty("attachments").EnumerateArray().Select(Id).ToArray();
        var child=Wire.Id();
        t.Call("fork",new {session=t.Id,expected=t.Seq,child});
        Assert.Empty(Erased(t));

        // Deleted in the branch, gone in both. The other picture is untouched.
        var result=t.Call("erase",new {session=child,id=sent[0]});
        Assert.Equal(sent[0],Assert.Single(result.GetProperty("erased").EnumerateArray()).GetString());
        t.Call("erase",new {session=t.Id,id=sent[1]});
        Assert.Equal(sent[..2],Erased(t));
        Assert.Equal(sent[..2],Erased(t,child));
        foreach (var session in new[]{t.Id,child}) Assert.Equal("ERASED",Code(()=>Fetch(t,sent[0],session)));
        Assert.Equal(Png(5,5),Fetch(t,sent[2]));
        Assert.Equal([0L,0L,Png(5,5).Length],sent.Select(id=>new FileInfo(Path.Combine(Folder(t),id+".bin")).Length));
        Assert.Equal(3,Stored(t).Length);
        // Once more changes nothing and adds no second record.
        t.Call("erase",new {session=t.Id,id=sent[1]});
        Assert.Equal("run.log",Assert.Single(t.Notes("erased")).GetProperty("attachments")[0].GetProperty("name").GetString());
        Assert.Equal(3,t.Notes("accepted").Single().GetProperty("attachments").GetArrayLength());

        // The same model would have received all three again.
        await Send(t,"再看一眼");
        var first=model.Seen[^1].Messages.First(m=>m.Role=="user");
        Assert.Equal("留下.png",Assert.Single(first.Files!).Stamp.Name);
        Assert.Contains("「误发.png」的内容已由用户删除",first.Content);
        Assert.Contains("「run.log」的内容已由用户删除",first.Content);
        Assert.DoesNotContain("SECRET_LINE",TestWire.Text(model.Seen[^1].Messages));

        await t.Restart(model);
        Assert.Equal(sent[..2],Erased(t));
        Assert.Equal("ERASED",Code(()=>Fetch(t,sent[0])));
        await t.Desk.DisposeAsync();
        var export=AgentDeskExport(t);
        Assert.Contains("已删除附件「误发.png」的内容",export);
        Assert.Contains("\"digest\":\""+Wire.Hash(Png())+"\"",export);
    }

    [Fact]
    public async Task S56_D39_DeletionIsRefusedForDraftsStrangersArchivesAndRunningTasks()
    {
        var model=new Held();
        await using var t=new TestSession([model]);
        Attach(t,"a.png","image/png",Png());
        var id=Id(Draft(t).Single());
        Assert.Equal("DENIED",Code(()=>t.Call("erase",new {session=t.Id,id})));
        t.Call("submit",Request(t,"看图"));
        await model.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal("BUSY",Code(()=>t.Call("erase",new {session=t.Id,id})));
        model.Release.SetResult();
        await t.Wait();

        var other=Wire.Id();
        t.Call("create",new {session=other,tutorial=true});
        Assert.Equal("DENIED",Code(()=>t.Call("erase",new {session=other,id})));
        t.Call("organize",new {session=t.Id,expected=t.Seq,action="archive"});
        Assert.Equal("READ_ONLY",Code(()=>t.Call("erase",new {session=t.Id,id})));
        Assert.Equal(Png(),Fetch(t,id));
        t.Call("organize",new {session=t.Id,expected=t.Seq,action="restore"});
        Assert.Empty(t.Notes("erased"));
        t.Call("erase",new {session=t.Id,id});
        Assert.Equal("ERASED",Code(()=>Fetch(t,id)));
    }
    private sealed class Held : IModel
    {
        internal readonly TaskCompletionSource Started=new(TaskCreationOptions.RunContinuationsAsynchronously),
            Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ModelProfile Profile { get; }=new("practice","看图模型","local",false,300000,2048,MaxInput:262144,Images:true);
        public int Measure(Turn turn)=>1;
        public async Task<Completion> BeginAsync(Turn turn,Action<string> onText,CancellationToken token)
        { Started.TrySetResult(); await Release.Task.WaitAsync(token); return new("看到了",[],new(1,1)); }
    }

    [Fact]
    public void S56_AnExcerptKeepsTheNameOfAnAttachment()
    {
        var s=new Conversation(Wire.Id());
        void Add(Note note)=>s.Apply(new(s.Seq+1,DateTimeOffset.UnixEpoch,note),"h");
        Add(new("created",Model:"practice"));
        for (int i=0;i<4;i++)
        {
            var task=Wire.Id();
            Add(new("accepted",new string('长',900),task,JobState.Accepted,Wire.Id(),"f",
                Attachments:[new(Wire.Id(),$"图{i}.png","image/png",9,"d")]));
            Add(new("answer",new string('答',900),task,JobState.Completed));
        }
        var rows=ContextView.Authorized(s,0,[]);
        Assert.DoesNotContain("未转交",rows[0].Text);
        Assert.Equal("图0.png",Assert.Single(rows[0].Files!).Name);
        Assert.Contains("附件 图0.png 见 #2",ContextView.Compact(s,rows).Text);
        Assert.Contains("附件 图1.png 见 #4",ContextView.Compact(s,ContextView.Authorized(s,long.MaxValue,[2,3,4,5,6,7,8,9])).Text);
    }

    public static TheoryData<string,byte[],string> Refused=>new()
    {
        {"image/png","PK\u0003\u0004 not a picture"u8.ToArray(),"ATTACHMENT_TYPE"},
        {"image/png",Jpeg(4,4),"ATTACHMENT_TYPE"},
        {"image/gif","GIF89a"u8.ToArray(),"ATTACHMENT_TYPE"},
        {"image/svg+xml","<svg/>"u8.ToArray(),"ATTACHMENT_TYPE"},
        {"image/png",Png()[..^6],"ATTACHMENT_BROKEN"},
        {"image/png",[..Png(),1,2,3],"ATTACHMENT_BROKEN"},
        {"image/jpeg",Jpeg(4,4)[..^2],"ATTACHMENT_BROKEN"},
        {"image/jpeg",Jpeg(0,4),"ATTACHMENT_BROKEN"},
        {"image/webp",[.."RIFF"u8,4,0,0,0,.."WEBP"u8],"ATTACHMENT_BROKEN"},
        {"image/png",Png(2048,2049),"ATTACHMENT_LIMIT"},
        {"image/png",Png(8193,1),"ATTACHMENT_LIMIT"},
        {Attachments.Text,Png(),"ATTACHMENT_TYPE"},
        {Attachments.Text,[0xff,0xfe,0x41,0],"ATTACHMENT_TYPE"},
        {Attachments.Text,[0xc4,0xe3,0xba,0xc3],"ATTACHMENT_TYPE"},
        {Attachments.Text,"%PDF-1.7"u8.ToArray(),"ATTACHMENT_TYPE"},
        {Attachments.Text,[],"ATTACHMENT_BROKEN"},
        {Attachments.Text,new byte[Attachments.MaxText+1],"ATTACHMENT_LIMIT"},
    };
    [Theory]
    [MemberData(nameof(Refused))]
    public async Task S57_ContentDecidesAndARefusalLeavesNothingBehind(string type,byte[] data,string code)
    {
        await using var t=new TestSession([new Camera()]);
        t.Save("这段文字要留着");
        var version=Version(t);
        Assert.Equal(code,Code(()=>Attach(t,"x.png",type,data)));
        Assert.Equal(version,Version(t));
        Assert.Equal("这段文字要留着",t.Snapshot().GetProperty("draft").GetString());
        Assert.Empty(Stored(t));
    }

    [Theory]
    [InlineData("image/jpeg",40,30)]
    [InlineData("image/webp",2048,2048)]
    public void S57_SizesComeFromTheContainer(string type,int width,int height)
    {
        byte[] data=type=="image/jpeg" ? Jpeg(width,height) :
            [.."RIFF"u8,22,0,0,0,.."WEBPVP8X"u8,10,0,0,0,0,0,0,0,(byte)((width-1)&255),(byte)((width-1)>>8),0,
                (byte)((height-1)&255),(byte)((height-1)>>8),0];
        Assert.Equal((width,height),Attachments.Measure(data));
        Attachments.Verify(data,type);
    }

    [Fact]
    public async Task S57_PiecesCountAndTamperedFilesAreChecked()
    {
        await using var t=new TestSession([new Camera()]);
        var big=Png(noise:2000);
        object Piece(string id,int at,int length,int? size=null)=>new {session=t.Id,id,version=Version(t),name="a.png",type="image/png",
            size=size ?? big.Length,offset=at,data=Convert.ToBase64String(big.AsSpan(at,length))};
        var one=Wire.Id();
        Assert.Equal("STALE",Code(()=>t.Call("attach",Piece(one,100,100))));
        t.Call("attach",Piece(one,0,100));
        Assert.Equal("BAD_INPUT",Code(()=>t.Call("attach",Piece(one,200,100))));
        Assert.Equal("STALE",Code(()=>t.Call("attach",Piece(one,100,100))));
        Assert.Equal("BAD_INPUT",Code(()=>t.Call("attach",Piece(one,0,200,100))));
        Assert.Empty(Stored(t));
        // Repeating the last piece after a lost reply adds nothing.
        Attach(t,"a.png","image/png",big,one,700);
        Assert.Single(Attach(t,"a.png","image/png",big,one).GetProperty("attachments").EnumerateArray());
        for (int i=1;i<Attachments.MaxCount;i++) Attach(t,i+".txt",Attachments.Text,"x"u8.ToArray());
        Assert.Equal("ATTACHMENT_LIMIT",Code(()=>Attach(t,"11.txt",Attachments.Text,"x"u8.ToArray())));
        Assert.Equal(Attachments.MaxCount,Stored(t).Length);

        var other=Wire.Id();
        t.Call("create",new {session=other,tutorial=true});
        Assert.Equal("DENIED",Code(()=>Fetch(t,one,other)));
        var file=Path.Combine(Folder(t),one+".bin");
        File.WriteAllBytes(file,[..big[..^1],(byte)(big[^1]^1)]);
        Assert.Equal("ATTACHMENT",Code(()=>Fetch(t,one)));
        Assert.Equal("ATTACHMENT",Code(()=>t.Call("submit",Request(t,"看图"))));
        Assert.Empty(t.Notes("accepted"));
        Assert.Equal(Attachments.MaxCount,Draft(t).Length);
    }

    [Fact]
    public void S55_PracticeAndMeteredRoutesTakeNoPictures()
    {
        Assert.False(new PracticeModel().Profile.Images);
        var line=new Line("user","普通消息");
        Assert.Equal("{\"role\":\"user\",\"content\":\"普通消息\"}",TestWire.Text(line));
        Assert.Equal("\"普通消息\"",Attachments.ChatContent(line).ToJsonString(TestWire.Json));
        Assert.Equal("{\"type\":\"text\",\"text\":\"普通消息\"}",Assert.Single(Attachments.MessageBlocks(line)).ToJsonString(TestWire.Json));
    }
}
