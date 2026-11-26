using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.Communications;

public partial class GemCommunicationModule
{
    private readonly PriorityCentralMediator _mediator;

    private void RegisterStrongTypedSubscriptions()
    {
        // 1. 本地 UI 启停控制
        _mediator.Subscribe(BusTopics.Ui.EnableComm, () => { _ = EnableCommunicationsAsync(); }, $"{Name}_Enable");
        _mediator.Subscribe(BusTopics.Ui.DisableComm, () => { _ = DisableCommunicationsImmediatelyAsync(); }, $"{Name}_Disable");


        // 2. 控制状态机 S1,F16 / S1,F18 响应回传
        _mediator.Subscribe(BusTopics.Control.HostOfflineAck, ack =>
            _ = ReplyAndCleanupAsync(ack.CorrelationId, 1, 16, new Dictionary<string, object> { ["OFLACK"] = ack.AckCode }), $"{Name}_S1F16");

        _mediator.Subscribe(BusTopics.Control.HostOnlineAck, ack =>
            _ = ReplyAndCleanupAsync(ack.CorrelationId, 1, 18, new Dictionary<string, object> { ["ONLACK"] = ack.AckCode }), $"{Name}_S1F18");

        // 3. 远程指令 S2,F42 响应回传
        _mediator.Subscribe(BusTopics.Secs.S2F42RcmdAck, ack =>
            _ = ReplyAndCleanupAsync(ack.CorrelationId, 2, 42, new Dictionary<string, object>
            {
                ["HCACK"] = ack.HcAck,
                ["CP_ERR_LIST"] = ack.RejectedParams
            }), $"{Name}_S2F42");

        // 4. SVID / ECID 读写响应回传
        _mediator.Subscribe(BusTopics.Secs.S1F3SvidQueryAck, ack =>
            _ = ReplyAndCleanupAsync(ack.CorrelationId, 1, 4, new Dictionary<string, object> { ["SV_LIST"] = ack.Values }), $"{Name}_S1F4");

        _mediator.Subscribe(BusTopics.Secs.S2F13EcidQueryAck, ack =>
            _ = ReplyAndCleanupAsync(ack.CorrelationId, 2, 14, new Dictionary<string, object> { ["ECV_LIST"] = ack.Values }), $"{Name}_S2F14");

        _mediator.Subscribe(BusTopics.Secs.S2F15WriteAck, ack =>
            _ = ReplyAndCleanupAsync(ack.CorrelationId, 2, 16, new Dictionary<string, object> { ["EAC"] = ack.EacCode }), $"{Name}_S2F16");

        // 5. 主动出站上报 (S6,F11 事件报告 / S5,F1 报警)
        _mediator.Subscribe(BusTopics.Secs.SendS6F11Packet, pkt => _ = SendPrimaryAsync(pkt), $"{Name}_S6F11");
        _mediator.Subscribe(BusTopics.Secs.SendS5F1AlarmReport, pkt => _ = SendPrimaryAsync(pkt), $"{Name}_S5F1");

        // 6. 配置热重载
        _mediator.Subscribe(BusTopics.Secs.EcidConfigReloaded, ApplyUpdatedEcidOptions, $"{Name}_EcidReload");
    }
}
