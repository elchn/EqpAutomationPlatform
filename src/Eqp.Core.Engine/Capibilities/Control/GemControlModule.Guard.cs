using Eqp.Core.Abstractions.Commands;
using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.Control;

/// <summary>
/// 声明式控制状态权限校验辅助器 (Declarative Control State Guard)
/// 统一收口 SEMI E30 ControlState 对 Host 指令与本地 UI 操作的权限仲裁及标准拒绝回复。
/// </summary>
public sealed class ControlGuard
{
    private readonly GemControlModule _controlModule;
    private readonly PriorityCentralMediator _mediator;

    public ControlGuard(GemControlModule controlModule, PriorityCentralMediator mediator)
    {
        _controlModule = controlModule;
        _mediator = mediator;
    }

    /// <summary>
    /// 通用声明式校验：检查当前状态是否满足允许集合
    /// </summary>
    public bool TryExecute(
        Func<ControlState, bool> predicate,
        Action onAllowed,
        Action<ControlState>? onDenied = null)
    {
        var currentState = _controlModule.CurrentState;
        if (predicate(currentState))
        {
            onAllowed();
            return true;
        }

        onDenied?.Invoke(currentState);
        return false;
    }

    // =========================================================================
    // 1. Host 远程控制指令守卫 (S2,F41 -> 自动回复 S2,F42 HCACK = 2)
    // =========================================================================
    public bool ExecuteForHostRcmd(GemRemoteCommandRequest cmd, Action onAllowed, IModule? sender = null)
    {
        return TryExecute(
            predicate: state => state == ControlState.REMOTE,
            onAllowed: onAllowed,
            onDenied: state =>
            {
                Console.WriteLine($"[CONTROL GUARD] 🛡️ Denied Host RCMD '{cmd.Command}' in state [{state}]. Replying HCACK=2.");
                _mediator.Publish(
                    BusTopics.Secs.S2F42RcmdAck,
                    new GemRemoteCommandAckPayload
                    {
                        CorrelationId = cmd.CorrelationId,
                        HcAck = 2, // SEMI E5: 2 = Cannot perform now
                        RejectedParams = new Dictionary<string, byte>()
                    },
                    sender,
                    EventPriority.High);
            });
    }

    // =========================================================================
    // 2. Host 修改设备常量守卫 (S2,F15 -> 自动回复 S2,F16 EAC = 2)
    // =========================================================================
    public bool ExecuteForHostEcidWrite(HostEcidWriteRequest req, Action onAllowed, IModule? sender = null)
    {
        return TryExecute(
            predicate: state => state == ControlState.REMOTE,
            onAllowed: onAllowed,
            onDenied: state =>
            {
                Console.WriteLine($"[CONTROL GUARD] 🛡️ Denied Host ECID write (ID:{req.Ecid}) in state [{state}]. Replying EAC=2.");
                _mediator.Publish(
                    BusTopics.Secs.S2F15WriteAck,
                    new GemWriteAckPayload
                    {
                        Vid = (uint)req.Ecid,
                        Success = false,
                        EacCode = 2, // SEMI E5: 2 = Busy / Cannot perform now
                        CorrelationId = req.CorrelationId
                    },
                    sender,
                    EventPriority.High);
            });
    }

    // =========================================================================
    // 3. 本地 UI 操作守卫 (REMOTE 模式下严格禁止本地抢占，自动推送 UI 告警提示)
    // =========================================================================
    public bool ExecuteForLocalUi(
        string actionDescription,
        Action onAllowed,
        Action<string>? onWarning = null)
    {
        return TryExecute(
            predicate: state => state != ControlState.REMOTE,
            onAllowed: onAllowed,
            onDenied: state =>
            {
                string msg = $"操作 [{actionDescription}] 被拦截：设备当前处于 [ON-LINE / REMOTE] 自动调度模式，请先切换至 LOCAL 或 OFF-LINE。";
                Console.WriteLine($"[CONTROL GUARD] ⚠️ {msg}");
                onWarning?.Invoke(msg);
            });
    }
}
