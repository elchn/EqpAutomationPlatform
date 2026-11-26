using Eqp.Core.Abstractions.Interfaces;
using System.Threading.Channels;

namespace Eqp.Core.Engine.Bus;

/// <summary>
/// 三级非对称优先级中央事件总线（工业加固版）
/// - High:   无界通道 + 绝对抢占（EMO急停、防撞/过压保护、状态机跃迁、Host S2,F41 控制）
/// - Normal: 有界通道(20,000) + Wait 背压零丢包（GEM S6,F11 事件、最终量测参数、WaferMap、FOUP 流程）
/// - Low:    有界通道(1,000) + DropOldest 丢旧保新（SPV/CV 高速原始波形、实时热力图预览、气隙传感器刷新）
/// </summary>
public class PriorityCentralMediator
{
    private readonly Dictionary<string, List<IModule>> _subscribers = new();
    private readonly object _subLock = new();

    private readonly Channel<EventEnvelope> _highPriorityChannel;
    private readonly Channel<EventEnvelope> _normalPriorityChannel;
    private readonly Channel<EventEnvelope> _lowPriorityChannel;

    private readonly CancellationTokenSource _cts = new();
    private Task? _consumerTask;
    private int _isStarted;
    private int _isStopped;

    public PriorityCentralMediator()
    {
        // 1. High 通道：无界无锁原子写入，保证急停与联锁秒级响应
        var highOptions = new UnboundedChannelOptions
        {
            SingleReader = true,
            AllowSynchronousContinuations = false
        };

        // 2. Normal 通道：有界背压限流，绝不丢弃任何一条 GEM 业务事件或最终量测结果
        var normalOptions = new BoundedChannelOptions(20000)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait
        };

        // 3. Low 通道：有界丢旧保新，满载时直接覆盖最旧波形帧，绝不阻塞发布者或拖慢 Normal 业务
        var lowOptions = new BoundedChannelOptions(1000)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.DropOldest
        };

        _highPriorityChannel = Channel.CreateUnbounded<EventEnvelope>(highOptions);
        _normalPriorityChannel = Channel.CreateBounded<EventEnvelope>(normalOptions);
        _lowPriorityChannel = Channel.CreateBounded<EventEnvelope>(lowOptions);
    }

    public void Start()
    {
        if (Volatile.Read(ref _isStopped) == 1)
            throw new InvalidOperationException("Cannot restart a stopped PriorityCentralMediator instance.");

        // 幂等防重：防止重复 Start 破坏 SingleReader 契约
        if (Interlocked.Exchange(ref _isStarted, 1) == 1)
            return;

        _consumerTask = Task.Factory.StartNew(
            () => ProcessPriorityEventsAsync(_cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        ).Unwrap();
    }

    /// <summary>
    /// 线程安全且幂等的事件订阅注册
    /// </summary>
    public void Subscribe(string eventName, IModule module)
    {
        if (string.IsNullOrWhiteSpace(eventName)) throw new ArgumentNullException(nameof(eventName));
        if (module == null) throw new ArgumentNullException(nameof(module));

        lock (_subLock)
        {
            if (!_subscribers.TryGetValue(eventName, out var list))
            {
                list = new List<IModule>();
                _subscribers[eventName] = list;
            }

            if (!list.Contains(module))
            {
                list.Add(module);
            }
        }
    }

    /// <summary>
    /// 线程安全的事件发布接口（停机后自动静默丢弃，杜绝 ChannelClosedException）
    /// </summary>
    public void Publish(string eventName, object payload, IModule? sender = null, EventPriority priority = EventPriority.Normal)
    {
        if (Volatile.Read(ref _isStopped) == 1)
            return;

        var envelope = new EventEnvelope(eventName, payload, sender, priority);

        switch (priority)
        {
            case EventPriority.High:
                _highPriorityChannel.Writer.TryWrite(envelope);
                break;

            case EventPriority.Normal:
                if (!_normalPriorityChannel.Writer.TryWrite(envelope))
                {
                    _ = WriteNormalWithBackpressureAsync(envelope);
                }
                break;

            case EventPriority.Low:
                // DropOldest 模式下 TryWrite 始终瞬时非阻塞返回
                _lowPriorityChannel.Writer.TryWrite(envelope);
                break;
        }
    }

    private async Task WriteNormalWithBackpressureAsync(EventEnvelope envelope)
    {
        try
        {
            if (Volatile.Read(ref _isStopped) == 0)
            {
                await _normalPriorityChannel.Writer.WriteAsync(envelope, _cts.Token);
            }
        }
        catch (ChannelClosedException)
        {
            // 停机瞬间通道关闭属于正常生命周期行为，安全忽略
        }
        catch (OperationCanceledException)
        {
            // 取消令牌触发，安全忽略
        }
    }

    /// <summary>
    /// 三级抢占与分流调度循环：
    /// 1. 彻底排空全部 High 事件
    /// 2. 若 High 为空，消费 1 条 Normal 事件后立即重检 High
    /// 3. 若 High 和 Normal 均为空，消费 1 条 Low 事件后立即重检 High 与 Normal
    /// </summary>
    private async Task ProcessPriorityEventsAsync(CancellationToken cancellationToken)
    {
        var highReader = _highPriorityChannel.Reader;
        var normalReader = _normalPriorityChannel.Reader;
        var lowReader = _lowPriorityChannel.Reader;

        while (!cancellationToken.IsCancellationRequested)
        {
            bool hasEvent = false;

            // Strategy 1: 绝对抢占，排空全部 High 优先级事件
            while (highReader.TryRead(out var highEvent))
            {
                DispatchEvent(highEvent);
                hasEvent = true;
            }

            // Strategy 2: 分流调度，High 清空后取 1 条 Normal，随后立刻重检 High
            if (normalReader.TryRead(out var normalEvent))
            {
                DispatchEvent(normalEvent);
                hasEvent = true;
            }
            // Strategy 3: 仅当 High 和 Normal 皆空时，才取 1 条 Low 遥测帧，随后立刻重检更高优先级
            else if (lowReader.TryRead(out var lowEvent))
            {
                DispatchEvent(lowEvent);
                hasEvent = true;
            }

            // Strategy 4: 三队列皆空时零 CPU 异步挂起等待任意新消息唤醒
            if (!hasEvent)
            {
                var highWait = highReader.WaitToReadAsync(cancellationToken).AsTask();
                var normalWait = normalReader.WaitToReadAsync(cancellationToken).AsTask();
                var lowWait = lowReader.WaitToReadAsync(cancellationToken).AsTask();

                try
                {
                    await Task.WhenAny(highWait, normalWait, lowWait);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void DispatchEvent(EventEnvelope envelope)
    {
        List<IModule>? snapshot = null;
        lock (_subLock)
        {
            if (_subscribers.TryGetValue(envelope.EventName, out var modules) && modules.Count > 0)
            {
                snapshot = new List<IModule>(modules);
            }
        }

        if (snapshot == null) return;

        foreach (var module in snapshot)
        {
            if (module == envelope.Sender) continue;

            try
            {
                module.Receive(envelope.EventName, envelope.Payload);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[CRITICAL EVENT ERROR] Module {module.Name} threw exception on {envelope.EventName}: {ex.Message}");
            }
        }
    }

    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _isStopped, 1) == 1)
            return;

        _highPriorityChannel.Writer.TryComplete();
        _normalPriorityChannel.Writer.TryComplete();
        _lowPriorityChannel.Writer.TryComplete();
        _cts.Cancel();

        if (_consumerTask != null)
        {
            try
            {
                await _consumerTask;
            }
            catch
            {
                // 忽略取消异常
            }
        }

        _cts.Dispose();
    }
}

public enum EventPriority
{
    Low,    // SPV/CV 高速原始波形、实时热力图预览、气隙传感器刷新 (DropOldest)
    Normal, // GEM S6,F11 事件、电学参数/Fe-Cu 最终结果、WaferMap、FOUP 流程 (Wait 背压不丢包)
    High    // EMO急停、纳米气隙防撞/电晕过压保护、状态机跃迁、Host S2,F41 控制 (无界抢占)
}

public class EventEnvelope
{
    public string EventName { get; }
    public object Payload { get; }
    public IModule? Sender { get; }
    public EventPriority Priority { get; }

    public EventEnvelope(string eventName, object payload, IModule? sender, EventPriority priority = EventPriority.Normal)
    {
        EventName = eventName;
        Payload = payload;
        Sender = sender;
        Priority = priority;
    }
}
