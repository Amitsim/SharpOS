# SharpKernel Concurrency & Synchronization Architecture

These rules govern execution contexts, locking hierarchy, cross-CPU synchronization, and scheduling invariants across SharpKernel.

---

## 1. Execution Contexts & CPU Model

SharpKernel runs an SMP kernel on x86-64 (up to 16 cores) using invariant TSC timekeeping and per-CPU state reached via `GS_BASE` (`Processor.Current` / `PerCpu*`).

| Context | Where | Interrupts (IF) | `IrqDepth` | Stack in Use |
|---|---|---|---|---|
| **Thread (Kernel)** | Boot thread, worker threads, idle threads | Normally ON (`0x202`) | `0` | Per-thread kernel stack (guard page below) |
| **Thread (Syscall)** | `Syscall.Entry` (via `syscall` instruction) | ON (`0x202` restored) | `0` | Thread kernel stack (`cpu->KernelRsp` via TSS RSP0) |
| **Interrupt / Exception** | `Processor.DispatchInterrupt` (vectors 0–255, IPIs) | OFF (cleared by IDT gate) | `> 0` | Interrupted stack or dedicated exception context |

- **`IrqDepth` Tracking:** Incremented on entry to `DispatchInterrupt` and decremented before return or scheduling.
- **Per-CPU Isolation:** Each CPU accesses its own `PerCpu` block via `%gs:0x10` (`UserRsp`, `KernelRsp`, `RqHead`, `TimerHead`, `RqLock`, etc.). Memory accesses to other CPUs' queues require acquiring their specific `RqLock`.

---

## 2. Synchronization Primitives

SharpKernel provides three primary synchronization building blocks, plus RAII scope wrappers:

| Primitive | Usage | Behavior & Invariants | API |
|---|---|---|---|
| **`SpinLock`** | Shared between threads and ISRs, or short critical sections across CPUs | Disables interrupts (`cli`), preserves previous RFLAGS in `ulong savedFlags`. Spins on atomic `xchg` with `pause`. | `SpinLock.Acquire` / `Release`<br>`using (SpinLock.Enter(&lock))` |
| **`Mutex`** | Thread-only exclusion | Non-recursive sleeping lock backed by `WaitQueue`. Uses adaptive spinning (`400` iterations) on SMP before parking. Panics if called from ISR or recursively. | `Mutex.Acquire` / `Release`<br>`using (Mutex.Enter(mutex))` |
| **`WaitQueue`** | Thread parking and notification | Intrusive FIFO thread queue protected by `SpinLock Guard`. Condition checks and parking must be atomic under `Guard`. | `Scheduler.Wait`<br>`Scheduler.WakeOneLocked`<br>`Scheduler.WakeAllLocked`<br>`Scheduler.ParkIf` |
| **`WaiterSlot`** | Single-waiter notification (`Channel`, `InterruptObject`, `ProcessReference`) | Embedded 1-process slot armed under the object lock; wakes target without full queue overhead. | `WaiterSlot.Arm`<br>`WaiterSlot.Cancel`<br>`WaiterSlot.WakeAndClear` |

---

## 3. Core Concurrency Rules

### R1. Never use raw `Cli` / `Sti` for mutual exclusion
Always use `SpinLock.Acquire(&lock)` (or `using (SpinLock.Enter(&lock))`). It captures prior RFLAGS and restores them on release, guaranteeing nested critical sections remain safe and interrupts are not re-enabled prematurely.

### R2. Never sleep with interrupts disabled or inside an interrupt handler
A spinlock critical section, an ISR, or any code with `IrqDepth != 0` must never call:
- `Mutex.Acquire`
- `Scheduler.Sleep`
- `Scheduler.Wait`

*Enforcement:* `Scheduler.Sleep` and `Scheduler.Wait` panic immediately if `IrqDepth != 0` or `(SaveFlags() & 0x200) == 0`.

### R3. Interrupt handlers stay tiny and allocation-free
Interrupt handlers (PIC/LAPIC timers, keyboard IRQ1, MSI-X vectors 64–127, IPIs) must:
- Never allocate from `KernelHeap` or `PhysicalMemoryAllocator`.
- Never modify page tables or call `PageTables`.
- Never acquire a sleeping `Mutex`.
- Take only the appropriate `SpinLock`, buffer data into fixed preallocated storage, acknowledge the hardware/LAPIC (`LocalApic.SignalEndOfInterrupt()`), and wake waiting threads via `WaitQueue` or `WaiterSlot`.

*Exception:* `Mutex.Acquire`/`Release` no-op when `IrqDepth != 0` solely to allow crash/panic diagnostics to write to the console without deadlocking.

### R4. Memory managers are thread-context only
`PhysicalMemoryAllocator`, `KernelHeap`, and `PageTables` take sleeping mutexes and may sleep or shoot down TLBs across CPUs. They must be called strictly from thread context with interrupts enabled. Preallocate all buffers needed by interrupt paths (e.g. keyboard ring, xHCI TRBs, MSI-X pools).

### R5. Condition checks and parking share one guard (No Lost Wakeups)
To avoid lost-wakeup races:
1. Acquire the condition's protecting `SpinLock` (typically `q->Guard` or the object's lock).
2. Check the condition (e.g. queue empty, slot available).
3. Call `Scheduler.Wait(q, savedFlags)` or `Scheduler.ParkIf(&process->DoneQueue, &process->WaitMask)` to transition to `ThreadState.Blocked` before dropping the lock.
4. Producers must mutate the condition state and call `Wake*Locked` under the exact same lock.

### R6. Safe cross-thread cancellation and deferred thread kill
Threads cannot be killed unconditionally while holding kernel locks. SharpKernel enforces a two-tier kill mechanism:
- If target thread is executing in user mode (`InKernel == 0`), it is transitioned directly to `ThreadState.Dead` and removed from run/timer queues.
- If target thread is executing a system call (`InKernel != 0`), `Scheduler.Kill` sets `target->KillPending = 1` and wakes it if blocked. The thread cleanly unwinds its kernel operation and terminates at `Scheduler.EndKernelOp` before returning to user space.

---

## 4. Global Lock Ordering & Deadlock Avoidance

To prevent deadlocks in an SMP environment, locks must **strictly** be acquired in the following order (top to bottom). Never acquire a higher lock while holding a lower lock.

```text
[TIER 1: Subsystem Mutexes] (Thread context only)
   │
   ├── Locks.Registry
   ├── Locks.DeviceTable
   ├── Locks.Loader
   ├── Locks.Input
   ├── Channel._mutex / ProcessReference._mutex
   ├── Locks.Heap
   ├── Locks.PhysicalMemory
   └── Locks.PageTable
   │
[TIER 2: Object SpinLocks]
   │
   ├── InterruptObject._lock
   └── WaitQueue.Guard (e.g. Process.DoneQueue.Guard, Mutex.Queue.Guard)
   │
[TIER 3: Core Scheduling SpinLocks]
   │
   ├── PerCpu.RqLock (LockHomeQueue)
   └── Locks.Scheduler (Global thread registry)
   │
[TIER 4: Leaf SpinLocks] (Never acquire any lock while holding these)
   │
   ├── Locks.Ipi
   ├── Locks.ExitRecords
   └── Locks.Console
```

### Key Ordering Rules:
1. **Registry before Memory:** `Locks.Registry` must be taken before modifying `Process` memory quotas or allocating from `PhysicalMemoryAllocator`.
2. **DeviceTable before Interrupts & Queues:** `Locks.DeviceTable` $\rightarrow$ `InterruptObject._lock` $\rightarrow$ `Process.DoneQueue.Guard` $\rightarrow$ `PerCpu.RqLock`.
3. **WaitQueue before RunQueue:** Always acquire `WaitQueue.Guard` before calling `Scheduler.Wake*` or acquiring `PerCpu.RqLock`.
4. **Leaf Locks:** `Locks.Console` and `Locks.Ipi` are absolute leaves. Never acquire any mutex, queue lock, or runqueue lock while holding `Ipi` or `Console`.

---

## 5. Subsystem Ownership & State Protection

| State | Protected By | Accessed From | Notes |
|---|---|---|---|
| **Physical Frames (`FreeFrames`, Bitmap)** | `Locks.PhysicalMemory` | Threads | Page-level allocation and reclamation. |
| **Kernel Heap (`KernelHeap`)** | `Locks.Heap` | Threads | Boundary-tag freelist; coalescing on `Free`. |
| **Page Tables & MMIO Aliases** | `Locks.PageTable` | Threads | Modifies PML4/PDPT/PD/PT; initiates TLB shootdown IPIs. |
| **Device Table & PCI Claim States** | `Locks.DeviceTable` | Threads | PCI BAR probing, claiming, and FLR resets. |
| **Registered Processes & Live Count** | `Locks.Registry` | Threads | Process lookup (`FindProcess`) and registration. |
| **ELF Program Loading** | `Locks.Loader` | Threads | Serializes ELF parsing and initial address space setup. |
| **Input Focus & Event Dispatch** | `Locks.Input` | Threads | Routes events from `KeyboardDriver` to focused channel. |
| **Per-CPU Run & Timer Queues** | `PerCpu.RqLock` | Threads, Timer ISR | Guards `RqHead`, `RqTail`, `TimerHead`, `RqLen`, `Deadline`. |
| **Global Thread List & ID Allocation** | `Locks.Scheduler` | Threads | Guards `s_allThreads` traversal and `s_nextId`. |
| **IPI Delivery (`ICR`)** | `Locks.Ipi` | Threads, ISRs | Serializes access to LAPIC ICR register during unicast/broadcast. |
| **Console Framebuffer & Cursor** | `Locks.Console` (SpinLock)<br>`Locks.ConsoleMutex` | Threads | Spinlock guards raw blit/scroll; mutex coordinates long prints. |
| **Keyboard Ring & Scan Buffer** | `Locks.KeyboardQueue->Guard` | IRQ1, Input Thread | Ring buffer between PS/2 / USB and `InputRouter`. |
| **MSI-X Binding Vector Descriptors** | `InterruptObject._lock` | IRQ Context, Threads | Vector handler saturates counters and triggers `WaiterSlot`. |
| **Channel Queues & Endpoints** | `Channel._mutex` | Threads | Mutual exclusion over both endpoint ring buffers. |
| **System Info Page (`SharedSystemInfo`)** | Seqlock (`WriterLock`, `Sequence`) | Timer ISR (writer), User space (reader) | Single-writer seqlock; user mode reads tear-free without syscalls. |
| **TSC Timekeeping (`SystemClock`)** | Invariant TSC (Atomic) | Any | Origin set once at boot; reads are lock-free. |

---

## 6. Scheduler & Preemption Facts

- **Preemption & Slicing:** Preemptive time-slicing runs every 10 ms (`SliceMilliseconds = 10`). Soft yield uses software vector `0x30` (`Processor.SoftYield()`).
- **Tickless LAPIC Timer:** On CPUs supporting TSC-deadline or one-shot mode (`LocalApic.StartTickless()`), the hardware timer is armed directly to the earliest sleeper's `WakeTsc` or the end of the current thread's time slice, eliminating periodic tick interrupts when idle.
- **Per-CPU Queues & Work Stealing:**
  - Each core schedules out of its own `PerCpu.RqHead`.
  - When a CPU exhausts its run queue, `StealWork` attempts non-blocking acquisition (`SpinLock.TryAcquire(&victim->RqLock)`) of other cores' queues, stealing threads from the tail.
- **Thread States:**
  - `Ready`: In a CPU's run queue (`Queued == 1`).
  - `Running`: Actively executing on a core (`OnCpu == 1`).
  - `Blocked`: Parked on a `WaitQueue` or `WaiterSlot`.
  - `Sleeping`: Sorted into a CPU's `TimerHead` list by target TSC deadline (`InTimer == 1`).
  - `Dead`: Terminated; unlinked by `Scheduler.Reap()` once `OnCpu == 0`, stack freed, and process notified.
- **Stacks & Guard Pages:**
  - Stacks are 32 KiB (8 pages) or 64 KiB (16 pages) with an unmapped bottom page (`PageTables.UnmapKernelPage`).
  - The guard page is remapped before returning frames to `PhysicalMemoryAllocator` to prevent subsequent allocators from faulting.

---

## 7. Checklist for Adding New Shared State

1. **Identify the Access Context:**
   - Touched by an interrupt handler or IPI? $\rightarrow$ Must use a **`SpinLock`**.
   - Touched only by threads? $\rightarrow$ Use a **`Mutex`**.
2. **Choose Lock Placement:**
   - Global kernel lock? $\rightarrow$ Add a dedicated 64-byte aligned slot in `Locks.cs` page.
   - Per-object state? $\rightarrow$ Embed the `SpinLock` or `Mutex` directly in the struct.
3. **Waiting & Blocking:**
   - If threads must wait for a condition $\rightarrow$ Use a `WaitQueue` and verify condition checks occur strictly under `WaitQueue.Guard` (R5).
   - If a single process waits on an object (`Channel`, `Device`, `IRQ`) $\rightarrow$ Use `WaiterSlot`.
4. **Audit Lock Hierarchy:**
   - Check where your lock sits in **Section 4**. Never call an allocator or a higher-tier lock while holding a lower-tier spinlock.
5. **SMP Memory Ordering:**
   - Use `Mmio.CompilerBarrier()` around hardware register writes.
   - Use `Processor.Xchg` or `Processor.Xadd` for lock-free counters and reference counting.

---

## 8. Current System Limits & Remaining Constraints

- **Fixed Priority:** Scheduling is dynamic round-robin with work-stealing, but lacks static priority levels and real-time classes.
- **No Priority Inheritance:** Priority inversion is minimized by short critical sections, but sleeping mutexes do not boost owner priorities.
- **CPU Ceiling:** Fixed table capacity for up to 16 cores (`Smp.MaxCpus = 16`).
- **Interrupt Stacks:** Hardware interrupts currently execute on the interrupted thread's kernel stack rather than an isolated per-CPU interrupt stack (TSS IST).
