using Eqp.Core.Abstractions.Models;

namespace Eqp.Core.Abstractions.Interfaces;

public interface ISecsDriverStack : IAsyncDisposable
{
    event Action<SecsMessagePacket> OnPrimaryMessageReceived;
    event Action<bool> OnHsmsConnectionStateChanged; // True = Selected, False = Disconnected
    Task EnableLinkAsync(CancellationToken ct);
    Task DisableAndFlushLinkAsync(); // Immediately closes socket & drops driver-level queues
    Task SendPrimaryAsync(SecsMessagePacket message, CancellationToken ct);
    Task SendReplyAsync(SecsMessagePacket primaryMessage, SecsMessagePacket replyMessage, CancellationToken ct);
    Task<SecsMessagePacket> SendPrimaryAndWaitReplyAsync(SecsMessagePacket message, CancellationToken ct);
}