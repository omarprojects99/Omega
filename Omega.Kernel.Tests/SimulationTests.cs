using System.IO;
using Omega.Kernel;

namespace Omega.Kernel.Tests;

public sealed class SimulationTests
{
    [Fact]
    public void SameSeedAndInputsProduceTheSameHash()
    {
        var first = CreateSimulation(123);
        var second = CreateSimulation(123);
        first.Schedule(new SimTime(4), new TestPayload(2));
        second.Schedule(new SimTime(4), new TestPayload(2));

        first.RunUntil(new SimTime(4));
        second.RunUntil(new SimTime(4));

        Assert.Equal(first.ComputeHash(), second.ComputeHash());
    }

    [Fact]
    public void DifferentSeedsProduceDifferentDraws()
    {
        var first = CreateSimulation(1);
        var second = CreateSimulation(2);

        Assert.NotEqual(first.NextRandom("worker-1", "route"), second.NextRandom("worker-1", "route"));
    }

    [Fact]
    public void EventsAtTheSameTimeRunInIdOrder()
    {
        var simulation = CreateSimulation();
        var firstId = simulation.Schedule(new SimTime(3), new TestPayload(1));
        var secondId = simulation.Schedule(new SimTime(3), new TestPayload(2));

        simulation.RunUntil(new SimTime(3));

        Assert.Equal(new[] { firstId, secondId }, simulation.Trace.Select(e => e.Id));
    }

    [Fact]
    public void RunUntilProcessesBoundaryEventsAndSetsNowToBoundary()
    {
        var simulation = CreateSimulation();
        simulation.Schedule(new SimTime(5), new TestPayload(1));
        simulation.Schedule(new SimTime(6), new TestPayload(1));

        simulation.RunUntil(new SimTime(5));

        Assert.Equal(new SimTime(5), simulation.Now);
        Assert.Single(simulation.Trace);
        Assert.Equal(1, simulation.State.Value);
    }

    [Fact]
    public void SchedulingInThePastThrows()
    {
        var simulation = CreateSimulation();
        simulation.RunUntil(new SimTime(2));

        Assert.Throws<ArgumentOutOfRangeException>(
            () => simulation.Schedule(new SimTime(1), new TestPayload(1)));
    }

    [Fact]
    public void EventsScheduledByAHandlerRecordTheirCause()
    {
        var simulation = CreateSimulation();
        var rootId = simulation.Schedule(new SimTime(1), new TestPayload(1, SpawnChild: true));

        simulation.RunUntil(new SimTime(1));

        Assert.Null(simulation.Trace[0].CausedById);
        Assert.Equal(rootId, simulation.Trace[1].CausedById);
    }

    [Fact]
    public void UnchangedForkProducesTheSameResultAsItsParent()
    {
        var parent = CreateSimulation();
        parent.Schedule(new SimTime(2), new TestPayload(3));
        var fork = parent.Fork();

        parent.RunUntil(new SimTime(2));
        fork.RunUntil(new SimTime(2));

        Assert.Equal(parent.ComputeHash(), fork.ComputeHash());
    }

    [Fact]
    public void ChangesToAForkDoNotMutateItsParent()
    {
        var parent = CreateSimulation();
        parent.Schedule(new SimTime(2), new TestPayload(1));
        var parentHash = parent.ComputeHash();
        var fork = parent.Fork(new TestHandler(10));
        fork.RunUntil(new SimTime(2));

        Assert.Equal(parentHash, parent.ComputeHash());
        Assert.Equal(0, parent.State.Value);
        Assert.Equal(10, fork.State.Value);
    }

    [Fact]
    public void DrawingForANewEntityDoesNotChangeOtherEntitiesDraws()
    {
        var baseline = CreateSimulation(77);
        var withExtraEntity = CreateSimulation(77);

        var expected = baseline.NextRandom("worker-1", "route");
        withExtraEntity.NextRandom("worker-2", "route");
        var actual = withExtraEntity.NextRandom("worker-1", "route");

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void InvalidNextIntDoesNotConsumeARandomDraw()
    {
        var afterInvalid = CreateSimulation(99);
        var untouched = CreateSimulation(99);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => afterInvalid.NextInt("worker-1", "choice", 5, 5));

        Assert.Equal(
            untouched.NextRandom("worker-1", "choice"),
            afterInvalid.NextRandom("worker-1", "choice"));
    }

    [Fact]
    public void ValidNextIntConsumesExactlyOneRandomDraw()
    {
        var afterNextInt = CreateSimulation(101);
        var afterOneDraw = CreateSimulation(101);

        afterNextInt.NextInt("worker-1", "choice", -5, 12);
        afterOneDraw.NextRandom("worker-1", "choice");

        Assert.Equal(
            afterOneDraw.NextRandom("worker-1", "choice"),
            afterNextInt.NextRandom("worker-1", "choice"));
    }

    private static Simulation<TestState> CreateSimulation(ulong seed = 42) =>
        new(seed, new TestState(), new TestHandler());

    private sealed class TestState : IWorldState<TestState>
    {
        public int Value { get; set; }

        public List<long> HandledIds { get; } = new();

        public TestState Clone()
        {
            var clone = new TestState { Value = Value };
            clone.HandledIds.AddRange(HandledIds);
            return clone;
        }

        public void WriteCanonical(BinaryWriter w)
        {
            w.Write(Value);
            w.Write(HandledIds.Count);
            foreach (var id in HandledIds)
            {
                w.Write(id);
            }
        }
    }

    private sealed record TestPayload(int Delta, bool SpawnChild = false) : IEventPayload
    {
        public void WriteCanonical(BinaryWriter w)
        {
            w.Write(Delta);
            w.Write(SpawnChild);
        }
    }

    private sealed class TestHandler(int multiplier = 1) : IEventHandler<TestState>
    {
        public void Handle(TestState state, ScheduledEvent e, ISimContext context)
        {
            var payload = (TestPayload)e.Payload;
            state.Value += payload.Delta * multiplier;
            state.HandledIds.Add(e.Id);

            if (payload.SpawnChild)
            {
                context.Schedule(context.Now, new TestPayload(1));
            }
        }
    }
}
