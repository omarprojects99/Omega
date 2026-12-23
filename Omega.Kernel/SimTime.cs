namespace Omega.Kernel;

public readonly record struct SimTime(long Ticks) : IComparable<SimTime>
{
    public int CompareTo(SimTime other) => Ticks.CompareTo(other.Ticks);

    public static bool operator <(SimTime left, SimTime right) => left.CompareTo(right) < 0;

    public static bool operator >(SimTime left, SimTime right) => left.CompareTo(right) > 0;

    public static bool operator <=(SimTime left, SimTime right) => left.CompareTo(right) <= 0;

    public static bool operator >=(SimTime left, SimTime right) => left.CompareTo(right) >= 0;
}
