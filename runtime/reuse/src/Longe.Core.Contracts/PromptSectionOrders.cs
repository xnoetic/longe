namespace Longe.Core;

/// <summary>
/// 中央 section 位次表的查询名。数值权威只存在于 SystemPrompt 服务实现内，
/// 调用方（含跨包插件）只能通过 <c>ISystemPromptProvider.GetSectionOrder</c> 取值；
/// 外部插件向 <see cref="PromptSection"/> 传任意 int 的能力保持不变。
/// </summary>
public enum PromptSectionOrder
{
    /// <summary>HARNESS_IDENTITY 段落。</summary>
    HarnessIdentity,

    /// <summary>HARNESS_SOURCE 段落。</summary>
    HarnessSource,

    /// <summary>WEB_SURFACE 段落。</summary>
    WebSurface,

    /// <summary>DEPLOYMENT_PERSONA_PREFIX 段落。</summary>
    DeploymentPersonaPrefix,

    /// <summary>DEPLOYMENT_PERSONA_SUFFIX 段落。</summary>
    DeploymentPersonaSuffix,

    /// <summary>PLAN_POLICY 段落。</summary>
    PlanPolicy,

    /// <summary>TEAM_POLICY 段落。</summary>
    TeamPolicy,

    /// <summary>PTC_ONLY 段落。</summary>
    PtcOnly,

    /// <summary>FILE_REFERENCE 段落。</summary>
    FileReference,

    /// <summary>TOOL_BASH 段落。</summary>
    ToolBash,

    /// <summary>TOOL_PWSH 段落。</summary>
    ToolPwsh,

    /// <summary>TOOL_READ 段落。</summary>
    ToolRead,

    /// <summary>TOOL_WRITE 段落。</summary>
    ToolWrite,

    /// <summary>TOOL_EDIT 段落。</summary>
    ToolEdit,

    /// <summary>TOOL_APPLY_PATCH 段落（上游 1350，位于 edit 与 glob 之间）。</summary>
    ToolApplyPatch,

    /// <summary>TOOL_GLOB 段落。</summary>
    ToolGlob,

    /// <summary>TOOL_GREP 段落。</summary>
    ToolGrep,

    /// <summary>TOOL_JOBS 段落。</summary>
    ToolJobs,

    /// <summary>TOOL_PTY 段落。</summary>
    ToolPty,

    /// <summary>TOOL_WEB_SEARCH 段落。</summary>
    ToolWebSearch,

    /// <summary>TOOL_WEB_FETCH 段落。</summary>
    ToolWebFetch,

    /// <summary>TOOL_LSP 段落。</summary>
    ToolLsp,

    /// <summary>TOOL_SESSION_QUERY 段落。</summary>
    ToolSessionQuery,

    /// <summary>TOOL_GOAL 段落。</summary>
    ToolGoal,

    /// <summary>TOOL_SCHEDULE 段落（schedule 工具共享授权指令）。</summary>
    ToolSchedule,

    /// <summary>TOOL_CORDIS 段落。</summary>
    ToolCordis,

    /// <summary>TOOL_WORKFLOW 段落。</summary>
    ToolWorkflow,

    /// <summary>TOOL_RALPH 段落。</summary>
    ToolRalph,

    /// <summary>TOOL_SUBAGENT 段落。</summary>
    ToolSubagent,

    /// <summary>TOOL_REPORT 段落。</summary>
    ToolReport,

    /// <summary>TOOL_COMPUTER_USE 段落。</summary>
    ToolComputerUse,

    /// <summary>MCP_SERVERS 段落。</summary>
    McpServers,

    /// <summary>TOOLS_SDK 段落。</summary>
    ToolsSdk,

    /// <summary>DELIVERABLE_FILE_REFERENCES 段落。</summary>
    DeliverableFileReferences,

    /// <summary>STRUCTURED_OUTPUT 段落。</summary>
    StructuredOutput,
}

/// <summary>
/// runtime-context 位次表的查询名（preset persona 的 runtime-context 段）。
/// 数值权威同样只在 SystemPrompt 服务实现内，经
/// <c>ISystemPromptProvider.GetContextOrder</c> 取值。
/// </summary>
public enum PromptContextOrder
{
    /// <summary>preset persona 的 runtime-context 段。</summary>
    RuntimeContext,

    /// <summary>会话当前工作目录。</summary>
    WorkingDirectory,

    /// <summary>子代理委派深度引导。</summary>
    SubagentDelegation,
}
