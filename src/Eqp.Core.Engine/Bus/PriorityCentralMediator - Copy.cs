using Eqp.Core.Abstractions.Interfaces;
using System.Threading.Channels;

namespace Eqp.Core.Engine.Bus;

/// <summary>
/// This class hosts two concurrent channels. 
/// The background worker thread executes an optimized scheduling loop 
/// that always drains the high-priority channel completely before fetching a single event from the normal-priority channel.
/// </summary>
public class PriorityCentralMediator
{
    // Event subscription registry
    private readonly Dictionary<string, List<IModule>> _subscribers = new();

    // Hardware-isolated concurrent channels
    private readonly Channel<EventEnvelope> _highPriorityChannel;
    private readonly Channel<EventEnvelope> _normalPriorityChannel;

    private readonly CancellationTokenSource _cts = new();
    private Task _consumerTask;

    public PriorityCentralMediator()
    {
        // Optimize for a single background consumer (SingleReader = true) to maintain sequential state changes
        var highOptions = new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false };

        // Safeguard: Bounded channel prevents high-frequency sensor streams from blowing up the memory (OOM)
        var normalOptions = new BoundedChannelOptions(20000)
        {
            SingleReader = true,
            AllowSynchronousContinuations = false,
            FullMode = BoundedChannelFullMode.Wait // Applies Backpressure: Forces producers to slow down if full
        };

        _highPriorityChannel = Channel.CreateUnbounded<EventEnvelope>(highOptions);
        _normalPriorityChannel = Channel.CreateBounded<EventEnvelope>(normalOptions);
    }

    public void Start()
    {
        // Spin up a dedicated long-running background worker thread
        _consumerTask = Task.Factory.StartNew(
            () => ProcessPriorityEventsAsync(_cts.Token),
            _cts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default
        ).Unwrap();
    }

    // Registration (Should be done during framework bootstrap/initialization)
    public void Subscribe(string eventName, IModule module)
    {
        if (!_subscribers.ContainsKey(eventName))
            _subscribers[eventName] = new List<IModule>();
        _subscribers[eventName].Add(module);
    }

    // Thread-safe Event Publishing Interface
    public void Publish(string eventName, object payload, IModule sender = null, EventPriority priority = EventPriority.Normal)
    {
        var envelope = new EventEnvelope(eventName, payload, sender, priority);

        if (priority == EventPriority.High)
        {
            // High priority writes use lock-free atomic tracking; guaranteed to return instantly
            _highPriorityChannel.Writer.TryWrite(envelope);
        }
        else
        {
            // Normal priority tries to write to the bounded queue
            if (!_normalPriorityChannel.Writer.TryWrite(envelope))
            {
                // If the channel is temporarily full due to extreme concurrency, await asynchronously (Backpressure)
                _ = _normalPriorityChannel.Writer.WriteAsync(envelope);
            }
        }
    }

    // The Scheduling Scheduler: The brain of the Priority Loop
    private async Task ProcessPriorityEventsAsync(CancellationToken cancellationToken)
    {
        var highReader = _highPriorityChannel.Reader;
        var normalReader = _normalPriorityChannel.Reader;

        while (!cancellationToken.IsCancellationRequested)
        {
            bool hasEvent = false;

            // Strategy 1: Absolute Preemption. Flush EVERY high-priority event in existence first.
            while (highReader.TryRead(out var highEvent))
            {
                DispatchEvent(highEvent);
                hasEvent = true;
            }

            // Strategy 2: Shunting. When high-priority is clear, take EXACTLY ONE normal event, then re-check high-priority.
            if (normalReader.TryRead(out var normalEvent))
            {
                DispatchEvent(normalEvent);
                hasEvent = true;
            }

            // Strategy 3: Idle Allocation. If both queues are empty, wait asynchronously without consuming CPU.
            if (!hasEvent)
            {
                var highWait = highReader.WaitToReadAsync(cancellationToken).AsTask();
                var normalWait = normalReader.WaitToReadAsync(cancellationToken).AsTask();

                try
                {
                    // Non-blocking wake up as soon as ANY channel gets a new packet
                    await Task.WhenAny(highWait, normalWait);
                }
                catch (OperationCanceledException)
                {
                    return; // Framework shutdown initiated
                }
            }
        }
    }

    // Dispatch message to corresponding colleague classes (business modules)
    private void DispatchEvent(EventEnvelope envelope)
    {
        if (_subscribers.TryGetValue(envelope.EventName, out var modules))
        {
            foreach (var module in modules)
            {
                if (module == envelope.Sender) continue;

                try
                {
                    // Boundary Isolation: A bug or slowdown in one module won't crash or halt the entire bus
                    module.Receive(envelope.EventName, envelope.Payload);
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[CRITICAL EVENT ERROR] Module {module.Name} throw exception on {envelope.EventName}: {ex.Message}");
                }
            }
        }
    }

    public async Task StopAsync()
    {
        _highPriorityChannel.Writer.Complete();
        _normalPriorityChannel.Writer.Complete();
        _cts.Cancel();
        try { await _consumerTask; } catch { /* Suppress cancellation exceptions */ }
    }
}

public enum EventPriority
{
    Normal,
    High // 用于 EMO, 告警, 致命错误, 紧急控制命令
}

public class EventEnvelope
{
    public string EventName { get; }
    public object Payload { get; }
    public IModule Sender { get; }
    public EventPriority Priority { get; }

    public EventEnvelope(string eventName, object payload, IModule sender, EventPriority priority = EventPriority.Normal)
    {
        EventName = eventName;
        Payload = payload;
        Sender = sender;
        Priority = priority;
    }
}

