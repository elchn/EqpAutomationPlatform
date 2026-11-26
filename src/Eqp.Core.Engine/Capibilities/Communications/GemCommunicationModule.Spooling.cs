using Eqp.Core.Abstractions.Events;
using Eqp.Core.Engine.Capibilities.Spooling;

namespace Eqp.Core.Engine.Capibilities.Communications;

partial class GemCommunicationModule
{
    private readonly SpoolingManager _spoolingManager;

    private async Task HandleS6F23SpoolControlAsync(GemSpoolControlRequest req)
    {
        try
        {
            // 1. 先回复 Host S6,F24 (RSDA = 0: Acknowledge)
            await ReplyAndCleanupAsync(req.CorrelationId, replyStream: 6, replyFunction: 24,
                new Dictionary<string, object> { ["RSDA"] = (byte)0 });

            // 2. 根据 RSDC 执行补发 (0 = Transmit) 或清空 (1 = Purge)
            if (req.Rsdc == 0)
            {
                await _spoolingManager.TransmitSpooledMessagesAsync(_secsStack, _enabledCts.Token);
            }
            else
            {
                await _spoolingManager.PurgeSpoolAsync();
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SPOOLING] ❌ Error handling S6F23: {ex.Message}");
        }
    }

}
