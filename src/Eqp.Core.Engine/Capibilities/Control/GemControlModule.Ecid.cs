using Eqp.Core.Abstractions.Models;
using Microsoft.Extensions.Options;

namespace Eqp.Core.Engine.Capibilities.Control;

public partial class GemControlModule
{
    private readonly IOptionsMonitor<GemEcidOptions>? _optionsMonitor;
    private readonly IDisposable? _optionsSubscription;

    /// <summary>
    /// 应用并热重载控制状态机配置（ECID 104 / ECID 105）
    /// </summary>
    private void ApplyControlOptions(GemEcidOptions opts)
    {
        _defaultOnlineSubstate = NormalizeOnlineSubstate(opts.OnlineSubstate);
        _commLostFallbackState = NormalizeFallbackState(opts.FallbackControlState);

        Console.WriteLine(
            $"[SECS CONTROL CONFIG] Updated: DefaultOnline={_defaultOnlineSubstate} (ECID 104={opts.DefaultOnlineSubstate}), " +
            $"CommLostFallback={_commLostFallbackState} (ECID 105={opts.CommLostFallbackState})");
    }

    /// <summary>
    /// 规范化开机后的默认子状态（仅允许 OFFLINE 下的三个具体子状态，默认为 EQUIPMENT_ONLINE）
    /// </summary>
    private static ControlState NormalizeControlState(ControlState state) =>
       state is ControlState.ATTEMPT_ONLINE or ControlState.HOST_OFFLINE or ControlState.EQUIPMENT_OFFLINE
            ? state
            : ControlState.EQUIPMENT_OFFLINE;

    /// <summary>
    /// 规范化进入 ON-LINE 后的默认子状态（仅允许 LOCAL 或 REMOTE，默认回退为 REMOTE）
    /// </summary>
    private static ControlState NormalizeOnlineSubstate(ControlState state) =>
        state is ControlState.LOCAL or ControlState.REMOTE
            ? state
            : ControlState.REMOTE;

    /// <summary>
    /// 规范化通信中断时的自动退守状态（仅允许 OFFLINE 下的三个具体子状态，默认回退为 ATTEMPT_ONLINE）
    /// </summary>
    private static ControlState NormalizeFallbackState(ControlState state) =>
        state is ControlState.ATTEMPT_ONLINE or ControlState.HOST_OFFLINE or ControlState.EQUIPMENT_OFFLINE
            ? state
            : ControlState.ATTEMPT_ONLINE;

}
