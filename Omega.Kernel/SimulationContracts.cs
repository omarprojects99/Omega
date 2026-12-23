using System.IO;

namespace Omega.Kernel;

public interface IEventPayload
{
    /// <summary>Writes this immutable payload in a stable, canonical format.</summary>
    void WriteCanonical(BinaryWriter w);
}

public sealed record ScheduledEvent(long Id, SimTime Time, long? CausedById, IEventPayload Payload);

public interface IWorldState<T>
{
    /// <summary>Returns a deep copy of all mutable state.</summary>
    T Clone();

    void WriteCanonical(BinaryWriter w);
}

public interface IEventHandler<TState>
{
    void Handle(TState state, ScheduledEvent e, ISimContext context);
}

public interface ISimContext
{
    SimTime Now { get; }

    long Schedule(SimTime at, IEventPayload p);

    ulong NextRandom(string entityId, string purpose);

    long NextInt(string entityId, string purpose, long min, long maxExclusive);
}
