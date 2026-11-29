# SharpOS TestKit

A zero-reflection, source-generated test framework for **SharpOS**, targeting both the **Kernel** (bare-metal / QEMU) and **OS** (user-space) environments. Tests are discovered at compile time via a Roslyn incremental source generator, validated by a built-in analyzer, and reported in **KTAP v1** format.

---

## Architecture

| Directory | Purpose |
| :--- | :--- |
| `Generators/` | Roslyn incremental source generator (`TestKitGenerator`) and static analyzer (`TestKitAnalyzer`). |
| `Runtime/Core/` | Target-agnostic runner, `Assert`/`Expect`, `Scope` cleanup, `OomHooks`, `TestFilter`, and KTAP formatting. |
| `Runtime/Kernel/` | Kernel boot entry (`KernelBoot`), kernel-thread isolation, leak tracking, PCI/CPU checks, and QEMU debugcon/exit support. |
| `Runtime/OS/` | User-space entry (`TestKitProgram`), bump-allocated arena, and process-isolated test execution. |

---

## Writing Tests

### Test Containers (Suites)
Tests must live inside a **top-level `partial` type** that is either:
- A `static class` (for stateless tests with `static` methods), or
- An `unmanaged struct` (fixture memory is allocated and zero-initialized before each test run, constructed via `new T()`, and cleaned up via `Dispose()` if a parameterless `Dispose()` method is present).

```csharp
using SharpOS.TestKit;

public unsafe partial struct AllocatorTests
{
    private void* _buffer;

    public AllocatorTests()
    {
        _buffer = Scope.Allocate(256);
    }

    [Fact]
    public void BufferIsZeroed()
    {
        Assert.NotNull(_buffer);
        Assert.Equal(0u, *(uint*)_buffer);
    }

    public void Dispose()
    {
        // Optional fixture teardown (runs after Scope.Defer callbacks)
    }
}
```

### Attributes

| Attribute | Target / Usage | Description |
| :--- | :--- | :--- |
| `[Fact(Skip = ..., Timeout = ...)]` | Parameterless `void` method | Standard single test case. |
| `[Theory(Skip = ..., Timeout = ...)]` | Parameterized `void` method | Data-driven test paired with one or more `[InlineData(...)]` attributes. |
| `[InlineData(...)]` | On `[Theory]` methods | Supplies compile-time constant arguments (primitives, enums, strings, `null`). |
| `[OomSweep(Persistent = ..., Timeout = ...)]` | Parameterless `void` method (Kernel) | Re-runs the test failing the *N*-th allocation (*N* = 0, 1, 2, …) up to 4096 steps until a run completes with zero injected failures. If `Persistent = true`, every allocation from step *N* onward fails. |
| `[Trait(name, value)]` | Any test method | Emits metadata (`name=value`) into `TestKit.Manifest.g.cs`. |
| `[NoLeakCheck]` | Any test method | Disables post-test heap byte and physical frame leak checking. |
| `[Cpus(Min = N)]` | Any test method | Skips the test if `CpuCount() < N`. |
| `[RequiresDevice(ClassCode = 0x...)]` | Any test method | Skips the test if no PCI function matches the 24-bit class/subclass/prog-if code. |
| `[ExpectKill]` | Any test method (**OS target only**) | Passes if and only if the child test process is killed (e.g., due to a CPU fault). |

---

### Assertions & Expectations

* **`Assert.*`** aborts the current test immediately on failure (running `Scope.Defer` and `Dispose()` before exiting the test thread/process). Do **not** call `Assert.*` inside a `SpinLockScope` or `MutexScope` `using` block (`TK005`).
* **`Expect.*`** records the failure and continues execution.

Available methods:
- **`Assert`**: `True`, `False`, `Equal` (`int`, `uint`, `long`, `ulong`, or `unmanaged` bytewise `T`), `NotEqual<T>`, `Status` (`KernelResult`), `Null`, `NotNull`, `InRange`, `Fail`, `Skip(reason)`
- **`Expect`**: `True`, `Equal<T>`, `Status`, `NotNull`

> **Note:** `Assert.Equal<T>` and `Assert.NotEqual<T>` compare raw bytes (`sizeof(T)`). Use them only on enums, pointers, or padding-free structs (not floats).

---

### Scoped Cleanup (`Scope`)

Because SharpOS tests do not use exceptions or `try`/`finally` (`TK004`), register teardown callbacks with `Scope`:

```csharp
// Runs LIFO when the test passes, fails, or aborts via Assert (max 16 per run)
Scope.Defer(&ReleaseResource, ptr);

// Zeroed allocation automatically freed at the end of the test
var node = Scope.Allocate<MyStruct>();
void* raw = Scope.Allocate(1024);
```

---

### OOM Sweep & Leak Checking

* **Leak Checking (Kernel):** Before a test runs, `TestRunner` snapshots `KernelHeap.UsedBytes` and `PhysicalMemoryAllocator.FreeFrames`. After cleanup (`Scope.Defer` and `Dispose()`), any difference fails the test unless `[NoLeakCheck]` is applied.
* **OOM Injection (Kernel):** Under `#if KTEST`, kernel allocators call `OomHooks.ShouldFail()`. Inside an `[OomSweep]` test, `Oom.Injected` indicates whether an allocation failure has occurred in the current sweep step. Injection only affects the owning test thread.

---

## Running & Filtering Tests

### Filter Syntax (`TestFilter`)
Filters match against `Suite.Case` (full namespace + type name + `.` + case display name):
- Comma-separated patterns: `Alloc, Chan*Full` (each glob has an implicit leading and trailing `*`, supporting `*` and `?`)
- Global case index: `#7`
- Negation: `!Slow*` (excludes matching cases)

### Kernel Target
* Call `KernelBoot.Run()` during kernel startup.
* **Filtering:** Place a `testkit.filter` file (up to 512 bytes, first line used) in the `Initrd`.
* **Execution:** Each case runs in its own kernel thread via `Scheduler.Create` with a timeout (default `30,000 ms`, or `120,000 ms` for `[OomSweep]`). Timed-out threads are killed via `Scheduler.Kill`.
* **Output & Exit:** Streams KTAP v1 output to QEMU debugcon (`0xE9`) and `KernelConsole`, then writes pass (`0`) or fail (`1`) to QEMU `isa-debug-exit` (`0xF4`, resulting in process exit code `1` for pass, `3` for fail).

### OS (User-Space) Target
* Provides `Main()` (disable by defining `TESTKIT_NO_MAIN`).
* **Filtering:** Pass `--filter "<patterns>"` on the command line.
* **Execution:** Re-spawns the test binary with `--case <index>` via `Syscall.SpawnProcess` so crashes/faults stay isolated to the child process. Memory allocations use a bump allocator backed by 64 mapped pages (no OOM injection or leak checking).
* **Output:** Writes KTAP v1 output to stdout via `Syscall.Write`.

---

## Source Generator & Build Integration

`TestKitGenerator` emits:
1. `<SuiteFullType>.TestKit.g.cs` — `__New`, `__Dispose`, `__Run_N`, `__Str`, and `__Register`.
2. `TestKit.Entry.g.cs` — `SharpOS.TestKit.TestKitEntry.Build()`.
3. `TestKit.Manifest.g.cs` — Comment manifest (`// TKM\t<index>\t<suite>\t<case>\t<traits>`) for external tooling.

* Set MSBuild property `TestKitTarget=Host` to skip source generation when compiling host-side tooling.

---

## Analyzer Diagnostics

| ID | Rule | Details |
| :--- | :--- | :--- |
| **TK001** | Top-level partial type required | Test containers cannot be nested and all declarations must be `partial`. |
| **TK002** | Static class or unmanaged struct | Fixtures live in runner-owned memory; managed classes/structs are disallowed. |
| **TK003** | Invalid test method signature | Test methods must return `void`, must not be `async`, and `[Fact]`/`[OomSweep]` must take no parameters. |
| **TK004** | No `try`/`catch`/`throw` | Exceptions are unsupported in SharpOS; use `Assert.Status`, `Expect.*`, or `[ExpectKill]`. |
| **TK005** | `Assert` inside a lock scope | Calling `Assert.*` inside a `using` block of `SpinLockScope` or `MutexScope` aborts the thread and leaks the lock. Use `Expect.*` or close the scope first. |
| **TK007** | `InlineData` parameter mismatch | The number of values in `[InlineData]` must match the `[Theory]` method's parameter count. |