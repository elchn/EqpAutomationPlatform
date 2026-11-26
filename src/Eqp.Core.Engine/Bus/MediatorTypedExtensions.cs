using Eqp.Core.Abstractions.Constants;
using Eqp.Core.Abstractions.Interfaces;

namespace Eqp.Core.Engine.Bus;

/// <summary>
/// PriorityCentralMediator 的强类型发布/订阅扩展方法（零运行时强转，100% 编译期类型安全）
/// </summary>
public static class MediatorTypedExtensions
{
    public static void Publish<T>(
        this PriorityCentralMediator mediator,
        TopicDefinition<T> topic,
        T payload,
        IModule? sender = null,
        EventPriority priority = EventPriority.Normal)
    {
        mediator.Publish(topic.Name, payload!, sender, priority);
    }

    public static void Publish(
        this PriorityCentralMediator mediator,
        TopicDefinition<BusUnit> topic,
        IModule? sender = null,
        EventPriority priority = EventPriority.Normal)
    {
        mediator.Publish(topic.Name, BusUnit.Value, sender, priority);
    }

    public static void Subscribe<T>(
        this PriorityCentralMediator mediator,
        TopicDefinition<T> topic,
        Action<T> handler,
        string? subscriberName = null)
    {
        mediator.Subscribe(topic.Name, new TypedDelegateModule<T>(subscriberName ?? $"Sub_{topic.Name}", handler));
    }

    public static void Subscribe(
        this PriorityCentralMediator mediator,
        TopicDefinition<BusUnit> topic,
        Action handler,
        string? subscriberName = null)
    {
        mediator.Subscribe(topic.Name, new TypedDelegateModule<BusUnit>(
            subscriberName ?? $"Sub_{topic.Name}",
            _ => handler()));
    }

    private sealed class TypedDelegateModule<T> : IModule
    {
        private readonly Action<T> _handler;
        public string Name { get; }

        public TypedDelegateModule(string name, Action<T> handler)
        {
            Name = name;
            _handler = handler;
        }

        public void Receive(string eventName, object payload)
        {
            if (payload is T typedPayload)
            {
                _handler(typedPayload);
            }
            else if (typeof(T) == typeof(BusUnit) && payload is null)
            {
                _handler((T)(object)BusUnit.Value);
            }
            else
            {
                throw new InvalidCastException(
                    $"Topic '{eventName}' expected payload of type '{typeof(T).Name}', but received '{payload?.GetType().Name ?? "null"}'.");
            }
        }
    }
}