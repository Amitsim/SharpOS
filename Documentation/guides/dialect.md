# Zero-Stdlib C# Dialect

Both `SharpKernel` and `SharpOS` compile under `bflat --stdlib:zero`. Without a garbage collector or standard class library runtime, all kernel and userspace code must follow strict unmanaged C# rules.

## Runtime Constraints

* **No GC or managed allocations:** `class` instantiation (`new`), managed arrays (`new T[]`), strings built dynamically at runtime, boxing, `LINQ`, `async`/`await`, and exception throwing/catching are unavailable.
* **String literals are static data:** Constant string literals (e.g., `"hello\n"`) are compiled into static read-only data and can be indexed (`s[i]`, `s.Length`) without allocation.
* **No static constructors:** Avoid `static readonly` fields initialized with runtime expressions or structs. Instead, use `const`, explicit `Initialize()` methods, or static factory methods (for example, `EfiGuids.GraphicsOutput()` in `SharpKernel/Boot/Uefi.cs`).
* **Explicit native runtime symbols:** Both binaries must export C-runtime primitives via `[UnmanagedCallersOnly]`:
  * Kernel (`SharpKernel/Memory/MemoryOperations.cs`): `memset`, `memcpy`, `memmove`.
  * Userspace (`SharpOS/Lib/Syscall.cs`): `memset`, `memcpy`, `memmove`, `SystemNative_Abort`, and `SystemNative_Malloc` (the latter two intentionally fault on null to catch accidental runtime calls).
* **UEFI entry bootstrap:** `SharpKernel/Program.cs` defines a minimal `UnsafeAccessorAttribute` to access `s_efiSystemTable` without standard BCL attributes.

## Supported Language Features

* **Unmanaged structs & layouts:** `[StructLayout(LayoutKind.Sequential, Size = ...)]` and `fixed` inline buffers (`public fixed byte Data[48]`).
* **Stack & manual memory:** `stackalloc` for local buffers, `KernelHeap.Allocate<T>()` in ring 0, and `Syscall.CreateMemory` / `MapMemory` in ring 3.
* **Function pointers:** Typed `delegate*<...>` and `delegate* unmanaged<...>` for ISR handlers, thread entry points, and kernel stub invocations.
* **RAII scopes with `ref struct`:** Pattern-based `using` blocks on `ref struct` types (such as `SpinLockScope` and `MutexScope` in `SharpKernel/Synchronization/`).
* **Generic zero-cost abstractions:** `struct` implementations of interfaces with `static abstract` methods (`where T : IMathOperation`), `readonly struct`, `in` / `out` parameters, `enum` bitwise operations, and `switch` expressions.

## Memory Barriers & MMIO Rules

Because C# has no `volatile` keyword semantics tailored to device MMIO or lock-free ring headers across `bflat` optimizations:

* **Kernel MMIO (`SharpKernel/Memory/Mmio.cs`):** All hardware register reads and writes go through `Mmio.ReadUInt32` / `Mmio.WriteUInt32`, which bracket pointer accesses with a non-inlined `Mmio.CompilerBarrier()` (`[MethodImpl(MethodImplOptions.NoInlining)]`).
* **Userspace MMIO & Rings (`SharpOS/Lib/Syscall.cs`, `SharpOS/Lib/Mmio.cs`):** Userspace calls `Syscall.MemoryBarrier()`, an opaque indirect call to the kernel-mapped `ret` instruction at `MemoryLayout.StubVa + 0x20`, preventing compiler reordering around MMIO registers (`MmioRegister32`), seqlock reads (`Deadline.CurrentTicks`), and NVMe/xHCI DMA rings.
* **Cross-CPU serialization:** When strict hardware ordering is needed (such as LAPIC LVT setup or PCID/TLB shootdown visibility), the kernel issues an atomic `Processor.Xchg` (`LOCK XCHG`).
