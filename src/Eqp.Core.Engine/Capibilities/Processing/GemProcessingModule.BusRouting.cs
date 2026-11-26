using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;


namespace Eqp.Core.Engine.Capibilities.Processing;

public partial class GemProcessingModule : IModule
{
    private readonly PriorityCentralMediator _mediator;

    private void RegisterStrongTypedSubscriptions()
    {
        // 接收来自通信层的 Host S2,F41 远程控制指令
        _mediator.Subscribe(BusTopics.Secs.S2F41RcmdReq, HandleHostRcmdRequest, $"{Name}_HostRcmd");

        // 接收来自本地 HMI 的工艺控制按钮指令
        _mediator.Subscribe<string>(BusTopics.Processing.UiProcessingCommandReq, HandleLocalUiCommand, $"{Name}_UiCmd");
    }



    // =========================================================================
    // 3. 状态变更联动：广播工艺状态 + 触发 GEM CEID 上报 (S6,F11)
    // =========================================================================
    private void HandleProcessingStateChanged(ProcessingStateChangedPayload change)
    {
        Console.WriteLine($"[SECS PROCESS] 🔄 State Changed: {change.PreviousFullPath} -> {change.CurrentFullPath} (CEID: {change.Ceid})");

        // 1) 广播给 UI 刷新工艺画面与 SVID 缓存更新
        _mediator.Publish(BusTopics.Processing.StateChanged, change, this, EventPriority.Normal);

        // 2) 触发 GEM 采集事件报告 -> 若在线则发 S6,F11，若断线则自动进入 Spooling 落盘缓存
        var attachedVids = new Dictionary<uint, object>
        {
            [2001] = change.PreviousFullPath, // SVID 2001: Previous Process State Path
            [2002] = change.CurrentFullPath   // SVID 2002: Current Process State Path
        };

        _mediator.Publish(
            BusTopics.Gem.TriggerCeid,
            new GemCollectionEventPayload(change.Ceid, $"ProcessingState:{change.CurrentFullPath}", attachedVids),
            this,
            EventPriority.High);
    }


    private static bool TryMapTrigger(string cmdName, out ProcessingTrigger trigger)
    {
        switch (cmdName.Trim().ToUpperInvariant())
        {
            case "START":
                trigger = ProcessingTrigger.START;
                return true;
            case "PAUSE":
                trigger = ProcessingTrigger.PAUSE;
                return true;
            case "RESUME":
                trigger = ProcessingTrigger.RESUME;
                return true;
            case "ABORT":
            case "STOP":
                trigger = ProcessingTrigger.ABORT;
                return true;
            default:
                trigger = default;
                return false;
        }
    }

}
