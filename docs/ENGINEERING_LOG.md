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
