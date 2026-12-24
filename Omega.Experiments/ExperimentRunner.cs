using System.Globalization;
using System.Text;
using Omega.Kernel;
using Omega.Warehouse;

namespace Omega.Experiments;

public sealed record ExperimentSummaryRow(
    int WorkerCount,
    int PackingStationCount,
    string Scenario,
    string Policy,
    int SeedCount,
    decimal MeanShippedLate,
    int WorstShippedLate,
    decimal MeanOpenOverdue,
    int WorstOpenOverdue,
    decimal MeanTotalTardiness,
    long WorstTotalTardiness,
    decimal MeanCycleTime,
    long WorstCycleTime,
    decimal MeanSteps,
    long WorstSteps,
    decimal? MeanPairedTardinessDifference,
    int? SeedsWon,
    int? SeedsTied,
    int? SeedsLost,
    decimal MeanPackingStationUtilization,
    decimal MeanPackingQueueWait,
    decimal MeanArrivalToAssignment);

public sealed record ExperimentReport(string Csv, IReadOnlyList<ExperimentSummaryRow> Rows);

public static class ExperimentRunner
{
    public const int DefaultSeedCount = 200;
    public static readonly SimTime DefaultHorizon = new(21_600);

    private static readonly (WarehouseScenario Scenario, string Name)[] Scenarios =
    {
        (WarehouseScenario.Normal, "Normal"),
        (WarehouseScenario.Busy, "Busy"),
        (WarehouseScenario.Overload, "Overload")
    };

    private static readonly (string Name, Func<IPickingPolicy> CreatePolicy)[] Policies =
    {
        ("FIFO", static () => new FifoPickingPolicy()),
        ("EarliestDeadline", static () => new EarliestDeadlinePickingPolicy()),
        ("NearestFirst", static () => new NearestFirstPickingPolicy())
    };

    public static ExperimentReport Run(
        int seedCount = DefaultSeedCount,
        SimTime? horizon = null,
        int workerCount = 3,
        int packingStationCount = 1)
    {
        ValidateRunParameters(seedCount, workerCount, packingStationCount);
        var endTime = horizon ?? DefaultHorizon;
        var aggregates = new Dictionary<(WarehouseScenario Scenario, string Policy), PolicyAggregate>();
        foreach (var scenario in Scenarios)
        {
            foreach (var policy in Policies)
            {
                aggregates.Add((scenario.Scenario, policy.Name), new PolicyAggregate());
            }

            for (var seed = 1; seed <= seedCount; seed++)
            {
                var config = WarehouseScenarioConfig.For(scenario.Scenario);
                var baseline = RunOne(
                    (ulong)seed,
                    config,
                    Policies[0].CreatePolicy(),
                    endTime,
                    workerCount,
                    packingStationCount);
                aggregates[(scenario.Scenario, Policies[0].Name)].Add(baseline.Metrics, null);

                for (var policyIndex = 1; policyIndex < Policies.Length; policyIndex++)
                {
                    var policy = Policies[policyIndex];
                    var result = RunOne(
                        (ulong)seed,
                        config,
                        policy.CreatePolicy(),
                        endTime,
                        workerCount,
                        packingStationCount);
                    if (!HaveSameOrders(baseline.Orders, result.Orders))
                    {
                        throw new InvalidOperationException(
                            $"{policy.Name} generated different orders from FIFO for {scenario.Name}, seed {seed}.");
                    }

                    aggregates[(scenario.Scenario, policy.Name)].Add(
                        result.Metrics,
                        baseline.Metrics.TotalTardiness);
                }
            }
        }

        var rows = new List<ExperimentSummaryRow>(Scenarios.Length * Policies.Length);
        foreach (var scenario in Scenarios)
        {
            foreach (var policy in Policies)
            {
                rows.Add(aggregates[(scenario.Scenario, policy.Name)].Summarize(
                    workerCount,
                    packingStationCount,
                    scenario.Name,
                    policy.Name,
                    seedCount));
            }
        }

        var immutableRows = rows.AsReadOnly();
        return new ExperimentReport(FormatCsv(immutableRows), immutableRows);
    }

    public static ExperimentReport RunAllCombinations(
        int seedCount = DefaultSeedCount,
        SimTime? horizon = null)
    {
        var rows = new List<ExperimentSummaryRow>(36);
        foreach (var workerCount in new[] { 3, 5 })
        {
            foreach (var stationCount in new[] { 1, 2 })
            {
                rows.AddRange(Run(seedCount, horizon, workerCount, stationCount).Rows);
            }
        }

        var immutableRows = rows.AsReadOnly();
        return new ExperimentReport(FormatCsv(immutableRows), immutableRows);
    }

    public static string FormatLegacyResultsCsv(IReadOnlyList<ExperimentSummaryRow> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "Scenario,Policy,SeedCount,MeanShippedLate,WorstShippedLate,MeanOpenOverdue,WorstOpenOverdue,MeanTotalTardiness,WorstTotalTardiness,MeanCycleTime,WorstCycleTime,MeanSteps,WorstSteps,MeanPairedTardinessDifference,SeedsWon,SeedsTied,SeedsLost");
        foreach (var row in rows.Where(row => row.WorkerCount == 3 && row.PackingStationCount == 1))
        {
            AppendLegacyRow(builder, row);
        }

        return builder.ToString();
    }

    public static string FormatTable(IReadOnlyList<ExperimentSummaryRow> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "Workers Stations Scenario  Policy           Late μ/max  Overdue μ/max  Tardiness μ/max    Cycle μ/max   Steps μ/max     ΔTardiness W/T/L  Util%   QueueWait  AssignWait");
        foreach (var row in rows)
        {
            var paired = row.MeanPairedTardinessDifference.HasValue
                ? $"{Format(row.MeanPairedTardinessDifference.Value),10} {row.SeedsWon}/{row.SeedsTied}/{row.SeedsLost}"
                : "                 -";
            builder.Append($"{row.WorkerCount,7} {row.PackingStationCount,8} ");
            builder.Append(row.Scenario.PadRight(9));
            builder.Append(' ');
            builder.Append(row.Policy.PadRight(16));
            builder.Append(' ');
            builder.Append($"{Format(row.MeanShippedLate),6}/{row.WorstShippedLate,-4} ");
            builder.Append($"{Format(row.MeanOpenOverdue),7}/{row.WorstOpenOverdue,-4} ");
            builder.Append($"{Format(row.MeanTotalTardiness),12}/{row.WorstTotalTardiness,-8} ");
            builder.Append($"{Format(row.MeanCycleTime),7}/{row.WorstCycleTime,-6} ");
            builder.Append($"{Format(row.MeanSteps),8}/{row.WorstSteps,-7} ");
            builder.Append(paired);
            builder.Append($" {Format(row.MeanPackingStationUtilization * 100),6}%");
            builder.Append($" {Format(row.MeanPackingQueueWait),9}");
            builder.AppendLine($" {Format(row.MeanArrivalToAssignment),11}");
        }

        return builder.ToString();
    }

    private static void ValidateRunParameters(int seedCount, int workerCount, int packingStationCount)
    {
        if (seedCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(seedCount), "Seed count must be positive.");
        }

        if (workerCount is not (3 or 5))
        {
            throw new ArgumentOutOfRangeException(nameof(workerCount), "Worker count must be 3 or 5.");
        }

        if (packingStationCount is not (1 or 2))
        {
            throw new ArgumentOutOfRangeException(nameof(packingStationCount), "Packing station count must be 1 or 2.");
        }
    }

    private static RunResult RunOne(
        ulong seed,
        WarehouseScenarioConfig config,
        IPickingPolicy policy,
        SimTime horizon,
        int workerCount,
        int packingStationCount)
    {
        var simulation = WarehouseSimulation.Create(
            seed,
            policy,
            config,
            workerCount,
            packingStationCount);
        simulation.RunUntil(horizon);
        return new RunResult(simulation.State.GetMetrics(simulation.Now), simulation.State.Orders);
    }

    private static bool HaveSameOrders(
        IReadOnlyList<WarehouseOrderView> left,
        IReadOnlyList<WarehouseOrderView> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (var index = 0; index < left.Count; index++)
        {
            var first = left[index];
            var second = right[index];
            if (first.Id != second.Id ||
                first.ArrivalTime != second.ArrivalTime ||
                first.Deadline != second.Deadline ||
                !first.Lines.SequenceEqual(second.Lines))
            {
                return false;
            }
        }

        return true;
    }

    private static string FormatCsv(IReadOnlyList<ExperimentSummaryRow> rows)
    {
        var builder = new StringBuilder();
        builder.AppendLine(
            "WorkerCount,PackingStationCount,Scenario,Policy,SeedCount,MeanShippedLate,WorstShippedLate,MeanOpenOverdue,WorstOpenOverdue,MeanTotalTardiness,WorstTotalTardiness,MeanCycleTime,WorstCycleTime,MeanSteps,WorstSteps,MeanPairedTardinessDifference,SeedsWon,SeedsTied,SeedsLost,MeanPackingStationUtilization,MeanPackingQueueWait,MeanArrivalToAssignment");
        foreach (var row in rows)
        {
            builder.Append(row.WorkerCount.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(row.PackingStationCount.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(row.Scenario).Append(',')
                .Append(row.Policy).Append(',')
                .Append(row.SeedCount.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Format(row.MeanShippedLate)).Append(',')
                .Append(row.WorstShippedLate.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Format(row.MeanOpenOverdue)).Append(',')
                .Append(row.WorstOpenOverdue.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Format(row.MeanTotalTardiness)).Append(',')
                .Append(row.WorstTotalTardiness.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Format(row.MeanCycleTime)).Append(',')
                .Append(row.WorstCycleTime.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(Format(row.MeanSteps)).Append(',')
                .Append(row.WorstSteps.ToString(CultureInfo.InvariantCulture)).Append(',')
                .Append(row.MeanPairedTardinessDifference.HasValue
                    ? Format(row.MeanPairedTardinessDifference.Value)
                    : string.Empty).Append(',')
                .Append(row.SeedsWon?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(row.SeedsTied?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(row.SeedsLost?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
                .Append(FormatUtilization(row.MeanPackingStationUtilization)).Append(',')
                .Append(Format(row.MeanPackingQueueWait)).Append(',')
                .AppendLine(Format(row.MeanArrivalToAssignment));
        }

        return builder.ToString();
    }

    private static void AppendLegacyRow(StringBuilder builder, ExperimentSummaryRow row)
    {
        builder.Append(row.Scenario).Append(',')
            .Append(row.Policy).Append(',')
            .Append(row.SeedCount.ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(Format(row.MeanShippedLate)).Append(',')
            .Append(row.WorstShippedLate.ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(Format(row.MeanOpenOverdue)).Append(',')
            .Append(row.WorstOpenOverdue.ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(Format(row.MeanTotalTardiness)).Append(',')
            .Append(row.WorstTotalTardiness.ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(Format(row.MeanCycleTime)).Append(',')
            .Append(row.WorstCycleTime.ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(Format(row.MeanSteps)).Append(',')
            .Append(row.WorstSteps.ToString(CultureInfo.InvariantCulture)).Append(',')
            .Append(row.MeanPairedTardinessDifference.HasValue
                ? Format(row.MeanPairedTardinessDifference.Value)
                : string.Empty).Append(',')
            .Append(row.SeedsWon?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
            .Append(row.SeedsTied?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
            .AppendLine(row.SeedsLost?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static string Format(decimal value) =>
        value.ToString("0.00", CultureInfo.InvariantCulture);

    private static string FormatUtilization(decimal value) =>
        value.ToString("0.0000", CultureInfo.InvariantCulture);

    private sealed record RunResult(WarehouseMetrics Metrics, IReadOnlyList<WarehouseOrderView> Orders);

    private sealed class PolicyAggregate
    {
        private readonly List<WarehouseMetrics> _metrics = new();
        private readonly List<long> _pairedTardinessDifferences = new();
        private int _won;
        private int _tied;
        private int _lost;

        public void Add(WarehouseMetrics metrics, long? baselineTardiness)
        {
            _metrics.Add(metrics);
            if (baselineTardiness is not long baseline)
            {
                return;
            }

            var difference = checked(metrics.TotalTardiness - baseline);
            _pairedTardinessDifferences.Add(difference);
            if (difference < 0)
            {
                _won++;
            }
            else if (difference > 0)
            {
                _lost++;
            }
            else
            {
                _tied++;
            }
        }

        public ExperimentSummaryRow Summarize(
            int workerCount,
            int packingStationCount,
            string scenario,
            string policy,
            int seedCount) =>
            new(
                workerCount,
                packingStationCount,
                scenario,
                policy,
                seedCount,
                Mean(_metrics.Select(metrics => (long)metrics.ShippedLate)),
                _metrics.Max(metrics => metrics.ShippedLate),
                Mean(_metrics.Select(metrics => (long)metrics.OpenOverdue)),
                _metrics.Max(metrics => metrics.OpenOverdue),
                Mean(_metrics.Select(metrics => metrics.TotalTardiness)),
                _metrics.Max(metrics => metrics.TotalTardiness),
                Mean(_metrics.Select(metrics => metrics.AverageCycleTime)),
                _metrics.Max(metrics => metrics.AverageCycleTime),
                Mean(_metrics.Select(metrics => metrics.CompletedSteps)),
                _metrics.Max(metrics => metrics.CompletedSteps),
                _pairedTardinessDifferences.Count == 0
                    ? null
                    : Mean(_pairedTardinessDifferences),
                _pairedTardinessDifferences.Count == 0 ? null : _won,
                _pairedTardinessDifferences.Count == 0 ? null : _tied,
                _pairedTardinessDifferences.Count == 0 ? null : _lost,
                MeanDecimal(_metrics.Select(metrics => metrics.PackingStationUtilization)),
                Mean(_metrics.Select(metrics => metrics.MeanPackingQueueWait)),
                MeanDecimal(_metrics.Select(metrics => metrics.MeanArrivalToAssignment)));

        private static decimal Mean(IEnumerable<long> values)
        {
            var samples = values.ToArray();
            return samples.Aggregate(0m, (sum, value) => sum + value) / samples.Length;
        }

        private static decimal MeanDecimal(IEnumerable<decimal> values)
        {
            var samples = values.ToArray();
            return samples.Sum() / samples.Length;
        }
    }
}
