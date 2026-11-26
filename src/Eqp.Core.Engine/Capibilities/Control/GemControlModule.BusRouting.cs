using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.Control;

public partial class GemControlModule
{
    private readonly PriorityCentralMediator _mediator;
    private Guid _pendingS1F1CorrelationId;
    private void RegisterStrongTypedSubscriptions()
    {
        // 1. 订阅底层通信状态机事件
        _mediator.Subscribe(BusTopics.Comm.Established, () =>
        {
            bool shouldProbe = false;
            lock (_stateLock)
            {
                _isCommunicating = true;

                if (CurrentState == ControlState.ATTEMPT_ONLINE)
                {
                    shouldProbe = true;
                }
                if (shouldProbe)
                {
                    TriggerAttemptOnlineS1F1Probe();
                }
            }
        }, $"{Name}_CommEstablished"); // 若当前正处于 ATTEMPT_ONLINE，立即发起 S1, F1 业务探测

        // 2. 订阅 S1,F1 探测结果（AckCode == 0 表示收到 S1,F2，否则超时/失败）
        _mediator.Subscribe(BusTopics.Control.AttemptOnlineS1F1Ack, ack =>
        {
            lock (_stateLock)
            {
                if (!_machine.IsInState(ControlState.ATTEMPT_ONLINE) || ack.CorrelationId != _pendingS1F1CorrelationId)
                    return;

                var trigger = ack.AckCode == 0 ? ControlTrigger.S1F1_SUCCEEDED : ControlTrigger.S1F1_FAILED;
                if (_machine.CanFire(trigger))
                {
                    _machine.Fire(trigger);
                }
            }
        }, $"{Name}_S1F1Ack");

        _mediator.Subscribe(BusTopics.Comm.Lost, _ =>
        {
            _isCommunicating = false;
            FireSafely(ControlTrigger.COMM_LOST);
        }, $"{Name}_CommLost");

        _mediator.Subscribe(BusTopics.Comm.Disabled, _ =>
        {
            _isCommunicating = false;
            FireSafely(ControlTrigger.COMM_DISABLED);
        }, $"{Name}_CommDisabled");

        // 2. 订阅 Host 控制权切换请求 (S1,F15 / S1,F17)
        _mediator.Subscribe(BusTopics.Control.HostOfflineReq, HandleHostOfflineRequest, $"{Name}_S1F15");
        _mediator.Subscribe(BusTopics.Control.HostOnlineReq, HandleHostOnlineRequest, $"{Name}_S1F17");

        // 3. 订阅 Host 远程控制指令 (S2,F41) 执行权限防火墙拦截
        _mediator.Subscribe(BusTopics.Secs.S2F41RcmdReq, HandleRemoteCommandFirewall, $"{Name}_S2F41Guard");
    }

    private void TriggerAttemptOnlineS1F1Probe()
    {
        var corrId = Guid.NewGuid();
        _pendingS1F1CorrelationId = corrId;
        Console.WriteLine($"[SECS CONTROL] 🔍 Probing Host via S1,F1 (Are You There) in ATTEMPT_ONLINE (CorrId: {corrId})...");
        _mediator.Publish(BusTopics.Control.AttemptOnlineS1F1Req, new GemSimpleCommandRequest(corrId), this, EventPriority.High);
    }
}
