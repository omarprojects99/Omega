using Omega.Kernel;
using Omega.Warehouse;

namespace Omega.Warehouse.Tests;

public sealed class WarehouseSimulationTests
{
    [Fact]
    public void LayoutHasTheSpecifiedSlotsAndWorkers()
    {
        var simulation = WarehouseSimulation.Create(1);

        Assert.Equal(18, simulation.State.Slots.Count);
        Assert.Equal(Enumerable.Range(0, 18), simulation.State.Slots.Select(slot => slot.Id));
        Assert.Equal(new GridPoint(1, 2), simulation.State.Slots[0].Position);
        Assert.Equal(new GridPoint(7, 7), simulation.State.Slots[17].Position);
        Assert.All(simulation.State.Inventory, slot => Assert.Equal(100, slot.OnHand));
        Assert.Equal(3, simulation.State.Workers.Count);
        Assert.All(simulation.State.Workers, worker => Assert.Equal(new GridPoint(0, 0), worker.Position));
        Assert.Equal(new[] { new GridPoint(0, 0) }, simulation.State.PackingStations.Select(station => station.Position));
    }

    [Fact]
    public void FiveWorkersAndTwoStationsUseTheSpecifiedLocations()
    {
        var simulation = WarehouseSimulation.Create(1, workerCount: 5, packingStationCount: 2);

        Assert.Equal(5, simulation.State.Workers.Count);
        Assert.Equal(
            new[] { new GridPoint(0, 0), new GridPoint(11, 0) },
            simulation.State.PackingStations.Select(station => station.Position));
    }

    [Fact]
    public void TwoPackingStationsCanPackConcurrently()
    {
        var simulation = WarehouseSimulation.Create(
            12,
            new FifoPickingPolicy(),
            WarehouseScenarioConfig.For(WarehouseScenario.Overload),
            workerCount: 5,
            packingStationCount: 2);
        var concurrentlyPacking = false;

        for (var tick = 0; tick <= 5_000 && !concurrentlyPacking; tick++)
        {
            simulation.RunUntil(new SimTime(tick));
            concurrentlyPacking = simulation.State.PackingStations.Count(station => station.IsPacking) == 2;
        }

        Assert.True(concurrentlyPacking);
    }

    [Fact]
    public void StockAndReservationsStayValidAndAllFiftyOrdersArrive()
    {
        var simulation = WarehouseSimulation.Create(1234);
        simulation.RunUntil(new SimTime(10_000));

        Assert.Equal(WarehouseSimulation.OrderLimit, simulation.State.CreatedOrders);
        Assert.Equal(WarehouseSimulation.OrderLimit, simulation.State.Orders.Count);
        Assert.All(simulation.State.Inventory, inventory =>
        {
            Assert.InRange(inventory.OnHand, 0, 100);
            Assert.InRange(inventory.Reserved, 0, inventory.OnHand);
            Assert.InRange(inventory.Available, 0, inventory.OnHand);
        });
        Assert.Equal(
            simulation.State.Workers.Where(worker => worker.OrderId.HasValue).Select(worker => worker.OrderId).Distinct().Count(),
            simulation.State.Workers.Count(worker => worker.OrderId.HasValue));
        simulation.State.ValidateInvariants();
    }

    [Fact]
    public void ArrivalsHaveDistinctSkusValidQuantitiesAndSpecifiedTimingBounds()
    {
        var simulation = WarehouseSimulation.Create(1357);
        simulation.RunUntil(new SimTime(10_000));
        var orders = simulation.State.Orders.OrderBy(order => order.Id).ToArray();

        Assert.Equal(50, orders.Length);
        foreach (var order in orders)
        {
            Assert.InRange(order.Lines.Count, 1, 3);
            Assert.Equal(order.Lines.Count, order.Lines.Select(line => line.SkuId).Distinct().Count());
            Assert.All(order.Lines, line => Assert.InRange(line.Quantity, 1, 3));
            Assert.InRange(order.Deadline.Ticks - order.ArrivalTime.Ticks, 600, 1800);
        }

        for (var index = 1; index < orders.Length; index++)
        {
            Assert.InRange(
                orders[index].ArrivalTime.Ticks - orders[index - 1].ArrivalTime.Ticks,
                20,
                60);
        }
    }

    [Fact]
    public void FifoPolicyUsesArrivalTimeThenOrderId()
    {
        var policy = new FifoPickingPolicy();
        var view = new[]
        {
            new WarehouseOrderView(9, new SimTime(10), new SimTime(20), Array.Empty<OrderLine>(), OrderStatus.Open, null, null),
            new WarehouseOrderView(4, new SimTime(10), new SimTime(20), Array.Empty<OrderLine>(), OrderStatus.Open, null, null),
            new WarehouseOrderView(1, new SimTime(11), new SimTime(20), Array.Empty<OrderLine>(), OrderStatus.Open, null, null)
        };

        Assert.Equal(4, policy.SelectOrder(view, 0));
    }

    [Fact]
    public void SameSeedProducesTheSameFinalHash()
    {
        var first = WarehouseSimulation.Create(5678);
        var second = WarehouseSimulation.Create(5678);

        first.RunUntil(new SimTime(5_000));
        second.RunUntil(new SimTime(5_000));

        Assert.Equal(first.ComputeHash(), second.ComputeHash());
    }

    [Fact]
    public void UnchangedMidRunForkMatchesItsParent()
    {
        var parent = WarehouseSimulation.Create(789);
        parent.RunUntil(new SimTime(200));
        var fork = parent.Fork();

        parent.RunUntil(new SimTime(2_000));
        fork.RunUntil(new SimTime(2_000));

        Assert.Equal(parent.ComputeHash(), fork.ComputeHash());
    }

    [Fact]
    public void BlockingAForkDoesNotChangeItsParent()
    {
        var parent = WarehouseSimulation.Create(987);
        parent.RunUntil(new SimTime(0));
        var fork = parent.Fork();
        var originalHash = parent.ComputeHash();
        fork.Schedule(new SimTime(0), new CellBlocked(new GridPoint(1, 0)));

        fork.RunUntil(new SimTime(5));

        Assert.Empty(parent.State.BlockedCells);
        Assert.Equal(originalHash, parent.ComputeHash());
        Assert.Contains(new GridPoint(1, 0), fork.State.BlockedCells);
    }

    [Fact]
    public void BlockingTheNextCellCausesAReplan()
    {
        var simulation = WarehouseSimulation.Create(44);
        simulation.RunUntil(new SimTime(0));
        var worker = simulation.State.Workers.Single(worker => worker.Id == 0);
        var oldNextCell = Assert.IsType<GridPoint>(worker.NextCell);

        simulation.Schedule(new SimTime(0), new CellBlocked(oldNextCell));
        simulation.RunUntil(new SimTime(0));

        var replannedWorker = simulation.State.Workers.Single(worker => worker.Id == 0);
        Assert.NotEqual(oldNextCell, replannedWorker.NextCell);
        Assert.NotEqual(WorkerStatus.WaitingForPath, replannedWorker.Status);
    }

    [Fact]
    public void WorkerWaitsWithoutAPathAndResumesAfterAnUnblock()
    {
        var simulation = WarehouseSimulation.Create(45);
        simulation.RunUntil(new SimTime(0));
        simulation.Schedule(new SimTime(0), new CellBlocked(new GridPoint(1, 0)));
        simulation.Schedule(new SimTime(0), new CellBlocked(new GridPoint(0, 1)));
        simulation.RunUntil(new SimTime(0));

        var waitingWorker = simulation.State.Workers.Single(worker => worker.Id == 0);
        Assert.Equal(WorkerStatus.WaitingForPath, waitingWorker.Status);

        simulation.Schedule(new SimTime(10), new CellUnblocked(new GridPoint(1, 0)));
        simulation.RunUntil(new SimTime(10));

        var resumedWorker = simulation.State.Workers.Single(worker => worker.Id == 0);
        Assert.NotEqual(WorkerStatus.WaitingForPath, resumedWorker.Status);
        Assert.Equal(new GridPoint(1, 0), resumedWorker.NextCell);
        simulation.RunUntil(new SimTime(11));
        Assert.Equal(new GridPoint(1, 0), simulation.State.Workers.Single(worker => worker.Id == 0).Position);
    }

    [Fact]
    public void PackingCompletionsAreSeparatedByAtLeastOnePackingDuration()
    {
        var simulation = WarehouseSimulation.Create(123);
        simulation.RunUntil(new SimTime(5_000));

        var completedPackTimes = simulation.Trace
            .Where(scheduledEvent => scheduledEvent.Payload is PackComplete)
            .Select(scheduledEvent => scheduledEvent.Time.Ticks)
            .ToArray();

        Assert.True(completedPackTimes.Length >= 2);
        for (var index = 1; index < completedPackTimes.Length; index++)
        {
            Assert.True(completedPackTimes[index] - completedPackTimes[index - 1] >= 30);
        }
    }

    [Fact]
    public void MetricsPartitionAllUnshippedOrdersAndIncludeTheirTardiness()
    {
        var simulation = WarehouseSimulation.Create(222);
        simulation.RunUntil(new SimTime(5_000));

        var metrics = simulation.State.GetMetrics(simulation.Now);
        var orders = simulation.State.Orders;
        var shipped = orders.Where(order => order.Status == OrderStatus.Shipped).ToArray();
        var open = orders.Where(order => order.Status != OrderStatus.Shipped).ToArray();
        var expectedTardiness = shipped
            .Where(order => order.ShippedAt > order.Deadline)
            .Sum(order => order.ShippedAt!.Value.Ticks - order.Deadline.Ticks)
            + open
                .Where(order => simulation.Now > order.Deadline)
                .Sum(order => simulation.Now.Ticks - order.Deadline.Ticks);

        Assert.Equal(shipped.Length, metrics.Shipped);
        Assert.Equal(shipped.Count(order => order.ShippedAt > order.Deadline), metrics.ShippedLate);
        Assert.Equal(open.Count(order => simulation.Now > order.Deadline), metrics.OpenOverdue);
        Assert.Equal(open.Count(order => simulation.Now <= order.Deadline), metrics.OpenNotDue);
        Assert.Equal(expectedTardiness, metrics.TotalTardiness);
        Assert.Equal(simulation.State.CompletedSteps, metrics.CompletedSteps);
    }
}
