namespace Longe.Core;

/// <summary>
/// 把 tool 管线的 dispatch 事实与已翻译的异常映射成保守的两轴证据（#1029）。
/// 规则：没有可信终态证据一律 <see cref="InvocationExecutionCertainty.OutcomeUnknown"/>；
/// transport 异常本身绝不证明「未执行」；只有宿主本地在 dispatch 之前拒绝才是
/// <see cref="InvocationExecutionCertainty.DefinitelyNotDispatched"/>；适配器最靠近实际
/// dispatch 处实时观察到的证据优先于缺省映射，但不得用它把已知终态反写成 Unknown。
/// </summary>
public static class ToolInvocationFailureEvidence
{
    /// <summary>
    /// 为一次失败结算证据。
    /// </summary>
    /// <param name="execution">已准备的调用身份（提供 operation id）。</param>
    /// <param name="error">翻译后的失败异常（可为 null，表示管线自身构造的失败）。</param>
    /// <param name="failure">从异常提取的 durable 失败身份（含 <see cref="ToolFailureInfo.Code"/>）。</param>
    /// <param name="wasDispatched">
    /// 该调用是否已越过 dispatch 边界：进入 tools/execute 管线、请求可能已交给远端。
    /// </param>
    /// <param name="canceled">该失败是否为调用方取消。</param>
    /// <returns>可直接写入 durable error 的两轴证据。</returns>
    public static ToolInvocationEvidence Resolve(
        ToolExecution execution,
        Exception? error,
        ToolFailureInfo? failure,
        bool wasDispatched,
        bool canceled = false)
    {
        ArgumentNullException.ThrowIfNull(execution);
        var operationId = execution.CallId;
        // 关联合同（#1029）：适配器证据只在携带同一 operation id 时才被采信——
        // callId 在工具管线下由注册表逐次盖戳、裸库调用每次 GUID，跨调用的证据
        // （另一调用的 Completed/Unknown）借不来也抹不掉本次事实。
        // 身份锚定（#1029）：不硬编码 attempt（适配器合法证据可为 attempt 2/7），
        // 由链上首个 operation 匹配证据锚定本次 attempt 与已知 boundary，外来
        // attempt/boundary 冲突的候选不参与合并。
        if (ToolInvocationEvidences.TryGetEvidence(error, operationId, attempt: null, out var adapterEvidence))
        {
            return adapterEvidence;
        }

        return FromPipeline(operationId, failure?.Code, wasDispatched, canceled);
    }

    /// <summary>
    /// 在没有适配器证据时按 pipeline 事实给出保守缺省映射。公开以便测试与诊断
    /// 对照，不构成第二份账本。
    /// </summary>
    /// <param name="operationId">调用关联 id。</param>
    /// <param name="code">稳定失败码；缺席按未知码处理。</param>
    /// <param name="wasDispatched">调用是否已越过 dispatch 边界。</param>
    /// <param name="canceled">是否为调用方取消。</param>
    /// <param name="cause">可选脱敏因由。</param>
    /// <returns>保守两轴证据。</returns>
    public static ToolInvocationEvidence FromPipeline(
        string operationId,
        string? code,
        bool wasDispatched,
        bool canceled,
        string? cause = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(operationId);
        if (canceled)
        {
            return wasDispatched
                ? Evidence(operationId, InvocationDispatchStage.DispatchedUnknown,
                    InvocationEvidenceSource.CallerCancellation,
                    InvocationExecutionCertainty.OutcomeUnknown,
                    InvocationDeliveryStatus.DeliveryUnknown,
                    InvocationBusinessOutcome.Unknown,
                    InvocationRetryDisposition.CanceledNoAutomaticRetry,
                    cause)
                : Evidence(operationId, InvocationDispatchStage.LocalPrecheck,
                    InvocationEvidenceSource.CallerCancellation,
                    InvocationExecutionCertainty.DefinitelyNotDispatched,
                    InvocationDeliveryStatus.NotDelivered,
                    InvocationBusinessOutcome.Unknown,
                    InvocationRetryDisposition.SafeToRetryNotDispatched,
                    cause);
        }

        if (!wasDispatched)
        {
            // 本地拒绝：尚未交给 transport，安全重试只依赖调用者是否仍需要该调用。
            return Evidence(operationId, InvocationDispatchStage.LocalPrecheck,
                InvocationEvidenceSource.LocalGuard,
                InvocationExecutionCertainty.DefinitelyNotDispatched,
                InvocationDeliveryStatus.NotDelivered,
                InvocationBusinessOutcome.Unknown,
                InvocationRetryDisposition.SafeToRetryNotDispatched,
                cause);
        }

        if (string.Equals(code, ToolFailureCodes.Aborted, StringComparison.Ordinal))
        {
            return Evidence(operationId, InvocationDispatchStage.DispatchedUnknown,
                InvocationEvidenceSource.CallerCancellation,
                InvocationExecutionCertainty.OutcomeUnknown,
                InvocationDeliveryStatus.DeliveryUnknown,
                InvocationBusinessOutcome.Unknown,
                InvocationRetryDisposition.CanceledNoAutomaticRetry,
                cause);
        }

        // 已 dispatch 的普通失败：transport/超时/body 异常都不能证明远端未执行，
        // 缺可信业务终态即 OutcomeUnknown，且不自动重放。
        return Evidence(operationId, InvocationDispatchStage.DispatchedUnknown,
            InvocationEvidenceSource.AdapterObservation,
            InvocationExecutionCertainty.OutcomeUnknown,
            InvocationDeliveryStatus.DeliveryFailed,
            InvocationBusinessOutcome.Unknown,
            InvocationRetryDisposition.ManualVerificationRequired,
            cause);
    }

    /// <summary>把证据写进 durable error 身份；已有证据不覆盖。</summary>
    /// <param name="info">原 durable 失败身份。</param>
    /// <param name="evidence">结算出的证据。</param>
    /// <returns>带证据的失败身份；<paramref name="info"/> 为 null 时返回 null。</returns>
    public static ToolFailureInfo? Attach(ToolFailureInfo? info, ToolInvocationEvidence evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        if (info is null || info.Invocation is not null)
        {
            return info;
        }

        return new ToolFailureInfo(info.Name, info.Code, info.Reason, evidence);
    }

    private static ToolInvocationEvidence Evidence(
        string operationId,
        InvocationDispatchStage stage,
        InvocationEvidenceSource source,
        InvocationExecutionCertainty execution,
        InvocationDeliveryStatus delivery,
        InvocationBusinessOutcome business,
        InvocationRetryDisposition retry,
        string? cause)
        => new(operationId, attempt: 1, stage, source, execution, delivery, business, retry, boundary: null, cause);
}
