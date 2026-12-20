using Eqp.Core.Abstractions.Alarm;
using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Engine.Bus;
using Eqp.Core.Engine.Capibilities.DataCollection;

namespace Eqp.Core.Engine.Capibilities.Alarm;

public sealed class GemAlarmManager
{
    public static readonly TopicDefinition<AlarmStateTransitionRequest> TopicAlarmTransition = new("GEM_ALARM_TRANSITION");
    public static readonly TopicDefinition<AlarmReportOutboxPayload> TopicSendS5F1 = new("GEM_OUTBOX_S5F1");
    public static readonly TopicDefinition<AlarmStateChangedEvent> TopicAlarmStateChanged = new("GEM_ALARM_STATE_CHANGED");

    private readonly PriorityCentralMediator _bus;
    private readonly IVariableRegistry _variables;
    private readonly IAlarmStore _store;
    private readonly uint _alarmsSetSvid;
    private readonly uint _alarmsEnabledSvid;
    private readonly uint _alarmIdDvVid;

    private readonly object _stateLock = new();
    private readonly Dictionary<uint, AlarmDefinition> _definitions = new();
    private readonly HashSet<uint> _setAlids = new();
    private readonly HashSet<uint> _enabledAlids = new();

    public GemAlarmManager(
        PriorityCentralMediator bus,
        IVariableRegistry variables,
        IAlarmStore store,
        uint alarmsSetSvid,
        uint alarmsEnabledSvid,
        uint alarmIdDvVid)
    {
        _bus = bus;
        _variables = variables;
        _store = store;
        _alarmsSetSvid = alarmsSetSvid;
        _alarmsEnabledSvid = alarmsEnabledSvid;
        _alarmIdDvVid = alarmIdDvVid;

        _bus.Subscribe(TopicAlarmTransition, HandleAlarmTransition, subscriberName: nameof(GemAlarmManager));
    }

    /// <summary>
    /// 启动时注册设备所有报警定义，并从非易失存储恢复使能状态
    /// </summary>
    public void RegisterAlarms(IEnumerable<AlarmDefinition> definitions)
    {
        lock (_stateLock)
        {
            var persistedEnabled = _store.LoadEnabledAlarms();

            foreach (var def in definitions)
            {
                if (!_definitions.TryAdd(def.Alid, def))
                    throw new InvalidOperationException($"Duplicate ALID '{def.Alid}' detected.");

                bool isEnabled = persistedEnabled != null
                    ? persistedEnabled.Contains(def.Alid)
                    : def.DefaultEnabled;

                if (isEnabled)
                    _enabledAlids.Add(def.Alid);
            }

            SyncStatusVariables();
        }
    }

    /// <summary>
    /// 响应 Host S5,F3 (Enable/Disable Alarm Send)，返回 ACKC5（0 = Accepted, 1 = Error）
    /// </summary>
    public byte SetAlarmsEnabled(bool enable, IReadOnlyCollection<uint> alids, bool applyToAllIfEmpty = false)
    {
        lock (_stateLock)
        {
            if (applyToAllIfEmpty && alids.Count == 0)
            {
                if (enable)
                {
                    foreach (var id in _definitions.Keys)
                        _enabledAlids.Add(id);
                }
                else
                {
                    _enabledAlids.Clear();
                }
            }
            else
            {
                foreach (var alid in alids)
                {
                    if (!_definitions.ContainsKey(alid))
                        return 1; // 存在未定义的 ALID，拒绝操作

                    if (enable)
                        _enabledAlids.Add(alid);
                    else
                        _enabledAlids.Remove(alid);
                }
            }

            SyncStatusVariables();
            _ = _store.SaveEnabledAlarmsAsync(_enabledAlids.ToArray());
            return 0; // ACKC5 = 0: Accepted
        }
    }

    /// <summary>
    /// 响应 Host S5,F5 (List Alarms Request)
    /// </summary>
    public IReadOnlyList<AlarmInfoItem> ListAlarms(IReadOnlyCollection<uint> requestedAlids)
    {
        lock (_stateLock)
        {
            IEnumerable<uint> targetIds = requestedAlids.Count == 0
                ? _definitions.Keys.OrderBy(k => k)
                : requestedAlids.Where(_definitions.ContainsKey);

            return targetIds.Select(id =>
            {
                var def = _definitions[id];
                byte alcd = _setAlids.Contains(id) ? (byte)0x80 : (byte)0x00;
                return new AlarmInfoItem(alcd, def.Alid, def.Altx);
            }).ToList();
        }
    }

    private void HandleAlarmTransition(AlarmStateTransitionRequest req)
    {
        AlarmReportOutboxPayload? s5f1Payload = null;
        CollectionEventTriggerPayload? ceidPayload = null;

        lock (_stateLock)
        {
            if (!_definitions.TryGetValue(req.Alid, out var def))
                return;

            // 状态未发生变化则幂等忽略
            bool changed = req.IsSet ? _setAlids.Add(req.Alid) : _setAlids.Remove(req.Alid);
            if (!changed)
                return;

            // 1. 必须在发送任何报文前先同步更新 AlarmsSet 状态变量 (E30 §4.3.3.2 & §4.3.3.4)
            SyncStatusVariables();

            // 2. 若报警已使能，准备 S5,F1 报文 (Bit 8 = 1 为 SET, 0 为 CLEAR)
            if (_enabledAlids.Contains(req.Alid))
            {
                byte alcd = req.IsSet ? (byte)0x80 : (byte)0x00;
                s5f1Payload = new AlarmReportOutboxPayload(alcd, def.Alid, def.Altx);
            }

            // 3. 准备对应的 Alarm Detected / Cleared CEID 触发载荷（附带当前 AlarmID DVVAL）
            uint targetCeid = req.IsSet ? def.SetCeid : def.ClearCeid;
            var dvValues = new Dictionary<uint, object> { [_alarmIdDvVid] = def.Alid };
            ceidPayload = new CollectionEventTriggerPayload(targetCeid, dvValues);
        }

        // 4. E30 §4.3.3.2 强制时序：S5,F1 必须严格先于 S6,F11 事件报告发送
        if (s5f1Payload != null)
        {
            _bus.Publish(TopicSendS5F1, s5f1Payload, priority: EventPriority.Normal);
        }

        if (ceidPayload != null)
        {
            _bus.Publish(GemDataCollectionEngine.TopicCeidTriggered, ceidPayload, priority: EventPriority.High);
        }

        // 5. 向总线广播纯客观事实（不耦合任何上层工艺动作）
        _bus.Publish(TopicAlarmStateChanged, new AlarmStateChangedEvent(req.Alid, req.IsSet), priority: EventPriority.High);
    }

    private void SyncStatusVariables()
    {
        _variables.UpdateValue(_alarmsSetSvid, _setAlids.ToArray());
        _variables.UpdateValue(_alarmsEnabledSvid, _enabledAlids.ToArray());
    }
}
