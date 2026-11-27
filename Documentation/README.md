# SharpOS Documentation  (WIP)

This is the top level of the SharpOS documentation tree. SharpOS is an x86-64 capability-based microkernel operating system (`SharpKernel`) with userspace device drivers, filesystem servers, and utilities (`SharpOS`) written in pure C# under `bflat --stdlib:zero`.

## Architecture & Development

Guides covering the overall system design, the zero-stdlib C# dialect constraints, the verification suite, and documentation conventions.

* [System Architecture](guides/architecture.md)
* [Zero-Stdlib C# Dialect](guides/dialect.md)
* [Testing & Benchmarks](guides/testing.md)
* [Writing Documentation](guides/writing-docs.md)

## Kernel Internals

Internal manuals for developers working on `SharpKernel` subsystems, memory management, scheduling, locking, and hardware isolation.

* [Core API & CPU](kernel/core-api.md)
* [Memory Management](kernel/memory.md)
* [Scheduler & SMP](kernel/scheduler.md)
* [Processes, Handles & IPC](kernel/processes-ipc.md)
* [Submission & Completion Rings](kernel/rings.md)
* [Locking & Synchronization](kernel/locking.md)
* [PCI Devices & MSI-X](kernel/devices-irq.md)
* [Console, Surfaces & Input](kernel/console-input.md)

## Userspace ABI & SDK

The binary contract defined in `Shared/` and the userspace runtime library in `SharpOS/Lib/`.

* [Ring Operations & Status Codes](abi/ring-abi.md)
* [Virtual Memory Layout](abi/memory-layout.md)
* [Handles & ABI Records](abi/handles-records.md)
* [Userspace SDK](userspace/sdk.md)

## Userspace Daemons & Tools

Documentation for the `init` supervisor, storage and USB drivers, and command-line utilities.

* [Init Shell & Supervisor](userspace/init-shell.md)
* [NVMe & Block Daemon (blkd)](userspace/blkd.md)
* [FAT32 Filesystem (fatd)](userspace/fatd.md)
* [USB xHCI Driver (xhcid)](userspace/xhcid.md)
* [CLI Tools & Utilities](userspace/tools.md)

## Firmware & Platform

Early boot, firmware handoff, and platform table discovery.

* [UEFI Boot & Initrd](firmware/uefi-boot.md)
* [ACPI & APIC Routing](firmware/acpi-apic.md)