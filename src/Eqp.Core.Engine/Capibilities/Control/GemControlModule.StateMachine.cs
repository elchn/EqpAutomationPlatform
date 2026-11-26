using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Stateless;

namespace Eqp.Core.Engine.Capibilities.Control;

public partial class GemControlModule
{
    private readonly StateMachine<ControlState, ControlTrigger> _machine;
    private readonly ControlState _defaultControlState = ControlState.OFFLINE;

    private readonly object _stateLock = new();
    public ControlState CurrentState
    {
        get
        {
            lock (_stateLock)
            {
                return _machine.State;
            }
        }
    }

    private volatile bool _isCommunicating;
    private volatile ControlState _defaultOnlineSubstate;
    private volatile ControlState _commLostFallbackState;
    private CancellationTokenSource? _attemptOnlineCts;
    private volatile int _attemptOnlineTimeoutMs = 2000;

    private void ConfigureGemControlStateModel()
    {
        _machine.Configure(ControlState.EQUIPMENT_OFFLINE)
            .SubstateOf(ControlState.OFFLINE)
            .OnEntry(() => NotifyStateChanged(ControlState.EQUIPMENT_OFFLINE, ceid: 1))
            .Permit(ControlTrigger.ATTEMPTING_ONLINE, ControlState.ATTEMPT_ONLINE);
        _machine.Configure(ControlState.ATTEMPT_ONLINE)
            .SubstateOf(ControlState.OFFLINE)
            .OnEntry(
                () =>
                {
                    NotifyStateChanged(ControlState.ATTEMPT_ONLINE, ceid: 2);
                    StartAttemptOnlineWatchdog();
                    // ✅ 当底层通信已建立时，立即发布 AttemptOnlineS1F1Req 探测主机
                    if (_isCommunicating)
                    {
                        TriggerAttemptOnlineS1F1Probe();
                    }
                }
            ).OnExit(() =>
            {
                CancelAttemptOnlineWatchdog(); // ✅ 离开暂态（成功上线、失败或被取消）立即销毁定时器
            })
            .PermitDynamic(ControlTrigger.ATTEMPT_TIMEOUT, () => _commLostFallbackState)
            .PermitDynamic(ControlTrigger.S1F1_FAILED, () => _commLostFallbackState)
            .PermitDynamic(ControlTrigger.S1F1_SUCCEEDED, () => _defaultOnlineSubstate);
        _machine.Configure(ControlState.HOST_OFFLINE)
            .SubstateOf(ControlState.OFFLINE)
            .OnEntry(() => NotifyStateChanged(ControlState.HOST_OFFLINE, ceid: 3))
            .PermitDynamic(ControlTrigger.REQUESTED2ONLINE, () => _defaultOnlineSubstate)
            .PermitDynamic(ControlTrigger.COMM_LOST, () => _commLostFallbackState)
            .Permit(ControlTrigger.SWITCH2OFFLINE, ControlState.EQUIPMENT_OFFLINE);

        _machine.Configure(ControlState.ONLINE)
            .Permit(ControlTrigger.GO_OFFLINE, ControlState.EQUIPMENT_OFFLINE)
            .PermitDynamic(ControlTrigger.COMM_LOST, () => _commLostFallbackState)
            .Permit(ControlTrigger.REQUESTED2OFFLINE, ControlState.HOST_OFFLINE);
        _machine.Configure(ControlState.LOCAL)
            .SubstateOf(ControlState.ONLINE)
            .OnEntry(() => NotifyStateChanged(ControlState.LOCAL, ceid: 4))
            .Permit(ControlTrigger.LOCAL2REMOTE, ControlState.REMOTE);
        _machine.Configure(ControlState.REMOTE)
            .SubstateOf(ControlState.ONLINE)
            .OnEntry(() => NotifyStateChanged(ControlState.REMOTE, ceid: 5))
            .Permit(ControlTrigger.REMOTE2LOCAL, ControlState.LOCAL);

    }

    private void NotifyStateChanged(ControlState newState, uint ceid)
    {
        Console.WriteLine($"[SECS CONTROL] 🎛️ Control State transitioned -> [{newState}] (CEID: {ceid})");

        _mediator.Publish(BusTopics.Control.StateChanged, newState, this, EventPriority.High);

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
        CancelAttemptOnlineWatchdog();
        var cts = new CancellationTokenSource();
        _attemptOnlineCts = cts;
        int timeoutMs = _attemptOnlineTimeoutMs > 0 ? _attemptOnlineTimeoutMs : 5000;

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(timeoutMs, cts.Token);
                lock (_stateLock)
                {
                    if (_machine.IsInState(ControlState.ATTEMPT_ONLINE) && _machine.CanFire(ControlTrigger.ATTEMPT_TIMEOUT))
                    {
                        Console.WriteLine($"[SECS CONTROL] ⏱️ ATTEMPT_ONLINE timed out after {timeoutMs}ms -> Falling back to HOST_OFFLINE.");
                        _pendingS1F1CorrelationId = Guid.Empty;
                        _machine.Fire(ControlTrigger.ATTEMPT_TIMEOUT);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 正常离开 ATTEMPT_ONLINE 时取消定时器，属于预期行为
            }
        });
    }

    private void CancelAttemptOnlineWatchdog()
    {
        var cts = Interlocked.Exchange(ref _attemptOnlineCts, null);
        if (cts != null)
        {
            cts.Cancel();
            cts.Dispose();
        }
    }

    private void FireSafely(ControlTrigger trigger)
    {
        lock (_stateLock)
        {
            if (_machine.CanFire(trigger))
            {
                _machine.Fire(trigger);
            }
        }
    }
}


