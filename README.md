SharpOS
=======

A 64-bit x86-64 microkernel (`SharpKernel`) and userspace (`SharpOS`) written in C# and compiled with `bflat --stdlib:zero`. running without a garbage collector or managed runtime. Built around capability handles and submission/completion rings rather than a Unix model.

### Priorities

#### User Experience
Getting actual work done. The OS shouldn't be your project. Everyday tasks are meant to work out of the box on standard hardware, without sudden reboots, terminal commands, manual config files, or an expensive locked-in ecosystem.

#### Gaming
Supporting both indie and major studio games natively is a long-term ambition, though native releases depend on developers choosing to target the platform. Full GPU and graphics driver support is a later milestone once the basic OS foundations are in place.

#### Privacy
Zero telemetry, no ads, and private by default. The OS does not collect usage data, run background tracking services, show desktop upsells, or require an online account.

#### Agentic
AI agents are intially planned for the OS rather than an afterthought. Because SharpOS uses explicit capability handles, an agent only receives access to the exact files, channels, or devices you grant for a given task.

### Current Status

SharpOS is in active kernel development. Today it boots via UEFI across multiple CPU cores and runs userspace NVMe storage, FAT32 read/write filesystems, USB xHCI keyboards, and basic framebuffer.

### Long-Term Ambitions

Beyond the base OS and driver stack, SharpOS aims to ship an optional everyday application suite:

* **.NET Runtime** - Running standard managed .NET applications.
* **Office** - Productivity applications for everyday work.
* **VisualSharp** - A native C# IDE.
* **Web Browser** - A native web browser.
* **Driver Finder** - Search and install official or community-made drivers from an online repository.

Prerequisites
-------------
* .NET 10 SDK
* `bflat` on `PATH`
* QEMU x86-64 (`qemu-system-x86_64` and `edk2-x86_64-code.fd`) on `PATH`

Building
--------
```bash
dotnet build SharpOS/SharpOS.csproj
dotnet build SharpKernel/SharpKernel.csproj
```

Running
--------
In Visual Studio, launch SharpKernel project (to use launchSettings.json).
Once booted, the kernel launches init.elf from \initrd.bin.
Typing exit returns to the kernel shell.
Run `help`.

## Next (v0.2)

* **Driver Kit** - Shared userspace driver SDK so new hardware drivers can be built safely without repeating low-level setup code.
* **Kernel Unit Testing** - Automated tests for core kernel components.
* **VirtIO Networking** - Userspace `virtio-net` driver and basic network stack.
* **Surfaces & Desktop** - Mouse input support and a basic userspace compositor built on the kernel `Surfaces`.
