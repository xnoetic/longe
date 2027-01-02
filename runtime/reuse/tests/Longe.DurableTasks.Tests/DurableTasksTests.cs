using System.Collections.Concurrent;
using System.Text.Json;
using Cordis;
using Longe.DurableTasks;
using Longe.Storage;
using Longe.Storage.Json;
using LongePlugins.DurableTasks;

namespace Longe.PluginExtensions.Tests;

/// <summary>
/// durable-tasks 插件（#652）进程内集成测试：真实 Context + 真实 JSON 介质后端 +
/// 真实调度器，覆盖创建/认领/推进/等待/子任务/取消/结算/留存/去重/缺失定义/迁移/
/// memo 先写者胜/状态矩阵。跨进程 SIGKILL 用例在 DurableTasksProcessTests。
/// </summary>
public partial class DurableTasksTests
{
    [Fact]
    public async Task Task_runs_phases_and_settles_completed_with_output()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 3 }),
            Producer = "test",
        });
        Assert.Equal(DurableTaskStateKind.Pending, created.State);

        var settled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskStateKind.Terminal, settled.State);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);
        Assert.Equal(3, settled.Output?.GetProperty("ran").GetInt32());
        Assert.True(settled.Revision > created.Revision);
    }

    [Fact]
    public async Task RequestId_dedup_converges_same_payload_and_rejects_conflicting_payload()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var input = JsonSerializer.SerializeToElement(new { steps = 0 });

        // 并发同键同载荷：全部收敛同一记录。
        var creates = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = input,
                RequestId = "r-1",
                Producer = "test",
            }).AsTask()));
        Assert.All(creates, record => Assert.Equal(creates[0].Id, record.Id));
        Assert.Single(await host.Tasks.ListAsync(new DurableTaskFilter { Kind = "counter" }));

        // 同键不同载荷 → task/conflict。
        await Assert.ThrowsAsync<DurableTaskConflictException>(() =>
            host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 1 }),
                RequestId = "r-1",
                Producer = "test",
            }).AsTask());

        // 终态后同键同载荷仍经 tombstone 收敛。
        var settled = await WaitTerminalAsync(host, creates[0].Id);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);
        var again = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = input,
            RequestId = "r-1",
            Producer = "test",
        });
        Assert.Equal(creates[0].Id, again.Id);
    }

    [Fact]
    public async Task RequestId_or_producer_with_unit_separator_is_rejected()
    {
        // DT-007 回归：字段含 \x1f 时在派生键处拒绝——否则两个不同
        // (producer, requestId) 经朴素 join 收敛到同一 record key
        // （错误去重返回他人记录，或对无辜方误报 task/conflict）。
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var input = JsonSerializer.SerializeToElement(new { steps = 0 });

        // 注意：C# \x 转义按变长吞 hex 数字，必须写 \u001f 才是 U+001F。
        await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = input,
                Producer = "p",
                RequestId = "a\u001fb",
            }).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = input,
                Producer = "p\u001fa",
                RequestId = "b",
            }).AsTask());

        // 不含分隔符的正常 requestId 不受影响。
        var ok = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = input,
            Producer = "p",
            RequestId = "a-1",
        });
        Assert.StartsWith("req-", ok.Id);
    }

    [Fact]
    public async Task Waiting_time_wakes_after_declared_wakeAt()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120);
        await host.Registry.RegisterAsync(host.Context, new SleeperDefinition());

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "sleeper",
            Input = JsonSerializer.SerializeToElement(new { ms = 700 }),
            Producer = "test",
        });

        // Check the record that was waiting. The scheduler can wake the task before another read.
        DurableTaskRecord? waiting = null;
        await SpinAsync(async () =>
        {
            waiting = await host.Tasks.GetAsync(created.Id);
            return waiting?.State == DurableTaskStateKind.Waiting;
        });
        Assert.Equal(DurableTaskWaitOn.Time, waiting!.Wait?.On);

        var settled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);
        Assert.True(settled.Output?.GetProperty("slept").GetBoolean());
    }

    [Fact]
    public async Task Abort_before_or_during_run_settles_cancelled_with_cleanup()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120);
        var definition = new CounterDefinition();
        var registration = await host.Registry.RegisterAsync(host.Context, definition);

        // hold 任务始终挂起直到被取消 → abort 无论是 pending 还是 running 裁决都收敛 cancelled。
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 9, hold = true }),
            Producer = "test",
        });
        await host.Tasks.AbortAsync(created.Id, "operator");
        var cancelled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskOutcome.Cancelled, cancelled.Outcome);
        Assert.Equal("operator", cancelled.AbortReason);
        Assert.True(definition.Aborts > 0);

        // 缺代码任务无法创建（create 处拒绝）：吊销唯一定义后新建报 missing-definition。
        await registration.DisposeAsync();
        var missing = await Assert.ThrowsAsync<DurableTaskException>(() =>
            host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
                Producer = "test",
            }).AsTask());
        Assert.Equal(DurableTaskErrorCodes.MissingDefinition, missing.Code);
    }

    [Fact]
    public async Task Migration_recovers_task_created_under_revoked_version()
    {
        using var temp = new TempDir();
        // 慢速 poll：创建后赶在认领前撤销 v1，留一条 v1 pending 记录。
        await using var host = await MountAsync(temp, pollMs: 400);
        var v1 = await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 1, holdMs = 2000 }),
            Producer = "test",
        });
        // v1 认领后阶段内占用 holdMs；DisposeAsync 排空该阶段后移除注册，
        // 后续阶段因 v1 封闭而回 pending——v2 迁移接管。
        await v1.DisposeAsync();
        // v2 带迁移定义：把 v1 checkpoint 升级为 v2 形状（phase "count"→"v2"）。
        await host.Registry.RegisterAsync(host.Context, new MigratingDefinition());
        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);
        Assert.True(settled.Output?.GetProperty("migrated").GetBoolean());
    }

    [Fact]
    public async Task Memo_first_writer_wins_and_is_stable_across_writes()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new MemoDefinition());

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "memo",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        var settled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);
        // memo 第二写读到先写者的值。
        Assert.Equal(1, settled.Output?.GetProperty("memo").GetProperty("v").GetInt32());
        Assert.Equal(1, settled.Memos?["seen"].GetProperty("v").GetInt32());
    }

    [Fact]
    public async Task Advance_without_semantic_progress_settles_faulted_no_progress()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new StuckDefinition());

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "stuck",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        var settled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskOutcome.Faulted, settled.Outcome);
        Assert.Contains("no-progress", settled.Output?.GetProperty("error").GetString());
    }

    [Fact]
    public async Task Uncaught_stage_exception_settles_faulted()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new FaultingDefinition());

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "faulter",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        var settled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskOutcome.Faulted, settled.Outcome);
    }

    [Fact]
    public async Task Registry_revocation_drains_then_blocks_new_stage_admission()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120);
        var registration = await host.Registry.RegisterAsync(
            host.Context, new CounterDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 4 }),
            Producer = "test",
        });
        // 撤销立即封闭新阶段并排空在飞的认领——任务可能完成，但绝不能一直 running。
        await registration.DisposeAsync();
        var settled = await host.Tasks.WaitAsync(created.Id, TimeSpan.FromSeconds(15));
        Assert.True(settled.State is DurableTaskStateKind.Terminal
            or DurableTaskStateKind.Pending);
        // 排空间窗内创建被拒（缺活跃定义）。
        await Assert.ThrowsAsync<DurableTaskException>(() => host.Tasks.CreateAsync(
            new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
                Producer = "test",
            }).AsTask());
    }

    [Fact]
    public async Task Parent_waits_children_then_settles()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        await host.Registry.RegisterAsync(host.Context, new ParentDefinition(host.Tasks));

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "parent",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Completed, settled.Outcome);

        var children = await host.Tasks.ListAsync(new DurableTaskFilter { ParentId = created.Id });
        var child = Assert.Single(children);
        Assert.Equal(DurableTaskOutcome.Completed, child.Outcome);
        Assert.StartsWith("child-", child.Id, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Abort_parent_cascades_and_joins_children()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        await host.Registry.RegisterAsync(host.Context,
            new ParentDefinition(host.Tasks, childSteps: 9, childHold: true));

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "parent",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        await SpinAsync(async () =>
            (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Waiting);
        await host.Tasks.AbortAsync(created.Id, "cancel-parent");

        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);
        var child = Assert.Single(
            await host.Tasks.ListAsync(new DurableTaskFilter { ParentId = created.Id }));
        Assert.Equal(DurableTaskStateKind.Terminal, child.State);
        Assert.Equal(DurableTaskOutcome.Cancelled, child.Outcome);
    }

    [Fact]
    public async Task Startup_reconciliation_finishes_before_scan_enumeration()
    {
        using var temp = new TempDir();
        SnapshotBarrierBackend? backend = null;
        await using var host = await MountAsync(temp, pollMs: 50,
            wrapBackend: inner => backend = new SnapshotBarrierBackend(inner, blockStartup: true));
        try
        {
            await backend!.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
            var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
                Producer = "test",
            });
            await Assert.ThrowsAsync<TimeoutException>(() =>
                backend.SecondEnumeration.Task.WaitAsync(TimeSpan.FromMilliseconds(300)));
            Assert.Equal(DurableTaskStateKind.Pending, (await host.Tasks.GetAsync(created.Id))!.State);
            backend.Release.TrySetResult();
            Assert.Equal(DurableTaskOutcome.Completed, (await WaitTerminalAsync(host, created.Id)).Outcome);
        }
        finally
        {
            backend!.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task Declared_child_that_is_physically_missing_still_faults()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 50);
        await host.Registry.RegisterAsync(host.Context, new MissingChildDefinition());
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "missing-child",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        var settled = await WaitTerminalAsync(host, created.Id);
        Assert.Equal(DurableTaskOutcome.Faulted, settled.Outcome);
        Assert.Equal("task/child-missing", settled.Output?.GetProperty("error").GetString());
    }

    [Theory]
    [InlineData("wait")]
    [InlineData("abort")]
    [InlineData("complete")]
    public async Task Parent_adjudication_reads_children_created_after_scan_key_enumeration(string mode)
    {
        using var temp = new TempDir();
        SnapshotBarrierBackend? backend = null;
        await using var host = await MountAsync(temp, pollMs: 50,
            wrapBackend: inner => backend = new SnapshotBarrierBackend(inner));
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        await host.Registry.RegisterAsync(host.Context, new ParentDefinition(
            host.Tasks,
            childHold: mode == "abort",
            beforeCreate: async () =>
            {
                backend!.Arm();
                await backend.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            },
            completing: mode == "complete"));
        string? childId = null;

        try
        {
            var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "parent",
                Input = JsonSerializer.SerializeToElement(new { }),
                Producer = "test",
            });
            childId = $"child-{created.Id}";
            await backend!.Captured.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await SpinAsync(async () =>
                (await host.Tasks.GetAsync(created.Id))?.State ==
                    (mode == "complete" ? DurableTaskStateKind.Completing : DurableTaskStateKind.Waiting));
            if (mode == "abort")
            {
                await host.Tasks.AbortAsync(created.Id, "cancel-parent");
            }

            backend.Release.TrySetResult();
            var settled = await WaitTerminalAsync(host, created.Id);
            Assert.True(settled.Outcome == (mode == "abort"
                ? DurableTaskOutcome.Cancelled : DurableTaskOutcome.Completed),
                $"outcome={settled.Outcome}, output={settled.Output}");
            var child = Assert.Single(
                await host.Tasks.ListAsync(new DurableTaskFilter { ParentId = created.Id }));
            Assert.Equal(DurableTaskStateKind.Terminal, child.State);
            Assert.Equal(mode == "abort" ? DurableTaskOutcome.Cancelled : DurableTaskOutcome.Completed,
                child.Outcome);
        }
        finally
        {
            backend!.Release.TrySetResult();
            if (childId is not null && await host.Tasks.GetAsync(childId) is not null)
            {
                await host.Tasks.AbortAsync(childId).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    [Fact]
    public async Task Completing_rejects_new_child_registration()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        await host.Registry.RegisterAsync(host.Context, new CompletingParentDefinition(host.Tasks));

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "completing-parent",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        // 进入 completing/terminal 后迟到的新子任务被拒。
        await SpinAsync(async () =>
            (await host.Tasks.GetAsync(created.Id))?.State is DurableTaskStateKind.Completing
                or DurableTaskStateKind.Terminal);
        await Assert.ThrowsAsync<DurableTaskConflictException>(() =>
            host.Tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
                Producer = "test",
                ParentId = created.Id,
            }).AsTask());
    }

    [Fact]
    public async Task Child_create_racing_parent_settle_rolls_back()
    {
        // DT-006 回归：父状态读与子创建无 CAS 关联（TOCTOU）。把子任务 create-only
        // 写卡在后端门前，让父任务在写尚未落盘时先结算终态——修复后 create 落盘
        // 即刻复核父、回收子记录并按冲突拒绝，不留「父已终态仍活跃子任务」孤儿。
        using var temp = new TempDir();
        ChildCreateGateBackend? gate = null;
        await using var host = await MountAsync(temp, pollMs: 40,
            wrapBackend: inner => gate = new ChildCreateGateBackend(inner));
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());

        // 父持 hold 常驻 Running：pre-read 必见 running，结算时机由测试控制。
        var parent = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 0, hold = true }),
            Producer = "test",
        });
        gate!.ParentKeySuffix = "/" + parent.Id;

        // pre-read(running) → 子写落盘 → create 链上的复核读被门卡住 →
        // abort 结算父（读在另一条链上，不被卡）→ 复核读读到 terminal →
        // 回滚子记录并按冲突拒绝（复演 TOCTOU 窗口）。
        ChildCreateGateBackend.CreateFlow.Value = true;
        var create = host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
            Producer = "test",
            TaskId = "child-1",
            ParentId = parent.Id,
        }).AsTask();
        ChildCreateGateBackend.CreateFlow.Value = false;

        await gate.ChildCommitted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // 若 create 先完成则是旧缺陷路径（无 post-verify）——继续断言失败。
        var blocked = await Task.WhenAny(gate.PostVerifyBlocked.Task, create);
        Assert.Same(gate.PostVerifyBlocked.Task, blocked);

        await host.Tasks.AbortAsync(parent.Id);
        var settled = await WaitTerminalAsync(host, parent.Id);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);

        await Assert.ThrowsAsync<DurableTaskConflictException>(() => create);
        Assert.Null(await host.Tasks.GetAsync("child-1"));
        Assert.Empty(await host.Tasks.ListAsync(
            new DurableTaskFilter { ParentId = parent.Id }));
    }

    [Fact]
    public async Task Abort_during_completing_cascades_and_settles_cancelled()
    {
        // DT-001 回归：completing 窗口内 AbortRequested 必须与 pending/waiting 同判——
        // 级联活跃非后台子任务→abort-join→结算 cancelled，不得按原 outcome 静默落账。
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 50);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        // 子任务 hold 住永不自发终态：父任务停在 completing 等子树。
        await host.Registry.RegisterAsync(host.Context, new ParentDefinition(
            host.Tasks, childHold: true, completing: true));

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "parent",
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        await SpinAsync(async () =>
            (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Completing);

        await host.Tasks.AbortAsync(created.Id, "user-cancel");

        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);
        var child = Assert.Single(
            await host.Tasks.ListAsync(new DurableTaskFilter { ParentId = created.Id }));
        Assert.Equal(DurableTaskStateKind.Terminal, child.State);
        Assert.Equal(DurableTaskOutcome.Cancelled, child.Outcome);
    }

    [Fact]
    public async Task Abort_settlement_gets_a_live_token_while_the_stage_is_in_flight()
    {
        // 返工 A：in-flight 取消时调度器曾把**已取消**的 abortSignal 交给收尾——
        // 收尾一开始就被打断（遵守 token 的定义直接抛 OperationCanceledException），
        // 外层只记诊断后照样 Settle(Cancelled)：对端未确认就终态化。
        // 扫描间隔拉大，让取消收尾只能由在途 flight 完成（不靠下一轮扫描兜底）。
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 5000);
        var definition = new TokenRespectingSettlementDefinition();
        definition.AwaitFor(1);
        await host.Registry.RegisterAsync(host.Context, definition);

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = definition.Kind,
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        await SpinAsync(async () => definition.Runs >= 1);

        await host.Tasks.AbortAsync(created.Id, "user-cancel");

        // 收尾必须在在途 flight 里执行，且拿到的是可用（未被取消）的 token。
        await EventuallyAsync(
            () => ValueTask.FromResult(definition.Aborts >= 1 || definition.SawCancelled),
            "abort settlement runs inside the in-flight flight");
        Assert.False(
            definition.SawCancelled,
            "settlement must not receive the already-cancelled abort signal token");

        // 定义报 AwaitingPeer：记录停在可观察停车态，不得终态化。
        // 复用批次：计数在收尾回调里先于调度器提交停车态递增，直接读取可能仍是 Running。
        // 等记录离开 Running 再断言；终态化或一直停在 Running 照样失败。
        DurableTaskRecord? mid = null;
        await EventuallyAsync(async () =>
        {
            mid = await host.Tasks.GetAsync(created.Id);
            return mid is not null && mid.State != DurableTaskStateKind.Running;
        }, "record leaves Running after the settlement reports AwaitingPeer");
        Assert.True(mid!.AbortRequested);
        Assert.Equal(DurableTaskStateKind.Waiting, mid.State);

        // 定义自报已收尾后才结算 Cancelled。
        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);
    }

    [Fact]
    public async Task Parked_abort_retry_does_not_rewrite_the_record()
    {
        // 返工 B(1)：停车态 + 定义这次没有任何状态变化（Checkpoint = null）时不得写 CAS——
        // 否则每个卡住的取消都会每轮扫描 Revision+1、刷一次存储。
        using var temp = new TempDir();
        CountingBackend? counter = null;
        await using var host = await MountAsync(
            temp, pollMs: 50, wrapBackend: inner => counter = new CountingBackend(inner));
        var definition = new SettlementDefinition();
        definition.KeepAwaiting(int.MaxValue);
        await host.Registry.RegisterAsync(host.Context, definition);

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = definition.Kind,
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        await SpinAsync(async () =>
            (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Waiting);

        await host.Tasks.AbortAsync(created.Id, "user-cancel");

        // 首次停车会写一次（释放 claim 的 ParkAbortRetry），之后进入稳态。
        await SpinAsync(async () => definition.Aborts >= 3);
        var writesAtPark = counter!.WritesFor(created.Id);
        await SpinAsync(async () => definition.Aborts >= writesAtPark + 6);
        Assert.Equal(writesAtPark, counter.WritesFor(created.Id));

        // 定义改报已收尾后照常结算。
        definition.KeepAwaiting(0);
        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);
        Assert.True(definition.Aborts > writesAtPark);
    }

    [Fact]
    public async Task Abort_settlement_exception_parks_instead_of_settling()
    {
        // 返工 3：实现了 IDurableTaskAbortSettlement 的定义抛异常 = 结局未知
        // （审计写失败、配额控制库瞬态），必须停车重试，不得终态化——
        // 否则「审计写失败即动作失败」退化成「审计失败 ⇒ 任务终态、配额永久持有」。
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 50);
        var definition = new SettlementDefinition();
        await host.Registry.RegisterAsync(host.Context, definition);

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = definition.Kind,
            Input = JsonSerializer.SerializeToElement(new { }),
            Producer = "test",
        });
        await SpinAsync(async () =>
            (await host.Tasks.GetAsync(created.Id))?.State == DurableTaskStateKind.Waiting);

        definition.FailAborts(6);
        await host.Tasks.AbortAsync(created.Id, "user-cancel");

        await SpinAsync(async () => definition.Aborts >= 2);
        var mid = await host.Tasks.GetAsync(created.Id);
        Assert.Equal(DurableTaskStateKind.Waiting, mid!.State);
        Assert.True(mid.AbortRequested);

        var settled = await WaitTerminalAsync(host, created.Id, 30_000);
        Assert.Equal(DurableTaskOutcome.Cancelled, settled.Outcome);
    }

    [Fact]
    public async Task Terminal_record_and_request_tombstone_expire_into_tombstone()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp, pollMs: 120, outcomeRetentionDays: 0);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());

        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
            RequestId = "keep-me",
            Producer = "test",
        });
        // 即期压缩可能发生在两次观察之间，不要求捕获短暂的 Terminal record；
        // 改为验证持久 tombstone 的 outcome 及 requestId 幂等结果。
        await SpinAsync(async () => (await host.Tasks.GetAsync(created.Id)) is null);
        var outcome = Assert.Single(await host.Tasks.OutcomesAsync(
            new DurableTaskFilter { RequestId = "keep-me" }));
        Assert.Equal(created.Id, outcome.Id);
        Assert.Equal(DurableTaskOutcome.Completed, outcome.Outcome);
        var again = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 0 }),
            RequestId = "keep-me",
            Producer = "test",
        });
        Assert.Equal(created.Id, again.Id);
        Assert.Equal(DurableTaskOutcome.Completed, again.Outcome);
    }

    // ---- 测试定义 ----

    private sealed class CounterDefinition(int version = 1)
        : IDurableTaskDefinition, IDurableTaskAbortDefinition
    {
        public int Aborts;

        public string Kind => "counter";

        public int Version => version;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("count", JsonSerializer.SerializeToElement(new { n = 0 }));

        public async ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
        {
            var n = task.Checkpoint.Body?.GetProperty("n").GetInt32() ?? 0;
            var steps = task.Input.GetProperty("steps").GetInt32();
            if (n == 0 && task.Input.TryGetProperty("holdMs", out var hm))
            {
                // 有界占用阶段：用于排空/迁移场景的确定性时序。
                await Task.Delay(hm.GetInt32(), ctx.CancellationToken);
            }
            else if (task.Input.TryGetProperty("hold", out var h) && h.GetBoolean() && n == 0)
            {
                // 保持 running 直到被取消（abort-signal 释放协作取消）。
                await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            }

            if (n >= steps)
            {
                return new DurableTaskStepResult.Done(
                    DurableTaskOutcome.Completed,
                    JsonSerializer.SerializeToElement(new { ran = n }));
            }

            return new DurableTaskStepResult.Advance(new DurableTaskCheckpoint(
                "count",
                JsonSerializer.SerializeToElement(new { n = n + 1 })));
        }

        public ValueTask AbortAsync(
            DurableTaskCheckpoint checkpoint,
            string? reason,
            CancellationToken cancellation)
        {
            Aborts++;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>实现 IDurableTaskAbortSettlement 的定义：先抛错若干次再自报已收尾。</summary>
    private sealed class SettlementDefinition : IDurableTaskDefinition, IDurableTaskAbortSettlement
    {
        private int _failures;
        private int _aborts;
        private int _pending;

        public int Aborts => Volatile.Read(ref _aborts);

        /// <summary>接下来 N 次 AbortAsync 抛异常（模拟审计写失败/控制库瞬态）。</summary>
        public void FailAborts(int times) => Volatile.Write(ref _failures, times);

        /// <summary>接下来 N 次 AbortAsync 报 AwaitingPeer（对端未确认停止）。</summary>
        public void KeepAwaiting(int times) => Volatile.Write(ref _pending, times);

        public string Kind => "settling";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("idle", JsonSerializer.SerializeToElement(new { phase = "held" }));

        public ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
            => ValueTask.FromResult<DurableTaskStepResult>(new DurableTaskStepResult.Waiting(
                task.Checkpoint,
                new DurableTaskWait(DurableTaskWaitOn.Signal)));

        public ValueTask<DurableTaskAbortSettlement> AbortAsync(
            DurableTaskCheckpoint checkpoint,
            string? reason,
            CancellationToken cancellation)
        {
            Interlocked.Increment(ref _aborts);
            if (Volatile.Read(ref _failures) > 0)
            {
                Interlocked.Decrement(ref _failures);
                throw new InvalidOperationException("audit writer unavailable");
            }

            if (Volatile.Read(ref _pending) > 0)
            {
                Interlocked.Decrement(ref _pending);
                return ValueTask.FromResult(DurableTaskAbortSettlement.AwaitingPeer());
            }

            return ValueTask.FromResult(DurableTaskAbortSettlement.Settled);
        }
    }

    /// <summary>
    /// 遵守取消 token 的结算定义（返工 A）：阶段阻塞到被协作取消打断，
    /// 收尾一开始就 `ThrowIfCancellationRequested()`——调度器若把已取消的
    /// abortSignal 交给收尾，这里必然抛 OperationCanceledException。
    /// </summary>
    private sealed class TokenRespectingSettlementDefinition : IDurableTaskDefinition, IDurableTaskAbortSettlement
    {
        private int _aborts;
        private int _runs;
        private int _pending;

        public int Aborts => Volatile.Read(ref _aborts);

        public int Runs => Volatile.Read(ref _runs);

        /// <summary>收尾调用进入时 token 是否已取消（返工 A 的缺陷形状）。</summary>
        public bool SawCancelled { get; private set; }

        /// <summary>前 N 次收尾报 AwaitingPeer，之后自报已收尾。</summary>
        public void AwaitFor(int times) => Volatile.Write(ref _pending, times);

        public string Kind => "settling-token";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("run", JsonSerializer.SerializeToElement(new { phase = "run" }));

        public async ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
        {
            Interlocked.Increment(ref _runs);
            // 停在阶段里，等协作取消（abortSignal）把它打断。
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            return new DurableTaskStepResult.Done(
                DurableTaskOutcome.Completed,
                JsonSerializer.SerializeToElement(new { done = true }));
        }

        public ValueTask<DurableTaskAbortSettlement> AbortAsync(
            DurableTaskCheckpoint checkpoint,
            string? reason,
            CancellationToken cancellation)
        {
            // 遵守 token：收尾拿到已取消的 token 就必须抛（这正是返工 A 的缺陷形状）。
            if (cancellation.IsCancellationRequested)
            {
                SawCancelled = true;
            }

            cancellation.ThrowIfCancellationRequested();
            Interlocked.Increment(ref _aborts);
            if (Volatile.Read(ref _pending) > 0)
            {
                Interlocked.Decrement(ref _pending);
                return ValueTask.FromResult(DurableTaskAbortSettlement.AwaitingPeer());
            }

            return ValueTask.FromResult(DurableTaskAbortSettlement.Settled);
        }
    }

    private sealed class SleeperDefinition : IDurableTaskDefinition
    {
        public string Kind => "sleeper";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("idle", JsonSerializer.SerializeToElement(new { phase = "pre" }));

        public ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
        {
            var slept = task.Checkpoint.Body?.TryGetProperty("slept", out var s) == true
                && s.GetBoolean();
            if (slept)
            {
                return ValueTask.FromResult<DurableTaskStepResult>(new DurableTaskStepResult.Done(
                    DurableTaskOutcome.Completed,
                    JsonSerializer.SerializeToElement(new { slept = true })));
            }

            var ms = task.Input.GetProperty("ms").GetInt32();
            var wakeAt = DateTimeOffset.UtcNow.AddMilliseconds(ms);
            var checkpoint = new DurableTaskCheckpoint(
                "idle",
                JsonSerializer.SerializeToElement(new
                {
                    phase = "pre",
                    slept = true,
                    wakeAt = wakeAt.ToString("O"),
                }));
            return ValueTask.FromResult<DurableTaskStepResult>(new DurableTaskStepResult.Waiting(
                checkpoint,
                new DurableTaskWait(DurableTaskWaitOn.Time)));
        }
    }

    private sealed class MemoDefinition : IDurableTaskDefinition
    {
        public string Kind => "memo";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("memo", JsonSerializer.SerializeToElement(new { done = false }));

        public async ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
        {
            await ctx.MemoAsync("seen", JsonSerializer.SerializeToElement(new { v = 1 }));
            var second = await ctx.MemoAsync("seen", JsonSerializer.SerializeToElement(new { v = 2 }));
            return new DurableTaskStepResult.Done(
                DurableTaskOutcome.Completed,
                JsonSerializer.SerializeToElement(new { memo = second }));
        }
    }

    private sealed class StuckDefinition : IDurableTaskDefinition
    {
        public string Kind => "stuck";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("loop", JsonSerializer.SerializeToElement(new { n = 0 }));

        public ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
            // 返回与现状相同的 checkpoint → task/no-progress。
            => ValueTask.FromResult<DurableTaskStepResult>(
                new DurableTaskStepResult.Advance(task.Checkpoint));
    }

    private sealed class MigratingDefinition : IDurableTaskMigrationDefinition
    {
        public string Kind => "counter";

        public int Version => 2;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("v2", JsonSerializer.SerializeToElement(new { done = false }));

        public ValueTask<DurableTaskCheckpoint> MigrateAsync(
            JsonElement input,
            DurableTaskCheckpoint checkpoint,
            int fromVersion,
            CancellationToken cancellation)
            // v1 checkpoint {n:k} → v2 形状（done 标记 + migrated 事实）。
            => ValueTask.FromResult(new DurableTaskCheckpoint(
                "v2",
                JsonSerializer.SerializeToElement(new { done = false, migrated = true })));

        public ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
            => ValueTask.FromResult<DurableTaskStepResult>(new DurableTaskStepResult.Done(
                DurableTaskOutcome.Completed,
                JsonSerializer.SerializeToElement(new
                {
                    migrated = task.Checkpoint.Body?.TryGetProperty("migrated", out var m) == true
                        && m.GetBoolean(),
                })));
    }

    private sealed class FaultingDefinition : IDurableTaskDefinition
    {
        public string Kind => "faulter";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("boom", null);

        public ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
            => throw new InvalidOperationException("stage blew up");
    }

    private sealed class ParentDefinition(
        IDurableTasks tasks,
        int childSteps = 0,
        bool childHold = false,
        Func<Task>? beforeCreate = null,
        bool completing = false)
        : IDurableTaskDefinition
    {
        public string Kind => "parent";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("spawn", JsonSerializer.SerializeToElement(new { phase = "spawn" }));

        public async ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
        {
            var phase = task.Checkpoint.Body?.GetProperty("phase").GetString();
            if (phase == "wait")
            {
                return new DurableTaskStepResult.Done(DurableTaskOutcome.Completed);
            }

            // 父子可重入协议：checkpoint 先 CAS 记 intent + 确定性子 id，再幂等物化。
            var childId = $"child-{task.Id}";
            var intent = new DurableTaskCheckpoint(
                "spawn",
                JsonSerializer.SerializeToElement(new { phase = "wait", children = new[] { childId } }));
            await ctx.CommitAsync(
                new DurableTaskStepResult.Advance(intent),
                ctx.CancellationToken);
            if (beforeCreate is not null)
            {
                await beforeCreate();
            }
            await tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = childSteps, hold = childHold }),
                Producer = "test",
                ParentId = task.Id,
                TaskId = childId,
            }, ctx.CancellationToken);
            return completing
                ? new DurableTaskStepResult.Completing(DurableTaskOutcome.Completed)
                : new DurableTaskStepResult.Waiting(
                    intent,
                    new DurableTaskWait(DurableTaskWaitOn.Children, DurableTaskWaitPolicy.AllSettled));
        }
    }

    private sealed class MissingChildDefinition : IDurableTaskDefinition
    {
        public string Kind => "missing-child";
        public int Version => 1;
        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("wait", JsonSerializer.SerializeToElement(new { children = new[] { "never-created" } }));
        public ValueTask<DurableTaskStepResult> RunAsync(DurableTaskRecord task, IDurableTaskContext ctx)
            => ValueTask.FromResult<DurableTaskStepResult>(new DurableTaskStepResult.Waiting(
                task.Checkpoint, new DurableTaskWait(DurableTaskWaitOn.Children, DurableTaskWaitPolicy.AllSettled)));
    }

    private sealed class CompletingParentDefinition(IDurableTasks tasks) : IDurableTaskDefinition
    {
        public string Kind => "completing-parent";

        public int Version => 1;

        public DurableTaskCheckpoint Initial(JsonElement input)
            => new("spawn", JsonSerializer.SerializeToElement(new { phase = "spawn" }));

        public async ValueTask<DurableTaskStepResult> RunAsync(
            DurableTaskRecord task,
            IDurableTaskContext ctx)
        {
            await tasks.CreateAsync(new DurableTaskCreateOptions
            {
                Kind = "counter",
                Input = JsonSerializer.SerializeToElement(new { steps = 4 }),
                Producer = "test",
                ParentId = task.Id,
                TaskId = $"child-{task.Id}",
            }, ctx.CancellationToken);
            return new DurableTaskStepResult.Completing(DurableTaskOutcome.Completed);
        }
    }

    // ---- 宿主/工具 ----

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = OwnerOnlyTempDirectory.Create("longe-dt-");

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class SnapshotBarrierBackend(IStorageBackend inner, bool blockStartup = false) : IStorageBackend
    {
        private int _armed;
        private int _startupEnumerations;
        public TaskCompletionSource SecondEnumeration { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Medium => inner.Medium;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);
        public ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
            => inner.ReadAsync(key, cancellation);
        public ValueTask<StorageEnvelope> WriteAsync(string key, StorageEnvelope envelope,
            StorageExpectation? expectation, CancellationToken cancellation = default)
            => inner.WriteAsync(key, envelope, expectation, cancellation);
        public ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
            => inner.DeleteAsync(key, cancellation);
        public async ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
        {
            var keys = await inner.ListAsync(cancellation);
            if ((blockStartup && !Release.Task.IsCompleted) || Interlocked.Exchange(ref _armed, 0) != 0)
            {
                if (blockStartup && Interlocked.Increment(ref _startupEnumerations) > 1)
                {
                    SecondEnumeration.TrySetResult();
                }
                // 键列表已捕获；父任务可继续物化子任务并发布 waiting/completing。
                Captured.TrySetResult();
                await Release.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
            }
            return keys;
        }
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>按 key 统计写次数（durable store 的 CAS 也是 WriteAsync）。</summary>
    private sealed class CountingBackend(IStorageBackend inner) : IStorageBackend
    {
        private readonly ConcurrentDictionary<string, int> _writes = new(StringComparer.Ordinal);
        public string Medium => inner.Medium;

        /// <summary>key 含 <paramref name="fragment"/> 的写次数合计。</summary>
        public int WritesFor(string fragment)
            => _writes.Where(entry => entry.Key.Contains(fragment, StringComparison.Ordinal))
                .Sum(entry => entry.Value);

        public ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
            => inner.ReadAsync(key, cancellation);

        public ValueTask<StorageEnvelope> WriteAsync(
            string key, StorageEnvelope envelope, StorageExpectation? expectation,
            CancellationToken cancellation = default)
        {
            _writes.AddOrUpdate(key, 1, (_, n) => n + 1);
            return inner.WriteAsync(key, envelope, expectation, cancellation);
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
            => inner.DeleteAsync(key, cancellation);

        public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
            => inner.ListAsync(cancellation);

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    /// <summary>确定性复演 DT-006：子写一落盘即武装——其后对父记录的读一律
    /// 卡到父的下一次写（completing/terminal 写）经过后端为止。pre-read 在武装前
    /// 已放行，post-verify 必然读到推进后的父状态。不卡写只卡读：
    /// StorageDomain._writeGate 串行所有 domain 写，卡写会让父的结算写排在门后。</summary>
    private sealed class ChildCreateGateBackend(IStorageBackend inner) : IStorageBackend
    {
        private int _armed;
        private readonly TaskCompletionSource _parentAdvanced =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ParentKeySuffix { get; set; }
        public TaskCompletionSource ChildCommitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource PostVerifyBlocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>随 ExecutionContext 标记「子登记调用链」——该链上的复核读被门卡，
        /// 其他链（调度器、AbortAsync）不受影响。测试在 CreateAsync 前置 true。</summary>
        internal static readonly AsyncLocal<bool> CreateFlow = new();
        public string Medium => inner.Medium;

        public async ValueTask<StorageEnvelope?> ReadAsync(string key, CancellationToken cancellation = default)
        {
            // 只卡 create 调用链上的父读：调度器/abort 的读照常放行，否则结算链自身死锁。
            if (CreateFlow.Value
                && _armed != 0 && ParentKeySuffix is { } suffix
                && key.EndsWith(suffix, StringComparison.Ordinal))
            {
                PostVerifyBlocked.TrySetResult();
                await _parentAdvanced.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellation);
            }

            return await inner.ReadAsync(key, cancellation);
        }

        public async ValueTask<StorageEnvelope> WriteAsync(
            string key,
            StorageEnvelope envelope,
            StorageExpectation? expectation,
            CancellationToken cancellation = default)
        {
            var stored = await inner.WriteAsync(key, envelope, expectation, cancellation);
            if (key.EndsWith("/child-1", StringComparison.Ordinal)
                && Interlocked.Exchange(ref _armed, 1) == 0)
            {
                ChildCommitted.TrySetResult(); // 子写已提交——pre-read 已过，可结算父。
            }

            if (ParentKeySuffix is { } suffix
                && key.EndsWith(suffix, StringComparison.Ordinal)
                && IsSettlingWrite(envelope))
            {
                _parentAdvanced.TrySetResult(); // 只有父推进到 completing/terminal 才放行。
            }

            return stored;
        }

        private static bool IsSettlingWrite(StorageEnvelope envelope)
        {
            try
            {
                using var doc = JsonDocument.Parse(envelope.Payload.GetRawText());
                return doc.RootElement.TryGetProperty("state", out var state)
                    && state.GetString() is "completing" or "terminal";
            }
            catch (JsonException)
            {
                return false;
            }
        }

        public ValueTask DeleteAsync(string key, CancellationToken cancellation = default)
            => inner.DeleteAsync(key, cancellation);
        public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellation = default)
            => inner.ListAsync(cancellation);
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }

    private sealed class Host : IAsyncDisposable
    {
        public required Context Context { get; init; }

        public required IDurableTasks Tasks { get; init; }

        public required IDurableTaskRegistry Registry { get; init; }

        public required DurableTaskScheduler Scheduler { get; init; }

        /// <summary>durable-tasks 插件的挂载句柄——#994 用例需要只卸载该插件
        /// （而不是整个 root Context）来复演「服务移除驱动依赖插件拆卸」。</summary>
        public required PluginHandle DurableTasksHandle { get; init; }

        public async ValueTask DisposeAsync() => await Context.DisposeAsync();
    }

    private static async Task<Host> MountAsync(
        TempDir temp,
        string name = "a",
        int pollMs = 150,
        int outcomeRetentionDays = 30,
        string? sharedStorage = null,
        int leaseRetryMs = 200,
        Func<IStorageBackend, IStorageBackend>? wrapBackend = null,
        bool recordCache = true)
    {
        var storage = sharedStorage ?? Path.Combine(temp.Path, $"storage-{name}");
        var home = Path.Combine(temp.Path, $"home-{name}");
        OwnerOnlyTestDirectory.Ensure(storage);
        OwnerOnlyTestDirectory.Ensure(home);
        var context = new Context();
        context.Provide<IStorageHub>(new StorageHub());
        if (wrapBackend is null)
        {
            var json = context.Plugin(new JsonStoragePlugin(
                "main", new JsonStorageOptions { Directory = storage }));
            await json.Completion;
        }
        else
        {
            var backend = wrapBackend(new JsonStorageBackend(new JsonStorageOptions { Directory = storage }));
            context.Effect(backend.DisposeAsync);
            context.Effect(context.Require<IStorageHub>().RegisterBackend("main", backend).DisposeAsync);
        }
        var handle = context.Plugin(new DurableTasksPlugin(new DurableTaskPluginOptions
        {
            Backend = "main",
            Home = home,
            Composition = "test",
            PollIntervalMs = pollMs,
            LeaseRetryMs = leaseRetryMs,
            PassiveReportEveryRounds = int.MaxValue,
            OutcomeRetentionDays = outcomeRetentionDays,
            RecordCache = recordCache,
        }));
        await handle.Completion;
        return new Host
        {
            Context = context,
            Tasks = context.Require<IDurableTasks>(),
            Registry = context.Require<IDurableTaskRegistry>(),
            Scheduler = context.Require<DurableTaskScheduler>(),
            DurableTasksHandle = handle,
        };
    }

    private static async Task<DurableTaskRecord> WaitTerminalAsync(
        Host host,
        string id,
        int timeoutMs = 15_000)
    {
        var record = await host.Tasks.WaitAsync(id, TimeSpan.FromMilliseconds(timeoutMs));
        Assert.Equal(DurableTaskStateKind.Terminal, record.State);
        return record;
    }

    private static async Task SpinAsync(Func<Task<bool>> condition, int timeoutMs = 15_000)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(60);
        }

        throw new TimeoutException("condition did not hold in time");
    }

    /// <summary>主控租约获取属于正常生命周期转换：走领域事件而非 internal/error，不触发 degraded 告警。</summary>
    [Fact]
    public async Task Acquiring_scheduler_lease_emits_domain_event_without_internal_error()
    {
        using var temp = new TempDir();
        var storage = Path.Combine(temp.Path, "storage-lease");
        var home = Path.Combine(temp.Path, "home-lease");
        OwnerOnlyTestDirectory.Ensure(storage);
        OwnerOnlyTestDirectory.Ensure(home);

        await using var context = new Context();
        context.Provide<IStorageHub>(new StorageHub());
        var json = context.Plugin(new JsonStoragePlugin(
            "main", new JsonStorageOptions { Directory = storage }));
        await json.Completion;

        var leaseAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var internalErrors = new ConcurrentBag<(Exception Failure, string? Label)>();
        context.On("durable-tasks/lease-acquired", () => leaseAcquired.TrySetResult());
        context.On(LifecycleEvents.Error, args =>
        {
            if (args.Length > 0 && args[0] is Exception failure)
            {
                var label = args.Length > 1 ? args[1] as string : null;
                internalErrors.Add((failure, label));
            }
            return ValueTask.FromResult<object?>(null);
        });

        var handle = context.Plugin(new DurableTasksPlugin(new DurableTaskPluginOptions
        {
            Backend = "main",
            Home = home,
            Composition = "test",
            PollIntervalMs = 150,
            LeaseRetryMs = 100,
            PassiveReportEveryRounds = int.MaxValue,
        }));
        await handle.Completion;

        await leaseAcquired.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var scheduler = context.Require<DurableTaskScheduler>();
        Assert.True(scheduler.IsPrimary);
        Assert.Empty(internalErrors);
    }

    // ---- #994: 卸载顺序回归——scheduler/存储的释放必须排在服务移除与依赖插件拆卸之后 ----
    //
    // 这三个用例只卸载 durable-tasks 插件本身（DurableTasksHandle.DisposeAsync），
    // 而不是整个 root Context：root 回收按子 scope 逆序进行，后挂载的 probe 会先于
    // durable-tasks scope 被回收，那样无论插件内部注册顺序如何，probe 的 disposer
    // 看到的都是「一切就绪」，无法复演 #994（本文件旧版用例因此修复前也全绿）。
    // 真实场景（HMR 单插件卸载；webhook-durable/jobs-durable 经 Inject 依赖
    // IDurableTasks）由「服务移除 → 激活图停用依赖插件 → 等待其清理」驱动，这里用
    // [Inject(typeof(IDurableTasks))] 的 probe 复现同一条路径。

    /// <summary>依赖插件的 disposer 里仍能正常调用 IDurableTasks（AbortAsync 写路径触存储）。</summary>
    [Fact]
    public async Task Dependent_disposer_can_call_IDurableTasks()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        await host.Registry.RegisterAsync(host.Context, new CounterDefinition());
        // hold 任务常驻 running：abort 必然落在「活跃任务」CAS 写路径上。
        var created = await host.Tasks.CreateAsync(new DurableTaskCreateOptions
        {
            Kind = "counter",
            Input = JsonSerializer.SerializeToElement(new { steps = 0, hold = true }),
            Producer = "test",
        });
        var dependent = new DependentProbe(
            Path.Combine(temp.Path, "home-a"), abortTaskId: created.Id);
        var dependentHandle = host.Context.Plugin(dependent);
        await dependentHandle.Completion;

        await host.DurableTasksHandle.DisposeAsync();

        Assert.True(dependent.DisposerCallSucceeded, dependent.DisposerError);
    }

    /// <summary>依赖插件拆卸期间租约仍被持有：第二个 owner 取不到 scheduler.lock。</summary>
    [Fact]
    public async Task Dependent_disposer_cannot_acquire_scheduler_lease()
    {
        using var temp = new TempDir();
        await using var host = await MountAsync(temp);
        // scheduler 在后台循环里异步取租约：先确认它已持有，否则 probe 可能抢在它之前拿到锁。
        await SpinAsync(() => Task.FromResult(host.Scheduler.IsPrimary));
        var dependent = new DependentProbe(Path.Combine(temp.Path, "home-a"));
        var dependentHandle = host.Context.Plugin(dependent);
        await dependentHandle.Completion;

        await host.DurableTasksHandle.DisposeAsync();

        Assert.False(dependent.LeaseAcquiredDuringDispose,
            $"lease was acquired during dependent teardown: {dependent.LeaseError}");
    }

    /// <summary>卸载窗口内（依赖插件尚未拆完）第二个宿主拿不到租约；拆完后接管主调度。</summary>
    [Fact]
    public async Task Second_host_stays_passive_during_unload_window_then_takes_over()
    {
        using var temp = new TempDir();
        await using var hostA = await MountAsync(temp, "a");
        // A 必须先成为主调度，B 才能在之后的窗口里被证明「拿不到」。
        await SpinAsync(() => Task.FromResult(hostA.Scheduler.IsPrimary));
        var dependent = new DependentProbe(
            Path.Combine(temp.Path, "home-a"), blockDispose: true);
        var dependentHandle = hostA.Context.Plugin(dependent);
        await dependentHandle.Completion;

        // 宿主 B：独立 Context、同 home、同存储介质目录，租约重试压到 100ms。
        var contextB = new Context();
        contextB.Provide<IStorageHub>(new StorageHub());
        var jsonB = contextB.Plugin(new JsonStoragePlugin(
            "main", new JsonStorageOptions { Directory = Path.Combine(temp.Path, "storage-a") }));
        await jsonB.Completion;
        var handleB = contextB.Plugin(new DurableTasksPlugin(new DurableTaskPluginOptions
        {
            Backend = "main",
            Home = Path.Combine(temp.Path, "home-a"),
            Composition = "test",
            PollIntervalMs = 150,
            LeaseRetryMs = 100,
            PassiveReportEveryRounds = int.MaxValue,
        }));
        await handleB.Completion;
        var schedulerB = contextB.Require<DurableTaskScheduler>();
        Assert.False(schedulerB.IsPrimary);

        // 只卸载 A 的 durable-tasks 插件，不 await：卸载会停在「等待依赖插件拆完」。
        var disposeA = hostA.DurableTasksHandle.DisposeAsync().AsTask();
        try
        {
            await dependent.DisposeEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            // 6 个租约重试周期：修复前租约此时已释放，B 必在窗口内转正。
            await Task.Delay(600);
            Assert.False(schedulerB.IsPrimary,
                "host B acquired the scheduler lease while host A's dependents were still tearing down");
        }
        finally
        {
            dependent.ReleaseDispose.TrySetResult();
        }

        await disposeA.WaitAsync(TimeSpan.FromSeconds(30));
        await SpinAsync(() => Task.FromResult(schedulerB.IsPrimary));
        await contextB.DisposeAsync();
    }

    /// <summary>#994 探测插件：经 Inject 真实依赖 IDurableTasks——durable-tasks 移除服务时
    /// 激活图会停用本插件并等待其清理（与 webhook-durable/jobs-durable 的生产路径一致）。
    /// disposer 可选阻塞（卸载窗口用例）、对既有任务调 AbortAsync（写路径）、并尝试夺取
    /// 同 home 的 scheduler.lock。</summary>
    [Inject(typeof(IDurableTasks))]
    private sealed class DependentProbe(
        string homeDirectory,
        string? abortTaskId = null,
        bool blockDispose = false) : Plugin
    {
        public bool DisposerCallSucceeded { get; private set; }
        public string? DisposerError { get; private set; }
        public bool? LeaseAcquiredDuringDispose { get; private set; }
        public string? LeaseError { get; private set; }
        public TaskCompletionSource DisposeEntered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseDispose { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override void Apply(Context context)
        {
            var tasks = context.Require<IDurableTasks>();
            context.OnDispose(async () =>
            {
                DisposeEntered.TrySetResult();
                if (blockDispose)
                {
                    await ReleaseDispose.Task;
                }

                if (abortTaskId is not null)
                {
                    try
                    {
                        await tasks.AbortAsync(abortTaskId, "dependent-teardown");
                        DisposerCallSucceeded = true;
                    }
                    catch (Exception ex)
                    {
                        DisposerError = ex.Message;
                    }
                }

                try
                {
                    var leasePath = Path.Combine(homeDirectory, "tasks", "scheduler.lock");
                    await using var lease = Longe.LocalStorage.OwnerOnlyPath
                        .OpenExclusiveLease(leasePath);
                    LeaseAcquiredDuringDispose = true;
                }
                catch (Longe.LocalStorage.LocalPathLeaseException ex)
                {
                    LeaseAcquiredDuringDispose = false;
                    LeaseError = ex.Message;
                }
            });
        }
    }
}
