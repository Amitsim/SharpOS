# System Architecture

SharpOS is a 64-bit capability-based microkernel operating system built in pure C# (`bflat --stdlib:zero`). Rather than embedding storage, filesystem, or USB stacks inside ring 0, the kernel enforces memory isolation, schedules threads across cores, mediates IPC, and hands hardware capabilities to unprivileged userspace drivers.

## Privilege Split: Ring 0 vs. Ring 3

```text
+-----------------------------------------------------------------------+
|  Ring 3 (Userspace - SharpOS)                                         |
|                                                                       |
|   init.elf (Shell & Supervisor)                                       |
|     |-- xhcid.elf  (USB 3.0 xHCI + HID keyboard -> InputSink)         |
|     |-- blkd.elf   (NVMe driver + block slices -> IPC channels)       |
|     '-- fatd.elf   (FAT32 server over BlockClient -> fs channels)     |
|   Tools: fstool, blkcat, blkbench, devprobe, nvmeqd, waitany, spike   |
+-----------------------------------------------------------------------+
        ^                           ^                           ^
        | SQ/CQ Ring + Doorbells    | Capability Handles        | InfoVa
        v                           v                           v
+-----------------------------------------------------------------------+
|  Ring 0 (Kernel - SharpKernel)                                        |
|                                                                       |
|   RingDispatcher | HandleTable | Channel | ElfLoader | WaitAny        |
|   Scheduler & SMP | PageTables (PCID/TLB) | PMM & KernelHeap          |
|   PciDevices (BARs, DMA pins, FLR) | InterruptObject (MSI-X)          |
|   FramebufferConsole & Surfaces | i8042 Keyboard & InputRouter        |
|   UEFI BootHandoff | ACPI & LAPIC/IOAPIC | Initrd (SKRD)              |
+-----------------------------------------------------------------------+
```

### Kernel Responsibilities (`SharpKernel`)

* **CPU, Memory & SMP:** Manages 4-level x86-64 page tables with PCID and cross-CPU TLB shootdowns, physical frame bitmap allocation, a boundary-tag kernel heap, per-CPU run queues, work stealing, and tickless LAPIC/TSC-deadline timers.
* **Processes & Capabilities:** Loads static ELF64 executables (`ElfLoader`), enforces W^X segment permissions, accounts physical page quotas per process (`Process.PageQuota`), and isolates all resources behind a 64-slot `HandleTable`.
* **IPC & Asynchronous Rings:** Executes batched operations from per-process submission/completion rings (`RingDispatcher`) and delivers small typed messages (up to 48 bytes plus one transferred handle) over `Channel` pairs.
* **Hardware Isolation:** Enumerates PCI functions, mediates exclusive device claims (`PciDevices`), masks MSI-X table pages out of user-mappable BARs, pins `MemoryObject` buffers for DMA, binds MSI-X vectors via `InterruptObject`, and quiesces hardware (PCIe FLR, NVMe `CC.EN=0`, or xHCI `HCRST`) when a driver closes or crashes.

### Userspace Responsibilities (`SharpOS`)

* **Supervision & Shell (`init.elf`):** Acts as the trusted initial userspace process (`IsTrusted = true`), provides an interactive shell, launches `xhcid.elf`, and supervises `blkd.elf` and `fatd.elf` with automatic restart on failure.
* **Device Drivers (`blkd.elf`, `xhcid.elf`):** Run entirely in ring 3 using claimed `Device` handles, `OpenDeviceBar`, `MapDma`, and `BindInterrupt`.
* **Filesystems & Tools (`fatd.elf`, `fstool.elf`):** Serve FAT32 volumes over shared-memory RPC channels on top of `blkd` disk slices.

## Capability & Handle Model

Processes hold no ambient global filesystem or device namespace by default. Every resource is accessed through an integer slot (`0..63`) in the process's `HandleTable`:

| `HandleKind` | Underlying Object | Transfer Semantics |
| :--- | :--- | :--- |
| `File` / `Directory` | Initrd entry metadata | Copied (rights masked) |
| `Memory` | Refcounted `MemoryObject` (RAM, Surface, or BAR) | Copied (`RefCount++`, except BAR handles lack `Transfer`) |
| `Process` | Refcounted `ProcessReference` | Copied (`RefCount++`) |
| `Channel` | One side (`0` or `1`) of a `Channel` | Moved (source slot cleared) |
| `Device` | Exclusive `PciDevice` claim | Moved (source slot cleared) |
| `Irq` | Bound `InterruptObject` vector | Non-transferable |
| `InputSink` | Key event injection capability | Copied (rights masked) |

Rights can only narrow during `SendChannel` or `SpawnProcess` (`Rights & rightsMask`). Certain privileged operations—opening PCI devices (`OpenDevice`), listing PCI devices (`GetDeviceList`), opening the keyboard focus channel (`OpenInput`), and opening an `InputSink` (`OpenInputSink`)—require `Process.IsTrusted`, which is granted only to `init.elf`.

## Boot-to-Userspace Flow

Kernel startup in `SharpKernel/Program.cs` proceeds through two distinct phases separated by `ExitBootServices`:

1. **UEFI Bootstrap (`Program.Main`)**
   * Disables the UEFI watchdog timer and attaches `KernelConsole` to `ConOut`.
   * Locates GOP and initializes `FramebufferConsole`.
   * Initializes `PhysicalMemoryAllocator` (claiming an initial 64 MiB arena from UEFI), `Locks`, `Processor.Prepare` (emitting GDT/IDT/ISR/syscall machine-code stubs), `KernelHeap` (16 MiB), and the RAM framebuffer shadow buffer.
   * Discovers ACPI tables (`Acpi`), scans the PCI bus (`PciBus`), and loads `\initrd.bin` (`Initrd`).
   * Calls `BootHandoff.ExitBootServices` after a key press (`Esc` drops into the kernel diagnostic `Shell`).
2. **Kernel Takeover & Service Launch (`Program.Kernel`)**
   * Claims conventional memory above 1 MiB, installs BSP GDT/IDT/TSS/PIC/PIT, initializes i8042 `Keyboard`, enables interrupts, builds kernel 2 MiB identity `PageTables`, and switches onto a guard-paged `KernelStack`.
   * Reclaims `BootServicesCode` and `BootServicesData`, switches from PIC/PIT to `LocalApic` + `IOAPIC`, initializes `Scheduler` and spawns `Keyboard.InputThread`.
   * Initializes `RingDispatcher` (shared syscall stub page + `SystemInfoPage`), `Process`, `PciDevices`, and `InterruptObject`.
   * Starts `Clock`, enables `CR4.PCIDE`, transitions the LAPIC timer to tickless mode, and boots secondary cores via `Smp.Start()` (INIT-SIPI-SIPI).
   * Invokes `InitLauncher.Run()`, which spawns `init.elf` from the initrd with slot `0` bound to the initrd root directory, and waits until `init.elf` exits before falling back to the kernel shell.
