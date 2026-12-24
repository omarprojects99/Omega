using Omega.Experiments;
using Omega.Kernel;
using Omega.Warehouse;

namespace Omega.Warehouse.Tests;

public sealed class PolicyAndExperimentTests
{
    [Fact]
    public void EarliestDeadlineUsesDeadlineThenOrderId()
    {
        var policy = new EarliestDeadlinePickingPolicy();
        var view = new[]
        {
            Order(8, 10, 4),
            Order(3, 10, 4),
            Order(1, 11, 5)
        };

        Assert.Equal(3, policy.SelectOrder(view, 0));
    }

    [Fact]
    public void NearestFirstUsesRouteDistanceThenArrivalAndIdAndSkipsUnreachable()
    {
        var policy = new NearestFirstPickingPolicy();
        var view = new[]
        {
            Order(8, 10, 2, routeDistance: 4),
            Order(3, 10, 4, routeDistance: 4),
            Order(1, 1, 1, routeDistance: null),
            Order(5, 11, 1, routeDistance: 4),
            Order(6, 9, 1, routeDistance: 3)
        };

        Assert.Equal(6, policy.SelectOrder(view, 0));

        var tiedRoutes = view.Where(order => order.RouteDistance == 4).ToArray();
        Assert.Equal(3, policy.SelectOrder(tiedRoutes, 0));
    }

    [Fact]
    public void AllPoliciesReceiveIdenticalOrdersForTheSameScenarioAndSeed()
    {
        var config = WarehouseScenarioConfig.For(WarehouseScenario.Busy);
        var policies = new IPickingPolicy[]
        {
            new FifoPickingPolicy(),
            new EarliestDeadlinePickingPolicy(),
            new NearestFirstPickingPolicy()
        };
        var orderSets = policies.Select(policy =>
        {
            var simulation = WarehouseSimulation.Create(91, policy, config);
            simulation.RunUntil(ExperimentRunner.DefaultHorizon);
            return simulation.State.Orders.Select(FormatOrder).ToArray();
        }).ToArray();

        Assert.All(orderSets.Skip(1), orders => Assert.Equal(orderSets[0], orders));
    }

    [Theory]
    [InlineData(WarehouseScenario.Busy, 15, 35, 300, 900)]
    [InlineData(WarehouseScenario.Overload, 8, 20, 300, 900)]
    public void ConfiguredScenariosUseTheirGapAndDeadlineRanges(
        WarehouseScenario scenario,
        int minGap,
        int maxGap,
        int minDeadline,
        int maxDeadline)
    {
        var simulation = WarehouseSimulation.Create(
            74,
            new FifoPickingPolicy(),
            WarehouseScenarioConfig.For(scenario));
        simulation.RunUntil(new SimTime(10_000));
        var orders = simulation.State.Orders.OrderBy(order => order.Id).ToArray();

        Assert.Equal(50, orders.Length);
        Assert.All(orders, order =>
            Assert.InRange(order.Deadline.Ticks - order.ArrivalTime.Ticks, minDeadline, maxDeadline));
        for (var index = 1; index < orders.Length; index++)
        {
            Assert.InRange(
                orders[index].ArrivalTime.Ticks - orders[index - 1].ArrivalTime.Ticks,
                minGap,
                maxGap);
        }
    }

    [Fact]
    public void RepeatingTheExperimentProducesIdenticalCsv()
    {
        var first = ExperimentRunner.Run(seedCount: 1);
        var second = ExperimentRunner.Run(seedCount: 1);

        Assert.Equal(first.Csv, second.Csv);
        Assert.Equal(9, first.Rows.Count);
    }

    [Fact]
    public void DefaultWorkerAndStationCountsReproduceThePreviousResultsCsvExactly()
    {
        var report = ExperimentRunner.Run();
        var root = FindSolutionRoot();
        var previousCsv = File.ReadAllText(Path.Combine(root, "docs", "results.csv"));

        Assert.Equal(previousCsv, ExperimentRunner.FormatLegacyResultsCsv(report.Rows));
    }

    [Fact]
    public void PackingMetricsReportUtilizationAndQueueWait()
    {
        var simulation = WarehouseSimulation.Create(
            1,
            new FifoPickingPolicy(),
            WarehouseScenarioConfig.For(WarehouseScenario.Overload),
            workerCount: 3,
            packingStationCount: 1);
        simulation.RunUntil(ExperimentRunner.DefaultHorizon);

        var metrics = simulation.State.GetMetrics(simulation.Now);
        var orders = simulation.State.Orders;
        var shipped = orders.Where(order => order.Status == OrderStatus.Shipped).ToArray();
        var firstArrival = orders.Min(order => order.ArrivalTime.Ticks);
        var lastShipment = shipped.Max(order => order.ShippedAt!.Value.Ticks);
        var assignedOrders = orders.Where(order => order.WorkerAssignedAt.HasValue).ToArray();
        var expectedAssignmentWait = (decimal)assignedOrders.Sum(order =>
            order.WorkerAssignedAt!.Value.Ticks - order.ArrivalTime.Ticks) / assignedOrders.Length;

        Assert.Equal(50, shipped.Length);
        Assert.InRange(metrics.PackingStationUtilization, 0m, 1m);
        Assert.Equal(
            (decimal)(shipped.Length * 30) / (lastShipment - firstArrival),
            metrics.PackingStationUtilization);
        Assert.True(metrics.MeanPackingQueueWait > 0);
        Assert.Equal(expectedAssignmentWait, metrics.MeanArrivalToAssignment);
        Assert.Contains("MeanArrivalToAssignment", ExperimentRunner.Run(seedCount: 1).Csv);
    }

    [Fact]
    public void MatrixContainsEveryWorkerAndStationCombination()
    {
        var report = ExperimentRunner.RunAllCombinations(seedCount: 1, horizon: new SimTime(2_000));

        Assert.Equal(36, report.Rows.Count);
        Assert.Equal(
            new[] { (3, 1), (3, 2), (5, 1), (5, 2) },
            report.Rows.Select(row => (row.WorkerCount, row.PackingStationCount)).Distinct());
    }

    private static WarehouseOrderView Order(
        long id,
        long arrival,
        long deadline,
        int? routeDistance = null) =>
        new(id, new SimTime(arrival), new SimTime(deadline), Array.Empty<OrderLine>(), OrderStatus.Open, null, null)
        {
            RouteDistance = routeDistance
        };

    private static string FormatOrder(WarehouseOrderView order) =>
        $"{order.Id}|{order.ArrivalTime.Ticks}|{order.Deadline.Ticks}|" +
        string.Join(';', order.Lines.Select(line => $"{line.SkuId}:{line.Quantity}"));

    private static string FindSolutionRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Omega.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Could not locate Omega.slnx from the test output directory.");
    }
}
