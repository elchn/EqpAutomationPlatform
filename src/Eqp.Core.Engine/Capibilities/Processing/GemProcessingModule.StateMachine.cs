using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Stateless;

namespace Eqp.Core.Engine.Capibilities.Processing;

public partial class GemProcessingModule
{
    private readonly CompositeStateMachine<ProcessingState, ProcessingTrigger> _machine;
    private readonly ProcessingState _defaultProcessingState = ProcessingState.INIT;
    private DeepHistoryTracker<ProcessingState, ProcessingTrigger> history = null;

    private readonly object _stateLock = new();

    private string _lastPath;
    //public ProcessingState CurrentState
    //{
    //    get
    //    {
    //        lock (_stateLock)
    //        {
    //            return _machine.State;
    //        }
    //    }
    //}

    private ProcessingState _defaultProcessingSubstate;

    private void ConfigureGemProcessingStateModel()
    {

    }

    private void NotifyStateChanged(ProcessingState newState, uint ceid)
    {
        Console.WriteLine($"[SECS CONTROL] 🎛️ Control State transitioned -> [{newState}] (CEID: {ceid})");

        _mediator.Publish(BusTopics.Processing.StateChanged, newState, this, EventPriority.High);

        // 同步上报 S6,F11 控制状态变更事件报告
        var s6f11 = new SecsMessagePacket
        {
            Stream = 6,
            Function = 11,
            ReplyExpected = true,
            BodyItems = new Dictionary<string, object>
            {
                ["CEID"] = ceid,
                ["REPORTS"] = new Dictionary<int, object> { [1] = newState.ToString() }
            }
        };
        _mediator.Publish(BusTopics.Secs.SendS6F11Packet, s6f11, this, EventPriority.Normal);
    }

    private void StartAttemptOnlineWatchdog()
    {
        //CancelAttemptOnlineWatchdog();
        //var cts = new CancellationTokenSource();
        //_attemptOnlineCts = cts;
        //int timeoutMs = _attemptOnlineTimeoutMs > 0 ? _attemptOnlineTimeoutMs : 5000;

        //_ = Task.Run(async () =>
        //{
        //    try
        //    {
        //        await Task.Delay(timeoutMs, cts.Token);
        //        lock (_stateLock)
        //        {
        //            if (_machine.IsInState(ControlState.ATTEMPT_ONLINE) && _machine.CanFire(ControlTrigger.ATTEMPT_TIMEOUT))
        //            {
        //                Console.WriteLine($"[SECS CONTROL] ⏱️ ATTEMPT_ONLINE timed out after {timeoutMs}ms -> Falling back to HOST_OFFLINE.");
        //                _pendingS1F1CorrelationId = Guid.Empty;
        //                _machine.Fire(ControlTrigger.ATTEMPT_TIMEOUT);
        //            }
        //        }
        //    }
        //    catch (OperationCanceledException)
        //    {
        //        // 正常离开 ATTEMPT_ONLINE 时取消定时器，属于预期行为
        //    }
        //});
    }

    //private void CancelAttemptOnlineWatchdog()
    //{
    //    var cts = Interlocked.Exchange(ref _attemptOnlineCts, null);
    //    if (cts != null)
    //    {
    //        cts.Cancel();
    //        cts.Dispose();
    //    }
    //}

    //private void FireSafely(ProcessingTrigger trigger)
    //{
    //    lock (_stateLock)
    //    {
    //        if (_machine.CanFire(trigger))
    //        {
    //            _machine.Fire(trigger);
    //        }
    //    }
    //}
}


/// <summary>
/// SEMI E30 标准复合工艺状态机
/// 支持：1. 深历史恢复 (PAUSED -> Previous PROCESS Substate)
///      2. 任意状态下继续嵌套子状态机 (AttachSubMachine)
/// </summary>
public sealed class GemProcessingStateMachine : CompositeStateMachine<ProcessingState, ProcessingTrigger>
{
    public override string NodeName => nameof(GemProcessingStateMachine);

    /// <summary>
    /// 硬件安全暂停回调（进入 PAUSING 时通知底层硬件执行安全挂起，如抬起汞针；若无需异步等待可直接回调完成）
    /// </summary>
    public Func<Task>? OnHardwarePausingAsync { get; set; }

    public GemProcessingStateMachine() : base(ProcessingState.INIT)
    {
        ConfigureStateMachine();
    }

    private void ConfigureStateMachine()
    {
        // 1. 启用深历史记忆 (Deep History H*)：记录离开 PROCESS 复合父状态时的最底层叶子子状态
        EnableDeepHistory(ProcessingState.PROCESS, defaultLowestLeaf: ProcessingState.EXECUTING);

        // 2. INIT 与 IDLE 初始状态
        Machine.Configure(ProcessingState.INIT)
            .Permit(ProcessingTrigger.INIT_COMPLETE, ProcessingState.IDLE);

        Machine.Configure(ProcessingState.IDLE)
            .Permit(ProcessingTrigger.START, ProcessingState.SETUP);

        // 3. PROCESSING_ACTIVE 顶层活跃父状态（所有加工与暂停阶段均响应 STOP 与 ABORT）
        Machine.Configure(ProcessingState.PROCESSING_ACTIVE)
            .Permit(ProcessingTrigger.STOP, ProcessingState.STOPPING)
            .Permit(ProcessingTrigger.ABORT, ProcessingState.ABORTING);

        // 4. PROCESS 正常工艺执行组（包含 SETUP 与 EXECUTING，支持 PAUSE）
        Machine.Configure(ProcessingState.PROCESS)
            .SubstateOf(ProcessingState.PROCESSING_ACTIVE)
            .Permit(ProcessingTrigger.PAUSE, ProcessingState.PAUSING);

        Machine.Configure(ProcessingState.SETUP)
            .SubstateOf(ProcessingState.PROCESS)
            .Permit(ProcessingTrigger.SETUP_COMPLETE, ProcessingState.EXECUTING);

        Machine.Configure(ProcessingState.EXECUTING)
            .SubstateOf(ProcessingState.PROCESS)
            .Permit(ProcessingTrigger.PROCESS_COMPLETE, ProcessingState.IDLE);

        // 5. PAUSING（瞬态安全停顿）与 PAUSED（稳态保持 + 深历史动态恢复）
        Machine.Configure(ProcessingState.PAUSING)
            .SubstateOf(ProcessingState.PROCESSING_ACTIVE)
            .OnEntry(() =>
            {
                if (OnHardwarePausingAsync != null)
                {
                    _ = Task.Run(async () =>
                    {
                        await OnHardwarePausingAsync();
                        Fire(ProcessingTrigger.PAUSE_COMPLETE);
                    });
                }
                else
                {
                    // 若当前硬件无需异步收尾，立即推进至 PAUSED 稳态
                    Fire(ProcessingTrigger.PAUSE_COMPLETE);
                }
            })
            .Permit(ProcessingTrigger.PAUSE_COMPLETE, ProcessingState.PAUSED);

        Machine.Configure(ProcessingState.PAUSED)
            .SubstateOf(ProcessingState.PROCESSING_ACTIVE)
            // ✅ 核心深历史还原：动态回到离开 PROCESS 前的最底层子状态（SETUP 或 EXECUTING），
            //    并由 CompositeStateMachine 自动递归唤醒内部挂载的子状态机还原其最底层叶子！
            .PermitDynamic(ProcessingTrigger.RESUME, () => GetSavedLowestLeaf(ProcessingState.PROCESS));

        // 6. STOPPING 与 ABORTING 终止收尾态
        Machine.Configure(ProcessingState.STOPPING)
            .Permit(ProcessingTrigger.PROCESS_COMPLETE, ProcessingState.IDLE);

        Machine.Configure(ProcessingState.ABORTING)
            .Permit(ProcessingTrigger.PROCESS_COMPLETE, ProcessingState.IDLE);
    }

    protected override bool IsPauseTrigger(ProcessingTrigger trigger) =>
        trigger == ProcessingTrigger.PAUSE;
}

/// <summary>
/// 通用深历史状态追踪器 (UML Deep History H*)
/// 无论状态机嵌套多少层子状态，均能精准记录离开复合父状态时的最底层叶子状态，并在恢复时逐层重新激活进入。
/// </summary>
public sealed class DeepHistoryTracker<TState, TTrigger> where TState : notnull
{
    private readonly Dictionary<TState, TState> _leafHistory = new();
    private readonly Dictionary<TState, TState> _defaultLeafStates = new();

    /// <summary>
    /// 为指定的复合父状态注册深历史记忆
    /// </summary>
    /// <param name="machine">Stateless 状态机实例</param>
    /// <param name="compositeParentState">需要记忆历史的复合父状态（如 PROCESS）</param>
    /// <param name="defaultLowestLeafState">兜底默认最底层子状态（防止从未进入过该组时直接触发恢复）</param>
    /// <param name="recordOnTriggers">仅在指定触发器（如 PAUSE / FAULT）离开时记录快照；若为空则任何离开均记录</param>
    public void EnableDeepHistory(
        StateMachine<TState, TTrigger> machine,
        TState compositeParentState,
        TState defaultLowestLeafState,
        params TTrigger[] recordOnTriggers)
    {
        _defaultLeafStates[compositeParentState] = defaultLowestLeafState;
        _leafHistory[compositeParentState] = defaultLowestLeafState;

        machine.Configure(compositeParentState)
            .OnExit(transition =>
            {
                // 关键点：Stateless 的 transition.Source 永远是最底层的具体叶子状态 (Lowest-Level Substate)
                if (recordOnTriggers.Length == 0 || recordOnTriggers.Contains(transition.Trigger))
                {
                    _leafHistory[compositeParentState] = transition.Source;
                    Console.WriteLine($"[DEEP HISTORY] 💾 Recorded lowest-level leaf '{transition.Source}' for '{compositeParentState}'");
                }
            });
    }

    /// <summary>
    /// 获取复合父状态离开前所处的最底层叶子子状态
    /// </summary>
    public TState GetLastLowestSubstate(TState compositeParentState)
    {
        if (_leafHistory.TryGetValue(compositeParentState, out var leaf))
        {
            return leaf;
        }
        return _defaultLeafStates[compositeParentState];
    }
}
