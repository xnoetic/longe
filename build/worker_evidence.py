"""A-21 needs the same named cases on both storage providers."""


RACE_CASES = (
    "SessionIntegrityTests.R2_ClientGoneRightAfterTheUserMessageIsStored_LeavesOneMessageOneReceiptAndARunningTurn",
    "SessionIntegrityTests.R2_SnapshotNeverClaimsAnEventItsEntriesDoNotContain",
    "SessionIntegrityTests.R9_RestoreRacingOffboard_NeverRevivesTheAccount",
)


def check_robustness(names):
    for case in RACE_CASES:
        if not any(name.endswith("." + case) for name in names):
            raise ValueError("Missing Worker race test " + case)
    required = {
        "A21_ConfirmedEntrySeqAllowsNextTurnButTheCardHeadIsStale": 2,
        "A21_BuildOfferedTools_OmitsMemoryToolsAndUnifiedGateBlocksByNameBypass": 1,
        "A21_InFlightToolTightening_TrimsOfferedToolsWithoutMutatingFrozenSystemPrompt": 1,
        "A21_MemoryAndInterviewRecheckWhileAwaitingModel": 2,
        "A21_CompactionRefusesStaleGenerationPartitionAndSequenceWithoutPartialWrite": 1,
        "A21_CompactSession_AuthoritativeBackfill_NoForgery_IncognitoForkPartitionAndOffboard": 1,
        "A21_HttpRoutedModelClient_CacheControlFallbackAndR8Redaction": 2,
    }
    for case, count in required.items():
        rows = [name for name in set(names) if name.partition("(")[0].endswith(".M10RobustnessTests." + case)]
        if len(rows) != count:
            raise ValueError(f"Missing Worker safety probe {case}, expected {count} distinct results")


def check_embed(names):
    required = {
        "A-21 / accepted SSE survives a lost HTTP receipt and preserves a newer draft",
        "A-21 / 连发两轮使用已提交的末条记录，不能拿助手气泡或事件游标作序号",
        "A-21 / 并发窗口提交后，旧序号只能核对，不能自动重发",
        "A-21 / 首条消息未能核实新会话，留在原输入框且不提交",
        "A-21 / 等待新建回执时改选会话，迟到结果不能覆盖选择和输入",
        "A-21 / a denied reconnect removes the old transcript and leaves typed text untouched",
        "A-21 / 重连游标过期后拒读快照，撤下旧历史并隔离输入",
        "A-21 / 提交序号冲突后拒读快照，撤下旧历史并隔离输入",
        "A-21 / 提交时会话已不可见，隔离草稿且区分个人模型或配置缺失",
        "A-21 / #235 ThreadStateLedger survives iframe remount, SSE drop, and concurrent stale snapshot without losing or duplicating messages",
    }
    missing = required.difference(names)
    if missing:
        raise ValueError("Missing Worker browser probes " + ", ".join(sorted(missing)))
