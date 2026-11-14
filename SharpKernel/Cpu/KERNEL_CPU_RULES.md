# SharpKernel concurrency rules

These rules describe how the kernel code is written. Every rule names the code that enforces it.
When you add shared state, read section 6 first.

## 1. Two execution contexts

| Context | Where | Interrupts | `Cpu.IrqDepth` |
|---|---|---|---|
| **Thread** | boot thread, threads from `Sched.Create` | normally on | 0 |
| **Interrupt** | `Cpu.Dispatch` (IRQs, exceptions, the yield vector) | off | > 0 |

`Dispatch` increments `IrqDepth` on entry and decrements it before it picks the next thread.
One CPU is assumed. The locks are written as real locks, so SMP later is a smaller job.

## 2. The three tools

| Data is touched by | Use | API |
|---|---|---|
| a thread and an interrupt handler | **SpinLock** (interrupts off, previous state restored) | `Lock.Acquire` / `Lock.Release` |
| threads only | **Mutex** (sleeping, owner is checked, not recursive) | `Mutex.Acquire` / `Mutex.Release` |
| a thread waiting for an event | **WaitQueue** (its `Guard` also protects the condition) | `Sched.Wait`, `Sched.WakeAllLocked`, `Sched.WakeOneLocked` |

## 3. Rules

**R1. Never use raw `Cli`/`Sti` for mutual exclusion.** Use `Lock.Acquire`, which returns the old
RFLAGS, and pass that to `Lock.Release`. Nested sections then stay correct. (This fixed the old
`Keyboard.TryRead`, which re-enabled interrupts too early.)

**R2. Never sleep with interrupts off, and never sleep in an interrupt handler.** A spinlock
section, an ISR and `Dispatch` must not call `Mutex.Acquire`, `Sched.Sleep` or `Sched.Wait`.
Enforced: `Sched.Wait` and `Sched.SleepTicks` panic if `IrqDepth != 0` or the saved flags have
IF clear.

**R3. Interrupt handlers stay tiny.** No `Heap`, `Pmm`, `Paging`, no console output, no
mutex. They may take a `SpinLock`, move data into a preallocated buffer, and wake a `WaitQueue`.
Everything else is deferred to a thread. Exception: `Mutex.Acquire`/`Release` do nothing when
`IrqDepth != 0`, which lets the crash screen and `#BP` print without deadlocking.

**R4. Memory managers are thread-context only.** `Pmm`, `Heap` and `Paging` take a mutex, so they
may sleep. Call them only from threads, never while holding a spinlock. Interrupt-side code uses
preallocated memory (the keyboard ring, the xHCI TRB rings).

**R5. Lock order.** Always take locks in this order, never the reverse:

1. `Paging` mutex, then `Pmm` mutex (`Paging.Map` allocates table pages)
2. any `WaitQueue.Guard` / `Mutex.Q.Guard`, then the scheduler lock (`Locks.SchedLock()`)
3. `Console` mutex is a leaf: do not hold other mutexes you can avoid while printing

**R6. Keep critical sections short.** No printing, no loops over the heap, no `Pmm` scans
inside a spinlock. Anything long uses a mutex so timer interrupts keep flowing.

**R7. Condition + wake-up share one guard.** A waiter checks its condition under
`q->Guard` and calls `Sched.Wait(q, flags)`, which queues it before dropping the guard. A
producer changes the data under the same guard and calls `WakeAllLocked`. No wake-up is lost.

**R8. Mutexes are handed over, not raced for.** `Mutex.Release` sets the owner to the first
waiter before waking it. Recursive acquire panics.

## 4. Who protects what

| State | Protected by | Touched from |
|---|---|---|
| Pmm bitmap, `FreeFrames` | `Locks.PmmMutex()` | threads |
| Heap blocks and counters | `Locks.HeapMutex()` | threads (`Check`/`LargestFree` are unlocked diagnostics) |
| Page tables, `Splits`, `Tables` | `Locks.PagingMutex()` | threads (`Translate`/`IsMapped` read lock-free) |
| Console (cursor, scroll) | `Locks.ConsoleMutex()` | threads |
| Keyboard ring, `shift`/`ext`, i8042 data port | `Locks.KeyboardQueue()->Guard` | IRQ1, input thread, readers |
| Thread states, list, `Current`, wait queues | `Locks.SchedLock()` (plus the queue guard) | threads, timer ISR |
| `Cpu.Ticks` | none: only the ISR writes it, 8-byte reads are atomic | any |
| xHCI rings and state | single owner: the input thread after `Sched.Init` | input thread |

## 5. Scheduler facts

- Round robin, preemption every timer tick (10 ms). `Sched.Yield()` is `int 0x30` (vector 48).
- A thread's state lives in its saved `InterruptFrame`. New threads start with a hand-built frame
  that returns into `Sched.ThreadMain`.
- The common ISR stub saves and restores FPU/SSE state (`fxsave`/`fxrstor`) next to the frame.
- Thread states: `Ready`, `Running`, `Blocked` (in a wait queue), `Sleeping` (until `WakeTick`),
  `Dead` (freed by `Sched.Reap`, which `Sched.Create` calls).
- The boot thread (id 0, the shell) never exits. The idle thread (id 1) halts the CPU and is not
  in the list.
- Stacks: 32 KiB plus an unmapped guard page. The guard page is remapped before the frames are freed.
- Sleep resolution is 10 ms. `Sched.Sleep(ms)` sleeps at least `ms`; `SleepTicks(1)` wakes at the next tick.

## 6. Checklist for new shared state

1. Who touches it: only threads, or an interrupt too? (section 2 picks the lock)
2. Put the lock in `Locks.cs` (a new 64-byte slot), never in a static struct field (`&static` is illegal).
3. If threads wait for it: use a `WaitQueue` and keep the condition under its guard (R7).
4. Decide where it sits in the lock order (R5) and add it to this file.
5. Add it to the table in section 4.

## 7. Known gaps

- No priorities, no priority inheritance, no thread kill, no join.
- Single CPU: the scheduler lock is taken but never contended.
- USB keyboard latency is one tick until xHCI moves to MSI interrupts.
- Console output from several threads can interleave between `Print` calls (not inside one).
- The shell's `scan` command reads the i8042 directly and competes with the input thread.
- Heap `Check`/`LargestFree` and `Paging.Translate` are not locked.