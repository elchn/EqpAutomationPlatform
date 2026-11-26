using Eqp.Core.Abstractions.Models;

namespace Eqp.Core.Engine.Capibilities.Communications;

partial class GemCommunicationModule
{
    /// <summary>
    /// 轨道 A 核心后台引擎：驱动 WAIT_CRA 发送 S1,F13 与 WAIT_DELAY 退避重试循环
    /// </summary>
    private async Task RunEquipmentInitiatedHandshakeLoopAsync(CancellationToken trackToken)
    {
        await Task.Yield();

        Console.WriteLine("[TRACK A] 🔄 Equipment-initiated S1,F13 handshake loop started (State: WAIT_CRA).");

        while (!trackToken.IsCancellationRequested && _machine.IsInState(CommunicationsState.NOT_COMMUNICATING))
        {
            EquipInitiatedCommunicationsState? currentSubState;
            lock (_syncRoot)
            {
                currentSubState = _equipInitiatedConnection?.State;
            }

            if (currentSubState == null) break;

            // =================================================================
            // 状态 1：WAIT_CRA（发送 S1,F13 并等待 Host 的 S1,F14 回复）
            // =================================================================
            if (currentSubState == EquipInitiatedCommunicationsState.WAIT_CRA)
            {
                var s1f13Packet = new SecsMessagePacket
                {
                    Stream = 1,
                    Function = 13,
                    ReplyExpected = true,
                    BodyItems = new Dictionary<string, object>
                    {
                        ["MDLN"] = "CV_METROLOGY_01",
                        ["SOFTREV"] = "1.0.0"
                    }
                };

                try
                {
                    Console.WriteLine("[TRACK A -> WAIT_CRA] 📤 Sending Equipment-initiated S1,F13...");
                    var reply = await _secsStack.SendPrimaryAndWaitReplyAsync(s1f13Packet, trackToken);

                    // 校验收到的 Secondary 是否为 S1,F14 且 COMMACK == 0 (Accepted)
                    if (reply.Stream == 1 && reply.Function == 14 && ExtractCommAck(reply) == 0)
                    {
                        Console.WriteLine("[TRACK A] ✅ Received S1,F14 (COMMACK=0). Handshake succeeded!");
                        TriggerEquipTrackSafely(CommunicationsTrigger.S1F14COMMACK0_RECEIVED);
                        TryNotifyParentCompleted(); // 原子抢占跃迁父状态机至 COMMUNICATING
                        break; // 握手成功，退出后台循环
                    }
                    else
                    {
                        // Host 回复了 COMMACK != 0（拒绝建连）-> 触发转换 6 进入 WAIT_DELAY
                        Console.WriteLine("[TRACK A] ⚠️ Host rejected S1,F13 (COMMACK != 0). Transitioning to WAIT_DELAY.");
                        TriggerEquipTrackSafely(CommunicationsTrigger.CONNECTION_TRANSACTION_FAILURE);
                    }
                }
                catch (OperationCanceledException)
                {
                    // 轨道 B 抢先握手成功，或操作员点击了 DISABLED，正常退出循环
                    break;
                }
                catch (Exception ex)
                {
                    // 发送失败（如 HSMS 未连接、T3 超时、Socket 异常）-> 触发转换 6 进入 WAIT_DELAY
                    Console.WriteLine($"[TRACK A] ❌ S1,F13 transaction failed ({ex.Message}). Transitioning to WAIT_DELAY.");
                    TriggerEquipTrackSafely(CommunicationsTrigger.CONNECTION_TRANSACTION_FAILURE);
                }
            }
            // =================================================================
            // 状态 2：WAIT_DELAY（等待 CommDelay 定时器，支持被转换 8 提前唤醒）
            // =================================================================
            else if (currentSubState == EquipInitiatedCommunicationsState.WAIT_DELAY)
            {
                int delayMs = Math.Max(500, EstablishCommunicationsTimeoutMs);
                Console.WriteLine($"[TRACK A -> WAIT_DELAY] ⏳ Waiting {delayMs}ms before next S1,F13 attempt...");

                using var linkedDelayCts = CreateLinkedDelayTokenSource(trackToken);
                try
                {
                    await Task.Delay(delayMs, linkedDelayCts.Token);

                    // 定时器自然到期 -> 触发转换 7 (COMMDELAY_TIMER_EXPIRED) 跳回 WAIT_CRA
                    TriggerEquipTrackSafely(CommunicationsTrigger.COMMDELAY_TIMER_EXPIRED);
                }
                catch (OperationCanceledException)
                {
                    if (trackToken.IsCancellationRequested)
                    {
                        // 整个 NOT_COMMUNICATING 状态已结束，退出循环
                        break;
                    }
                    // 否则说明是被外部转换 8 (NONS1F13MESSAGE_RECEIVED) 或物理连通瞬间唤醒
                    // 此时状态机已在 OnExit 中跳回 WAIT_CRA，直接进入下一轮 while 循环立即发送 S1,F13
                    Console.WriteLine("[TRACK A] ⚡ WAIT_DELAY interrupted early! Retrying S1,F13 immediately.");
                }
            }
        }
    }

    private static byte ExtractCommAck(SecsMessagePacket s1f14)
    {
        if (s1f14.BodyItems != null && s1f14.BodyItems.TryGetValue("COMMACK", out var ackObj))
        {
            return Convert.ToByte(ackObj);
        }
        return 1; // 缺少 COMMACK 字段按规范视为拒绝
    }

    private CancellationTokenSource CreateLinkedDelayTokenSource(CancellationToken trackToken)
    {
        lock (_syncRoot)
        {
            _delayInterruptCts?.Dispose();
            _delayInterruptCts = new CancellationTokenSource();
            return CancellationTokenSource.CreateLinkedTokenSource(trackToken, _delayInterruptCts.Token);
        }
    }
}
