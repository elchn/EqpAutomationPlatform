namespace Eqp.Core.Abstractions.Interfaces;

public interface IModule
{
    string Name { get; }
    void Receive(string eventName, object payload);
}