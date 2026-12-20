using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Persistence;
using Eqp.Core.Engine.Bus;

namespace Eqp.Core.Engine.Capibilities.DataCollection;

/// <summary>
/// E30 Data Collection 统一总线协调枢纽（完全基于通用持久化底座）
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
        IKeyValueSnapshotStore<string, ReportConfigSnapshot> reportSnapshotStore,
        IKeyValueSnapshotStore<uint, List<VariableLimitSpec>> limitsSnapshotStore,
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
        Reports = new DynamicReportManager(Variables, reportSnapshotStore);
        Limits = new LimitsMonitor(Variables, limitsSnapshotStore, HandleLimitZoneTransition);
        Traces = new TraceScheduler(Variables, _bus);

        _bus.Subscribe(TopicCeidTriggered, HandleCollectionEvent, subscriberName: nameof(GemDataCollectionEngine));
    }

    private void HandleCollectionEvent(CollectionEventTriggerPayload trigger)
    {
        var outboxPayload = Reports.BuildEventReportOnTrigger(trigger);
        if (outboxPayload != null)
        {
            _bus.Publish(TopicSendS6F11, outboxPayload, priority: EventPriority.Normal);
        }
    }

    private void HandleLimitZoneTransition(uint vid, IReadOnlyList<uint> crossedLimitIds, byte transitionType)
    {
        if (!_vidToLimitCeidMap.TryGetValue(vid, out var limitCeid))
            return;

        var dvSnapshot = new Dictionary<uint, object>
        {
            [_limitVariableVid] = vid,
            [_eventLimitVid] = crossedLimitIds,
            [_transitionTypeVid] = transitionType
        };

        _bus.Publish(
            TopicCeidTriggered,
            new CollectionEventTriggerPayload(limitCeid, dvSnapshot),
            priority: EventPriority.High);
    }

    public void Dispose()
    {
        Limits.Dispose();
        Traces.Dispose();
    }
}
