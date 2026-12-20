using System.Collections.Concurrent;
using Eqp.Core.Abstractions.DataCollection;
using Eqp.Core.Abstractions.Persistence;

namespace Eqp.Core.Engine.Capibilities.DataCollection;

public sealed class LimitsMonitor : IDisposable
{
    private readonly IVariableRegistry _registry;
    private readonly IKeyValueSnapshotStore<uint, List<VariableLimitSpec>> _limitsStore;
    private readonly Action<uint, IReadOnlyList<uint>, byte> _onZoneTransition;

    private readonly ConcurrentDictionary<uint, VariableLimitTracker> _trackers = new();

    public LimitsMonitor(
        IVariableRegistry registry,
        IKeyValueSnapshotStore<uint, List<VariableLimitSpec>> limitsStore,
        Action<uint, IReadOnlyList<uint>, byte> onZoneTransition)
    {
        _registry = registry;
        _limitsStore = limitsStore;
        _onZoneTransition = onZoneTransition;

        RestoreFromPersistentStore();
        _registry.VariableValueChanged += OnVariableValueChanged;
    }

    private void RestoreFromPersistentStore()
    {
        var saved = _limitsStore.LoadAll();
        foreach (var (vid, specs) in saved)
        {
            if (specs.Count == 0) continue;
            var tracker = _trackers.GetOrAdd(vid, _ => new VariableLimitTracker());
            tracker.ConfigureLimits(specs);
        }
    }

    /// <summary>
    /// 响应 Host S2,F45 (Define Variable Limit Attributes)
    /// </summary>
    public bool DefineLimits(uint vid, IReadOnlyList<VariableLimitSpec> specs)
    {
        // E30 §4.2.4.3.2 合法性校验: LIMITMAX >= UPPERDB >= LOWERDB >= LIMITMIN，且必须成对定义或成对未定义
        foreach (var s in specs)
        {
            if (s.LowerDb.HasValue != s.UpperDb.HasValue) return false;
            if (s.LowerDb.HasValue && s.UpperDb.HasValue)
            {
                if (!(s.LimitMax >= s.UpperDb.Value && s.UpperDb.Value >= s.LowerDb.Value && s.LowerDb.Value >= s.LimitMin))
                    return false;
            }
        }

        var tracker = _trackers.GetOrAdd(vid, _ => new VariableLimitTracker());
        tracker.ConfigureLimits(specs);

        try
        {
            var currentVal = Convert.ToDouble(_registry.GetValue(vid));
            tracker.Evaluate(currentVal, emitEvents: false);
        }
        catch { /* 忽略初始无值状态 */ }

        // 仅增量持久化发生变更的单个 VID 限值记录，同时提供全量快照供 JSON 后端原子写入
        var changedItem = new KeyValuePair<uint, List<VariableLimitSpec>>(vid, tracker.GetSpecsSnapshot());
        var fullSnapshot = _trackers.ToDictionary(k => k.Key, v => v.Value.GetSpecsSnapshot());
        _limitsStore.SaveChanges(new[] { changedItem }, fullSnapshot);

        return true;
    }

    private void OnVariableValueChanged(uint vid, object rawValue)
    {
        if (!_trackers.TryGetValue(vid, out var tracker))
            return;

        double numericVal = rawValue is bool b ? (b ? 1.0 : 0.0) : Convert.ToDouble(rawValue);
        var transitions = tracker.Evaluate(numericVal, emitEvents: true);

        foreach (var group in transitions.GroupBy(t => t.TransitionType))
        {
            var limitIds = group.Select(g => g.LimitId).ToList();
            _onZoneTransition(vid, limitIds, group.Key);
        }
    }

    public void Dispose()
    {
        _registry.VariableValueChanged -= OnVariableValueChanged;
    }

    private sealed class VariableLimitTracker
    {
        private readonly object _lock = new();
        private readonly Dictionary<uint, (VariableLimitSpec Spec, LimitZoneState State)> _limits = new();

        public void ConfigureLimits(IReadOnlyList<VariableLimitSpec> specs)
        {
            lock (_lock)
            {
                if (specs.Count == 0)
                {
                    _limits.Clear();
                    return;
                }

                foreach (var spec in specs)
                {
                    var initialState = spec.LowerDb.HasValue ? LimitZoneState.NoZone : LimitZoneState.Disabled;
                    _limits[spec.LimitId] = (spec, initialState);
                }
            }
        }

        public List<(uint LimitId, byte TransitionType)> Evaluate(double val, bool emitEvents)
        {
            var triggered = new List<(uint LimitId, byte TransitionType)>();

            lock (_lock)
            {
                foreach (var limitId in _limits.Keys.ToList())
                {
                    var (spec, state) = _limits[limitId];
                    if (state == LimitZoneState.Disabled || !spec.LowerDb.HasValue || !spec.UpperDb.HasValue)
                        continue;

                    double upper = spec.UpperDb.Value;
                    double lower = spec.LowerDb.Value;
                    LimitZoneState nextState = state;

                    if (val >= upper && state != LimitZoneState.AboveLimit)
                    {
                        nextState = LimitZoneState.AboveLimit;
                        if (emitEvents) triggered.Add((limitId, 0)); // Lower -> Upper
                    }
                    else if (val <= lower && state != LimitZoneState.BelowLimit)
                    {
                        nextState = LimitZoneState.BelowLimit;
                        if (emitEvents) triggered.Add((limitId, 1)); // Upper -> Lower
                    }

                    _limits[limitId] = (spec, nextState);
                }
            }

            return triggered;
        }

        public List<VariableLimitSpec> GetSpecsSnapshot()
        {
            lock (_lock) return _limits.Values.Select(v => v.Spec).ToList();
        }
    }
}
