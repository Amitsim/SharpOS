# Ring Operations & Status Codes

SharpOS replaces traditional register-per-syscall dispatch with per-process asynchronous submission and completion rings (`Shared/RingAbi.cs` and `Shared/KernelResult.cs`), invoked via lightweight kernel doorbells.

## Submission & Completion Ring Layout

Every process receives two contiguous, zeroed pages mapped read/write at `MemoryLayout.RingVa` (`0x0000_0100_0000_1000`):

```text
RingVa + 0x0000  [Header]
                   +0x00  uint SqHead   (updated by kernel)
                   +0x04  uint SqTail   (updated by userspace)
                   +0x08  uint CqHead   (updated by userspace)
                   +0x0C  uint CqTail   (updated by kernel)
                   +0x10  uint Flags    (bit 0 = NEEDS_WAKEUP, set at attach)
RingVa + 0x0100  CompletionQueueEntry[128]   (128 x 16 B = 2048 B)
RingVa + 0x1000  SubmissionQueueEntry[64]    ( 64 x 64 B = 4096 B)
```

* Queue indices wrap with bitmasks (`SqTail & 63`, `CqHead & 127`).
* If `SqTail - SqHead > 64` when ringing the doorbell, the kernel kills the process for ring corruption.
* Batch execution stops immediately if the completion queue becomes full (`CqTail - CqHead >= 128`), an `Exit` operation runs, or a blocking wait (`WaitForChannel`, `WaitForProcess`, `WaitAny`) parks the process (`WaitSet != 0`).

### `SubmissionQueueEntry` (64 bytes)

| Offset | Type | Field | Description |
| :--- | :--- | :--- | :--- |
| `0x00` | `RingOperation` (`uint`) | `Op` | Operation code (`0..44`). |
| `0x04` | `uint` | `Flags` | Must be `0`; any non-zero value returns `KernelResult.Invalid`. |
| `0x08` | `ulong` | `UserData` | Opaque tag copied verbatim into the matching `CompletionQueueEntry`. |
| `0x10` | `ulong` | `Arg0` | Operation argument 0. |
| `0x18` | `ulong` | `Arg1` | Operation argument 1. |
| `0x20` | `ulong` | `Arg2` | Operation argument 2. |
| `0x28` | `ulong` | `Arg3` | Operation argument 3. |
| `0x30` | `ulong` | `Arg4` | Operation argument 4. |
| `0x38` | `ulong` | `Arg5` | Operation argument 5. |

### `CompletionQueueEntry` (16 bytes)

| Offset | Type | Field | Description |
| :--- | :--- | :--- | :--- |
| `0x00` | `ulong` | `UserData` | Copied from the corresponding `SubmissionQueueEntry.UserData`. |
| `0x08` | `int` | `Result` | `>= 0` on success, or negative `KernelResult` on failure. |
| `0x0C` | `uint` | `Flags` | Reserved (`0`). |

## Doorbells & Stub Entrypoints

The read/execute stub page mapped at `MemoryLayout.StubVa` (`0x0000_0100_0000_0000`) provides the userspace syscall entrypoints:

| Offset | Instruction Sequence | Purpose |
| :--- | :--- | :--- |
| `+0x00` | `syscall ; ret` | Raw syscall invocation (`rax` holds syscall number). |
| `+0x10` | `mov eax, edi ; syscall ; ret` | Doorbell helper taking the syscall number as its first argument. |
| `+0x20` | `ret` | Opaque compiler memory barrier target (`Syscall.MemoryBarrier()`). |

Two kernel doorbell syscall numbers are active (`SharpKernel/Cpu/Syscall.cs`):

* **`0x100` (`DoorbellNumber`):** Submits pending SQEs without parking on `DoneQueue` (`wait: false`).
* **`0x101` (`DoorbellWaitNumber`):** Submits pending SQEs and parks the calling thread if a wait operation armed `Process.WaitSet` (`wait: true`).

## `RingOperation` Reference

### Core, Process & Synchronization

| Op | Name | Arguments (`Arg0`–`Arg5`) | Return / Behavior |
| :--- | :--- | :--- | :--- |
| `0` | `Nop` | — | Returns `0`. |
| `2` | `Exit` | `Arg0`: exit code | Records `ExitCode` and `ProcessExitKind.Exited`; terminates process. |
| `3` | `Yield` | — | No-op in batch; yields slice if parked/rescheduled. Returns `0`. |
| `4` | `Sleep` | `Arg0`: milliseconds (clamped to `60000`) | Sleeps after batch completion. Returns `0`. |
| `23` | `SetTls` | `Arg0`: TLS virtual address (`< UserTop`) | Updates main thread `FS_BASE`. Returns `0` or `OutOfRange`. |
| `24` | `SpawnProcess` | `Arg0`: exec `File` slot (`Read`)<br>`Arg1`: NUL-delimited arg block VA<br>`Arg2`: block length (`1..1024`, max 16 args)<br>`Arg3`: `SpawnHandleEntry*` VA<br>`Arg4`: handle count (`<= 64`)<br>`Arg5`: quota pages (`0` = `2048`, min `64`) | Spawns static ELF64 child. Returns new `Process` handle slot (`Wait \| Kill \| Transfer`), or negative error. |
| `25` | `WaitForProcess` | `Arg0`: `Process` slot (`Wait`) | Returns `0` if already exited, or `1` and parks until exit. |
| `26` | `KillProcess` | `Arg0`: `Process` slot (`Kill`) | Terminates target process (cannot target self). Returns `Ok`. |
| `40` | `WaitAny` | `Arg0`: 64-bit bitmask of `Channel` (`Receive`), `Process` (`Wait`), or `Irq` (`Wait`) slots | Returns ready slot (`0..63`) immediately if ready, or `64` (`WaitAnyParked`) and parks until one wakes. |

### Console & Graphics Surfaces

| Op | Name | Arguments (`Arg0`–`Arg5`) | Return / Behavior |
| :--- | :--- | :--- | :--- |
| `1` | `Write` | `Arg0`: buffer VA, `Arg1`: length (`<= 4096`) | Prints sanitized ASCII (`\n`, `\b`, printable) to kernel console. Returns bytes written. |
| `7` | `CreateSurface` | `Arg0`: width (`1..4096`), `Arg1`: height (`1..4096`) | Allocates contiguous 32-bpp surface (max `4096` pages), maps at `Surfaces.GetSlotAddress(slot)`. Returns `Memory` slot. |
| `8` | `DestroySurface` | `Arg0`: surface `Memory` slot | Unmaps and releases surface handle. Returns `Ok`. |
| `9` | `PresentSurface` | `Arg0`: surface `Memory` slot (`Read`)<br>`Arg1`: `sx \| (sy << 32)`<br>`Arg2`: `w \| (h << 32)`<br>`Arg3`: `dx \| (dy << 32)` | Blits surface rectangle to the GOP framebuffer. Returns `Ok`. |
| `28` | `ClearConsole` | — | Clears the kernel framebuffer console. Returns `0`. |

### Files, Handles & Channels

| Op | Name | Arguments (`Arg0`–`Arg5`) | Return / Behavior |
| :--- | :--- | :--- | :--- |
| `5` | `WaitForChannel` | `Arg0`: `Channel` slot (`Receive`) | Returns `0` if readable or peer closed, or `1` and parks until readable/closed. |
| `11` | `Read` | `Arg0`: `File` slot (`Read`), `Arg1`: buf VA, `Arg2`: count (clamped to `65536`) | Reads from initrd file into buffer and advances position. Returns byte count. |
| `12` | `Seek` | `Arg0`: `File` slot, `Arg1`: `(long)offset`, `Arg2`: whence (`0`=SET, `1`=CUR, `2`=END) | Repositions file cursor. Returns new offset. |
| `13` | `Close` | `Arg0`: any handle slot | Releases handle (unmaps `Memory`, quiesces `Device`, closes `Channel` side). Returns `Ok`. |
| `14` | `ReadDirectory` | `Arg0`: `Directory` slot (`Read`), `Arg1`: `DirectoryEntryRecord*` VA | Reads next initrd entry. Returns `1` on entry, `0` at end. |
| `15` | `OpenAt` | `Arg0`: `Directory` slot (`Lookup`), `Arg1`: path VA, `Arg2`: len (`<= 255`), `Arg3`: flags (`1` = drop `Write`) | Opens initrd file/directory relative to `Arg0`. Returns new handle slot. |
| `16` | `SendChannel` | `Arg0`: `Channel` slot (`Send`)<br>`Arg1`: payload VA, `Arg2`: len (`<= 48`)<br>`Arg3`: message type<br>`Arg4`: handle slot to transfer (`>= 64` for none)<br>`Arg5`: rights mask (`0` = `All`) | Atomically enqueues message (and optional copied/moved handle) onto outbound queue. Returns `Ok` or `Full` / `Closed`. |
| `17` | `ReceiveChannel` | `Arg0`: `Channel` slot (`Receive`), `Arg1`: `ChannelMessageRecord*` VA | Dequeues next message (installing attached handle if any). Returns `1`, `0` if empty, or `Closed`. |
| `18` | `CreateChannel` | — | Allocates connected pair with `Send \| Receive \| Transfer`. Returns `slot0 \| (slot1 << 16)`. |
| `19` | `CreateMemory` | `Arg0`: page count (`1..8192`), `Arg1`: flags (`1` = physically contiguous) | Allocates zeroed RAM `MemoryObject` charged against process quota. Returns `Memory` slot. |
| `20` | `MapMemory` | `Arg0`: `Memory` slot, `Arg1`: VA in `[MapRangeStart, MapRangeEnd)`, `Arg2`: `0`=RO, `1`=RW | Maps memory object into process address space (once per handle). Returns `Ok`. |
| `21` | `UnmapMemory` | `Arg0`: `Memory` slot | Unmaps previously mapped memory handle. Returns `Ok`. |
| `22` | `GetHandleInfo` | `Arg0`: handle slot, `Arg1`: `HandleInfoRecord*` VA | Populates kind, rights, and kind-specific `Data0`/`Data1`. Returns `Ok`. |

### Input, PCI Devices & Interrupts

| Op | Name | Arguments (`Arg0`–`Arg5`) | Return / Behavior |
| :--- | :--- | :--- | :--- |
| `27` | `OpenInput` | *(Trusted process only)* | Creates receive-only kernel keyboard channel and transfers focus. Returns `Channel` slot. |
| `33` | `OpenDevice` | *(Trusted process only)* `Arg0`: PCI class code (`0xFFFFFFFF` = any), `Arg1`: match index, `Arg2`: flags (`0`) | Claims PCI endpoint exclusively, sizes BARs/MSI-X. Returns `Device` slot. |
| `34` | `GetDeviceInfo` | `Arg0`: `Device` slot (`Map`), `Arg1`: `DeviceInfoRecord*` VA | Copies PCI location, class, ID, and BAR addresses/sizes. Returns `Ok`. |
| `35` | `OpenDeviceBar` | `Arg0`: `Device` slot (`Map`), `Arg1`: BAR index (`0..5`) | Returns uncached MMIO `Memory` handle (`Read \| Write \| Map`, no `Transfer`; MSI-X pages masked out). |
| `36` | `SetDeviceControl` | `Arg0`: `Device` slot (`Control`), `Arg1`: `DeviceControlFlags` | Updates PCI Command Memory Decode / Bus Master bits (keeps legacy INTx disabled). Returns `Ok`. |
| `37` | `BindInterrupt` | `Arg0`: `Device` slot (`Irq`), `Arg1`: MSI-X entry index (`<= 2047`) | Allocates vector (`64..127`), programs MSI-X table entry, returns `Irq` slot (`Wait \| Irq`). |
| `38` | `AcknowledgeInterrupt` | `Arg0`: `Irq` slot | Returns and clears pending interrupt count (`>= 0`), or `Closed` if unbound. |
| `39` | `MapDma` | `Arg0`: `Device` slot (`Dma`), `Arg1`: RAM `Memory` slot (`Read \| Write`), `Arg2`: `ulong*` frame array VA, `Arg3`: array capacity | Pins memory object to device and writes physical frame addresses. Returns total `PageCount`. |
| `41` | `GetDeviceList` | *(Trusted process only)* `Arg0`: index, `Arg1`: `DeviceListRecord*` VA | Populates `DeviceListRecord`. Returns `1`, or `0` past last device. |
| `42` | `UnmapDma` | `Arg0`: `Device` slot (`Dma`), `Arg1`: RAM `Memory` slot (`Read \| Write`) | Unpins DMA memory object from device. Returns `Ok`. |
| `43` | `OpenInputSink` | *(Trusted process only)* | Allocates an `InputSink` handle (`Send \| Transfer`). Returns slot. |
| `44` | `PostInputEvent` | `Arg0`: `InputSink` slot (`Send`), `Arg1`: `InputEventType` (`1`\|`2`), `Arg2`: key (`1..0x1FF`), `Arg3`: modifiers (`0..7`) | Injects key event into kernel keyboard buffer (used by `xhcid`). Returns `Ok`. |

*(Opcodes `6`, `10`, and `29..32` are reserved.)*

## `SharedSystemInfo` (`InfoVa`)

A single read-only page mapped at `MemoryLayout.InfoVa` (`0x0000_0100_0000_3000`) exposes kernel counters protected by a seqlock (`Sequence` is odd while the kernel is updating fields):

| Offset | Type | Field | Notes |
| :--- | :--- | :--- | :--- |
| `0x00` | `uint` | `Sequence` | Seqlock counter; retry read if odd or changed across read. |
| `0x04` | `uint` | `_pad0` | Alignment padding. |
| `0x08` | `ulong` | `Ticks` | 100 Hz kernel ticks. |
| `0x10` | `ulong` | `TscFrequencyKilohertz` | Calibrated TSC frequency in kHz. |
| `0x18` | `ulong` | `ScreenWidth` | GOP framebuffer width in pixels. |
| `0x20` | `ulong` | `ScreenHeight` | GOP framebuffer height in pixels. |
| `0x28` | `ulong` | `MouseX` | Reserved / mouse X coordinate. |
| `0x30` | `ulong` | `MouseY` | Reserved / mouse Y coordinate. |
| `0x38` | `ulong` | `LiveProcessCount` | Current number of live processes. |
| `0x40` | `ulong` | `ContextSwitches` | Total non-idle context switches across all CPUs. |
| `0x48` | `ulong` | `Doorbells` | Total doorbell submissions processed. |
| `0x50` | `ulong` | `RingOperations` | Total individual SQEs executed. |
| `0x58` | `ulong` | `PixelFormat` | UEFI GOP pixel format (`0` = RGBx, `1` = BGRx). |
| `0x60` | `uint` | `WriterLock` | Kernel-internal atomic guard for timer/context-switch updates. |

## `KernelResult` Status Codes

| Value | Name | Meaning |
| :--- | :--- | :--- |
| `0` | `Ok` | Success. |
| `-1` | `Invalid` | Invalid opcode, flags, alignment, or argument. |
| `-2` | `Fault` | User virtual pointer outside valid range or missing required mapping/write permissions. |
| `-3` | `TooBig` | Payload, path, argument block, or memory object exceeds limit. |
| `-4` | `BadObject` | Invalid or empty handle slot. |
| `-5` | `OutOfMemory` | Physical frames or kernel heap exhausted. |
| `-6` | `OutOfRange` | Address, index, offset, or seek target out of bounds. |
| `-7` | `Busy` | No free handle slot, address already mapped, or waiter already armed. |
| `-8` | `NoVolume` | No volume mounted. |
| `-9` | `IoError` | Underlying I/O or PCI programming failed. |
| `-10` | `NotFound` | File, directory, device, BAR, or DMA pin not found. |
| `-11` | `WrongType` | Handle kind does not match operation requirement. |
| `-12` | `NoCapability` | Handle lacks required `HandleRights` or process is not trusted. |
| `-13` | `Closed` | Peer closed channel or unbound interrupt. |
| `-14` | `QuotaExceeded` | Process `PageQuota` or `MaxProcesses` limit reached. |
| `-15` | `Full` | Channel queue, IRQ table, or DMA pin table full. |
| `-16` | `AlreadyExists` | Entry already exists. |
| `-17` | `NoSpace` | No space left on volume. |
| `-18` | `ReadOnly` | Volume is read-only. |
| `-19` | `NotEmpty` | Directory is not empty. |
| `-100` | `Timeout` | Userspace driver operation timed out. |
| `-101` | `DeviceError` | Userspace driver hardware error. |
| `-102` | `Unsupported` | Hardware capability or format unsupported by driver. |


