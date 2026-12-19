using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capabilities.DataCollection;

/// <summary>
/// E30 Data Collection 统一总线协调枢纽
/// </summary>
public sealed class GemDataCollectionEngine : IDisposable
{
    public static readonly TopicDefinition<CollectionEventTriggerPayload> TopicCeidTriggered = new("GEM_CEID_TRIGGERED");
    public static readonly TopicDefinition<EventReportOutboxPayload> TopicSendS6F11 = new("GEM_OUTBOX_S6F11");

    private readonly PriorityCentralMediator _bus;
    private readonly IReadOnlyDictionary<uint, uint> _vidToLimitCeidMap;
    private readonly uint _limitVariableVid;
    private readonly uint _eventLimitVid;
    private readonly uint _transitionTypeVid;

    public IVariableRegistry Variables { get; }
    public DynamicReportManager Reports { get; }
    public LimitsMonitor Limits { get; }

    public TraceScheduler Traces { get; }

    public GemDataCollectionEngine(
        PriorityCentralMediator bus,
        IDataCollectionStore store,
        IReadOnlyDictionary<uint, uint> vidToLimitCeidMap,
        uint limitVariableVid,
        uint eventLimitVid,
        uint transitionTypeVid)
    {
        _bus = bus;
        _vidToLimitCeidMap = vidToLimitCeidMap;
        _limitVariableVid = limitVariableVid;
        _eventLimitVid = eventLimitVid;
        _transitionTypeVid = transitionTypeVid;

        Variables = new VariableRegistry();
        Reports = new DynamicReportManager(Variables, store);
        Limits = new LimitsMonitor(Variables, store, HandleLimitZoneTransition);
        Traces = new TraceScheduler(Variables, _bus);

        // 订阅总线上的所有 Collection Event 触发请求
        _bus.Subscribe(TopicCeidTriggered, HandleCollectionEvent, subscriberName: nameof(GemDataCollectionEngine));
    }

    private void HandleCollectionEvent(CollectionEventTriggerPayload trigger)
    {
        var outboxPayload = Reports.BuildEventReportOnTrigger(trigger);
        if (outboxPayload != null)
        {
            // 组装完毕后投递至 Normal 通道交由 HSMS 通信层发送 S6,F11（保证 100% 零丢包）
            _bus.Publish(TopicSendS6F11, outboxPayload, priority: EventPriority.Normal);
        }
    }

    private void HandleLimitZoneTransition(uint vid, IReadOnlyList<uint> crossedLimitIds, byte transitionType)
    {
        if (!_vidToLimitCeidMap.TryGetValue(vid, out var limitCeid))
            return;

        // E30 §4.2.4.2: 封装 LimitVariable, EventLimit, TransitionType 三个瞬时 DVVAL
        var dvSnapshot = new Dictionary<uint, object>
        {
            [_limitVariableVid] = vid,
            [_eventLimitVid] = crossedLimitIds,
            [_transitionTypeVid] = transitionType
        };

        // 越限属于高优先级事件，通过 High 通道立即触发报告生成
        _bus.Publish(
            TopicCeidTriggered,
            new CollectionEventTriggerPayload(limitCeid, dvSnapshot),
            priority: EventPriority.High);
    }

    public void Dispose() => Traces.Dispose();
}
