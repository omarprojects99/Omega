using System.IO;
using Omega.Kernel;

namespace Omega.Warehouse;

public sealed record NextArrival(int OrderNumber) : IEventPayload
{
    public void WriteCanonical(BinaryWriter w) => w.Write(OrderNumber);
}

public sealed record CellBlocked(GridPoint Cell) : IEventPayload
{
    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(Cell.X);
        w.Write(Cell.Y);
    }
}

public sealed record CellUnblocked(GridPoint Cell) : IEventPayload
{
    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(Cell.X);
        w.Write(Cell.Y);
    }
}

internal sealed record WorkerStep(int WorkerId, long Version) : IEventPayload
{
    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(WorkerId);
        w.Write(Version);
    }
}

internal sealed record PickUnitComplete(int WorkerId, long OrderId, int SkuId) : IEventPayload
{
    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(WorkerId);
        w.Write(OrderId);
        w.Write(SkuId);
    }
}

internal sealed record PackComplete(long OrderId, int WorkerId, int StationId) : IEventPayload
{
    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(OrderId);
        w.Write(WorkerId);
        w.Write(StationId);
    }
}
