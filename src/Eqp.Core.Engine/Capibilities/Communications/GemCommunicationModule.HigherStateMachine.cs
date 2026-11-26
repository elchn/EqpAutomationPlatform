using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Stateless;

namespace Eqp.Core.Engine.Capibilities.Communications;

partial class GemCommunicationModule
{
    #region State Machine Configuration
    private readonly StateMachine<CommunicationsState, CommunicationsTrigger> _machine;
    private readonly CommunicationsState _defaultState = CommunicationsState.DISABLED;
    public CommunicationsState CurrentState => _machine.State;

    private StateMachine<HostInitiatedCommunicationsState, CommunicationsTrigger>? _hostInitiatedConnection;
    private StateMachine<EquipInitiatedCommunicationsState, CommunicationsTrigger>? _equipInitiatedConnection;
    private bool _hasTriggeredTransition;
    private readonly object _syncRoot = new();
    private readonly object _stateLock = new();

    // Master token controlling the lifecycle of the entire active communication session
    // Controls the lifetime of the ENABLED state
    private CancellationTokenSource _enabledCts = new();

    // 控制轨道 A 生命周期的取消令牌（离开 NOT_COMMUNICATING 时自动销毁）
    private CancellationTokenSource? _equipTrackCts;

    // 用于在 WAIT_DELAY 期间被转换 8 或物理连通事件瞬间唤醒的令牌
    private CancellationTokenSource? _delayInterruptCts;

    // 线程安全存储当前生效的 EstablishCommunicationsTimeoutMs (即 SEMI E30 CommDelay)
    private volatile int _establishCommunicationsTimeoutMs = 5000;

    public int EstablishCommunicationsTimeoutMs
    {
        get => _establishCommunicationsTimeoutMs;
        private set => _establishCommunicationsTimeoutMs = Math.Max(500, value);
    }

    private void ConfigureGemCommunicationModel()
    {
        // level 1
        _machine.Configure(CommunicationsState.DISABLED)
            .Permit(CommunicationsTrigger.ENABLE, CommunicationsState.ENABLED);

        _machine.Configure(CommunicationsState.ENABLED)
            .InitialTransition(CommunicationsState.NOT_COMMUNICATING)
            .Permit(CommunicationsTrigger.DISABLE, CommunicationsState.DISABLED);

        // level 2
        _machine.Configure(CommunicationsState.NOT_COMMUNICATING)
            .SubstateOf(CommunicationsState.ENABLED)
            .OnEntry(EnterNotCommunicatingState)
            .OnExit(LeaveNotCommunicatingState)
            .Permit(CommunicationsTrigger.CONNECTED, CommunicationsState.COMMUNICATING);

        _machine.Configure(CommunicationsState.COMMUNICATING)
            .SubstateOf(CommunicationsState.ENABLED)
            .OnEntry(() =>
            {
                Console.WriteLine("[SECS COMM] 🟢 Entered [COMMUNICATING] state!");
                _mediator.Publish("GEM_COMMUNICATION_ESTABLISHED", null, this, EventPriority.High);

                // ✅ 必须在此通知 SpoolingManager 通信已恢复，使其在队列为空时自动复位为 SpoolInactive
                _spoolingManager.OnCommunicationStateChanged(isConnected: true);
            })
            .Permit(CommunicationsTrigger.COMMUNICATION_FAILED, CommunicationsState.NOT_COMMUNICATING);

    }

    private void EnterNotCommunicatingState()
    {
        _hasTriggeredTransition = false;
        _spoolingManager.OnCommunicationStateChanged(isConnected: false);

        _hostInitiatedConnection = new StateMachine<HostInitiatedCommunicationsState, CommunicationsTrigger>(HostInitiatedCommunicationsState.WAIT_CR_FROM_HOST);
        _hostInitiatedConnection.Configure(HostInitiatedCommunicationsState.WAIT_CR_FROM_HOST)
            .InternalTransition(CommunicationsTrigger.S1F13_RECEIVED, TryNotifyParentCompleted);

        _equipInitiatedConnection = new StateMachine<EquipInitiatedCommunicationsState, CommunicationsTrigger>(EquipInitiatedCommunicationsState.WAIT_CRA);
        _equipInitiatedConnection.Configure(EquipInitiatedCommunicationsState.WAIT_DELAY)
            .Permit(CommunicationsTrigger.NONS1F13MESSAGE_RECEIVED, EquipInitiatedCommunicationsState.WAIT_CRA)
            .Permit(CommunicationsTrigger.COMMDELAY_TIMER_EXPIRED, EquipInitiatedCommunicationsState.WAIT_CRA);

        _equipInitiatedConnection.Configure(EquipInitiatedCommunicationsState.WAIT_CRA)
            .Permit(CommunicationsTrigger.CONNECTION_TRANSACTION_FAILURE, EquipInitiatedCommunicationsState.WAIT_DELAY);

        _equipTrackCts = CancellationTokenSource.CreateLinkedTokenSource(_enabledCts.Token);
        _ = RunEquipmentInitiatedHandshakeLoopAsync(_equipTrackCts.Token);
    }

    // =========================================================================
    // 线程安全的状态触发与定时器中断辅助方法
    // =========================================================================

    private void TryNotifyParentCompleted()
    {
        // Implementation for trying to notify parent completed
        bool shouldFire = false;

        lock (_syncRoot)
        {
            if (_machine.State == CommunicationsState.NOT_COMMUNICATING &&
                !_hasTriggeredTransition &&
                _machine.CanFire(CommunicationsTrigger.CONNECTED))
            {
                _hasTriggeredTransition = true;
                shouldFire = true;
            }
        }

        if (shouldFire)
        {
            _machine.Fire(CommunicationsTrigger.CONNECTED);
        }
    }

    private void LeaveNotCommunicatingState()
    {
        if (_equipTrackCts != null)
        {
            _equipTrackCts.Cancel();
            _equipTrackCts.Dispose();
            _equipTrackCts = null;
        }

        InterruptDelayTimer();

        lock (_syncRoot)
        {
            _hostInitiatedConnection = null;
            _equipInitiatedConnection = null;
        }
    }
    private void InterruptDelayTimer()
    {
        lock (_syncRoot)
        {
            if (_delayInterruptCts != null && !_delayInterruptCts.IsCancellationRequested)
            {
                _delayInterruptCts.Cancel();
            }
        }
    }

    // =========================================================================
    // Operator Action: Switch from ENABLED to DISABLED (Hard Circuit Breaker)
    // =========================================================================
    public async Task DisableCommunicationsImmediatelyAsync()
    {
        CancellationTokenSource? ctsToCancel = null;

        lock (_stateLock)
        {
            // 1. 统一交由 Stateless 状态机判断与跃迁（会自动触发 NotCommunicating.OnExit() 终止轨道A）
            if (_machine.IsInState(CommunicationsState.DISABLED) ||
                !_machine.CanFire(CommunicationsTrigger.DISABLE))
            {
                return;
            }

            Console.WriteLine("\n[SECS COMM] 🛑 Operator switched to DISABLED. Terminating all SECS-II activity immediately...");

            // 触发状态跃迁 -> Disabled
            _machine.Fire(CommunicationsTrigger.DISABLE);

            // 2. 交换并重置令牌（延迟到锁外 Cancel，避免回调引起锁重入）
            ctsToCancel = _enabledCts;
            _enabledCts = new CancellationTokenSource();

            // 3. 清理未决事务追踪
            int droppedTxCount = _pendingTransactions.Count;
            _pendingTransactions.Clear();
            Console.WriteLine($"  -> Terminated {droppedTxCount} open transactions/conversations.");
        }

        // 4. 在锁外瞬间熔断所有挂起任务与 T3 定时器
        if (ctsToCancel != null)
        {
            ctsToCancel.Cancel();
            ctsToCancel.Dispose();
        }

        // 5. 立即通知内部模块与 UI（无需等待底层 TCP FIN 挥手完成）
        _mediator.Publish("GEM_COMMUNICATION_DISABLED", null, this, EventPriority.High);

        // 6. 异步关闭物理 HSMS Socket 并清空驱动层发送队列
        await _secsStack.DisableAndFlushLinkAsync();
        Console.WriteLine("  -> Physical HSMS link closed and driver outbound queues discarded.");
    }

    // =========================================================================
    // Operator Action: Switch from DISABLED to ENABLED
    // =========================================================================
    public async Task EnableCommunicationsAsync()
    {
        CancellationToken currentToken;

        lock (_stateLock)
        {
            // 1. 统一交由 Stateless 状态机检查并执行跃迁（Disabled -> NotCommunicating）
            if (!_machine.IsInState(CommunicationsState.DISABLED) ||
                !_machine.CanFire(CommunicationsTrigger.ENABLE))
            {
                return;
            }

            Console.WriteLine("\n[SECS COMM] 🟢 Operator switched to ENABLED. Entering [NOT COMMUNICATING] state...");

            // 2. 确保取消令牌处于全新未取消状态
            if (_enabledCts.IsCancellationRequested)
            {
                _enabledCts.Dispose();
                _enabledCts = new CancellationTokenSource();
            }
            currentToken = _enabledCts.Token;

            // 3. 触发状态跃迁（会自动触发 NotCommunicating.OnEntry() 启动轨道 A 的 S1,F13 循环）
            _machine.Fire(CommunicationsTrigger.ENABLE);
        }

        // 4. 通知内部模块与 UI：已进入 ENABLED / NOT COMMUNICATING（UI 指示灯可切为黄色）
        _mediator.Publish("GEM_COMMUNICATION_ENABLED_WAITING", null, this, EventPriority.High);

        // 5. 异步激活底层 HSMS TCP/IP 监听或主动连接
        try
        {
            await _secsStack.EnableLinkAsync(currentToken);
        }
        catch (OperationCanceledException)
        {
            // 刚开启就被瞬间 Disable 取消，属于正常熔断
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SECS COMM ERROR] Failed to start HSMS link: {ex.Message}");
            // 若端口被占用等原因导致底层启动失败，强制熔断回退到 DISABLED 状态
            await DisableCommunicationsImmediatelyAsync();
        }
    }

    #endregion
}



