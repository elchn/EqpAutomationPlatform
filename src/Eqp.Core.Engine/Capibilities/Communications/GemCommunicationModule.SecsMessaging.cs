using Eqp.Core.Abstractions.Commands;
using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Events;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.Spooling;
using System.Collections.Concurrent;

namespace Eqp.Core.Engine.Capibilities.Communications;

public partial class GemCommunicationModule
{
    private readonly ISecsDriverStack _secsStack;

    // Tracks all open Primary -> Secondary transactions (SystemBytes)
    private readonly ConcurrentDictionary<Guid, SecsMessagePacket> _pendingTransactions = new();

    private void HandleInboundPrimaryMessage(SecsMessagePacket msg)
    {
        var currentState = _machine.State;

        // 1. 第一道防线： Instantly drop any trailing socket packets if operator just clicked DISABLED
        if (currentState == CommunicationsState.DISABLED)
        {
            Console.WriteLine($"[COMM GUARD] Ignored trailing inbound S{msg.Stream}F{msg.Function} (State is DISABLED).");
            return;
        }

        // 2. 第二道防线：NOT_COMMUNICATING 状态下的 SEMI E30 特殊处理
        if (currentState == CommunicationsState.NOT_COMMUNICATING)
        {
            // 2a. 收到 Host 主动发起的 S1,F13 (Establish Communications Request) -> 触发轨道 B
            if (msg.Stream == 1 && msg.Function == 13)
            {
                HandleHostInitiatedS1F13(msg);
                return;
            }

            // 2b. 收到非 S1,F13 报文：
            //     ① 发送 Stream 9 诊断反馈给 Host（S9,Fx 在 NOT_COMMUNICATING 出站白名单内）
            //     ② 执行 SEMI E30 转换 8，驱动轨道 A 提前结束 WAIT_DELAY 立即重试 S1,F13
            Console.WriteLine($"[COMM GUARD] Rejected S{msg.Stream}F{msg.Function} in NOT_COMMUNICATING -> Sending S9 diagnostic & triggering Transition 8.");
            byte s9Func = IsSupportedInCommunicating(msg.Stream, msg.Function, out var errFunc) ? (byte)5 : errFunc;
            _ = SendStream9ErrorAsync(msg, errorFunction: s9Func, _enabledCts.Token);
            TriggerEquipTrackSafely(CommunicationsTrigger.NONS1F13MESSAGE_RECEIVED);
            return;
        }

        // 3. 第三道防线：COMMUNICATING 状态下的常规业务报文处理
        // 检查是否为本设备支持的合法 Stream/Function，若不支持则回复 S9,F3 (Unrecognized Stream) 或 S9,F5 (Unrecognized Function)
        if (!IsSupportedInCommunicating(msg.Stream, msg.Function, out var s9ErrorFunction))
        {
            _ = SendStream9ErrorAsync(msg, errorFunction: s9ErrorFunction, _enabledCts.Token);
            return;
        }

        // 4.Track open transaction
        Guid correlationId = Guid.NewGuid();
        if (msg.ReplyExpected)
        {
            _pendingTransactions[correlationId] = msg;
        }

        RouteToMediator(msg, correlationId);
    }

    // =========================================================================
    // 轨道 B 处理器：处理 Host 发来的 S1,F13 并仲裁跃迁至 COMMUNICATING
    // =========================================================================
    private async void HandleHostInitiatedS1F13(SecsMessagePacket s1f13Msg)
    {
        Console.WriteLine("[SECS HANDSHAKE] 📥 Received Host-initiated S1,F13.");
        CancellationToken currentToken = _enabledCts.Token;

        var s1f14Reply = new SecsMessagePacket
        {
            Stream = 1,
            Function = 14,
            ReplyExpected = false,
            BodyItems = new Dictionary<string, object>
            {
                ["COMMACK"] = (byte)0, // 0 = Accepted
                ["MDLN"] = "CV_METROLOGY_01",
                ["SOFTREV"] = "1.0.0"
            }
        };

        try
        {
            // 1. 先物理发送 S1,F14 (COMMACK=0) 给 Host
            await _secsStack.SendReplyAsync(s1f13Msg, s1f14Reply, currentToken);

            // 2. 确认 S1,F14 发送成功后，再安全触发轨道 B 跃迁进入 COMMUNICATING
            lock (_syncRoot)
            {
                if (_hostInitiatedConnection != null &&
                    _hostInitiatedConnection.CanFire(CommunicationsTrigger.S1F13_RECEIVED))
                {
                    _hostInitiatedConnection.Fire(CommunicationsTrigger.S1F13_RECEIVED);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 发送途中操作员点击了 DISABLED，静默退出，绝不跃迁状态
        }
        catch (Exception ex)
        {
            // 网络闪断导致 S1,F14 发送失败：保持在 NOT_COMMUNICATING 等待重试，防止与 Host 状态失步
            Console.WriteLine($"[SECS HANDSHAKE] ❌ Failed to send S1,F14 reply: {ex.Message}");
        }
    }


    private void TriggerEquipTrackSafely(CommunicationsTrigger trigger)
    {
        lock (_syncRoot)
        {
            if (_equipInitiatedConnection != null && _equipInitiatedConnection.CanFire(trigger))
            {
                _equipInitiatedConnection.Fire(trigger);
            }
        }
    }

    private bool IsSupportedInNotCommunicating(byte stream, byte function)
    {
        return (stream == 1 && (function == 13 || function == 14)) || stream == 9;
    }

    // 1. 定义本设备支持接收的所有 Primary (奇数 Function) 报文白名单
    //    Key = Stream, Value = 该 Stream 下支持的所有奇数 Function 集合
    private static readonly Dictionary<byte, HashSet<byte>> SupportedInboundPrimaryMessages = new()
    {
        // Stream 1: 设备状态与通信建立
        [1] = new HashSet<byte>
        {
            1,  // S1,F1: Are You There Request (在线状态查询)
            3,  // S1,F3: Selected Equipment Status Request (SVID 查询)
            11, // S1,F11: Status Variable Namelist Request (SVID 列表与单位查询)
            13, // S1,F13: Establish Communications Request (建立通信请求)
            15, // S1,F15: Request OFF-LINE (请求切换至离线)
            17  // S1,F17: Request ON-LINE (请求切换至在线)
        },

        // Stream 2: 设备控制与常量配置
        [2] = new HashSet<byte>
        {
            13, // S2,F13: Equipment Constant Request (ECID 读取)
            15, // S2,F15: New Equipment Constant Send (ECID 远程修改)
            17, // S2,F17: Date and Time Request (时间同步查询)
            29, // S2,F29: Equipment Constant Namelist Request (ECID 名称/Min/Max 查询)
            31, // S2,F31: Date and Time Set Request (主机校时)
            33, // S2,F33: Define Report (动态定义报告 RPTID)
            35, // S2,F35: Link Event Report (绑定事件 CEID 与报告 RPTID)
            37, // S2,F37: Enable/Disable Event Report (启用/禁用事件上报)
            41, // S2,F41: Host Command Send (远程控制指令，如 START/STOP)
            49  // S2,F49: Enhanced Remote Command (增强型远程指令，如带复杂参数的作业下发)
        },

        // Stream 5: 报警管理
        [5] = new HashSet<byte>
        {
            3,  // S5,F3: Enable/Disable Alarm Send (启用/禁用报警上报)
            5,  // S5,F5: List Alarms Request (查询设备所有报警定义)
            7   // S5,F7: List Enabled Alarms Request (查询当前已启用的报警)
        },

        // Stream 6: 数据采集与断线缓存 (Spooling)
        [6] = new HashSet<byte>
        {
            15, // S6,F15: Event Report Request (主机主动轮询某个 CEID 的报告)
            23  // S6,F23: Purge/Transmit Spool Request (指令补发或清空断线缓存)
        },

        // Stream 7: 工艺配方 (Recipe / Process Program) 管理
        [7] = new HashSet<byte>
        {
            1,  // S7,F1: Process Program Load Inquire (配方下载空间预申请)
            3,  // S7,F3: Process Program Send (配方下载)
            5,  // S7,F5: Process Program Request (配方上传)
            17, // S7,F17: Delete Process Program Send (删除指定配方)
            19  // S7,F19: Current EPPD Request (查询设备当前所有配方列表)
        }
    };

    /// <summary>
    /// 校验入站报文在 COMMUNICATING 状态下是否受支持，并返回对应的 SEMI E5 Stream 9 错误码
    /// </summary>
    /// <returns>true 表示合法支持；false 表示不支持，同时通过 out 参数输出应回复的 S9Fx 功能码</returns>
    private bool IsSupportedInCommunicating(byte stream, byte function, out byte s9ErrorFunction)
    {
        s9ErrorFunction = 0;

        // 规则 1：入站请求必须是 Primary Message（奇数 Function）。
        // 如果收到未预期的偶数 Secondary 回复报文，按 SEMI E5 应回复 S9,F13 (Conversation Timeout) 或直接忽略
        if (function % 2 == 0)
        {
            s9ErrorFunction = 5; // Unrecognized Function Type
            return false;
        }

        // 规则 2：检查 Stream 是否受支持 -> 不支持则回复 S9,F3 (Unrecognized Stream Type)
        if (!SupportedInboundPrimaryMessages.TryGetValue(stream, out var supportedFunctions))
        {
            s9ErrorFunction = 3;
            return false;
        }

        // 规则 3：Stream 支持，但该 Function 未实现 -> 回复 S9,F5 (Unrecognized Function Type)
        if (!supportedFunctions.Contains(function))
        {
            s9ErrorFunction = 5;
            return false;
        }

        return true;
    }

    private async Task SendStream9ErrorAsync(SecsMessagePacket offendingMsg, byte errorFunction, CancellationToken ct)
    {
        // 修正点：允许在 NOT_COMMUNICATING 和 COMMUNICATING（即所有 ENABLED 状态）下发送，仅在 DISABLED 时拦截
        if (_machine.State == CommunicationsState.DISABLED || ct.IsCancellationRequested)
        {
            return;
        }

        byte[] mhead = BuildSecsMessageHeaderBytes(offendingMsg);

        var s9Packet = new SecsMessagePacket
        {
            Stream = 9,
            Function = errorFunction,
            ReplyExpected = false, // W-Bit 必须为 0
            BodyItems = new Dictionary<string, object>
            {
                ["MHEAD"] = mhead
            }
        };

        try
        {
            Console.WriteLine($"[SECS S9 ERROR] ⚠️ Sending S9F{errorFunction} in response to S{offendingMsg.Stream}F{offendingMsg.Function} (State: {_machine.State}, SysBytes: {offendingMsg.SystemBytes}).");
            await _secsStack.SendPrimaryAsync(s9Packet, ct);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Console.WriteLine($"[SECS S9 ERROR] Failed to transmit S9F{errorFunction}: {ex.Message}");
        }
    }

    /// <summary>
    /// 按照 SEMI E5 / E37 (HSMS) 规范重建引发错误的原始报文 10 字节消息头 (MHEAD)
    /// </summary>
    private static byte[] BuildSecsMessageHeaderBytes(SecsMessagePacket msg)
    {
        byte[] header = new byte[10];

        // Byte 0-1: Session ID / Device ID (大端序 Big-Endian，默认 0)
        ushort deviceId = 0;
        header[0] = (byte)(deviceId >> 8);
        header[1] = (byte)(deviceId & 0xFF);

        // Byte 2: W-Bit (最高位) + Stream (低7位)
        header[2] = (byte)((msg.ReplyExpected ? 0x80 : 0x00) | (msg.Stream & 0x7F));

        // Byte 3: Function
        header[3] = msg.Function;

        // Byte 4-5: PType = 0x00 (SECS-II), SType = 0x00 (Data Message)
        header[4] = 0x00;
        header[5] = 0x00;

        // Byte 6-9: 原始报文的 4 字节 SystemBytes (大端序 Big-Endian)
        uint sysBytes = msg.SystemBytes;
        header[6] = (byte)((sysBytes >> 24) & 0xFF);
        header[7] = (byte)((sysBytes >> 16) & 0xFF);
        header[8] = (byte)((sysBytes >> 8) & 0xFF);
        header[9] = (byte)(sysBytes & 0xFF);

        return header;
    }

    /// <summary>
    /// 原子取出并移除挂起的事务，组装 Secondary 报文发回 Host，彻底防止内存泄漏与重复回复
    /// </summary>
    private async Task ReplyAndCleanupAsync(
        Guid? correlationId,
        byte replyStream,
        byte replyFunction,
        Dictionary<string, object> bodyItems)
    {
        if (!correlationId.HasValue) return;

        // 1. 原子取出并删除追踪记录（保证同一笔请求绝不会触发两次回复）
        if (!_pendingTransactions.TryRemove(correlationId.Value, out var originalPrimaryMsg))
        {
            Console.WriteLine($"[COMM REPLY WARN] CorrelationId {correlationId} not found (already replied or flushed by Disable).");
            return;
        }

        // 2. 防火墙检查：若在业务处理期间操作员点击了 DISABLED，直接丢弃回复
        if (_machine.State == CommunicationsState.DISABLED)
        {
            Console.WriteLine($"[COMM GUARD] Dropped outbound reply S{replyStream}F{replyFunction} (State is DISABLED).");
            return;
        }

        // 3. 如果原报文未要求回复 (W-Bit = 0)，则无需发送 Secondary 报文
        if (!originalPrimaryMsg.ReplyExpected) return;

        // 4. 组装 Secondary 报文（携带原报文的 SystemBytes 以便 Host 匹配事务）
        var secondaryPacket = new SecsMessagePacket
        {
            Stream = replyStream,
            Function = replyFunction,
            ReplyExpected = false, // Secondary 报文 W-Bit 永远为 0
            SystemBytes = originalPrimaryMsg.SystemBytes,
            BodyItems = bodyItems
        };

        try
        {
            await _secsStack.SendReplyAsync(originalPrimaryMsg, secondaryPacket, _enabledCts.Token);
            Console.WriteLine($"[SECS REPLY] 📤 Sent S{replyStream}F{replyFunction} (SysBytes: {originalPrimaryMsg.SystemBytes}).");
        }
        catch (OperationCanceledException)
        {
            // 发送瞬间被 Disable 熔断，静默退出
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SECS REPLY ERROR] Failed to send S{replyStream}F{replyFunction}: {ex.Message}");
        }
    }


    /// <summary>
    /// 设备主动出站发送 Primary 报文统一总闸门 (Equipment -> Host)
    /// </summary>
    public async Task SendPrimaryAsync(SecsMessagePacket packet)
    {
        var currentState = _machine.State;
        CancellationToken currentToken = _enabledCts.Token;

        // =====================================================================
        // 1. 第一道防线：DISABLED 状态下绝对禁止任何出站报文
        // =====================================================================
        if (currentState == CommunicationsState.DISABLED || currentToken.IsCancellationRequested)
        {
            Console.WriteLine($"[COMM OUTBOUND GUARD] Dropped outbound S{packet.Stream}F{packet.Function} (State is DISABLED).");
            return;
        }

        // =====================================================================
        // 2. 第二道防线：NOT_COMMUNICATING 状态下的白名单与 Spooling 分流
        // =====================================================================
        if (currentState == CommunicationsState.NOT_COMMUNICATING)
        {
            // SEMI E30 出站白名单：仅允许 S1,F13 (建立通信请求) 和 Stream 9 (S9,Fx 错误诊断)
            bool isAllowedInNotComm = (packet.Stream == 1 && packet.Function == 13) || (packet.Stream == 9);

            if (!isAllowedInNotComm)
            {
                // 交由你现有的 SpoolingManager 拦截并落盘（支持 Stream 5/6 及 OverwriteOnFull 策略）
                if (_spoolingManager.TryInterceptAndSpool(packet))
                {
                    Console.WriteLine($"[COMM -> SPOOL] Diverted S{packet.Stream}F{packet.Function} to SpoolingManager (State is NOT_COMMUNICATING).");
                    return; // 已被成功写入本地 Spool 磁盘缓存，无需发往网络
                }
                // 若该报文既不在白名单中，也不属于允许 Spooling 的 Stream，则直接丢弃
                Console.WriteLine($"[COMM GUARD] Dropped non-spoolable S{packet.Stream}F{packet.Function} in NOT_COMMUNICATING.");
                return;
            }
        }

        // =====================================================================
        // 3. 第三道防线：COMMUNICATING 状态下，若 Spool 仍处于 TransmitSpool 补发中，
        //    继续调用 TryInterceptAndSpool 排入队尾，严格保障 SEMI E30 FIFO 因果顺序
        // =====================================================================
        if (currentState == CommunicationsState.COMMUNICATING &&
            _spoolingManager.CurrentState == SpoolState.TransmitSpool)
        {
            if (_spoolingManager.TryInterceptAndSpool(packet))
            {
                return;
            }
        }

        // =====================================================================
        // 4. 执行底层物理发送（根据 ReplyExpected 区分是否等待 Secondary 回复）
        // =====================================================================
        try
        {
            if (packet.ReplyExpected)
            {
                // 需要 Host 回复的 Primary 报文（如 S1F13, S6F11(W=1), S5F1(W=1)）
                var reply = await _secsStack.SendPrimaryAndWaitReplyAsync(packet, currentToken);
                HandleSecondaryReply(packet, reply);
            }
            else
            {
                // 单向通知 Primary 报文（如 S9Fx 或 W-Bit=0 的事件报告）
                await _secsStack.SendPrimaryAsync(packet, currentToken);
                Console.WriteLine($"[SECS OUTBOUND] 📤 Sent one-way Primary S{packet.Stream}F{packet.Function}.");
            }
        }
        catch (OperationCanceledException)
        {
            // 发送或等待回复期间操作员点击了 DISABLED，属于正常硬熔断，静默退出
        }
        catch (TimeoutException ex)
        {
            // T3 回复超时：发送 S9,F9 (Transaction Timer Timeout) 并记录日志
            Console.WriteLine($"[SECS T3 TIMEOUT] Primary S{packet.Stream}F{packet.Function} timed out: {ex.Message}");
            _ = SendStream9ErrorAsync(packet, errorFunction: 9, currentToken);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[SECS OUTBOUND ERROR] Failed to send S{packet.Stream}F{packet.Function}: {ex.Message}");
        }
    }

    /// <summary>
    /// 处理设备主动发出 Primary 报文后收到的 Secondary 回复（如 S6F12, S5F2）
    /// </summary>
    private void HandleSecondaryReply(SecsMessagePacket primary, SecsMessagePacket secondary)
    {
        Console.WriteLine($"[SECS SECONDARY] 📥 Received S{secondary.Stream}F{secondary.Function} for Primary S{primary.Stream}F{primary.Function}.");
        // 可在此根据需要解析 ACKC6 / ACKC5 并通知内部业务模块
    }

    /// <summary>
    /// 防腐层路由表：将底层 SECS-II 报文解析为强类型领域命令/查询并发布到 PriorityCentralMediator
    /// </summary>
    private void RouteToMediator(SecsMessagePacket msg, Guid correlationId)
    {
        var body = msg.BodyItems ?? new Dictionary<string, object>();

        try
        {
            switch ((msg.Stream, msg.Function))
            {
                // =============================================================
                // Stream 1: 在线状态、变量查询与控制权切换
                // =============================================================
                case (1, 1): // Are You There -> 通信层直接秒回 S1,F2
                    SendQuickS1F2Reply(correlationId);
                    break;

                case (1, 3): // Selected Equipment Status Request (批量查询 SVID)
                    var svidList = body.TryGetValue("SVID_LIST", out var svObj) && svObj is List<uint> svs
                        ? svs
                        : new List<uint>();
                    _mediator.Publish(BusTopics.Secs.S1F3SvidQueryReq,
                        new GemVidQueryRequest(correlationId, svidList), this, EventPriority.Normal);
                    break;

                case (1, 15): // Request OFF-LINE
                    _mediator.Publish(BusTopics.Control.HostOfflineReq,
                        new GemSimpleCommandRequest(correlationId), this, EventPriority.High);
                    break;

                case (1, 17): // Request ON-LINE
                    _mediator.Publish(BusTopics.Control.HostOnlineReq,
                        new GemSimpleCommandRequest(correlationId), this, EventPriority.High);
                    break;

                // =============================================================
                // Stream 2: ECID 配置、时钟校准、动态事件报告与远程指令
                // =============================================================
                case (2, 13): // Equipment Constant Request (批量查询 ECID)
                    var ecidList = body.TryGetValue("ECID_LIST", out var ecObj) && ecObj is List<uint> ecs
                        ? ecs
                        : new List<uint>();
                    _mediator.Publish(BusTopics.Secs.S2F13EcidQueryReq,
                        new GemVidQueryRequest(correlationId, ecidList), this, EventPriority.Normal);
                    break;

                case (2, 15): // New Equipment Constant Send (Host 修改 ECID)
                    uint targetEcid = Convert.ToUInt32(body["ECID"]);
                    object targetVal = body["ECV"];
                    _mediator.Publish(BusTopics.Secs.S2F15HostWriteReq,
                        new HostEcidWriteRequest(targetEcid, targetVal, correlationId), this, EventPriority.High);
                    break;

                case (2, 31): // Date and Time Set Request
                    string timeStr = body["TIME"]?.ToString() ?? string.Empty;
                    _mediator.Publish(BusTopics.Secs.S2F31TimeSyncReq,
                        new GemTimeSyncRequest(correlationId, timeStr), this, EventPriority.Normal);
                    break;

                case (2, 33): // Define Report (动态定义 RPTID 与 VID 绑定关系)
                    _mediator.Publish(BusTopics.Secs.S2F33DefineReportReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;

                case (2, 35): // Link Event Report (绑定 CEID 与 RPTID)
                    _mediator.Publish(BusTopics.Secs.S2F35LinkEventReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;

                case (2, 37): // Enable/Disable Event Report (使能或禁用 CEID 上报)
                    _mediator.Publish(BusTopics.Secs.S2F37EnableEventReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;

                case (2, 41): // Host Command Send (远程控制指令 RCMD，如 START / STOP)
                    string rcmd = body["RCMD"]?.ToString() ?? string.Empty;
                    var cpDict = body.TryGetValue("CP_LIST", out var cpObj) && cpObj is Dictionary<string, object> cps
                        ? cps
                        : new Dictionary<string, object>();
                    _mediator.Publish(BusTopics.Secs.S2F41RcmdReq,
                        new GemRemoteCommandRequest(correlationId, rcmd, cpDict), this, EventPriority.High);
                    break;

                // =============================================================
                // Stream 5: 报警管理
                // =============================================================
                case (5, 3): // Enable/Disable Alarm Send
                    _mediator.Publish(BusTopics.Secs.S5F3AlarmMgmtReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;

                case (5, 5): // List Alarms Request
                    _mediator.Publish(BusTopics.Secs.S5F5AlarmMgmtReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;

                // =============================================================
                // Stream 6: Spooling 断线缓存控制（通信层内部直接异步响应，不绕行总线）
                // =============================================================
                case (6, 23): // Transmit or Purge Spool (RSDC: 0=Transmit, 1=Purge)
                    byte rsdc = body.TryGetValue("RSDC", out var rVal) ? Convert.ToByte(rVal) : (byte)0;
                    FireAndForgetSafe(
                        () => HandleS6F23SpoolControlAsync(new GemSpoolControlRequest(correlationId, rsdc)),
                        "HandleS6F23");
                    break;

                // =============================================================
                // Stream 7: Recipe 工艺配方管理（显式映射到强类型 Topic，消除字符串拼接）
                // =============================================================
                case (7, 1):
                    _mediator.Publish(BusTopics.Secs.S7F1RecipeReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;
                case (7, 3):
                    _mediator.Publish(BusTopics.Secs.S7F3RecipeReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;
                case (7, 5):
                    _mediator.Publish(BusTopics.Secs.S7F5RecipeReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;
                case (7, 17):
                    _mediator.Publish(BusTopics.Secs.S7F17RecipeReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;
                case (7, 19):
                    _mediator.Publish(BusTopics.Secs.S7F19RecipeReq,
                        new GemRawBodyRequest(correlationId, body), this, EventPriority.Normal);
                    break;

                // =============================================================
                // Stream 10: 终端屏幕消息
                // =============================================================
                case (10, 3 or 5): // Terminal Display (Single / Multi-block)
                    byte tid = body.TryGetValue("TID", out var tidVal) ? Convert.ToByte(tidVal) : (byte)0;
                    string text = body.TryGetValue("TEXT", out var txtVal) ? txtVal?.ToString() ?? string.Empty : string.Empty;
                    _mediator.Publish(BusTopics.Secs.S10F3TerminalDisplayReq,
                        new GemTerminalDisplayRequest(correlationId, tid, text), this, EventPriority.Normal);
                    break;
            }
        }
        catch (Exception ex) when (ex is KeyNotFoundException or FormatException or InvalidCastException)
        {
            Console.WriteLine($"[SECS S9F7] Illegal data in S{msg.Stream}F{msg.Function}: {ex.Message}");
            _pendingTransactions.TryRemove(correlationId, out _);
            _ = SendStream9ErrorAsync(msg, errorFunction: 7, _enabledCts.Token);
        }
    }

    /// <summary>
    /// 快速回复 Host S1,F1 (Are You There) -> S1,F2 (On Line Data)
    /// </summary>
    private void SendQuickS1F2Reply(Guid correlationId)
    {
        _ = ReplyAndCleanupAsync(correlationId, replyStream: 1, replyFunction: 2,
            new Dictionary<string, object>
            {
                ["MDLN"] = "CV_METROLOGY_01",
                ["SOFTREV"] = "1.0.0"
            });
    }

    /// <summary>
    /// 响应底层 HSMS 协议栈 TCP/IP 物理连接状态变化 (Selected / Disconnected)
    /// </summary>
    private void HandleHsmsConnectionChanged(bool isConnected)
    {
        Console.WriteLine($"[HSMS LINK] Physical connection state changed -> {(isConnected ? "SELECTED (Connected)" : "DISCONNECTED")}");

        // 1. 广播底层物理链路状态给总线（供 UI 指示灯显示 TCP 物理连通性）
        _mediator.Publish(BusTopics.Comm.HsmsLinkStateChanged, isConnected, this, EventPriority.High);

        if (!isConnected)
        {
            // 2. 物理断线（拔网线 / Host 进程崩溃 / T6 超时）：
            //    若主状态机正处于 COMMUNICATING，触发 COMMUNICATION_FAILED 跌回 NOT_COMMUNICATING
            lock (_stateLock)
            {
                if (_machine.IsInState(CommunicationsState.COMMUNICATING) &&
                    _machine.CanFire(CommunicationsTrigger.COMMUNICATION_FAILED))
                {
                    Console.WriteLine("[SECS COMM] ⚠️ Link lost while COMMUNICATING -> Falling back to NOT_COMMUNICATING.");
                    _machine.Fire(CommunicationsTrigger.COMMUNICATION_FAILED);
                }
            }
        }
        else
        {
            // 3. 物理 HSMS 刚完成 Select 握手的瞬间：
            //    若主状态机当前正处于 NOT_COMMUNICATING，通知轨道 A 立即发起 S1,F13 建立业务层通信
            if (_machine.IsInState(CommunicationsState.NOT_COMMUNICATING))
            {
                TriggerEquipTrackSafely(CommunicationsTrigger.COMMDELAY_TIMER_EXPIRED);
            }
        }
    }
}
