using System.Collections.Concurrent;

namespace NextChats.Core.Abstractions;

/// <summary>
/// 运行观察者注册表：打断 RunHub 与观察者之间的构造期循环依赖。
/// RunHub 只依赖本注册表；观察者（如 A2A 任务协调器）在自己的构造函数里注册自己。
/// </summary>
public interface IRunObserverRegistry
{
    void Register(IRunObserver observer);

    IReadOnlyList<IRunObserver> All { get; }
}

public sealed class RunObserverRegistry : IRunObserverRegistry
{
    private readonly ConcurrentDictionary<IRunObserver, byte> _observers = new();

    public void Register(IRunObserver observer)
    {
        if (observer is not null) _observers.TryAdd(observer, 0);
    }

    public IReadOnlyList<IRunObserver> All => _observers.Keys.ToList();
}
