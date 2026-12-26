# OMEGA: a deterministic warehouse simulator

**Orders are running late. Should you change the picking rule, or add a second packing station?**

OMEGA simulates outbound warehouse work (order arrival, walking, picking and packing) so that such decisions can be compared on identical demand.

## Result

Overload scenario, 3 workers, 50 orders per run, mean of 200 seeds:

| Setup | Total tardiness (s) | Change | Late shipments |
|---|---:|---:|---:|
| First in, first out (FIFO), 1 station | 3,509 | baseline | 17.7 |
| Earliest deadline first, 1 station | 1,620 | −54 % | 16.6 |
| FIFO, 2 stations | 1,622 | −54 % | 11.2 |
| Earliest deadline first, 2 stations | 162 | −95 % | 3.9 |
| Nearest first, 1 station | 6,498 | +85 % | 18.3 |

*Total tardiness* is the sum of seconds past the deadline over all orders in a run.

- Changing the picking rule reduced total tardiness about as much as adding a station.
- With one station, earliest deadline first made orders **less late**, but barely reduced **how many** were late.
- Picking the nearest order first was worse than FIFO.

All configurations (3 or 5 workers, 1 or 2 stations, three load levels, three policies: 7,200 runs) are in [`docs/bottleneck.csv`](docs/bottleneck.csv).

## How it works

- **Own discrete-event engine.** Events are ordered by time and ID. Random draws are derived from the seed with SHA-256, so a run can be reproduced exactly.
- **Fair comparison.** Every policy receives the same generated orders for a given seed.
- **Forking.** A running simulation can be copied and continued with a different handler. This is covered by tests; the experiment above does not use it.
- **Blocked aisles.** Cells can be blocked and unblocked, and workers replan their route. The experiment above does not use this either.

| Project | Content |
|---|---|
| `Omega.Kernel` | Event engine, seeded randomness, state hashing, forking |
| `Omega.Warehouse` | Layout, workers, stock, packing, picking policies |
| `Omega.Experiments` | Runs all combinations and writes the CSV |
| `*.Tests` | xUnit tests |

## Run it

Requires the .NET 10 SDK.

```bash
dotnet test Omega.slnx
dotnet run -c Release --project Omega.Experiments
```

The second command overwrites `docs/bottleneck.csv`.

## Limits

- The layout (12 × 10 grid), timings, demand and deadlines are invented. The results compare rules inside this model and are not predictions for a real warehouse.
- Only 3 or 5 workers and 1 or 2 packing stations are supported.
- Each run has 50 orders, so long-running behaviour is not studied.

## How it was built

This is a prototype. I directed it using AI assistants for design support and implementation. Decisions and failures are recorded in the [engineering log](docs/ENGINEERING_LOG.md).
