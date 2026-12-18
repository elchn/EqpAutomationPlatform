using Eqp.Core.Abstractions.Interfaces;
using Stateless;

namespace Eqp.Core.Engine.StateMachine;

public abstract class CompositeStateMachine<TState, TTrigger> : ICompositeStateMachine<TState, TTrigger>
    where TState : notnull
    where TTrigger : notnull
{
    protected readonly StateMachine<TState, TTrigger> Machine;
    protected readonly object StateLock = new();

    private readonly Dictionary<TState, IStateMachineNode> _attachedSubMachines = new();
    private readonly Dictionary<TState, TState> _deepHistory = new();
    private readonly Dictionary<TState, TState> _defaultLeaves = new();

    private string _lastPublishedPath = string.Empty;
    private bool _isSuspended;
    private int _transitionDepth;

    public abstract string NodeName { get; }

    public TState CurrentState
    {
        get { lock (StateLock) return Machine.State; }
    }

    public event Action<string>? StatePathChanged;

    protected CompositeStateMachine(TState initialState)
    {
        Machine = new StateMachine<TState, TTrigger>(initialState);
        _lastPublishedPath = initialState.ToString()!;

        // 本级状态跃迁时尝试向外冒泡（若处于 _transitionDepth > 0 级联过渡期，将由最外层统一收口发布）
        Machine.OnTransitioned(_ => BubblePathChanged());
    }

    /// <summary>
    /// 核心组装接口：将独立设计的子状态机挂载到本级的某个宿主状态上（支持无限层递归嵌套）
    /// </summary>
    public ICompositeStateMachine<TState, TTrigger> AttachSubMachine(TState hostState, IStateMachineNode subMachine)
    {
        if (subMachine == null) throw new ArgumentNullException(nameof(subMachine));

        lock (StateLock)
        {
            if (_attachedSubMachines.ContainsKey(hostState))
                throw new InvalidOperationException($"Host state '{hostState}' already has an attached sub-machine.");

            _attachedSubMachines[hostState] = subMachine;

            // 1. 订阅子状态机的路径变更事件，自动向更上层父机冒泡
            subMachine.StatePathChanged += _ =>
            {
                if (EqualityComparer<TState>.Default.Equals(CurrentState, hostState))
                {
                    BubblePathChanged();
                }
            };

            // 2. 自动绑定宿主状态的进入/退出生命周期钩子
            Machine.Configure(hostState)
                .OnEntry(() => subMachine.ActivateOrRestore())
                .OnExit(transition =>
                {
                    if (IsPauseTrigger(transition.Trigger))
                    {
                        subMachine.SuspendAndSnapshot();
                    }
                    else
                    {
                        subMachine.DeactivateAndReset();
                    }
                });
        }

        return this; // 支持流式链式调用 (Fluent API)
    }

    /// <summary>
    /// 为本级复合父状态启用深历史记忆 (Deep History H*)
    /// </summary>
    protected void EnableDeepHistory(TState compositeParent, TState defaultLowestLeaf)
    {
        _defaultLeaves[compositeParent] = defaultLowestLeaf;
        _deepHistory[compositeParent] = defaultLowestLeaf;

        Machine.Configure(compositeParent)
            .OnExit(transition =>
            {
                if (IsPauseTrigger(transition.Trigger))
                {
                    _deepHistory[compositeParent] = transition.Source;
                }
            });
    }

    protected TState GetSavedLowestLeaf(TState compositeParent) =>
        _deepHistory.TryGetValue(compositeParent, out var leaf) ? leaf : _defaultLeaves[compositeParent];

    public string GetFullStatePath()
    {
        lock (StateLock)
        {
            var current = Machine.State;
            if (_attachedSubMachines.TryGetValue(current, out var child))
            {
                return $"{current}/{child.GetFullStatePath()}";
            }
            return current.ToString()!;
        }
    }

    public bool Fire(TTrigger trigger)
    {
        bool shouldBubble = false;

        lock (StateLock)
        {
            if (!Machine.CanFire(trigger)) return false;

            _transitionDepth++;
            try
            {
                Machine.Fire(trigger);
            }
            finally
            {
                _transitionDepth--;
                if (_transitionDepth == 0)
                {
                    shouldBubble = true;
                }
            }
        }

        // 在 StateLock 外部收口触发外部事件通知，杜绝锁内回调死锁与中间瞬态泄漏
        if (shouldBubble)
        {
            BubblePathChanged();
        }

        return true;
    }

    // =========================================================================
    // IStateMachineNode 生命周期协议实现（供父机自动调度）
    // =========================================================================
    void IStateMachineNode.ActivateOrRestore()
    {
        bool shouldBubble = false;

        lock (StateLock)
        {
            _transitionDepth++;
            try
            {
                if (_isSuspended)
                {
                    _isSuspended = false;
                    OnRestoreFromSnapshot();
                }
                else
                {
                    OnActivateFresh();
                }

                if (_attachedSubMachines.TryGetValue(Machine.State, out var child))
                {
                    child.ActivateOrRestore();
                }
            }
            finally
            {
                _transitionDepth--;
                if (_transitionDepth == 0)
                {
                    shouldBubble = true;
                }
            }
        }

        if (shouldBubble)
        {
            BubblePathChanged();
        }
    }

    void IStateMachineNode.SuspendAndSnapshot()
    {
        lock (StateLock)
        {
            _transitionDepth++;
            try
            {
                if (_attachedSubMachines.TryGetValue(Machine.State, out var child))
                {
                    child.SuspendAndSnapshot();
                }
                _isSuspended = true;
                OnSaveSnapshotAndSuspend();
            }
            finally
            {
                _transitionDepth--;
            }
        }
    }

    void IStateMachineNode.DeactivateAndReset()
    {
        lock (StateLock)
        {
            _transitionDepth++;
            try
            {
                if (_attachedSubMachines.TryGetValue(Machine.State, out var child))
                {
                    child.DeactivateAndReset();
                }
                _isSuspended = false;
                OnResetToDormant();
            }
            finally
            {
                _transitionDepth--;
            }
        }
    }

    private void BubblePathChanged()
    {
        // 处于多层级联跃迁过渡期时静默抑制，等待最外层 Fire() 收口后统一发布
        lock (StateLock)
        {
            if (_transitionDepth > 0) return;
        }

        var fullPath = GetFullStatePath();
        var prev = Interlocked.Exchange(ref _lastPublishedPath, fullPath);
        if (prev != fullPath)
        {
            StatePathChanged?.Invoke(fullPath);
        }
    }

    // 子状态机按需覆写的生命周期钩子
    protected abstract bool IsPauseTrigger(TTrigger trigger);
    protected virtual void OnActivateFresh() { }
    protected virtual void OnSaveSnapshotAndSuspend() { }
    protected virtual void OnRestoreFromSnapshot() { }
    protected virtual void OnResetToDormant() { }
}
