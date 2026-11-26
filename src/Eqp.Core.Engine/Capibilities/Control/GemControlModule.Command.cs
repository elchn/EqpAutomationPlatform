using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.Control;

public partial class GemControlModule
{
    // =========================================================================
    // 操作员本地界面触发入口 (UI -> Control State Machine)
    // =========================================================================
    public void SwitchToOnlineByOperator() => FireSafely(ControlTrigger.ATTEMPTING_ONLINE);
    public void SwitchToOfflineByOperator()
    {
        lock (_stateLock)
        {
            if (_machine.IsInState(ControlState.ONLINE))
            {
                // 场景 1：当前处于 ONLINE (LOCAL / REMOTE) -> 终止在线控制会话
                if (_machine.CanFire(ControlTrigger.GO_OFFLINE))
                {
                    _machine.Fire(ControlTrigger.GO_OFFLINE);
                }
            }
            else if (_machine.IsInState(ControlState.OFFLINE))
            {
                // 场景 2：当前已处于 OFFLINE (ATTEMPT_ONLINE / HOST_OFFLINE / EQUIPMENT_OFFLINE) -> 中止尝试并物理锁定
                if (_machine.CanFire(ControlTrigger.SWITCH2OFFLINE))
                {
                    _machine.Fire(ControlTrigger.SWITCH2OFFLINE);
                }
            }
        }
    }

    public void SwitchToLocalByOperator() => FireSafely(ControlTrigger.REMOTE2LOCAL);
    public void SwitchToRemoteByOperator() => FireSafely(ControlTrigger.LOCAL2REMOTE);

    // =========================================================================
    // 主机指令仲裁与权限防火墙
    // =========================================================================
    private void HandleHostOfflineRequest(GemSimpleCommandRequest req)
    {
        bool accepted;
        lock (_stateLock)
        {
            // SEMI E30: 仅在 ONLINE 状态下允许主机请求离线 (OFLACK = 0)
            if (_machine.IsInState(ControlState.ONLINE) && _machine.CanFire(ControlTrigger.REQUESTED2OFFLINE))
            {
                _machine.Fire(ControlTrigger.REQUESTED2OFFLINE);
                accepted = true;
            }
            else
            {
                accepted = false;
            }
        }

        _mediator.Publish(
            BusTopics.Control.HostOfflineAck,
            new GemSimpleAckPayload { CorrelationId = req.CorrelationId, AckCode = accepted ? (byte)0 : (byte)1 },
            this,
            EventPriority.High);
    }

    private void HandleHostOnlineRequest(GemSimpleCommandRequest req)
    {
        bool accepted;
        lock (_stateLock)
        {
            // SEMI E30: 仅当处于 HOST_OFFLINE 且通信已建立时允许主机上线 (ONLACK = 0)；
            // 若操作员已将设备锁定在 EQUIPMENT_OFFLINE，则必须拒绝 (ONLACK = 1)！
            if (_machine.IsInState(ControlState.HOST_OFFLINE) &&
                _isCommunicating &&
                _machine.CanFire(ControlTrigger.REQUESTED2ONLINE))
            {
                _machine.Fire(ControlTrigger.REQUESTED2ONLINE);
                accepted = true;
            }
            else
            {
                accepted = false;
            }
        }

        _mediator.Publish(
            BusTopics.Control.HostOnlineAck,
            new GemSimpleAckPayload { CorrelationId = req.CorrelationId, AckCode = accepted ? (byte)0 : (byte)1 },
            this,
            EventPriority.High);
    }

    private void HandleRemoteCommandFirewall(GemRemoteCommandRequest cmd)
    {
        bool isRemote;
        lock (_stateLock)
        {
            isRemote = _machine.IsInState(ControlState.REMOTE);
        }

        if (!isRemote)
        {
            // 非 REMOTE 状态（如 LOCAL / OFFLINE）：严格拦截下发，直接回复 HCACK = 2 (Cannot perform now)
            Console.WriteLine($"[CONTROL GUARD] 🛡️ Blocked Host S2,F41 '{cmd.Command}' (Current ControlState: {CurrentState}).");
            _mediator.Publish(
                BusTopics.Secs.S2F42RcmdAck,
                new GemRemoteCommandAckPayload
                {
                    CorrelationId = cmd.CorrelationId,
                    HcAck = 2, // 2 = Cannot perform now
                    RejectedParams = new Dictionary<string, byte>()
                },
                this,
                EventPriority.High);
            return;
        }

        // 处于 REMOTE 全自动模式：放行转发给下位机设备执行模块
        Console.WriteLine($"[CONTROL] ✅ Forwarded Host S2,F41 '{cmd.Command}' to Equipment Executor.");
        _mediator.Publish(BusTopics.Control.ExecEquipmentCommand, cmd, this, EventPriority.High);
    }
}
