using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Stateless;
using System.Collections.Concurrent;
using System.Text.Json;
using Eqp.Core.Abstractions.Spooling;

namespace Eqp.Core.Engine.Capibilities.Spooling;

public class SpoolingManager
{
    private readonly StateMachine<SpoolState, SpoolTrigger> _spoolMachine;
    private readonly string _spoolFilePath;
    private readonly int _maxSpoolCapacity;
    private readonly bool _overwriteOnFull;
    private readonly object _fileLock = new();

    // 内存镜像队列（与磁盘文件保持严格同步，保证补发时的极速读取）
    private readonly ConcurrentQueue<SpooledMessageRecord> _memoryQueue = new();
    private long _sequenceCounter = 0;

    // 配置哪些 Stream 允许被 Spooling（SEMI E30 默认允许 Stream 5 报警和 Stream 6 数据）
    private readonly HashSet<byte> _spoolableStreams = new() { 5, 6 };

    public SpoolState CurrentState => _spoolMachine.State;

    public SpoolingManager(string spoolDirectory, int maxCapacity = 10000, bool overwriteOnFull = true)
    {
        Directory.CreateDirectory(spoolDirectory);
        _spoolFilePath = Path.Combine(spoolDirectory, "eqp_spool_buffer.jsonl");
        _maxSpoolCapacity = maxCapacity;
        _overwriteOnFull = overwriteOnFull;

        // 1. 启动时从磁盘恢复未发送的历史缓存（防断电丢失）
        RecoverFromDisk();

        // 2. 配置 SEMI E30 Spooling 状态机
        _spoolMachine = new StateMachine<SpoolState, SpoolTrigger>(
            _memoryQueue.IsEmpty ? SpoolState.SpoolInactive : SpoolState.SpoolNotFull);

        ConfigureSpoolStateMachine();
    }

    private void ConfigureSpoolStateMachine()
    {
        _spoolMachine.Configure(SpoolState.SpoolInactive)
            .Permit(SpoolTrigger.CommLost, SpoolState.SpoolNotFull);

        _spoolMachine.Configure(SpoolState.SpoolActive)
            .Permit(SpoolTrigger.HostStartTransmit, SpoolState.TransmitSpool)
            .Permit(SpoolTrigger.CommRestored, SpoolState.SpoolInactive); // 新增：若重连时队列为空，直接恢复在线不缓存状态

        _spoolMachine.Configure(SpoolState.SpoolNotFull)
            .SubstateOf(SpoolState.SpoolActive)
            .Permit(SpoolTrigger.SpoolCapacityReached, SpoolState.SpoolFull);

        _spoolMachine.Configure(SpoolState.SpoolFull)
            .SubstateOf(SpoolState.SpoolActive);

        _spoolMachine.Configure(SpoolState.TransmitSpool)
            .Permit(SpoolTrigger.TransmitComplete, SpoolState.SpoolInactive)
            .Permit(SpoolTrigger.CommLost, SpoolState.SpoolNotFull); // 补发中途再次断线，立刻退回缓存状态
    }

    public void OnCommunicationStateChanged(bool isConnected)
    {
        if (!isConnected && _spoolMachine.CanFire(SpoolTrigger.CommLost))
        {
            _spoolMachine.Fire(SpoolTrigger.CommLost);
            Console.WriteLine("\n[SPOOLING] ⚠️ HSMS Connection Lost! Spooling Activated.");
        }
        else if (isConnected)
        {
            if (_memoryQueue.IsEmpty)
            {
                // ✅ 队列为空（首次建连成功，或断线期间未产生任何报文）：直接切回 SpoolInactive 正常直通模式
                if (_spoolMachine.CanFire(SpoolTrigger.CommRestored))
                {
                    _spoolMachine.Fire(SpoolTrigger.CommRestored);
                    Console.WriteLine("\n[SPOOLING] ✅ HSMS Connected with empty spool. State is SpoolInactive.");
                }
            }
        }
        else
        {
            Console.WriteLine($"\n[SPOOLING] 🔄 HSMS Reconnected! {_memoryQueue.Count} messages waiting in spool. Awaiting Host S6F23...");
            // 实际生产中，重连后通常等待 Host 发送 S6F23 (Purge/Transmit) 指令，此处演示自动触发补发
        }
    }

    // 核心拦截方法：供 GemCommunicationModule 在发送 Primary Message 前调用
    public bool TryInterceptAndSpool(SecsMessagePacket packet)
    {
        // 如果当前处于正常在线状态，不拦截，直接放行发往网络
        if (_spoolMachine.State == SpoolState.SpoolInactive)
            return false;

        // 检查该 Stream 是否在 Host 配置的允许缓存列表中
        if (!_spoolableStreams.Contains(packet.Stream))
            return false;

        // 处理队列满载边界
        if (_memoryQueue.Count >= _maxSpoolCapacity)
        {
            if (_spoolMachine.CanFire(SpoolTrigger.SpoolCapacityReached))
                _spoolMachine.Fire(SpoolTrigger.SpoolCapacityReached);

            if (_overwriteOnFull)
            {
                _memoryQueue.TryDequeue(out _); // 丢弃最旧的一条
            }
            else
            {
                Console.WriteLine($"[SPOOLING] Spool Full! Dropping new S{packet.Stream}F{packet.Function}.");
                return true; // 拦截但不写入
            }
        }

        // 序列化并持久化到磁盘
        var record = new SpooledMessageRecord
        {
            SequenceId = ++_sequenceCounter,
            TimestampUtc = DateTime.UtcNow,
            Stream = packet.Stream,
            Function = packet.Function,
            SerializedBodyJson = JsonSerializer.Serialize(packet.BodyItems)
        };

        lock (_fileLock)
        {
            File.AppendAllText(_spoolFilePath, JsonSerializer.Serialize(record) + Environment.NewLine);
        }

        _memoryQueue.Enqueue(record);
        Console.WriteLine($"[SPOOLING] 💾 Saved S{packet.Stream}F{packet.Function} to local disk (Queue Count: {_memoryQueue.Count}).");
        return true; // 返回 true 表示已被接管缓存，无需再发往 Socket
    }

    // 收到 Host 的 S6F23 (Transmit Spool) 指令后，按严格顺序逐条发送并等待 Secondary 确认
    public async Task TransmitSpooledMessagesAsync(ISecsDriverStack secsStack, CancellationToken ct = default)
    {
        if (!_spoolMachine.CanFire(SpoolTrigger.HostStartTransmit)) return;
        _spoolMachine.Fire(SpoolTrigger.HostStartTransmit);

        Console.WriteLine($"\n[SPOOLING] 🚀 Starting sequential transmission of {_memoryQueue.Count} spooled messages...");

        while (!ct.IsCancellationRequested && _memoryQueue.TryPeek(out var record))
        {
            // 若补发过程中再次断线，立即中止补发（队首报文未被 Dequeue，下次重连继续从该条重发）
            if (_spoolMachine.State != SpoolState.TransmitSpool) return;

            var packet = new SecsMessagePacket
            {
                Stream = record.Stream,
                Function = record.Function,
                ReplyExpected = true,
                BodyItems = DeserializeNormalizedBody(record.SerializedBodyJson)
            };

            try
            {
                // 1. 阻塞等待 Host 真正收到并回复 Secondary 报文 (S6F12 / S5F2)
                var reply = await secsStack.SendPrimaryAndWaitReplyAsync(packet, ct);

                // 2. 校验 Host 回复的确认码 (ACKC6 / ACKC5)：0 = 接受，非 0 = 拒绝
                byte ackCode = ExtractAckCode(reply);
                if (ackCode != 0)
                {
                    Console.WriteLine($"[SPOOLING] ⚠️ Host rejected Spool Seq #{record.SequenceId} with ACK={ackCode}. Pausing transmission.");
                    PauseTransmissionOnFailure();
                    return;
                }

                // 3. 确认 Host 接收成功后，才安全地将队首报文正式出队
                _memoryQueue.TryDequeue(out _);
                Console.WriteLine($"[SPOOLING] ✅ Confirmed & Transmitted Spool Seq #{record.SequenceId} (S{record.Stream}F{record.Function}). Remaining: {_memoryQueue.Count}");
            }
            catch (OperationCanceledException)
            {
                // 操作员点击 DISABLED 熔断，保留队列现状并静默退出
                return;
            }
            catch (Exception ex)
            {
                // T3 超时或网络闪断：保留队首记录不丢失，并将状态机切回 SpoolNotFull / SpoolFull 等待下次恢复
                Console.WriteLine($"[SPOOLING] ❌ Transmission failed on Seq #{record.SequenceId}: {ex.Message}. Retaining in spool.");
                PauseTransmissionOnFailure();
                return;
            }
        }

        if (ct.IsCancellationRequested) return;

        // 全部补发完毕：清空磁盘持久化文件并切回 SpoolInactive 状态
        lock (_fileLock)
        {
            if (File.Exists(_spoolFilePath)) File.Delete(_spoolFilePath);
        }

        if (_spoolMachine.CanFire(SpoolTrigger.TransmitComplete))
        {
            _spoolMachine.Fire(SpoolTrigger.TransmitComplete);
        }
        Console.WriteLine("[SPOOLING] 🎉 Spool completely drained. Returned to SpoolInactive.\n");
    }
    private static Dictionary<string, object> DeserializeNormalizedBody(string json)
    {
        var rawDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        if (rawDict == null) return new Dictionary<string, object>();

        var result = new Dictionary<string, object>(rawDict.Count);
        foreach (var kv in rawDict)
        {
            if (kv.Key == "REPORTS" && kv.Value.ValueKind == JsonValueKind.Object)
            {
                // 还原 S6,F11 的 REPORTS 为 Dictionary<int, object>
                var reports = new Dictionary<int, object>();
                foreach (var prop in kv.Value.EnumerateObject())
                {
                    if (int.TryParse(prop.Name, out int rptKey))
                    {
                        reports[rptKey] = ConvertJsonElement(prop.Value)!;
                    }
                }
                result[kv.Key] = reports;
            }
            else
            {
                var converted = ConvertJsonElement(kv.Value);
                if (converted != null) result[kv.Key] = converted;
            }
        }
        return result;
    }
    private static object? ConvertJsonElement(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.String => el.GetString()!,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.Number => el.TryGetUInt32(out uint u4) ? u4
                            : el.TryGetInt64(out long i8) ? i8
                            : el.GetDouble(),
        JsonValueKind.Array => el.EnumerateArray().Select(ConvertJsonElement).ToList(),
        JsonValueKind.Object => el.EnumerateObject()
                                  .ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value)!),
        _ => el.ToString()
    };
    /// <summary>
    /// 补发中途遇到断线、T3 超时或 Host 拒收时，安全退回未满/已满缓存状态
    /// </summary>
    private void PauseTransmissionOnFailure()
    {
        if (_spoolMachine.CanFire(SpoolTrigger.CommLost))
        {
            _spoolMachine.Fire(SpoolTrigger.CommLost);
        }
        if (_memoryQueue.Count >= _maxSpoolCapacity && _spoolMachine.CanFire(SpoolTrigger.SpoolCapacityReached))
        {
            _spoolMachine.Fire(SpoolTrigger.SpoolCapacityReached);
        }
    }

    /// <summary>
    /// 从 Secondary 回复报文 (S6F12 / S5F2) 中提取确认码 (ACKC6 / ACKC5)
    /// </summary>
    private static byte ExtractAckCode(SecsMessagePacket reply)
    {
        if (reply.BodyItems == null) return 0;

        if (reply.BodyItems.TryGetValue("ACKC6", out var ack6)) return Convert.ToByte(ack6);
        if (reply.BodyItems.TryGetValue("ACKC5", out var ack5)) return Convert.ToByte(ack5);
        if (reply.BodyItems.TryGetValue("ACK", out var genericAck)) return Convert.ToByte(genericAck);

        return 0; // 若底层驱动已解包为空确认，默认视为 0 (Accepted)
    }

    public Task PurgeSpoolAsync()
    {
        _memoryQueue.Clear();
        lock (_fileLock)
        {
            if (File.Exists(_spoolFilePath)) File.Delete(_spoolFilePath);
        }
        if (_spoolMachine.CanFire(SpoolTrigger.TransmitComplete))
        {
            _spoolMachine.Fire(SpoolTrigger.TransmitComplete);
        }
        return Task.CompletedTask;
    }

    private void RecoverFromDisk()
    {
        if (!File.Exists(_spoolFilePath)) return;
        foreach (var line in File.ReadLines(_spoolFilePath))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var record = JsonSerializer.Deserialize<SpooledMessageRecord>(line);
            _memoryQueue.Enqueue(record);
            _sequenceCounter = Math.Max(_sequenceCounter, record.SequenceId);
        }
    }
}
