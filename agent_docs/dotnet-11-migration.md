# .NET 11 migration

The solution targets `net11.0` with SDK 11.0.101 and runtime, Native AOT compiler,
and linker 11.0.1. The current native proof host runs in the matching SDK
container. Historical producers use separate dependency-serviced checkouts
with .NET 10 SDK 10.0.405 and YamlDotNet 18.1.2. Receipts bind each serviced
checkout and its original source commit. All five fixtures retain their
original saved-operation behavior and require a clean package audit.

Terminal.Gui 2.6.1-develop.61 uses Microsoft.Extensions 11.0.1. Editor 2.5.8-develop.7
retains the inherited text-setter behavior required by our rendering tests.
.NET 11 provides logging abstractions and options through the framework.
Application Insights stays at exact 2.23.0 for Microsoft Testing Platform 2.5.3.

## Runtime and API changes

- Linux and macOS regular-file admission opens with `O_NONBLOCK`, rejects the unexpected
  type, and clears that flag on the held regular-file descriptor before
  constructing a `FileStream`. The .NET 11 runtime observes nonblocking
  descriptor flags when selecting stream semantics. The change preserves the
  initial nonblocking open, native identity comparisons, same-file registry
  locks, bounded reads, and cancellation. See
  [Unix handle compatibility](https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/11/safefilehandle-isasync-unix).
- Captured link bytes and backup verification use `ReadOnlyMemoryStream`.
  The adapter wraps the existing bytes and expresses the immutable input
  directly. Backup verification still retains and validates the same complete
  archive, applies its entry and size budgets, and rechecks the native source.
  See [the new stream adapters](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/libraries#in-memory-stream-adapters).
- The product continues to use its bounded `ProcessRunner` to track child
  admission, drain streams separately, and report possible writes after
  cancellation. The new convenience capture APIs target different ownership
  and output contracts. Runtime Async remains a preview application opt-in.
  It would need separate shutdown, cancellation and Native AOT measurements.
  See [process APIs](https://devblogs.microsoft.com/dotnet/process-api-improvements-in-dotnet-11/)
  and [Runtime Async](https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/runtime-async).
- The runtime raises the x64 instruction baseline to x86-64-v2. Check target
  machines against the [.NET 11 hardware requirements](https://learn.microsoft.com/en-us/dotnet/core/compatibility/jit/11/minimum-hardware-requirements).

## Verify

Run locked restore, build and formatting on the pinned SDK. Verify the normal
managed tests, real PTY startup, live GitHub CLI contracts, all four AOT RIDs,
and the managed proof host. Publish the standalone and extension sequentially.
Use [the inventory measurement harness](../tools/measure_inventory.py) with
already-built native binaries and disposable fixture homes. Compare repeated
samples, retained counts and input identity checks before attributing wall
time differences to the runtime. The measurement includes process launch,
native scanning, the local GitHub CLI and JSON output.
