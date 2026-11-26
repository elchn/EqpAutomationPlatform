using Eqp.Core.Abstractions.Models;
using Microsoft.Extensions.Options;

namespace Eqp.Core.Engine.Capibilities.Communications;

partial class GemCommunicationModule
{
    private readonly IOptionsMonitor<GemEcidOptions> _ecidOptionsMonitor;
    private readonly IDisposable? _optionsChangeSubscription;

    /// <summary>
    /// 热重载应用最新的 ECID 配置参数
    /// </summary>
    private void ApplyUpdatedEcidOptions(GemEcidOptions updatedOptions)
    {
        int oldTimeout = EstablishCommunicationsTimeoutMs;
        int newTimeout = Math.Max(500, updatedOptions.EstablishCommunicationsTimeoutMs);

        if (oldTimeout == newTimeout) return;

        EstablishCommunicationsTimeoutMs = newTimeout;
        Console.WriteLine($"[SECS ECID HOT-RELOAD] 🔄 EstablishCommunicationsTimeoutMs updated: {oldTimeout}ms -> {newTimeout}ms.");

        // 进阶优化：如果当前轨道 A 正卡在 WAIT_DELAY 倒计时中（例如从 60000ms 改小为 2000ms），
        // 触发 COMMDELAY_TIMER_EXPIRED 立即唤醒并按新周期重新开始，无需傻等旧的 60 秒！
        if (_machine.IsInState(CommunicationsState.NOT_COMMUNICATING) && newTimeout < oldTimeout)
        {
            Console.WriteLine("[SECS ECID HOT-RELOAD] ⚡ New timeout is shorter; waking up active WAIT_DELAY timer.");
            TriggerEquipTrackSafely(CommunicationsTrigger.COMMDELAY_TIMER_EXPIRED);
        }
    }
}
