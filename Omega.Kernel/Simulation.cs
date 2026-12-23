using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Omega.Kernel;

public sealed class Simulation<TState> : ISimContext
    where TState : IWorldState<TState>
{
    private static readonly IComparer<ScheduledEvent> EventComparer = Comparer<ScheduledEvent>.Create(
        (left, right) =>
        {
            var timeComparison = left.Time.CompareTo(right.Time);
            return timeComparison != 0 ? timeComparison : left.Id.CompareTo(right.Id);
        });

    private readonly ulong _seed;
    private readonly IEventHandler<TState> _handler;
    private readonly SortedSet<ScheduledEvent> _pendingEvents;
    private readonly List<ScheduledEvent> _trace;
    private readonly IReadOnlyList<ScheduledEvent> _traceView;
    private readonly Dictionary<RandomKey, ulong> _randomCounters;
    private long _nextEventId;
    private long? _currentEventId;

    public Simulation(ulong seed, TState initialState, IEventHandler<TState> handler)
    {
        ArgumentNullException.ThrowIfNull(initialState);
        ArgumentNullException.ThrowIfNull(handler);

        _seed = seed;
        State = initialState.Clone();
        _handler = handler;
        _pendingEvents = new SortedSet<ScheduledEvent>(EventComparer);
        _trace = new List<ScheduledEvent>();
        _traceView = _trace.AsReadOnly();
        _randomCounters = new Dictionary<RandomKey, ulong>();
    }

    private Simulation(
        ulong seed,
        TState state,
        IEventHandler<TState> handler,
        SimTime now,
        IEnumerable<ScheduledEvent> pendingEvents,
        IEnumerable<ScheduledEvent> trace,
        long nextEventId,
        Dictionary<RandomKey, ulong> randomCounters)
    {
        _seed = seed;
        State = state;
        _handler = handler;
        Now = now;
        _pendingEvents = new SortedSet<ScheduledEvent>(pendingEvents, EventComparer);
        _trace = new List<ScheduledEvent>(trace);
        _traceView = _trace.AsReadOnly();
        _nextEventId = nextEventId;
        _randomCounters = randomCounters;
    }

    public SimTime Now { get; private set; }

    public TState State { get; }

    public IReadOnlyList<ScheduledEvent> Trace => _traceView;

    public long Schedule(SimTime at, IEventPayload p)
    {
        ArgumentNullException.ThrowIfNull(p);
        if (at < Now)
        {
            throw new ArgumentOutOfRangeException(nameof(at), at, "Events cannot be scheduled in the past.");
        }

        var id = _nextEventId;
        var nextEventId = checked(id + 1);
        var scheduledEvent = new ScheduledEvent(id, at, _currentEventId, p);
        _pendingEvents.Add(scheduledEvent);
        _nextEventId = nextEventId;
        return id;
    }

    public void RunUntil(SimTime until)
    {
        if (until < Now)
        {
            throw new ArgumentOutOfRangeException(nameof(until), until, "Simulation time cannot move backwards.");
        }

        while (_pendingEvents.Count > 0)
        {
            var next = _pendingEvents.Min!;
            if (next.Time > until)
            {
                break;
            }

            _pendingEvents.Remove(next);
            Now = next.Time;
            _currentEventId = next.Id;
            _trace.Add(next);
            try
            {
                _handler.Handle(State, next, this);
            }
            finally
            {
                _currentEventId = null;
            }
        }

        Now = until;
    }

    public Simulation<TState> Fork(IEventHandler<TState>? handler = null)
    {
        var randomCounters = new Dictionary<RandomKey, ulong>(_randomCounters);
        return new Simulation<TState>(
            _seed,
            State.Clone(),
            handler ?? _handler,
            Now,
            _pendingEvents,
            _trace,
            _nextEventId,
            randomCounters);
    }

    public ulong NextRandom(string entityId, string purpose)
    {
        ArgumentNullException.ThrowIfNull(entityId);
        ArgumentNullException.ThrowIfNull(purpose);

        var key = new RandomKey(entityId, purpose);
        _randomCounters.TryGetValue(key, out var drawIndex);
        if (drawIndex == ulong.MaxValue)
        {
            throw new OverflowException("The random draw counter is exhausted.");
        }

        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(_seed);
            CanonicalWriter.WriteString(writer, entityId);
            CanonicalWriter.WriteString(writer, purpose);
            writer.Write(drawIndex);
        }

        var digest = SHA256.HashData(buffer.ToArray());
        var value = BinaryPrimitives.ReadUInt64LittleEndian(digest);
        _randomCounters[key] = drawIndex + 1;
        return value;
    }

    /// <summary>Uses multiply-high mapping; the accepted bias grows as the range approaches 2^64 values.</summary>
    public long NextInt(string entityId, string purpose, long min, long maxExclusive)
    {
        if (maxExclusive <= min)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), "The exclusive upper bound must exceed the lower bound.");
        }

        return MapToRange(NextRandom(entityId, purpose), min, maxExclusive);
    }

    internal static long MapToRange(ulong value, long min, long maxExclusive)
    {
        if (maxExclusive <= min)
        {
            throw new ArgumentOutOfRangeException(nameof(maxExclusive), "The exclusive upper bound must exceed the lower bound.");
        }

        var range = unchecked((ulong)maxExclusive - (ulong)min);
        var offset = Math.BigMul(value, range, out _);
        return unchecked((long)((ulong)min + offset));
    }

    public byte[] ComputeHash()
    {
        using var buffer = new MemoryStream();
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(_seed);
            writer.Write(Now.Ticks);
            writer.Write(_nextEventId);
            State.WriteCanonical(writer);

            writer.Write(_pendingEvents.Count);
            foreach (var scheduledEvent in _pendingEvents)
            {
                CanonicalWriter.WriteEvent(writer, scheduledEvent);
            }

            var counters = _randomCounters.ToList();
            counters.Sort(static (left, right) =>
            {
                var entityComparison = StringComparer.Ordinal.Compare(left.Key.EntityId, right.Key.EntityId);
                return entityComparison != 0
                    ? entityComparison
                    : StringComparer.Ordinal.Compare(left.Key.Purpose, right.Key.Purpose);
            });

            writer.Write(counters.Count);
            foreach (var counter in counters)
            {
                CanonicalWriter.WriteString(writer, counter.Key.EntityId);
                CanonicalWriter.WriteString(writer, counter.Key.Purpose);
                writer.Write(counter.Value);
            }

            writer.Write(_trace.Count);
            foreach (var scheduledEvent in _trace)
            {
                CanonicalWriter.WriteEvent(writer, scheduledEvent);
            }
        }

        return SHA256.HashData(buffer.ToArray());
    }

    private readonly record struct RandomKey(string EntityId, string Purpose);
}

internal static class CanonicalWriter
{
    public static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    public static void WriteEvent(BinaryWriter writer, ScheduledEvent scheduledEvent)
    {
        writer.Write(scheduledEvent.Id);
        writer.Write(scheduledEvent.Time.Ticks);
        writer.Write(scheduledEvent.CausedById.HasValue);
        if (scheduledEvent.CausedById.HasValue)
        {
            writer.Write(scheduledEvent.CausedById.Value);
        }

        var typeName = scheduledEvent.Payload.GetType().FullName
            ?? throw new InvalidOperationException("Event payload type must have a full name.");
        WriteString(writer, typeName);
        scheduledEvent.Payload.WriteCanonical(writer);
    }
}
