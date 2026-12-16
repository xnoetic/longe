using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("Longe.Core.Agent")]
[assembly: InternalsVisibleTo("Longe.Core.AgentLoop")]
[assembly: InternalsVisibleTo("Longe.Core.Session")]
[assembly: InternalsVisibleTo("Longe.Core.Tools")]
[assembly: InternalsVisibleTo("Longe.Core.Tools.Tests")]
[assembly: InternalsVisibleTo("Longe.PtcRuntime.Tests")]
[assembly: InternalsVisibleTo("Longe.Presets.Tests")]
[assembly: InternalsVisibleTo("Longe.Goal.RoundDriver")]
[assembly: InternalsVisibleTo("Longe.Orchestration")]
[assembly: InternalsVisibleTo("Longe.Orchestration.Tests")]
[assembly: InternalsVisibleTo("Longe.Goal.Tests")]
[assembly: InternalsVisibleTo("Longe.Session.Checkpoint.Tests")]
[assembly: InternalsVisibleTo("Longe.Acp.Tests")]
[assembly: InternalsVisibleTo("Longe.Mcp.Tests")]
// OAuth 宿主交互的过期/未作答回归用真实 UserQuestionService + 真实 generation lease。
[assembly: InternalsVisibleTo("Longe.Mcp.OAuth.HostInteraction.Tests")]
[assembly: InternalsVisibleTo("Longe.Jobs.Local.Tests")]
[assembly: InternalsVisibleTo("Longe.JobsDurable.Tests")]
[assembly: InternalsVisibleTo("Longe.JobsDurable.Fixture")]
[assembly: InternalsVisibleTo("Longe.Workflow.Tests")]
[assembly: InternalsVisibleTo("Longe.Schedule.Local")]
[assembly: InternalsVisibleTo("Longe.Schedule.Local.Tests")]

// roster 集成测试构造真实 request authority，避免 fake 工具路径掩盖限制。
[assembly: InternalsVisibleTo("Longe.PluginExtensions.Tests")]
