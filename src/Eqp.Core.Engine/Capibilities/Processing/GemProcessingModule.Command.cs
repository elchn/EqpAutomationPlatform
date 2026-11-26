using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Models;

using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.Processing
{
    public partial class GemProcessingModule
    {
        // =========================================================================
        // 1. Host S2,F41 远程指令入口（经 ControlGuard 门禁保护）
        // =========================================================================
        private void HandleHostRcmdRequest(GemRemoteCommandRequest cmd)
        {
            // 第一重门禁：ControlGuard 校验 ControlState 是否为 ON-LINE / REMOTE
            // 若处于 LOCAL 或 OFFLINE，ControlGuard 自动回复 S2,F42 (HCACK = 2) 并拦截
            _controlGuard.ExecuteForHostRcmd(cmd, () =>
            {
                // 第二重校验：映射 RCMD 字符串到状态机触发器
                if (!TryMapTrigger(cmd.Command, out var trigger))
                {
                    // 不支持的指令名 -> 回复 HCACK = 1 (Command does not exist)
                    PublishRcmdAck(cmd.CorrelationId, hcAck: 1);
                    return;
                }

                // 第三重校验：当前工艺状态是否允许执行该跃迁（例如 IDLE 时不能发 RESUME）
                if (!_machine.Fire(trigger))
                {
                    // 状态机拒绝跃迁 -> 回复 HCACK = 2 (Cannot perform now)
                    Console.WriteLine($"[SECS PROCESS] ⚠️ Rejected RCMD '{cmd.Command}' in state [{_machine.GetFullStatePath()}].");
                    PublishRcmdAck(cmd.CorrelationId, hcAck: 2);
                    return;
                }

                // 全部校验通过 -> 回复 HCACK = 0 (Acknowledge, command has been performed)
                Console.WriteLine($"[SECS PROCESS] ✅ Executed Host RCMD '{cmd.Command}' -> New Path: [{_machine.GetFullStatePath()}]");
                PublishRcmdAck(cmd.CorrelationId, hcAck: 0);
            }, this);
        }

        // =========================================================================
        // 2. 本地 UI 工艺按钮入口（经 ControlGuard 本地锁保护）
        // =========================================================================
        private void HandleLocalUiCommand(string commandName)
        {
            _controlGuard.ExecuteForLocalUi($"工艺操作 [{commandName}]", () =>
            {
                if (TryMapTrigger(commandName, out var trigger))
                {
                    _machine.Fire(trigger);
                }
            });
        }

        private void HandleFullPathChanged(string newFullPath)
        {
            var prevPath = Interlocked.Exchange(ref _lastPath, newFullPath);
            uint ceid = ResolveCeid(_stateMachine.CurrentState);

            var changePayload = new ProcessingStateChangedPayload(prevPath, newFullPath, ceid);
            Console.WriteLine($"[SECS PROCESS] 🔄 {prevPath} -> {newFullPath} (CEID={ceid})");

            // 1. 广播给 UI 刷新工艺画面
            _mediator.Publish(BusTopics.Processing.StateChanged, changePayload, this, EventPriority.Normal);

            // 2. 触发 GEM CEID 上报 (S6,F11 / Spooling)，附带当前完整层级路径 SVID
            var vids = new Dictionary<uint, object>
            {
                [2001] = prevPath,
                [2002] = newFullPath
            };
            _mediator.Publish(
                BusTopics.Gem.TriggerCeid,
                new GemCollectionEventPayload(ceid, $"ProcessingState:{newFullPath}", vids),
                this,
                EventPriority.High);
        }

        private static uint ResolveCeid(ProcessingState state) => state switch
        {
            ProcessingState.IDLE => 100,
            ProcessingState.SETUP => 101,
            ProcessingState.EXECUTING => 102,
            ProcessingState.PAUSING => 103,
            ProcessingState.PAUSED => 104,
            ProcessingState.STOPPING => 105,
            ProcessingState.ABORTING => 106,
            _ => 109
        };

        private static bool TryParseTrigger(string cmdName, out ProcessingTrigger trigger)
        {
            switch (cmdName.Trim().ToUpperInvariant())
            {
                case "START": trigger = ProcessingTrigger.START; return true;
                case "PAUSE": trigger = ProcessingTrigger.PAUSE; return true;
                case "RESUME": trigger = ProcessingTrigger.RESUME; return true;
                case "STOP": trigger = ProcessingTrigger.STOP; return true;
                case "ABORT": trigger = ProcessingTrigger.ABORT; return true;
                default: trigger = default; return false;
            }
        }

        private void PublishRcmdAck(Guid correlationId, byte hcAck)
        {
            _mediator.Publish(BusTopics.Secs.S2F42RcmdAck, new GemRemoteCommandAckPayload
            {
                CorrelationId = correlationId,
                HcAck = hcAck,
                RejectedParams = new Dictionary<string, byte>()
            }, this, EventPriority.High);
        }
    }
}