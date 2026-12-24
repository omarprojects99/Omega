using Omega.Kernel;

namespace Omega.Warehouse;

public static class WarehouseSimulation
{
    public const int OrderLimit = 50;

    private static readonly HashSet<GridPoint> ShelfCells = CreateShelfCells();

    public static Simulation<WarehouseState> Create(
        ulong seed,
        IPickingPolicy? pickingPolicy = null,
        WarehouseScenarioConfig? scenarioConfig = null,
        int workerCount = 3,
        int packingStationCount = 1)
    {
        if (workerCount is not (3 or 5))
        {
            throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be 3 or 5.");
        }

        if (packingStationCount is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(packingStationCount), "Packing station count must be 1 or 2.");
        }

        var config = scenarioConfig ?? WarehouseScenarioConfig.For(WarehouseScenario.Normal);
        config.Validate();
        var handler = new WarehouseEventHandler(pickingPolicy ?? new FifoPickingPolicy(), config);
        var simulation = new Simulation<WarehouseState>(
            seed,
            new WarehouseState(workerCount, packingStationCount),
            handler);
        simulation.Schedule(new SimTime(0), new NextArrival(0));
        return simulation;
    }

    internal static bool IsWalkable(GridPoint point) =>
        point.X >= 0 && point.X < 12 &&
        point.Y >= 0 && point.Y < 10 &&
        !ShelfCells.Contains(point);

    private static HashSet<GridPoint> CreateShelfCells()
    {
        var result = new HashSet<GridPoint>();
        foreach (var x in new[] { 2, 5, 8 })
        {
            for (var y = 2; y <= 7; y++)
            {
                result.Add(new GridPoint(x, y));
            }
        }

        return result;
    }
}

internal sealed class WarehouseEventHandler(
    IPickingPolicy pickingPolicy,
    WarehouseScenarioConfig scenarioConfig) : IEventHandler<WarehouseState>
{
    public void Handle(WarehouseState state, ScheduledEvent e, ISimContext context)
    {
        switch (e.Payload)
        {
            case NextArrival arrival:
                HandleArrival(state, arrival, context);
                break;
            case CellBlocked blocked:
                HandleCellBlocked(state, blocked.Cell, context);
                break;
            case CellUnblocked unblocked:
                HandleCellUnblocked(state, unblocked.Cell, context);
                break;
            case WorkerStep step:
                HandleWorkerStep(state, step, context);
                break;
            case PickUnitComplete pick:
                HandlePickComplete(state, pick, context);
                break;
            case PackComplete pack:
                HandlePackComplete(state, pack, context);
                break;
            default:
                throw new InvalidOperationException($"Unsupported warehouse event payload {e.Payload.GetType().FullName}.");
        }

        state.ValidateInvariants();
    }

    private void HandleArrival(WarehouseState state, NextArrival arrival, ISimContext context)
    {
        if (arrival.OrderNumber != state.CreatedOrders || arrival.OrderNumber >= WarehouseSimulation.OrderLimit)
        {
            throw new InvalidOperationException("Arrival sequence is invalid.");
        }

        var lineCount = checked((int)context.NextInt("arrivals", "line-count", 1, 4));
        var skuPool = Enumerable.Range(0, state.Slots.Count).ToArray();
        var selectedSkus = new List<int>(lineCount);
        for (var i = 0; i < lineCount; i++)
        {
            var selectedIndex = checked((int)context.NextInt("arrivals", "sku-selection", i, skuPool.Length));
            (skuPool[i], skuPool[selectedIndex]) = (skuPool[selectedIndex], skuPool[i]);
            selectedSkus.Add(skuPool[i]);
        }

        var lines = selectedSkus
            .Select(skuId => new OrderLine(
                skuId,
                checked((int)context.NextInt("arrivals", "line-quantity", 1, 4))))
            .OrderBy(line => line.SkuId)
            .ToArray();
        var deadlineOffset = context.NextInt(
            "arrivals",
            "deadline-seconds",
            scenarioConfig.MinimumDeadlineSeconds,
            (long)scenarioConfig.MaximumDeadlineSeconds + 1);
        var order = new OrderData(
            state.NextOrderId,
            context.Now,
            new SimTime(checked(context.Now.Ticks + deadlineOffset)),
            lines);
        state.AddOrder(order);

        if (arrival.OrderNumber + 1 < WarehouseSimulation.OrderLimit)
        {
            var gap = context.NextInt(
                "arrivals",
                "arrival-gap-seconds",
                scenarioConfig.MinimumArrivalGapSeconds,
                (long)scenarioConfig.MaximumArrivalGapSeconds + 1);
            context.Schedule(new SimTime(checked(context.Now.Ticks + gap)), new NextArrival(arrival.OrderNumber + 1));
        }

        Dispatch(state, context);
    }

    private static void HandleCellBlocked(WarehouseState state, GridPoint cell, ISimContext context)
    {
        ValidateDynamicCell(cell);
        if (state.MutableBlockedCells.Add(cell))
        {
            ReplanWalkingWorkers(state, context);
        }
    }

    private void HandleCellUnblocked(WarehouseState state, GridPoint cell, ISimContext context)
    {
        ValidateDynamicCell(cell);
        if (state.MutableBlockedCells.Remove(cell))
        {
            ReplanWalkingWorkers(state, context);
            Dispatch(state, context);
        }
    }

    private static void ValidateDynamicCell(GridPoint cell)
    {
        if (!WarehouseSimulation.IsWalkable(cell))
        {
            throw new ArgumentOutOfRangeException(nameof(cell), cell, "Only walkable grid cells can be dynamically blocked.");
        }
    }

    private void HandleWorkerStep(WarehouseState state, WorkerStep step, ISimContext context)
    {
        if (!state.MutableWorkers.TryGetValue(step.WorkerId, out var worker) ||
            worker.MovementVersion != step.Version ||
            worker.Status is not (
                WorkerStatus.WalkingToPick or
                WorkerStatus.WalkingToPack or
                WorkerStatus.WalkingToAssignedStation))
        {
            return;
        }

        if (worker.PlannedPath.Count == 0)
        {
            PlanMovement(state, worker, context);
            return;
        }

        var nextCell = worker.PlannedPath[0];
        if (state.MutableBlockedCells.Contains(nextCell))
        {
            PlanMovement(state, worker, context);
            return;
        }

        worker.PlannedPath.RemoveAt(0);
        worker.Position = nextCell;
        state.AddCompletedStep();

        if (worker.Position == worker.Target)
        {
            worker.PlannedPath.Clear();
            worker.MovementVersion = checked(worker.MovementVersion + 1);
            ArriveAtTarget(state, worker, context);
        }
        else
        {
            ScheduleNextStep(worker, context);
        }
    }

    private static void HandlePickComplete(WarehouseState state, PickUnitComplete pick, ISimContext context)
    {
        if (!state.MutableWorkers.TryGetValue(pick.WorkerId, out var worker) ||
            worker.OrderId != pick.OrderId ||
            worker.Status != WorkerStatus.Picking ||
            worker.CurrentSkuId != pick.SkuId)
        {
            return;
        }

        var order = state.MutableOrders[pick.OrderId];
        var slot = state.MutableSlots[pick.SkuId];
        if (slot.OnHand <= 0 || slot.Reserved <= 0 ||
            !order.Reservations.TryGetValue(pick.SkuId, out var reserved) || reserved <= 0)
        {
            throw new InvalidOperationException("A reserved pick has no available physical stock.");
        }

        slot.OnHand--;
        slot.Reserved--;
        if (reserved == 1)
        {
            order.Reservations.Remove(pick.SkuId);
        }
        else
        {
            order.Reservations[pick.SkuId] = reserved - 1;
        }

        worker.RemainingQuantity--;
        if (worker.RemainingQuantity > 0)
        {
            SchedulePickUnit(worker, context);
            return;
        }

        worker.CurrentSkuId = null;
        worker.PickLineIndex++;
        BeginNextPickLeg(state, worker, context);
    }

    private void HandlePackComplete(WarehouseState state, PackComplete pack, ISimContext context)
    {
        if (!state.MutablePackingStations.TryGetValue(pack.StationId, out var station) ||
            station.AssignedOrderId != pack.OrderId ||
            station.AssignedWorkerId != pack.WorkerId ||
            station.PackingStartedAt is not SimTime packingStartedAt)
        {
            return;
        }

        var order = state.MutableOrders[pack.OrderId];
        var worker = state.MutableWorkers[pack.WorkerId];
        station.TotalBusyTicks = checked(
            station.TotalBusyTicks + context.Now.Ticks - packingStartedAt.Ticks);
        station.AssignedOrderId = null;
        station.AssignedWorkerId = null;
        station.PackingStartedAt = null;
        order.Status = OrderStatus.Shipped;
        order.ShippedAt = context.Now;
        order.WorkerId = null;
        worker.Status = WorkerStatus.Idle;
        worker.OrderId = null;
        worker.Target = null;
        worker.AssignedStationId = null;
        worker.QueueEnteredAt = null;
        worker.PlannedPath.Clear();

        AssignWaitingWorkersToStations(state, context);
        Dispatch(state, context);
    }

    private void Dispatch(WarehouseState state, ISimContext context)
    {
        foreach (var worker in state.MutableWorkers.Values)
        {
            if (worker.Status != WorkerStatus.Idle)
            {
                continue;
            }

            var eligible = state.MutableOrders.Values
                .Where(order => order.Status == OrderStatus.Open && IsFullyReservable(state, order))
                .Select(order => order.ToView() with
                {
                    RouteDistance = CalculateOrderRouteDistance(state, worker, order)
                })
                .ToArray();
            var selectedOrderId = pickingPolicy.SelectOrder(Array.AsReadOnly(eligible), worker.Id);
            if (selectedOrderId is null)
            {
                continue;
            }

            var selectedOrder = eligible.FirstOrDefault(order => order.Id == selectedOrderId.Value);
            if (selectedOrder is null)
            {
                throw new InvalidOperationException($"Picking policy selected ineligible order {selectedOrderId.Value}.");
            }

            AssignOrder(state, worker, state.MutableOrders[selectedOrderId.Value], context);
        }
    }

    private static bool IsFullyReservable(WarehouseState state, OrderData order) =>
        order.Lines.All(line =>
            state.MutableSlots[line.SkuId].OnHand - state.MutableSlots[line.SkuId].Reserved >= line.Quantity);

    private static int? CalculateOrderRouteDistance(WarehouseState state, WorkerData worker, OrderData order)
    {
        var current = worker.Position;
        var distance = 0;
        foreach (var line in order.Lines.OrderBy(line => line.SkuId))
        {
            var target = state.MutableSlots[line.SkuId].Slot.Position;
            if (!TryFindPath(current, target, state.MutableBlockedCells, out var path))
            {
                return null;
            }

            distance = checked(distance + path.Count);
            current = target;
        }

        int? shortestPackingRoute = null;
        foreach (var station in state.MutablePackingStations.Values)
        {
            if (TryFindPath(current, station.Position, state.MutableBlockedCells, out var pathToStation) &&
                (!shortestPackingRoute.HasValue || pathToStation.Count < shortestPackingRoute.Value))
            {
                shortestPackingRoute = pathToStation.Count;
            }
        }

        return shortestPackingRoute.HasValue
            ? checked(distance + shortestPackingRoute.Value)
            : null;
    }

    private static void AssignOrder(
        WarehouseState state,
        WorkerData worker,
        OrderData order,
        ISimContext context)
    {
        foreach (var line in order.Lines)
        {
            var slot = state.MutableSlots[line.SkuId];
            slot.Reserved = checked(slot.Reserved + line.Quantity);
            order.Reservations.Add(line.SkuId, line.Quantity);
        }

        order.Status = OrderStatus.InProgress;
        order.WorkerId = worker.Id;
        order.WorkerAssignedAt = context.Now;
        worker.OrderId = order.Id;
        worker.Status = WorkerStatus.WalkingToPick;
        worker.PickLineIndex = 0;
        worker.RemainingQuantity = order.Lines[0].Quantity;
        worker.CurrentSkuId = order.Lines[0].SkuId;
        BeginNextPickLeg(state, worker, context);
    }

    private static void BeginNextPickLeg(WarehouseState state, WorkerData worker, ISimContext context)
    {
        var order = state.MutableOrders[worker.OrderId!.Value];
        if (worker.PickLineIndex >= order.Lines.Count)
        {
            worker.CurrentSkuId = null;
            PlanToNearestQueueStation(state, worker, context);
            return;
        }

        var line = order.Lines[worker.PickLineIndex];
        worker.CurrentSkuId = line.SkuId;
        worker.RemainingQuantity = line.Quantity;
        worker.Target = state.MutableSlots[line.SkuId].Slot.Position;
        worker.Status = WorkerStatus.WalkingToPick;
        PlanMovement(state, worker, context);
    }

    private static void PlanMovement(WarehouseState state, WorkerData worker, ISimContext context)
    {
        worker.MovementVersion = checked(worker.MovementVersion + 1);
        worker.PlannedPath.Clear();
        if (worker.Target is not GridPoint target)
        {
            throw new InvalidOperationException("A moving worker must have a target.");
        }

        if (!TryFindPath(worker.Position, target, state.MutableBlockedCells, out var path))
        {
            worker.Status = WorkerStatus.WaitingForPath;
            return;
        }

        worker.Status = GetWalkingStatus(state, worker);
        worker.PlannedPath.AddRange(path);
        if (path.Count == 0)
        {
            ArriveAtTarget(state, worker, context);
            return;
        }

        ScheduleNextStep(worker, context);
    }

    private static void ScheduleNextStep(WorkerData worker, ISimContext context) =>
        context.Schedule(
            new SimTime(checked(context.Now.Ticks + 1)),
            new WorkerStep(worker.Id, worker.MovementVersion));

    private static void ArriveAtTarget(WarehouseState state, WorkerData worker, ISimContext context)
    {
        if (worker.Status == WorkerStatus.WalkingToPack)
        {
            worker.Status = WorkerStatus.WaitingForPacking;
            worker.QueueEnteredAt = context.Now;
            state.MutablePackingQueue.Enqueue(new PackingQueueEntry(
                worker.OrderId!.Value,
                worker.Id,
                context.Now));
            AssignWaitingWorkersToStations(state, context);
            return;
        }

        if (worker.Status == WorkerStatus.WalkingToAssignedStation)
        {
            if (worker.AssignedStationId is not int stationId)
            {
                throw new InvalidOperationException($"Worker {worker.Id} reached an unassigned packing station.");
            }

            StartPacking(state, state.MutablePackingStations[stationId], worker, context);
            return;
        }

        if (worker.Status == WorkerStatus.WalkingToPick)
        {
            worker.Status = WorkerStatus.Picking;
            SchedulePickUnit(worker, context);
            return;
        }

        throw new InvalidOperationException($"Worker {worker.Id} arrived while in state {worker.Status}.");
    }

    private static void SchedulePickUnit(WorkerData worker, ISimContext context) =>
        context.Schedule(
            new SimTime(checked(context.Now.Ticks + 5)),
            new PickUnitComplete(worker.Id, worker.OrderId!.Value, worker.CurrentSkuId!.Value));

    private static WorkerStatus GetWalkingStatus(WarehouseState state, WorkerData worker)
    {
        if (worker.AssignedStationId.HasValue)
        {
            return WorkerStatus.WalkingToAssignedStation;
        }

        if (worker.OrderId is long orderId &&
            worker.PickLineIndex >= state.MutableOrders[orderId].Lines.Count)
        {
            return WorkerStatus.WalkingToPack;
        }

        return WorkerStatus.WalkingToPick;
    }

    private static void PlanToNearestQueueStation(
        WarehouseState state,
        WorkerData worker,
        ISimContext context)
    {
        PackingStationData? nearest = null;
        List<GridPoint>? nearestPath = null;
        foreach (var station in state.MutablePackingStations.Values)
        {
            if (!TryFindPath(worker.Position, station.Position, state.MutableBlockedCells, out var path))
            {
                continue;
            }

            if (nearestPath is null || path.Count < nearestPath.Count)
            {
                nearest = station;
                nearestPath = path;
            }
        }

        if (nearest is null)
        {
            worker.Target = null;
            worker.PlannedPath.Clear();
            worker.MovementVersion = checked(worker.MovementVersion + 1);
            worker.Status = WorkerStatus.WaitingForPath;
            return;
        }

        worker.Target = nearest.Position;
        worker.Status = WorkerStatus.WalkingToPack;
        PlanMovement(state, worker, context);
    }

    private static void AssignWaitingWorkersToStations(WarehouseState state, ISimContext context)
    {
        foreach (var station in state.MutablePackingStations.Values)
        {
            if (station.AssignedWorkerId.HasValue)
            {
                continue;
            }

            if (state.MutablePackingQueue.Count == 0)
            {
                return;
            }

            var entry = state.MutablePackingQueue.Dequeue();
            var worker = state.MutableWorkers[entry.WorkerId];
            station.AssignedWorkerId = worker.Id;
            station.AssignedOrderId = entry.OrderId;
            worker.AssignedStationId = station.Id;
            worker.Target = station.Position;
            worker.Status = WorkerStatus.WalkingToAssignedStation;
            PlanMovement(state, worker, context);
        }
    }

    private static void StartPacking(
        WarehouseState state,
        PackingStationData station,
        WorkerData worker,
        ISimContext context)
    {
        if (station.AssignedWorkerId != worker.Id ||
            station.AssignedOrderId != worker.OrderId ||
            station.PackingStartedAt.HasValue ||
            worker.QueueEnteredAt is not SimTime queueEnteredAt)
        {
            throw new InvalidOperationException($"Packing station {station.Id} has an inconsistent assignment.");
        }

        station.PackingStartedAt = context.Now;
        worker.Status = WorkerStatus.Packing;
        state.AddPackingQueueWait(context.Now.Ticks - queueEnteredAt.Ticks);
        context.Schedule(
            new SimTime(checked(context.Now.Ticks + 30)),
            new PackComplete(worker.OrderId!.Value, worker.Id, station.Id));
    }

    private static void ReplanWalkingWorkers(WarehouseState state, ISimContext context)
    {
        foreach (var worker in state.MutableWorkers.Values)
        {
            if (worker.Status is WorkerStatus.WalkingToPick or
                WorkerStatus.WalkingToPack or
                WorkerStatus.WalkingToAssignedStation or
                WorkerStatus.WaitingForPath)
            {
                if (worker.AssignedStationId is int stationId)
                {
                    worker.Target = state.MutablePackingStations[stationId].Position;
                    PlanMovement(state, worker, context);
                }
                else if (worker.OrderId is long orderId &&
                         worker.PickLineIndex >= state.MutableOrders[orderId].Lines.Count)
                {
                    PlanToNearestQueueStation(state, worker, context);
                }
                else if (worker.Target is not null)
                {
                    PlanMovement(state, worker, context);
                }
            }
        }
    }

    private static bool TryFindPath(
        GridPoint start,
        GridPoint target,
        HashSet<GridPoint> blockedCells,
        out List<GridPoint> path)
    {
        path = new List<GridPoint>();
        if (start == target)
        {
            return true;
        }

        var queue = new Queue<GridPoint>();
        var visited = new HashSet<GridPoint> { start };
        var previous = new Dictionary<GridPoint, GridPoint>();
        queue.Enqueue(start);
        var found = false;

        while (queue.Count > 0 && !found)
        {
            var current = queue.Dequeue();
            foreach (var neighbor in Neighbors(current))
            {
                if (!WarehouseSimulation.IsWalkable(neighbor) ||
                    blockedCells.Contains(neighbor) ||
                    !visited.Add(neighbor))
                {
                    continue;
                }

                previous.Add(neighbor, current);
                if (neighbor == target)
                {
                    found = true;
                    break;
                }

                queue.Enqueue(neighbor);
            }
        }

        if (!found)
        {
            return false;
        }

        var reverse = new List<GridPoint>();
        for (var cell = target; cell != start; cell = previous[cell])
        {
            reverse.Add(cell);
        }

        reverse.Reverse();
        path = reverse;
        return true;
    }

    private static IEnumerable<GridPoint> Neighbors(GridPoint point)
    {
        yield return new GridPoint(point.X, point.Y - 1);
        yield return new GridPoint(point.X + 1, point.Y);
        yield return new GridPoint(point.X, point.Y + 1);
        yield return new GridPoint(point.X - 1, point.Y);
    }
}
