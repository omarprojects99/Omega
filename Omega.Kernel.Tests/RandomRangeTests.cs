using Omega.Kernel;

namespace Omega.Kernel.Tests;

public sealed class RandomRangeTests
{
    [Fact]
    public void ZeroMapsToTheMinimum()
    {
        Assert.Equal(4, Simulation<TestState>.MapToRange(0, 4, 10));
    }

    [Fact]
    public void MaximumValueMapsToTheLastValue()
    {
        Assert.Equal(9, Simulation<TestState>.MapToRange(ulong.MaxValue, 0, 10));
    }

    [Fact]
    public void MidpointValueMapsToTheUpperHalfForTenValues()
    {
        Assert.Equal(5, Simulation<TestState>.MapToRange(1UL << 63, 0, 10));
    }

    [Fact]
    public void MultiplyHighMappingHandlesTheFullSignedRange()
    {
        Assert.Equal(
            long.MinValue,
            Simulation<TestState>.MapToRange(0, long.MinValue, long.MaxValue));
        Assert.Equal(
            long.MaxValue - 1,
            Simulation<TestState>.MapToRange(ulong.MaxValue, long.MinValue, long.MaxValue));
    }

    [Theory]
    [InlineData(5, 5)]
    [InlineData(6, 5)]
    public void EmptyOrReversedRangesThrow(long min, long maxExclusive)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => Simulation<TestState>.MapToRange(0, min, maxExclusive));
    }

    private sealed class TestState : IWorldState<TestState>
    {
        public TestState Clone() => new();

        public void WriteCanonical(BinaryWriter w)
        {
        }
    }
}
