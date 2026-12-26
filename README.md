# Engineering Log

## Decisions

- The solution targets .NET 10 and contains `Omega.Kernel` and `Omega.Kernel.Tests`.
- The kernel has no NuGet package references; the test project uses xUnit.
- Canonical strings are UTF-8 bytes prefixed by a 32-bit little-endian byte count. Numeric values use their little-endian `BinaryWriter` representation.
- Event payload type identifiers in simulation hashes use `Type.FullName`.
- The first scheduled event ID is 0. Events are ordered by time, then ID.
- A simulation clones its initial state. Forks clone state and copy pending events, trace, random counters, time, and the next event ID.
- Random draws are SHA-256 over seed, length-prefixed entity and purpose strings, and draw index. The first 8 digest bytes are read little-endian.
- `NextInt` uses the requested multiply-high mapping via `Math.BigMul`. This has accepted modulo-like bias from multiply-high; every valid call consumes one draw, and invalid bounds consume none.

## Tech

- .NET SDK 10.0.404
- C# class library and xUnit test project
- No database, UI, broker, or external runtime dependency in the kernel

## Tests

- Command: `dotnet test Omega.slnx --no-restore`
- Final result: Passed! - Failed: 0, Passed: 17, Skipped: 0, Total: 17.

## Real failures

- The initial scaffold command targeted `Omega.sln`, but the .NET 10 template generated `Omega.slnx`; adding the projects using the generated `.slnx` succeeded.
- The first test run had one failed assertion: the fork test expected 11, while the handler's configured multiplication correctly produced 10. Corrected the test expectation; the final run passed all 17 tests.

## Omega.Warehouse

### Decisions

- Added `Omega.Warehouse` and `Omega.Warehouse.Tests`; `Omega.Warehouse` references `Omega.Kernel` and adds no NuGet dependencies. No kernel files were changed for this feature.
- SKU and slot IDs are zero-based, matching “SKU n is in slot n”; slots are enumerated by x, then y.
- A non-shipped order (Open or InProgress) is counted as open in metrics. Lateness is derived using strict `time > deadline`.
- Reservations reduce available stock at assignment; each physical unit and its reservation are both decremented when its 5-second pick completes.
- Worker and order dispatch are deterministic by ascending worker ID; FIFO order selection is by arrival time then order ID. Pick lines are ordered by slot/SKU ID.
- A worker occupies its order through the packing queue and becomes available when packing completes.
- Dynamic blocks apply only to in-bounds walkable cells. A blocked current position is allowed as a BFS start so the worker can leave it.
- If an unblock restores a path, the worker resumes with a one-second movement step. Stale movement events are invalidated with a per-worker version.
- The default scenario uses arrival purposes `line-count`, `sku-selection`, `line-quantity`, `deadline-seconds`, and `arrival-gap-seconds`, all with entity ID `arrivals`.
- Multiply-high `NextInt` bounds are inclusive/exclusive as appropriate: the requested arrival gap, line count, quantity, and deadline ranges are implemented with exclusive upper bounds 61, 4, 4, and 1801.

### Tests

- Full solution command: `dotnet test Omega.slnx`.
- Warehouse coverage includes exact slot/worker layout, generated order and time bounds, FIFO selection, stock/reservation invariants, deterministic hash and fork behavior, blocking/replanning, no-path wait/resume, single-packer serialization, and metric partitioning.
- Final output:
  - Kernel: `Passed! - Failed: 0, Passed: 17, Skipped: 0, Total: 17`
  - Warehouse: `Passed! - Failed: 0, Passed: 11, Skipped: 0, Total: 11`

### Real failures

- The first solution build found instance-dispatch methods incorrectly declared static; corrected their declarations.
- The first warehouse test run exposed an unblock transition that retained `WaitingForPath` after finding a route; `PlanMovement` now restores the appropriate walking status.
- The final `dotnet test Omega.slnx` run succeeded for both test projects.

## Policy and experiment extension

### Decisions

- Added `EarliestDeadlinePickingPolicy` (deadline, then ID) and `NearestFirstPickingPolicy` (BFS route length through sorted pick slots and back to packing, then arrival and ID). Unreachable nearest-policy candidates have no route distance and are not selected.
- Preserved the `IPickingPolicy.SelectOrder` signature; per-worker `WarehouseOrderView.RouteDistance` supplies the nearest policy's route input.
- Added configurable arrival-gap and deadline ranges. Normal remains the default; Busy and Overload use the requested ranges.
- `Omega.Experiments` runs all three policies against the same seed and scenario. It verifies generated order definitions match FIFO before aggregating metrics.
- The CSV reports per-seed mean and maximum (worst) of the requested metrics. Paired tardiness is policy minus FIFO; a win means strictly lower tardiness.
- Results are formatted with invariant-culture two-decimal means and written to `docs/results.csv`.

### Tests

- Final command: `dotnet test Omega.slnx`.
- Final output:
  - Kernel: `Passed! - Failed: 0, Passed: 17, Skipped: 0, Total: 17`
  - Warehouse: `Passed! - Failed: 0, Passed: 17, Skipped: 0, Total: 17`
- Added tests for each policy's choice, identical order generation, Busy/Overload ranges, and repeatable experiment CSV output.

### Experiment

- Command: `dotnet run --project Omega.Experiments\Omega.Experiments.csproj --no-build`
- Completed 1,800 runs (3 scenarios × 3 policies × 200 seeds), each to 21,600 seconds; wrote `docs/results.csv`.
- Paired tardiness results from the printed table:
  - Normal: EarliestDeadline and NearestFirst tied FIFO on all 200 seeds.
  - Busy: EarliestDeadline mean difference `-25.72` (90 wins, 110 ties); NearestFirst `+1362.85` (0 wins, 0 ties, 200 losses).
  - Overload: EarliestDeadline `-1889.96` (200 wins); NearestFirst `+2988.39` (200 losses).

### Real failures

- Initial experiment build failed because integer metric selectors did not match the aggregation helper's `long` input; converted those values explicitly.
- An initial EarliestDeadline test fixture accidentally gave a different order the earlier deadline; corrected the fixture to exercise the deadline/ID tie-break as intended.
- The final test suite and all 1,800 experiment runs completed successfully.

## Packing capacity extension — prediction recorded before execution

### Prediction

- The 3-worker/1-station default will reproduce all existing rows and metric values in `docs/results.csv` exactly.
- Two stations will lower mean packing-queue wait in Busy and Overload scenarios; five workers will reduce mean tardiness in Overload.
- Utilization per station will generally be lower with two stations than with one. These predictions will be checked against `docs/bottleneck.csv`.

### Previous task's two failed test runs

- Run 1 failed to build because shipped-late and open-overdue counts were `int`, while the mean helper accepted `IEnumerable<long>`; explicit conversions fixed the aggregation.
- Run 2 failed the EarliestDeadline test because its fixture accidentally assigned a third order the same earlier deadline and a smaller ID; the fixture deadline was corrected to test the intended tie-break.

## Configurable packing capacity

### Decisions

- Supported configurations are exactly 3 or 5 workers and 1 or 2 packing stations. Defaults remain 3 workers and 1 station.
- Station 0 is at `(0,0)` and station 1 is at `(11,0)`. Workers route to the nearest reachable queue-entry station by BFS distance, breaking ties by station ID.
- One shared FIFO queue stores order, worker, and enqueue time. Available stations are filled in ascending station ID; an assigned worker walks from the queue-entry station to the assigned station before packing begins.
- Mean queue wait is measured from joining the shared queue until packing starts (including any assigned-station walk). Station utilization is total packing busy time divided by total available station-seconds, reported as a fraction in CSV and percent in the console.
- Packing station assignment, active intervals, and queue accounting are included in cloned and canonical warehouse state.
- The experiment runner now covers all four worker/station combinations, all policies/scenarios, and seeds 1–200. The CLI writes only `docs/bottleneck.csv`; `docs/results.csv` remains unchanged.

### Tests

- Command: `dotnet test Omega.slnx`
- Output: Kernel `Passed! - Failed: 0, Passed: 17, Skipped: 0, Total: 17`; Warehouse `Passed! - Failed: 0, Passed: 22, Skipped: 0, Total: 22`.
- The default 3-worker/1-station test compares the legacy projection against the checked-in `docs/results.csv` byte-for-byte; it passed.
- Additional tests cover station locations, simultaneous packing, utilization/queue-wait metrics, and all four matrix configurations.

### Experiment output and prediction check

- Command: `dotnet run --project Omega.Experiments\Omega.Experiments.csproj --no-build`
- Completed 7,200 runs (4 worker/station configurations × 3 policies × 3 scenarios × 200 seeds), each to 21,600 seconds; wrote 36 data rows to `docs/bottleneck.csv`.
- The default 3/1 rows matched the previous `docs/results.csv`; the existing file was not regenerated.
- Predictions were confirmed: two stations lowered mean queue wait in Busy and Overload (for 3 workers, FIFO Busy `17.25 → 7.17` and Overload `17.61 → 7.33`); five workers reduced Overload FIFO mean tardiness with either station count (1 station `3509.48 → 3169.76`; 2 stations `1622.10 → 1.89`); mean station utilization was `6.94%` with one station and `3.47%` with two.

## Utilization definition correction and assignment-wait metric

- Corrected utilization to busy packing seconds divided by `station count × (last shipment time - first arrival time)`. Packing in progress at the metric cutoff is clipped at the last shipment time. If the interval is undefined or zero, utilization is zero.
- Added `MeanArrivalToAssignment`, calculated over assigned orders as the decimal mean of assignment time minus arrival time. Assignment timestamps are cloned and included in canonical state.
- Regenerated `docs/bottleneck.csv` with the added `MeanArrivalToAssignment` column. The prior `docs/results.csv` was not written or changed; the legacy-default parity test still passed.
- Test command: `dotnet test Omega.slnx`.
- Actual output: Kernel `Passed! - Failed: 0, Passed: 17, Skipped: 0, Total: 17`; Warehouse `Passed! - Failed: 0, Passed: 22, Skipped: 0, Total: 22`.
- Actual experiment: 7,200 runs completed, producing 36 data rows. For the default 3-worker/1-station FIFO rows, corrected utilization was 73.87% Normal, 95.09% Busy, and 95.65% Overload.
- Default 3/1 FIFO mean arrival-to-assignment was 0.42 seconds Normal, 128.48 seconds Busy, and 387.15 seconds Overload.

## Baseline repository hygiene

- The Omega.Warehouse build failed during the bottleneck task; cause not recorded.
