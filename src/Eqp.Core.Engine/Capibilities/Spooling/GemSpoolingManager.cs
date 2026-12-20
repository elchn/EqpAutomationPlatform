using System.Collections.Concurrent;
using System.Text.Json;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Abstractions.Models;
using Eqp.Core.Abstractions.Persistence;
using Eqp.Core.Abstractions.Spooling;
using Stateless;

namespace Eqp.Core.Engine.Capibilities.Spooling;

public sealed class GemSpoolingManager
{
    // SEMI E30 §4.11.3 禁止被 Spooling 的受限 Stream（Stream 1 通信建立、Stream 9 异常报错）
    private static readonly HashSet<byte> ForbiddenStreams = new() { 1, 9 };

    private readonly StateMachine<SpoolUnloadState, SpoolTransitionTrigger> _unloadMachine;
    private readonly IPersistentQueueStore<SpooledMessageRecord> _queueStore;
    private readonly IKeyValueSnapshotStore<string, SpoolHistorySnapshot> _historyStore;
    private readonly IVariableRegistry? _variableRegistry;
    private readonly object _syncLock = new();

    private readonly ConcurrentQueue<SpooledMessageRecord> _memoryQueue = new();
    private readonly Dictionary<byte, HashSet<byte>> _spoolRules = new();

    private long _sequenceCounter;
    private uint _spoolCountTotal;
    private string _spoolStartTime = string.Empty;
    private string _spoolFullTime = string.Empty;

    // 记忆断电前的精确状态，供转换 8 (POWER OFF -> H*) 恢复
    private SpoolUnloadState _deepHistoryUnload = SpoolUnloadState.SpoolInactive;
    private SpoolLoadState _deepHistoryLoad = SpoolLoadState.NotApplicable;

    // 可由 ECID 动态配置的参数
    public bool SpoolingEnabled { get; set; } = true;
    public int MaxSpoolCapacity { get; set; } = 10000;
    public bool OverwriteOnFull { get; set; } = true;
    public uint MaxSpoolTransmit { get; set; } = 0; // 0 = 一次全部发完；>0 = 单次 S6,F23 最多发 N 条

    // 暴露 Figure 4.11 两个正交区域的实时状态
    public SpoolUnloadState UnloadState => _unloadMachine.State;
    public SpoolLoadState LoadState { get; private set; } = SpoolLoadState.NotApplicable;
    public bool IsSpoolActive => _unloadMachine.IsInState(SpoolUnloadState.SpoolActive);

    // SEMI E30 §4.11.2 强制状态变量 (SV)
    public uint SpoolCountActual => (uint)_memoryQueue.Count;
    public uint SpoolCountTotal => _spoolCountTotal;
    public string SpoolStartTime => _spoolStartTime;
    public string SpoolFullTime => _spoolFullTime;

    public GemSpoolingManager(
        IPersistentQueueStore<SpooledMessageRecord> queueStore,
        IKeyValueSnapshotStore<string, SpoolHistorySnapshot> historyStore,
        IVariableRegistry? variableRegistry = null,
        int maxCapacity = 10000,
        bool overwriteOnFull = true)
    {
        _queueStore = queueStore;
        _historyStore = historyStore;
        _variableRegistry = variableRegistry;
        MaxSpoolCapacity = maxCapacity;
        OverwriteOnFull = overwriteOnFull;

        // 初始处于 POWER OFF，加载持久化队列与 H* 历史快照后执行转换 8 上电恢复
        _unloadMachine = new StateMachine<SpoolUnloadState, SpoolTransitionTrigger>(SpoolUnloadState.PowerOff);
        ConfigureFigure411Topology();
        LoadPersistedHistory();
        PowerOn();
    }

    private void ConfigureFigure411Topology()
    {
        // 转换 8：POWER OFF -> H* (深历史伪状态恢复)
        _unloadMachine.Configure(SpoolUnloadState.PowerOff)
            .PermitDynamic(SpoolTransitionTrigger.T8_PowerOnRestoreHistory, () =>
            {
                if (_deepHistoryUnload == SpoolUnloadState.SpoolInactive || _memoryQueue.IsEmpty)
                {
                    LoadState = SpoolLoadState.NotApplicable;
                    return SpoolUnloadState.SpoolInactive;
                }

                LoadState = _deepHistoryLoad == SpoolLoadState.NotApplicable
                    ? (_memoryQueue.Count >= MaxSpoolCapacity ? SpoolLoadState.SpoolFull : SpoolLoadState.SpoolNotFull)
                    : _deepHistoryLoad;

                // 若断电前正在回放（TransmitSpool），重新上电后按规范退回 NoSpoolOutput 等待主机重新下发 S6,F23
                return _deepHistoryUnload == SpoolUnloadState.TransmitSpool
                    ? SpoolUnloadState.NoSpoolOutput
                    : _deepHistoryUnload;
            });

        // SPOOL INACTIVE (POWER ON 默认初始态)
        _unloadMachine.Configure(SpoolUnloadState.SpoolInactive)
            .OnEntry(() =>
            {
                LoadState = SpoolLoadState.NotApplicable;
                _spoolCountTotal = 0;
                _spoolStartTime = string.Empty;
                _spoolFullTime = string.Empty;
                SaveHistorySnapshot();
                SyncStatusVariables();
            })
            .Permit(SpoolTransitionTrigger.T1_ActivateSpool, SpoolUnloadState.NoSpoolOutput) // 转换 1
            .Permit(SpoolTransitionTrigger.T7_PowerOff, SpoolUnloadState.PowerOff);          // 转换 7

        // SPOOL ACTIVE 父状态
        _unloadMachine.Configure(SpoolUnloadState.SpoolActive)
            .Permit(SpoolTransitionTrigger.T7_PowerOff, SpoolUnloadState.PowerOff);          // 转换 7

        // SPOOL UNLOAD 区域：NO SPOOL OUTPUT
        _unloadMachine.Configure(SpoolUnloadState.NoSpoolOutput)
            .SubstateOf(SpoolUnloadState.SpoolActive)
            .OnEntryFrom(SpoolTransitionTrigger.T1_ActivateSpool, () =>
            {
                // 转换 1 同步进入下半区默认子状态：SPOOL NOT FULL
                LoadState = SpoolLoadState.SpoolNotFull;
                _spoolStartTime = FormatSecsTimestamp(DateTime.UtcNow);
                SaveHistorySnapshot();
                SyncStatusVariables();
            })
            .Permit(SpoolTransitionTrigger.T4_HostPurgeRequest, SpoolUnloadState.PurgeSpool)       // 转换 4
            .Permit(SpoolTransitionTrigger.T5_HostTransmitRequest, SpoolUnloadState.TransmitSpool); // 转换 5

        // SPOOL UNLOAD 超状态：SPOOL OUTPUT (包裹 PURGE SPOOL 与 TRANSMIT SPOOL)
        // 转换 3：直接定义在超状态 SPOOL OUTPUT 上，任一卸载子状态完成后统一退回 SPOOL INACTIVE
        _unloadMachine.Configure(SpoolUnloadState.SpoolOutput)
            .SubstateOf(SpoolUnloadState.SpoolActive)
            .Permit(SpoolTransitionTrigger.T3_UnloadCompleted, SpoolUnloadState.SpoolInactive);

        // SPOOL OUTPUT 子状态 1：PURGE SPOOL
        _unloadMachine.Configure(SpoolUnloadState.PurgeSpool)
            .SubstateOf(SpoolUnloadState.SpoolOutput)
            .OnEntry(() =>
            {
                _memoryQueue.Clear();
                _queueStore.Clear();
                _unloadMachine.Fire(SpoolTransitionTrigger.T3_UnloadCompleted); // 触发转换 3
            });

        // SPOOL OUTPUT 子状态 2：TRANSMIT SPOOL
        _unloadMachine.Configure(SpoolUnloadState.TransmitSpool)
            .SubstateOf(SpoolUnloadState.SpoolOutput)
            .Permit(SpoolTransitionTrigger.T6_TransmitSuspended, SpoolUnloadState.NoSpoolOutput); // 转换 6
    }

    /// <summary>
    /// 转换 8：设备上电，从 H* 深历史恢复
    /// </summary>
    public void PowerOn()
    {
        lock (_syncLock)
        {
            if (_unloadMachine.CanFire(SpoolTransitionTrigger.T8_PowerOnRestoreHistory))
            {
                _unloadMachine.Fire(SpoolTransitionTrigger.T8_PowerOnRestoreHistory);
                SaveHistorySnapshot();
                SyncStatusVariables();

                if (_unloadMachine.State == SpoolUnloadState.PurgeSpool)
                {
                    _memoryQueue.Clear();
                    _queueStore.Clear();
                    _unloadMachine.Fire(SpoolTransitionTrigger.T3_UnloadCompleted);
                }
            }
        }
    }

    /// <summary>
    /// 转换 7：设备断电，保存 H* 深历史快照
    /// </summary>
    public void PowerOff()
    {
        lock (_syncLock)
        {
            if (_unloadMachine.CanFire(SpoolTransitionTrigger.T7_PowerOff))
            {
                SaveHistorySnapshot();
                _unloadMachine.Fire(SpoolTransitionTrigger.T7_PowerOff);
            }
        }
    }

    /// <summary>
    /// 通信状态变更通知：
    /// • 断线 (isConnected = false)：触发转换 1 激活 Spool；若正在 TransmitSpool 则触发转换 6 暂停
    /// • 重连 (isConnected = true)：保持 SPOOL ACTIVE 不变，等待主机主动发送 S6,F23
    /// </summary>
    public void OnCommunicationStateChanged(bool isConnected)
    {
        lock (_syncLock)
        {
            if (!isConnected)
            {
                if (SpoolingEnabled && _unloadMachine.CanFire(SpoolTransitionTrigger.T1_ActivateSpool))
                {
                    _unloadMachine.Fire(SpoolTransitionTrigger.T1_ActivateSpool);
                }
                else if (_unloadMachine.CanFire(SpoolTransitionTrigger.T6_TransmitSuspended))
                {
                    _unloadMachine.Fire(SpoolTransitionTrigger.T6_TransmitSuspended);
                    SaveHistorySnapshot();
                }
            }
        }
    }

    /// <summary>
    /// 核心发送拦截器：在任何 SPOOL ACTIVE 子状态下拦截匹配 S2,F43 规则的 Primary 报文，处理转换 2
    /// </summary>
    public bool TryInterceptAndSpool(SecsMessagePacket packet)
    {
        if (!SpoolingEnabled || !IsSpoolActive)
            return false;

        lock (_syncLock)
        {
            if (!IsMessageSpoolable(packet.Stream, packet.Function))
                return false;

            _spoolCountTotal++;

            // 1. 若队列已满且配置为 Discard（不覆盖），直接拦截丢弃新消息
            if (_memoryQueue.Count >= MaxSpoolCapacity && !OverwriteOnFull)
            {
                if (LoadState == SpoolLoadState.SpoolNotFull)
                {
                    LoadState = SpoolLoadState.SpoolFull;
                    if (string.IsNullOrEmpty(_spoolFullTime))
                        _spoolFullTime = FormatSecsTimestamp(DateTime.UtcNow);
                }

                SaveHistorySnapshot();
                SyncStatusVariables();
                return true;
            }

            // 2. 入队持久化与内存队列（若 OverwriteOnFull = true 且已满，则淘汰最旧一条）
            var record = new SpooledMessageRecord
            {
                SequenceId = ++_sequenceCounter,
                TimestampUtc = DateTime.UtcNow,
                Stream = packet.Stream,
                Function = packet.Function,
                SerializedBodyJson = JsonSerializer.Serialize(packet.BodyItems)
            };

            _queueStore.Enqueue(record, MaxSpoolCapacity, OverwriteOnFull, out bool evictedOldest);
            if (evictedOldest)
                _memoryQueue.TryDequeue(out _);

            _memoryQueue.Enqueue(record);

            // 3. 方式二核心：只要当前入队后队列达到容量上限（或发生过淘汰），立即触发转换 2 进入 SpoolFull
            if ((evictedOldest || _memoryQueue.Count >= MaxSpoolCapacity) && LoadState == SpoolLoadState.SpoolNotFull)
            {
                LoadState = SpoolLoadState.SpoolFull;
                if (string.IsNullOrEmpty(_spoolFullTime))
                    _spoolFullTime = FormatSecsTimestamp(DateTime.UtcNow);
            }

            SaveHistorySnapshot();
            SyncStatusVariables();
            return true;
        }
    }

    /// 
    /// 响应 Host S2,F43 (Reset Spooling Streams and Functions)
    /// 返回 RSPACK: 0 = Accepted, 1 = Rejected
    /// 
    public byte ConfigureSpoolingRules(IReadOnlyCollection<SpoolStreamRule> rules)
    {
        lock (_syncLock)
        {
            foreach (var rule in rules)
            {
                if (ForbiddenStreams.Contains(rule.Stream) || rule.Functions.Any(f => f % 2 == 0))
                    return 1; // RSPACK = 1: 受限 Stream 或非法 Secondary Function
            }
            _spoolRules.Clear();
            foreach (var rule in rules)
                _spoolRules[rule.Stream] = [.. rule.Functions];
            SaveHistorySnapshot();
            return 0; // RSPACK = 0: OK
        }
    }
    /// 
    /// 响应 Host S6,F23 (Request Spooled Data: RSDC 0 = Transmit 触发转换 5; 1 = Purge 触发转换 4)
    /// 返回 RSDA: 0 = OK, 1 = Busy, 2 = No data available
    /// 
    public byte HandleRequestSpooledData(
    SpoolDataCommand rsdc,
    ISecsDriverStack secsStack,
    CancellationToken ct = default)
    {
        lock (_syncLock)
        {
            if (_unloadMachine.IsInState(SpoolUnloadState.SpoolOutput))
                return 1; // RSDA = 1: Busy
            if (!IsSpoolActive)
                return 2; // RSDA = 2: No data available
            if (rsdc == SpoolDataCommand.Purge || _memoryQueue.IsEmpty)
            {
                _unloadMachine.Fire(SpoolTransitionTrigger.T4_HostPurgeRequest);
                return 0; // RSDA = 0: OK
            }
            _unloadMachine.Fire(SpoolTransitionTrigger.T5_HostTransmitRequest);
            SaveHistorySnapshot();
        }
        _ = TransmitBatchAsync(secsStack, ct);
        return 0;
    }
    private async Task TransmitBatchAsync(ISecsDriverStack secsStack, CancellationToken ct)
    {
        uint sentInBatch = 0;
        while (!ct.IsCancellationRequested && _memoryQueue.TryPeek(out var record))
        {
            if (_unloadMachine.State != SpoolUnloadState.TransmitSpool)
                return;
            // 达到单次 MaxSpoolTransmit 限制 -> 触发转换 6 暂停退回 NO SPOOL OUTPUT
            if (MaxSpoolTransmit > 0 && sentInBatch >= MaxSpoolTransmit)
            {
                FireSuspendTransition6();
                return;
            }
            var packet = new SecsMessagePacket
            {
                Stream = record.Stream,
                Function = record.Function,
                ReplyExpected = true,
                BodyItems = DeserializeNormalizedBody(record.SerializedBodyJson)
            };
            try
            {
                var reply = await secsStack.SendPrimaryAndWaitReplyAsync(packet, ct);
                if (ExtractAckCode(reply) != 0)
                {
                    FireSuspendTransition6(); // 转换 6
                    return;
                }
                // 确认 Host 收到后，原子从存储与内存队列移除队首（防断电重复投递）
                lock (_syncLock)
                {
                    _queueStore.RemoveHead(record.SequenceId);
                    _memoryQueue.TryDequeue(out _);
                    SyncStatusVariables();
                }
                sentInBatch++;
            }
            catch
            {
                FireSuspendTransition6(); // 转换 6
                return;
            }
        }
        if (ct.IsCancellationRequested)
            return;
        lock (_syncLock)
        {
            if (_memoryQueue.IsEmpty && _unloadMachine.CanFire(SpoolTransitionTrigger.T3_UnloadCompleted))
            {
                _queueStore.Clear();
                // 全部发送完毕 -> 触发超状态转换 3: SPOOL OUTPUT -> SPOOL INACTIVE
                _unloadMachine.Fire(SpoolTransitionTrigger.T3_UnloadCompleted);
            }
            else
            {
                FireSuspendTransition6();
            }
        }
    }
    private void FireSuspendTransition6()
    {
        lock (_syncLock)
        {
            if (_unloadMachine.CanFire(SpoolTransitionTrigger.T6_TransmitSuspended))
            {
                _unloadMachine.Fire(SpoolTransitionTrigger.T6_TransmitSuspended);
                SaveHistorySnapshot();
            }
        }
    }
    private bool IsMessageSpoolable(byte stream, byte function)
    {
        if (!_spoolRules.TryGetValue(stream, out var allowedFunctions))
            return false;
        return allowedFunctions.Count == 0 || allowedFunctions.Contains(function);
    }
    private void LoadPersistedHistory()
    {
        var snapshotDict = _historyStore.LoadAll();
        if (snapshotDict.TryGetValue("SPOOL_HISTORY", out var hist))
        {
            _deepHistoryUnload = hist.LastUnloadState;
            _deepHistoryLoad = hist.LastLoadState;
            _spoolCountTotal = hist.SpoolCountTotal;
            _spoolStartTime = hist.SpoolStartTime;
            _spoolFullTime = hist.SpoolFullTime;
            foreach (var r in hist.Rules)
                _spoolRules[r.Stream] = [.. r.Functions];
        }
        else
        {
            // E30 默认允许 Stream 5 (报警) 与 Stream 6 (事件报告)
            _spoolRules[5] = new HashSet<byte>();
            _spoolRules[6] = new HashSet<byte>();
        }
        foreach (var rec in _queueStore.LoadAll())
        {
            _memoryQueue.Enqueue(rec);
            _sequenceCounter = Math.Max(_sequenceCounter, rec.SequenceId);
        }
    }
    private void SaveHistorySnapshot()
    {
        if (_unloadMachine.State != SpoolUnloadState.PowerOff)
        {
            _deepHistoryUnload = _unloadMachine.State;
            _deepHistoryLoad = LoadState;
        }
        var rulesList = _spoolRules
        .Select(kv => new SpoolStreamRule(kv.Key, kv.Value.ToList()))
        .ToList();
        var snap = new SpoolHistorySnapshot(
        _deepHistoryUnload,
        _deepHistoryLoad,
        rulesList,
        _spoolCountTotal,
        _spoolStartTime,
        _spoolFullTime);
        var dict = new Dictionary<string, SpoolHistorySnapshot> { ["SPOOL_HISTORY"] = snap };
        _historyStore.SaveChanges(dict.ToList(), dict);
    }
    private void SyncStatusVariables()
    {
        if (_variableRegistry == null) return;
        _variableRegistry.UpdateValue(2001, SpoolCountActual);
        _variableRegistry.UpdateValue(2002, SpoolCountTotal);
        _variableRegistry.UpdateValue(2003, _spoolStartTime);
        _variableRegistry.UpdateValue(2004, _spoolFullTime);
    }
    private static string FormatSecsTimestamp(DateTime utc) => utc.ToString("yyyyMMddHHmmssff");
    private static Dictionary<string, object> DeserializeNormalizedBody(string json)
    {
        var rawDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
        if (rawDict == null) return new Dictionary<string, object>();
        var result = new Dictionary<string, object>(rawDict.Count);
        foreach (var kv in rawDict)
        {
            if (kv.Key == "REPORTS" && kv.Value.ValueKind == JsonValueKind.Object)
            {
                var reports = new Dictionary<int, object>();
                foreach (var prop in kv.Value.EnumerateObject())
                {
                    if (int.TryParse(prop.Name, out int rptKey))
                        reports[rptKey] = ConvertJsonElement(prop.Value)!;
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
        JsonValueKind.Object => el.EnumerateObject().ToDictionary(p => p.Name, p => ConvertJsonElement(p.Value)!),
        _ => el.ToString()
    };
    private static byte ExtractAckCode(SecsMessagePacket reply)
    {
        if (reply.BodyItems == null) return 0;
        if (reply.BodyItems.TryGetValue("ACKC6", out var ack6)) return Convert.ToByte(ack6);
        if (reply.BodyItems.TryGetValue("ACKC5", out var ack5)) return Convert.ToByte(ack5);
        if (reply.BodyItems.TryGetValue("ACK", out var genericAck)) return Convert.ToByte(genericAck);
        return 0;
    }
}
