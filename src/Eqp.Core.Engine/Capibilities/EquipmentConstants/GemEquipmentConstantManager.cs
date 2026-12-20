using Eqp.Core.Abstractions.Commands;
using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Interfaces;
using Eqp.Core.Engine.Bus;
using System;
using System.Collections.Generic;
using System.Text;

namespace Eqp.Core.Engine.Capibilities.EquipmentConstants;



public sealed class GemEquipmentConstantsManager : IModule
{
    public static readonly TopicDefinition<EquipmentConstantsChangedEvent> TopicEquipmentConstantChanged =
        new("GEM_EQUIPMENT_CONSTANT_CHANGED");

    public string Name => nameof(GemEquipmentConstantsManager);

    private readonly PriorityCentralMediator _mediator;
    private readonly IEquipmentConstantStore _store;
    private readonly IVariableRegistry? _variableRegistry;
    private readonly object _lock = new();

    private readonly Dictionary<uint, EquipmentConstantDefinition> _definitions = new();
    // 不可变强类型值快照，供所有业务线程零锁、高并发读取
    private IReadOnlyDictionary<uint, object> _snapshot = new Dictionary<uint, object>();
    // 持久化记录快照，供全量落盘存储（如 JSON 全量快照覆盖）使用
    private Dictionary<uint, PersistedConstantRecord> _persistedSnapshot = new();

    public GemEquipmentConstantManager(
        PriorityCentralMediator mediator,
        IEquipmentConstantStore store,
        IVariableRegistry? variableRegistry = null)
    {
        _mediator = mediator;
        _store = store;
        _variableRegistry = variableRegistry;
    }

    /// <summary>
    /// 各子系统在启动时动态注册自己拥有的 ECID，并通过 ConstantValueCodec 自动从持久化存储恢复历史值
    /// </summary>
    public void RegisterConstants(IEnumerable<EquipmentConstantsDefinition> definitions)
    {
        lock (_lock)
        {
            var storedRecords = _store.LoadAll();
            var nextValues = new Dictionary<uint, object>(_snapshot);

            foreach (var def in definitions)
            {
                if (!_definitions.TryAdd(def.Ecid, def))
                    throw new InvalidOperationException($"Duplicate ECID '{def.Ecid}' registered.");

                if (!IsValueValid(def, def.DefaultValue))
                    throw new ArgumentException($"DefaultValue for ECID '{def.Ecid}' is invalid or out of range.");

                object initialVal = def.DefaultValue;
                PersistedConstantsRecord recordToKeep;

                // 尝试从持久化仓储中解码历史记录，并验证类型与 Min/Max 合法性
                if (storedRecords.TryGetValue(def.Ecid, out var existingRecord) &&
                    ConstantValueCodec.TryDecode(existingRecord, def.DataType, out var decodedVal) &&
                    decodedVal != null &&
                    IsValueValid(def, decodedVal))
                {
                    initialVal = decodedVal;
                    recordToKeep = existingRecord;
                }
                else
                {
                    // 首次冷启动或存储数据已越界时，使用默认值构造初始记录
                    recordToKeep = ConstantValueCodec.Encode(def.Ecid, initialVal, def.DataType, source: "SYSTEM_DEFAULT");
                }

                nextValues[def.Ecid] = initialVal;
                _persistedSnapshot[def.Ecid] = recordToKeep;
                _variableRegistry?.UpdateValue(def.Ecid, initialVal);
            }

            Volatile.Write(ref _snapshot, nextValues);
        }
    }

    /// <summary>
    /// 供任何业务模块随时零锁读取最新强类型常量值
    /// </summary>
    public T GetValue<T>(uint ecid)
    {
        var current = Volatile.Read(ref _snapshot);
        if (!current.TryGetValue(ecid, out var val))
            throw new KeyNotFoundException($"ECID '{ecid}' is not registered.");
        return (T)val;
    }

    public void Receive(string eventName, object payload)
    {
        switch (eventName)
        {
            case "S2F15_HOST_WRITE_REQ" when payload is HostEcidWriteRequest hostReq:
                TryUpdateAndPersist(hostReq, source: "HOST_S2F15", correlationId: hostReq.CorrelationId);
                break;

            case "UI_ECID_UPDATE_REQ" when payload is OperatorEcidUpdateRequest uiReq:
                TryUpdateAndPersist(uiReq, source: $"OPERATOR:{uiReq.OperatorId}", correlationId: null);
                break;
        }
    }

    public bool TryUpdateAndPersist(EcidUpdateCommand command, string source, Guid? correlationId = null)
    {
        byte eac = TryBatchUpdateAndPersist(
            new Dictionary<uint, object> { [command.Ecid] = command.NewValue },
            source,
            correlationId);

        return eac == 0;
    }

    /// <summary>
    /// SEMI E30 §4.5.3.2 批量原子更新（All-or-Nothing）：
    /// 任一项不存在或越界则整批回滚，绝不部分写库或部分生效
    /// </summary>
    public byte TryBatchUpdateAndPersist(
        IReadOnlyDictionary<uint, object> updates,
        string source,
        Guid? correlationId = null)
    {
        if (updates.Count == 0)
            return 0;

        lock (_lock)
        {
            uint firstFailedEcid = updates.Keys.First();
            var convertedUpdates = new Dictionary<uint, object>(updates.Count);
            var changedRecords = new List<PersistedConstantsRecord>();
            var changes = new List<EquipmentConstantsChangedEvent>();

            // 阶段一：全量原子预检（检查存在性、类型转换与 Min/Max 范围）
            foreach (var (ecid, rawVal) in updates)
            {
                firstFailedEcid = ecid;
                if (!_definitions.TryGetValue(ecid, out var def))
                {
                    SendAck(ecid, success: false, eacCode: 1, correlationId); // EAC = 1: ECID 不存在
                    return 1;
                }

                try
                {
                    object typedVal = Convert.ChangeType(rawVal, def.DataType);
                    if (!IsValueValid(def, typedVal))
                    {
                        SendAck(ecid, success: false, eacCode: 3, correlationId); // EAC = 3: 超出 Min/Max 范围
                        return 3;
                    }

                    convertedUpdates[ecid] = typedVal;
                    object oldVal = _snapshot[ecid];
                    if (!Equals(oldVal, typedVal))
                    {
                        changedRecords.Add(ConstantValueCodec.Encode(ecid, typedVal, def.DataType, source));
                        changes.Add(new EquipmentConstantsChangedEvent(ecid, oldVal, typedVal, source));
                    }
                }
                catch
                {
                    SendAck(ecid, success: false, eacCode: 3, correlationId); // 类型非法同样返回 EAC = 3
                    return 3;
                }
            }

            // 阶段二：仅当存在实质数值变化时，执行持久化提交、刷新快照与总线广播
            if (changes.Count > 0)
            {
                var nextPersistedSnapshot = new Dictionary<uint, PersistedConstantsRecord>(_persistedSnapshot);
                foreach (var rec in changedRecords)
                {
                    nextPersistedSnapshot[rec.Ecid] = rec;
                }

                try
                {
                    // 先写持久化仓储（若数据库事务或磁盘写入异常，将直接抛出，不污染内存快照）
                    _store.SaveChanges(changedRecords, nextPersistedSnapshot);
                }
                catch
                {
                    SendAck(firstFailedEcid, success: false, eacCode: 2, correlationId); // EAC = 2: Busy / 持久化失败
                    return 2;
                }

                var nextValues = new Dictionary<uint, object>(_snapshot);
                foreach (var (ecid, typedVal) in convertedUpdates)
                {
                    nextValues[ecid] = typedVal;
                    _variableRegistry?.UpdateValue(ecid, typedVal);
                }

                _persistedSnapshot = nextPersistedSnapshot;
                Volatile.Write(ref _snapshot, nextValues);

                // 发布溯源审计与客观变更事实事件
                foreach (var change in changes)
                {
                    _mediator.Publish("ECID_AUDIT_TRAIL", new
                    {
                        change.Ecid,
                        change.OldValue,
                        change.NewValue,
                        change.Source,
                        TimestampUtc = DateTime.UtcNow
                    }, this);

                    _mediator.Publish(TopicEquipmentConstantChanged, change, priority: EventPriority.High);
                }
            }

            SendAck(firstFailedEcid, success: true, eacCode: 0, correlationId); // EAC = 0: 成功
            return 0;
        }
    }

    /// <summary>
    /// 响应 Host S2,F13 (Equipment Constant Request)
    /// </summary>
    public IReadOnlyList<EquipmentConstantsValueItem> GetConstants(IReadOnlyCollection<uint> requestedEcids)
    {
        var current = Volatile.Read(ref _snapshot);
        lock (_lock)
        {
            IEnumerable<uint> targetIds = requestedEcids.Count == 0
                ? _definitions.Keys.OrderBy(k => k)
                : requestedEcids;

            return targetIds.Select(id =>
                current.TryGetValue(id, out var val)
                    ? new EquipmentConstantsValueItem(id, val)
                    : new EquipmentConstantsValueItem(id, null)
            ).ToList();
        }
    }

    /// <summary>
    /// 响应 Host S2,F29 (Equipment Constant Namelist Request)
    /// </summary>
    public IReadOnlyList<EquipmentConstantNamelistItem> GetConstantNamelist(IReadOnlyCollection<uint> requestedEcids)
    {
        lock (_lock)
        {
            IEnumerable<uint> targetIds = requestedEcids.Count == 0
                ? _definitions.Keys.OrderBy(k => k)
                : requestedEcids;

            return targetIds.Select(id =>
            {
                if (!_definitions.TryGetValue(id, out var def))
                    return new EquipmentConstantsNamelistItem(id, string.Empty, null, null, null, string.Empty, Exists: false);

                return new EquipmentConstantsNamelistItem(
                    def.Ecid,
                    def.Name,
                    def.MinValue,
                    def.MaxValue,
                    def.DefaultValue,
                    def.Units,
Exists: true);
            }).ToList();
        }
    }
    private static bool IsValueValid(EquipmentConstantsDefinition def, object? value)
    {
        if (value == null || !def.DataType.IsInstanceOfType(value))
            return false;
        if (value is IComparable comparable)
        {
            if (def.MinValue != null && comparable.CompareTo(def.MinValue) < 0)
                return false;
            if (def.MaxValue != null && comparable.CompareTo(def.MaxValue) > 0)
                return false;
        }
        return true;
    }
    private void SendAck(uint ecid, bool success, byte eacCode, Guid? correlationId)
    {
        if (correlationId.HasValue)
        {
            _mediator.Publish("S2F15_WRITE_ACK", new GemWriteAckPayload
            {
                Vid = ecid,
                Success = success,
                EacCode = eacCode,
                CorrelationId = correlationId
            }, this);
        }
        else
        {
            _mediator.Publish("UI_ECID_UPDATE_ACK", new GemWriteAckPayload
            {
                Vid = ecid,
                Success = success,
                EacCode = eacCode
            }, this);
        }
    }
}