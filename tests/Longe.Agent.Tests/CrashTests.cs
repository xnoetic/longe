using System.Diagnostics;
using Longe.Agent;
using Longe.Agent.CrashFixture;

namespace Longe.Agent.Tests;

public sealed class CrashTests
{
    private static readonly TimeProvider Clock=TimeProvider.System;
    private static void OnlyOnce(string observed)
    {
        if (observed.Length>1) throw new InvalidDataException("Duplicate publication");
    }

    [Theory]
    [InlineData("committed:accepted",null,false)]
    [InlineData("committed:modelIntent",null,false)]
    [InlineData("committed:dispatch",null,false)]
    [InlineData("committed:tool",null,false)]
    [InlineData("committed:toolStarted",null,false)]
    [InlineData("committed:intent","NotExecuted",false)]
    [InlineData("reserved","NotExecuted",false)]
    [InlineData("committed:issuing","Unknown",false)]
    [InlineData("published","Unknown",true)]
    [InlineData("receipt","Published",true)]
    [InlineData("committed:receipt","Published",true)]
    public Task T07_T15_KillOnlySyntheticChildAndRecoverTwice(string phase,string? effect,bool exists)=>
        CheckAsync(phase,effect,exists,0);

    internal static async Task CheckAsync(string phase,string? effect,bool exists,int seed)
    {
        var id=Wire.Id();
        var root=Path.Combine(Path.GetTempPath(),"longe-crash-"+id);
        Directory.CreateDirectory(root);
        try
        {
            var folder=Path.Combine(root,"log");
            string observed=Path.Combine(root,"observed"), output=Path.Combine(root,"result.md");
            Journal Open()=>new(folder,"probe",Clock);
            var start=new ProcessStartInfo("dotnet")
            {
                UseShellExecute=false,RedirectStandardOutput=true,RedirectStandardError=true,
                ArgumentList={"exec","--runtimeconfig",Path.Combine(AppContext.BaseDirectory,"Longe.Agent.Tests.runtimeconfig.json"),
                    typeof(Probe).Assembly.Location,id,phase,seed.ToString()}
            };
            using var child=Process.Start(start)!;
            try
            {
                var line=await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
                Assert.True(line=="paused",line==null ? await child.StandardError.ReadToEndAsync() : line);
                using var other=Open();
                Assert.Throws<DeskError>(()=>other.Own());
                Assert.Single(other.Read(id).Requests);
            }
            finally
            {
                if (!child.HasExited) child.Kill();
                await child.WaitForExitAsync();
            }
            Assert.NotEqual(0,child.ExitCode);
            var service=new DocumentService(Path.Combine(root,"effects"),"probe",Clock);
            long final=0;
            for (var restart=0;restart<2;restart++)
            {
                using var log=Open();
                var s=log.Read(id);
                if (restart==0) Assert.True(s.Busy);
                log.Recover(s);
                service.Reconcile(log,s);
                Assert.Equal(JobState.Interrupted,s.Phase);
                Assert.Equal(effect,s.Document?.State.ToString());
                Assert.Equal(exists,File.Exists(output));
                if (exists) Assert.Equal("verified-"+seed+"\n",File.ReadAllText(output));
                if (effect=="Unknown") Assert.Throws<DeskError>(()=>service.Available(s.Document! with {Id=Wire.Id()}));
                if (phase=="committed:tool")
                    Assert.Contains(s.Events,e=>e.Item.Code=="TOOL_NOT_STARTED");
                if (phase=="committed:toolStarted")
                    Assert.Contains(s.Events,e=>e.Item.Code=="TOOL_OUTCOME_UNKNOWN");
                if (phase=="committed:dispatch") Assert.Contains(s.Events,e=>e.Item.Code=="MODEL_OUTCOME_UNKNOWN");
                if (phase=="committed:modelIntent") Assert.Contains(s.Events,e=>e.Item.Code=="MODEL_NOT_STARTED");
                Assert.Single(s.Requests);
                Assert.Single(s.Events,e=>e.Item.Kind=="interrupt");
                if (restart==0) final=s.Seq;
                else Assert.Equal(final,s.Seq);
            }
            var count=File.Exists(observed)?File.ReadAllText(observed):"";
            OnlyOnce(count);
            Assert.Equal(exists ? "1" : "",count);
            Assert.Throws<InvalidDataException>(()=>OnlyOnce("11"));
        }
        finally { Directory.Delete(root,true); }
    }
}
