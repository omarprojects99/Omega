using System.Collections.ObjectModel;
using System.IO;
using Omega.Kernel;

namespace Omega.Warehouse;

public readonly record struct GridPoint(int X, int Y);

public sealed record WarehouseSlot(int Id, int SkuId, GridPoint Position);

public sealed record OrderLine(int SkuId, int Quantity);

public enum OrderStatus
{
    Open,
    InProgress,
    Shipped
}

public enum WorkerStatus
{
    Idle,
    WalkingToPick,
    Picking,
    WalkingToPack,
    WaitingForPath,
    WaitingForPacking,
    Packing,
    WalkingToAssignedStation
}

public sealed record WarehouseOrderView(
    long Id,
    SimTime ArrivalTime,
    SimTime Deadline,
    IReadOnlyList<OrderLine> Lines,
    OrderStatus Status,
    SimTime? ShippedAt,
    int? WorkerId)
{
    public int? RouteDistance { get; init; }

    public SimTime? WorkerAssignedAt { get; init; }
}

public sealed record WarehouseWorkerView(
    int Id,
    GridPoint Position,
    WorkerStatus Status,
    long? OrderId,
    GridPoint? Target,
    GridPoint? NextCell)
{
    public int? AssignedStationId { get; init; }
}

public sealed record PackingStationView(
    int Id,
    GridPoint Position,
    int? WorkerId,
    long? OrderId,
    bool IsPacking);

public sealed record SlotInventoryView(int SlotId, int SkuId, int OnHand, int Reserved)
{
    public int Available => OnHand - Reserved;
}

public sealed record WarehouseMetrics(
    int Shipped,
    int ShippedLate,
    int OpenOverdue,
    int OpenNotDue,
    long TotalTardiness,
    long AverageCycleTime,
    long CompletedSteps,
    decimal PackingStationUtilization,
    long MeanPackingQueueWait,
    decimal MeanArrivalToAssignment);

public interface IPickingPolicy
{
    long? SelectOrder(IReadOnlyList<WarehouseOrderView> readOnlyView, int workerId);
}

public sealed class FifoPickingPolicy : IPickingPolicy
{
    public long? SelectOrder(IReadOnlyList<WarehouseOrderView> readOnlyView, int workerId) =>
        readOnlyView
            .OrderBy(order => order.ArrivalTime.Ticks)
            .ThenBy(order => order.Id)
            .Select(order => (long?)order.Id)
            .FirstOrDefault();
}

public sealed class EarliestDeadlinePickingPolicy : IPickingPolicy
{
    public long? SelectOrder(IReadOnlyList<WarehouseOrderView> readOnlyView, int workerId) =>
        readOnlyView
            .OrderBy(order => order.Deadline.Ticks)
            .ThenBy(order => order.Id)
            .Select(order => (long?)order.Id)
            .FirstOrDefault();
}

public sealed class NearestFirstPickingPolicy : IPickingPolicy
{
    public long? SelectOrder(IReadOnlyList<WarehouseOrderView> readOnlyView, int workerId) =>
        readOnlyView
            .Where(order => order.RouteDistance.HasValue)
            .OrderBy(order => order.RouteDistance)
            .ThenBy(order => order.ArrivalTime.Ticks)
            .ThenBy(order => order.Id)
            .Select(order => (long?)order.Id)
            .FirstOrDefault();
}

public enum WarehouseScenario
{
    Normal,
    Busy,
    Overload
}

public sealed record WarehouseScenarioConfig(
    int MinimumArrivalGapSeconds,
    int MaximumArrivalGapSeconds,
    int MinimumDeadlineSeconds,
    int MaximumDeadlineSeconds)
{
    public static WarehouseScenarioConfig For(WarehouseScenario scenario) =>
        scenario switch
        {
            WarehouseScenario.Normal => new(20, 60, 600, 1800),
            WarehouseScenario.Busy => new(15, 35, 300, 900),
            WarehouseScenario.Overload => new(8, 20, 300, 900),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };

    internal void Validate()
    {
        if (MinimumArrivalGapSeconds <= 0 ||
            MaximumArrivalGapSeconds < MinimumArrivalGapSeconds ||
            MinimumDeadlineSeconds <= 0 ||
            MaximumDeadlineSeconds < MinimumDeadlineSeconds)
        {
            throw new ArgumentOutOfRangeException(nameof(WarehouseScenarioConfig), "Scenario ranges must be positive and ordered.");
        }
    }
}

public sealed class WarehouseState : IWorldState<WarehouseState>
{
    private readonly SortedDictionary<int, SlotData> _slots;
    private readonly SortedDictionary<long, OrderData> _orders;
    private readonly SortedDictionary<int, WorkerData> _workers;
    private readonly SortedDictionary<int, PackingStationData> _packingStations;
    private readonly HashSet<GridPoint> _blockedCells;
    private readonly Queue<PackingQueueEntry> _packingQueue;
    private readonly ReadOnlyCollection<WarehouseSlot> _layoutView;
    private long _totalPackingQueueWait;
    private long _packingQueueWaitCount;

    internal WarehouseState(int workerCount, int packingStationCount)
    {
        _slots = new SortedDictionary<int, SlotData>();
        var layout = new List<WarehouseSlot>(18);
        var slotId = 0;
        foreach (var x in new[] { 1, 4, 7 })
        {
            for (var y = 2; y <= 7; y++)
            {
                var slot = new WarehouseSlot(slotId, slotId, new GridPoint(x, y));
                layout.Add(slot);
                _slots.Add(slotId, new SlotData(slot, 100));
                slotId++;
            }
        }

        _layoutView = layout.AsReadOnly();
        _orders = new SortedDictionary<long, OrderData>();
        _workers = new SortedDictionary<int, WorkerData>();
        for (var workerId = 0; workerId < workerCount; workerId++)
        {
            _workers.Add(workerId, new WorkerData(workerId, new GridPoint(0, 0)));
        }

        _packingStations = new SortedDictionary<int, PackingStationData>();
        _packingStations.Add(0, new PackingStationData(0, new GridPoint(0, 0)));
        if (packingStationCount == 2)
        {
            _packingStations.Add(1, new PackingStationData(1, new GridPoint(11, 0)));
        }

        _blockedCells = new HashSet<GridPoint>();
        _packingQueue = new Queue<PackingQueueEntry>();
    }

    private WarehouseState(WarehouseState source)
    {
        _slots = new SortedDictionary<int, SlotData>();
        foreach (var slot in source._slots)
        {
            _slots.Add(slot.Key, slot.Value.Clone());
        }

        _orders = new SortedDictionary<long, OrderData>();
        foreach (var order in source._orders)
        {
            _orders.Add(order.Key, order.Value.Clone());
        }

        _workers = new SortedDictionary<int, WorkerData>();
        foreach (var worker in source._workers)
        {
            _workers.Add(worker.Key, worker.Value.Clone());
        }

        _packingStations = new SortedDictionary<int, PackingStationData>();
        foreach (var station in source._packingStations)
        {
            _packingStations.Add(station.Key, station.Value.Clone());
        }

        _blockedCells = new HashSet<GridPoint>(source._blockedCells);
        _packingQueue = new Queue<PackingQueueEntry>(source._packingQueue);
        _layoutView = source._layoutView;
        _totalPackingQueueWait = source._totalPackingQueueWait;
        _packingQueueWaitCount = source._packingQueueWaitCount;
        NextOrderId = source.NextOrderId;
        CompletedSteps = source.CompletedSteps;
        CreatedOrders = source.CreatedOrders;
    }

    public IReadOnlyList<WarehouseSlot> Slots => _layoutView;

    public IReadOnlyList<WarehouseOrderView> Orders =>
        _orders.Values.Select(order => order.ToView()).ToArray();

    public IReadOnlyList<WarehouseWorkerView> Workers =>
        _workers.Values.Select(worker => worker.ToView()).ToArray();

    public IReadOnlyList<SlotInventoryView> Inventory =>
        _slots.Values.Select(slot => new SlotInventoryView(
            slot.Slot.Id, slot.Slot.SkuId, slot.OnHand, slot.Reserved)).ToArray();

    public IReadOnlyList<GridPoint> BlockedCells =>
        _blockedCells.OrderBy(cell => cell.X).ThenBy(cell => cell.Y).ToArray();

    public IReadOnlyList<PackingStationView> PackingStations =>
        _packingStations.Values.Select(station => station.ToView()).ToArray();

    public int PackingStationCount => _packingStations.Count;

    public long? ActivePackingOrderId =>
        _packingStations.Values
            .Where(station => station.PackingStartedAt.HasValue)
            .Select(station => station.AssignedOrderId)
            .FirstOrDefault();

    public int PackingQueueLength => _packingQueue.Count;

    public long CompletedSteps { get; private set; }

    public int CreatedOrders { get; private set; }

    internal long NextOrderId { get; private set; }

    internal SortedDictionary<int, SlotData> MutableSlots => _slots;

    internal SortedDictionary<long, OrderData> MutableOrders => _orders;

    internal SortedDictionary<int, WorkerData> MutableWorkers => _workers;

    internal SortedDictionary<int, PackingStationData> MutablePackingStations => _packingStations;

    internal HashSet<GridPoint> MutableBlockedCells => _blockedCells;

    internal Queue<PackingQueueEntry> MutablePackingQueue => _packingQueue;

    internal void AddPackingQueueWait(long wait) =>
        (_totalPackingQueueWait, _packingQueueWaitCount) =
        (checked(_totalPackingQueueWait + wait), checked(_packingQueueWaitCount + 1));

    internal void AddOrder(OrderData order)
    {
        _orders.Add(order.Id, order);
        NextOrderId = checked(order.Id + 1);
        CreatedOrders++;
    }

    internal void AddCompletedStep() => CompletedSteps = checked(CompletedSteps + 1);

    public WarehouseMetrics GetMetrics(SimTime now)
    {
        var shipped = _orders.Values.Where(order => order.Status == OrderStatus.Shipped).ToArray();
        var shippedLate = 0;
        var openOverdue = 0;
        var openNotDue = 0;
        long totalTardiness = 0;
        long totalCycleTime = 0;
        long totalAssignmentWait = 0;
        long assignmentCount = 0;

        foreach (var order in _orders.Values)
        {
            if (order.WorkerAssignedAt is SimTime assignedAt)
            {
                totalAssignmentWait = checked(
                    totalAssignmentWait + assignedAt.Ticks - order.ArrivalTime.Ticks);
                assignmentCount = checked(assignmentCount + 1);
            }

            if (order.Status == OrderStatus.Shipped)
            {
                var shippedAt = order.ShippedAt!.Value;
                totalCycleTime = checked(totalCycleTime + shippedAt.Ticks - order.ArrivalTime.Ticks);
                if (shippedAt > order.Deadline)
                {
                    shippedLate++;
                    totalTardiness = checked(totalTardiness + shippedAt.Ticks - order.Deadline.Ticks);
                }
            }
            else if (now > order.Deadline)
            {
                openOverdue++;
                totalTardiness = checked(totalTardiness + now.Ticks - order.Deadline.Ticks);
            }
            else
            {
                openNotDue++;
            }
        }

        var firstArrival = _orders.Count == 0
            ? (long?)null
            : _orders.Values.Min(order => order.ArrivalTime.Ticks);
        var lastShipment = shipped.Length == 0
            ? (long?)null
            : shipped.Max(order => order.ShippedAt!.Value.Ticks);
        long totalBusyTicks = 0;
        if (lastShipment is long lastShipmentTicks)
        {
            foreach (var station in _packingStations.Values)
            {
                totalBusyTicks = checked(totalBusyTicks + station.TotalBusyTicks);
                if (station.PackingStartedAt is SimTime startedAt && startedAt.Ticks < lastShipmentTicks)
                {
                    var busyUntil = Math.Min(now.Ticks, lastShipmentTicks);
                    if (busyUntil > startedAt.Ticks)
                    {
                        totalBusyTicks = checked(totalBusyTicks + busyUntil - startedAt.Ticks);
                    }
                }
            }
        }

        var utilizationDenominator = firstArrival.HasValue && lastShipment.HasValue
            ? checked((lastShipment.Value - firstArrival.Value) * _packingStations.Count)
            : 0;
        var utilization = utilizationDenominator <= 0
            ? 0
            : (decimal)totalBusyTicks / utilizationDenominator;

        return new WarehouseMetrics(
            shipped.Length,
            shippedLate,
            openOverdue,
            openNotDue,
            totalTardiness,
            shipped.Length == 0 ? 0 : totalCycleTime / shipped.Length,
            CompletedSteps,
            utilization,
            _packingQueueWaitCount == 0 ? 0 : _totalPackingQueueWait / _packingQueueWaitCount,
            assignmentCount == 0 ? 0 : (decimal)totalAssignmentWait / assignmentCount);
    }

    internal void ValidateInvariants()
    {
        foreach (var slot in _slots.Values)
        {
            if (slot.OnHand < 0 || slot.Reserved < 0 || slot.Reserved > slot.OnHand)
            {
                throw new InvalidOperationException($"Inventory invariant failed for slot {slot.Slot.Id}.");
            }
        }

        var expectedReservations = new SortedDictionary<int, int>();
        foreach (var order in _orders.Values)
        {
            foreach (var reservation in order.Reservations)
            {
                expectedReservations.TryGetValue(reservation.Key, out var current);
                expectedReservations[reservation.Key] = checked(current + reservation.Value);
            }
        }

        foreach (var slot in _slots.Values)
        {
            expectedReservations.TryGetValue(slot.Slot.SkuId, out var expected);
            if (slot.Reserved != expected)
            {
                throw new InvalidOperationException($"Reservation ownership invariant failed for SKU {slot.Slot.SkuId}.");
            }
        }

        var assignedOrders = new HashSet<long>();
        foreach (var worker in _workers.Values)
        {
            if (worker.OrderId is long orderId && !assignedOrders.Add(orderId))
            {
                throw new InvalidOperationException($"Order {orderId} is assigned to multiple workers.");
            }
        }

        var queuedWorkers = new HashSet<int>();
        foreach (var entry in _packingQueue)
        {
            if (!queuedWorkers.Add(entry.WorkerId) ||
                !_workers.TryGetValue(entry.WorkerId, out var worker) ||
                worker.Status != WorkerStatus.WaitingForPacking ||
                worker.OrderId != entry.OrderId ||
                worker.QueueEnteredAt != entry.EnqueuedAt)
            {
                throw new InvalidOperationException("Packing queue ownership invariant failed.");
            }
        }

        foreach (var station in _packingStations.Values)
        {
            if (station.AssignedWorkerId.HasValue != station.AssignedOrderId.HasValue ||
                station.PackingStartedAt.HasValue && !station.AssignedWorkerId.HasValue)
            {
                throw new InvalidOperationException($"Packing station {station.Id} assignment invariant failed.");
            }

            if (station.AssignedWorkerId is int workerId)
            {
                var worker = _workers[workerId];
                if (worker.AssignedStationId != station.Id ||
                    worker.OrderId != station.AssignedOrderId ||
                    station.PackingStartedAt.HasValue != (worker.Status == WorkerStatus.Packing))
                {
                    throw new InvalidOperationException($"Packing station {station.Id} worker invariant failed.");
                }
            }
        }

        foreach (var worker in _workers.Values)
        {
            if (worker.AssignedStationId is int stationId &&
                (!_packingStations.TryGetValue(stationId, out var station) ||
                 station.AssignedWorkerId != worker.Id ||
                 station.AssignedOrderId != worker.OrderId))
            {
                throw new InvalidOperationException($"Worker {worker.Id} station assignment invariant failed.");
            }
        }
    }

    public WarehouseState Clone() => new(this);

    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(12);
        w.Write(10);
        w.Write(_slots.Count);
        foreach (var slot in _slots.Values)
        {
            w.Write(slot.Slot.Id);
            w.Write(slot.Slot.SkuId);
            WritePoint(w, slot.Slot.Position);
            w.Write(slot.OnHand);
            w.Write(slot.Reserved);
        }

        w.Write(_blockedCells.Count);
        foreach (var cell in BlockedCells)
        {
            WritePoint(w, cell);
        }

        w.Write(_orders.Count);
        foreach (var order in _orders.Values)
        {
            order.WriteCanonical(w);
        }

        w.Write(_workers.Count);
        foreach (var worker in _workers.Values)
        {
            worker.WriteCanonical(w);
        }

        w.Write(_packingStations.Count);
        foreach (var station in _packingStations.Values)
        {
            station.WriteCanonical(w);
        }

        w.Write(_packingQueue.Count);
        foreach (var entry in _packingQueue)
        {
            w.Write(entry.OrderId);
            w.Write(entry.WorkerId);
            w.Write(entry.EnqueuedAt.Ticks);
        }

        w.Write(NextOrderId);
        w.Write(CreatedOrders);
        w.Write(CompletedSteps);
        w.Write(_totalPackingQueueWait);
        w.Write(_packingQueueWaitCount);
    }

    private static void WritePoint(BinaryWriter w, GridPoint point)
    {
        w.Write(point.X);
        w.Write(point.Y);
    }
}

internal sealed class SlotData(WarehouseSlot slot, int onHand)
{
    public WarehouseSlot Slot { get; } = slot;

    public int OnHand { get; set; } = onHand;

    public int Reserved { get; set; }

    public SlotData Clone() => new(Slot, OnHand) { Reserved = Reserved };
}

internal sealed class OrderData(long id, SimTime arrivalTime, SimTime deadline, IReadOnlyList<OrderLine> lines)
{
    public long Id { get; } = id;

    public SimTime ArrivalTime { get; } = arrivalTime;

    public SimTime Deadline { get; } = deadline;

    public IReadOnlyList<OrderLine> Lines { get; } = lines.ToArray();

    public OrderStatus Status { get; set; }

    public SimTime? ShippedAt { get; set; }

    public SimTime? WorkerAssignedAt { get; set; }

    public int? WorkerId { get; set; }

    public SortedDictionary<int, int> Reservations { get; } = new();

    public WarehouseOrderView ToView() =>
        new(Id, ArrivalTime, Deadline, Lines.ToArray(), Status, ShippedAt, WorkerId)
        {
            WorkerAssignedAt = WorkerAssignedAt
        };

    public OrderData Clone()
    {
        var clone = new OrderData(Id, ArrivalTime, Deadline, Lines)
        {
            Status = Status,
            ShippedAt = ShippedAt,
            WorkerAssignedAt = WorkerAssignedAt,
            WorkerId = WorkerId
        };
        foreach (var reservation in Reservations)
        {
            clone.Reservations.Add(reservation.Key, reservation.Value);
        }

        return clone;
    }

    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(ArrivalTime.Ticks);
        w.Write(Deadline.Ticks);
        w.Write((int)Status);
        w.Write(ShippedAt.HasValue);
        if (ShippedAt.HasValue)
        {
            w.Write(ShippedAt.Value.Ticks);
        }

        w.Write(WorkerAssignedAt.HasValue);
        if (WorkerAssignedAt.HasValue)
        {
            w.Write(WorkerAssignedAt.Value.Ticks);
        }

        w.Write(WorkerId.HasValue);
        if (WorkerId.HasValue)
        {
            w.Write(WorkerId.Value);
        }

        w.Write(Lines.Count);
        foreach (var line in Lines)
        {
            w.Write(line.SkuId);
            w.Write(line.Quantity);
        }

        w.Write(Reservations.Count);
        foreach (var reservation in Reservations)
        {
            w.Write(reservation.Key);
            w.Write(reservation.Value);
        }
    }
}

internal sealed class WorkerData(int id, GridPoint position)
{
    public int Id { get; } = id;

    public GridPoint Position { get; set; } = position;

    public WorkerStatus Status { get; set; }

    public long? OrderId { get; set; }

    public GridPoint? Target { get; set; }

    public long MovementVersion { get; set; }

    public int PickLineIndex { get; set; }

    public int RemainingQuantity { get; set; }

    public int? CurrentSkuId { get; set; }

    public int? AssignedStationId { get; set; }

    public SimTime? QueueEnteredAt { get; set; }

    public List<GridPoint> PlannedPath { get; } = new();

    public WorkerData Clone()
    {
        var clone = new WorkerData(Id, Position)
        {
            Status = Status,
            OrderId = OrderId,
            Target = Target,
            MovementVersion = MovementVersion,
            PickLineIndex = PickLineIndex,
            RemainingQuantity = RemainingQuantity,
            CurrentSkuId = CurrentSkuId,
            AssignedStationId = AssignedStationId,
            QueueEnteredAt = QueueEnteredAt
        };
        clone.PlannedPath.AddRange(PlannedPath);
        return clone;
    }

    public GridPoint? NextCell => PlannedPath.Count == 0 ? null : PlannedPath[0];

    public WarehouseWorkerView ToView() =>
        new(Id, Position, Status, OrderId, Target, NextCell)
        {
            AssignedStationId = AssignedStationId
        };

    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(Position.X);
        w.Write(Position.Y);
        w.Write((int)Status);
        w.Write(OrderId.HasValue);
        if (OrderId.HasValue)
        {
            w.Write(OrderId.Value);
        }

        w.Write(Target.HasValue);
        if (Target.HasValue)
        {
            w.Write(Target.Value.X);
            w.Write(Target.Value.Y);
        }

        w.Write(MovementVersion);
        w.Write(PickLineIndex);
        w.Write(RemainingQuantity);
        w.Write(CurrentSkuId.HasValue);
        if (CurrentSkuId.HasValue)
        {
            w.Write(CurrentSkuId.Value);
        }

        w.Write(AssignedStationId.HasValue);
        if (AssignedStationId.HasValue)
        {
            w.Write(AssignedStationId.Value);
        }

        w.Write(QueueEnteredAt.HasValue);
        if (QueueEnteredAt.HasValue)
        {
            w.Write(QueueEnteredAt.Value.Ticks);
        }

        w.Write(PlannedPath.Count);
        foreach (var point in PlannedPath)
        {
            w.Write(point.X);
            w.Write(point.Y);
        }
    }

}

internal readonly record struct PackingQueueEntry(long OrderId, int WorkerId, SimTime EnqueuedAt);

internal sealed class PackingStationData(int id, GridPoint position)
{
    public int Id { get; } = id;

    public GridPoint Position { get; } = position;

    public int? AssignedWorkerId { get; set; }

    public long? AssignedOrderId { get; set; }

    public SimTime? PackingStartedAt { get; set; }

    public long TotalBusyTicks { get; set; }

    public PackingStationData Clone() => new(Id, Position)
    {
        AssignedWorkerId = AssignedWorkerId,
        AssignedOrderId = AssignedOrderId,
        PackingStartedAt = PackingStartedAt,
        TotalBusyTicks = TotalBusyTicks
    };

    public PackingStationView ToView() =>
        new(Id, Position, AssignedWorkerId, AssignedOrderId, PackingStartedAt.HasValue);

    public void WriteCanonical(BinaryWriter w)
    {
        w.Write(Id);
        w.Write(Position.X);
        w.Write(Position.Y);
        w.Write(AssignedWorkerId.HasValue);
        if (AssignedWorkerId.HasValue)
        {
            w.Write(AssignedWorkerId.Value);
        }

        w.Write(AssignedOrderId.HasValue);
        if (AssignedOrderId.HasValue)
        {
            w.Write(AssignedOrderId.Value);
        }

        w.Write(PackingStartedAt.HasValue);
        if (PackingStartedAt.HasValue)
        {
            w.Write(PackingStartedAt.Value.Ticks);
        }

        w.Write(TotalBusyTicks);
    }
}
