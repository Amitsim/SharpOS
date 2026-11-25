// SharpKernel kernel entry point: initial UEFI bootstrap, hardware takeover, and service launch.

using System;
using System.Runtime.CompilerServices;
using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Drivers;
using SharpKernel.Execution;
using SharpKernel.FileSystem;
using SharpKernel.Graphics;
using SharpKernel.Interrupts;
using SharpKernel.Ipc;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;

namespace System.Runtime.CompilerServices
{
    internal enum UnsafeAccessorKind { Constructor, Method, StaticMethod, Field, StaticField }

    internal sealed class UnsafeAccessorAttribute : Attribute
    {
        public UnsafeAccessorAttribute(UnsafeAccessorKind kind) { Kind = kind; }
        public UnsafeAccessorKind Kind { get; }
        public string? Name { get; set; }
    }
}

unsafe class Program
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_efiSystemTable")]
    static extern ref void* GetEfiSystemTable(object? _);

    static void Main()
    {
        void* rawSystemTable = GetEfiSystemTable(null);
        if (rawSystemTable == null)
        {
            Console.WriteLine("FAIL: system table pointer is NULL");
            KernelConsole.HaltForever();
        }

        var systemTable = (EfiSystemTable*)rawSystemTable;
        systemTable->BootServices->SetWatchdogTimer(0, 0, 0, null);
        KernelConsole.InitializeBootServices(systemTable);

        KernelConsole.Write("SharpKernel\n");
        KernelConsole.Write("  table sig : ");
        KernelConsole.Write(systemTable->Hdr.Signature == 0x5453595320494249UL ? "OK\n" : "BAD\n");
        KernelConsole.Write("  UEFI spec : ");
        KernelConsole.WriteDecimal(systemTable->Hdr.Revision >> 16);
        KernelConsole.Write(".");
        KernelConsole.WriteDecimal(systemTable->Hdr.Revision & 0xFFFF);
        KernelConsole.Write("\n");

        // Locate GOP and initialize early framebuffer console
        EfiGuid gopGuid = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        if (EfiStatus.IsError(systemTable->BootServices->LocateProtocol(&gopGuid, null, (void**)&gop)) ||
            !FramebufferConsole.Initialize(gop))
        {
            KernelConsole.Write("no usable GOP, refusing to exit boot services\n");
            Shell.Run();
        }

        KernelConsole.Write("Framebuffer console online.\n");
        FramebufferConsole.DrawColorBars();

        // Physical memory allocator
        if (!PhysicalMemoryAllocator.Initialize(systemTable->BootServices))
        {
            KernelConsole.Write("physical memory allocator initialization FAILED\n");
            Shell.Run();
        }

        KernelConsole.Write("pmm arena: ");
        KernelConsole.WriteHex(PhysicalMemoryAllocator.ArenaBase.Value);
        KernelConsole.Write("\nfree before exit: ");
        KernelConsole.WriteDecimal((uint)(PhysicalMemoryAllocator.FreeFrames / 256));
        KernelConsole.Write(" MiB\n");

        if (!Locks.Initialize())
        {
            KernelConsole.Write("locks initialization FAILED\n");
            Shell.Run();
        }

        if (!Processor.Prepare(systemTable->BootServices))
        {
            KernelConsole.Write("cpu prepare FAILED\n");
            Shell.Run();
        }

        if (!KernelHeap.Initialize(4096)) // 16 MiB
        {
            KernelConsole.Write("kernel heap initialization FAILED\n");
            Shell.Run();
        }

        KernelConsole.Write("heap: ");
        KernelConsole.WriteDecimal((uint)(KernelHeap.TotalBytes / 1024));
        KernelConsole.Write(" KiB\n");
        FramebufferConsole.InitializeShadowBuffer();

        if (Acpi.Initialize(systemTable))
        {
            KernelConsole.Write("acpi: rev ");
            KernelConsole.WriteDecimal(Acpi.Revision);
            KernelConsole.Write(", ");
            KernelConsole.WriteDecimal(Acpi.TableCount);
            KernelConsole.Write(" tables\n");
        }
        else
        {
            KernelConsole.Write("acpi: not found\n");
        }

        PciBus.Initialize();
        KernelConsole.Write("pci: ");
        KernelConsole.Write(PciBus.UseEcam ? "ECAM" : "legacy");
        KernelConsole.Write(", ");
        KernelConsole.WriteDecimal(PciBus.Scan());
        KernelConsole.Write(" functions, ");
        KernelConsole.WriteDecimal(PciBus.XhciControllerCount);
        KernelConsole.Write(" xHCI\n");

        if (InitrdFileSystem.Load(systemTable->BootServices))
        {
            KernelConsole.Write("initrd: ");
            KernelConsole.WriteDecimal(InitrdFileSystem.FileCount);
            KernelConsole.Write(" files (");
            KernelConsole.WriteDecimal((uint)(InitrdFileSystem.TotalSize / 1024));
            KernelConsole.Write(" KiB)\n");
        }
        else
        {
            KernelConsole.Write("initrd: none\n");
        }

        KernelConsole.Write("\nPress any key to ExitBootServices (Esc = shell instead)...\n");
        EfiInputKey key = KernelConsole.ReadKeyBlocking();
        if (key.ScanCode == EfiScanCode.Escape)
        {
            Shell.Run();
        }

        KernelConsole.Write("exiting boot services...\n");
        if (!BootManager.ExitBootServices(systemTable))
        {
            KernelConsole.Write("ExitBootServices FAILED\n");
            Shell.Run();
        }

        // ================= UEFI boot services are gone =================
        BootManager.ClaimConventionalMemory();
        Processor.InstallBsp();
        KernelConsole.Write("GDT + IDT + PIC + PIT installed\n");

        KeyboardDriver.InitializeHardware();
        KernelConsole.Write("i8042: ctrl=");
        KernelConsole.Write(KeyboardDriver.IsPresent ? "yes" : "NO");
        KernelConsole.Write(" reset=");
        KernelConsole.Write(KeyboardDriver.IsResetSuccessful ? "ok" : "fail");
        KernelConsole.Write(" translated=");
        KernelConsole.Write(KeyboardDriver.IsTranslated ? "yes" : "NO");
        KernelConsole.Write("\n");

        Processor.Sti();
        Processor.Int3();

        if (Processor.CheckTimer())
        {
            ulong t0 = Processor.Ticks;
            while (Processor.Ticks - t0 < 100) Processor.Hlt();
            KernelConsole.Write("timer ok, ticks = ");
            KernelConsole.WriteDecimal((uint)Processor.Ticks);
            KernelConsole.Write("\n");
        }
        else
        {
            KernelConsole.Write("WARNING: PIT IRQ0 not arriving\n");
        }

        if (!PageTableManager.Initialize())
        {
            KernelConsole.Write("paging initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        KernelConsole.Write("own page tables, cr3 = ");
        KernelConsole.WriteHex(Processor.ReadCr3());
        KernelConsole.Write("\n");

        if (!KernelStack.SetupBootStack())
        {
            KernelConsole.Write("kernel stack setup FAILED\n");
            KernelConsole.HaltForever();
        }

        KernelConsole.Write("kernel stack: ");
        KernelConsole.WriteHex(KernelStack.BootBase.Value);
        KernelConsole.Write(" - ");
        KernelConsole.WriteHex(KernelStack.BootTop.Value);
        KernelConsole.Write(" (guard page unmapped)\n");

        Processor.CallOnStack(KernelStack.BootTop.Value, (void*)(delegate*<void>)&Kernel);
    }

    static void Kernel()
    {
        ulong freed = BootManager.ReclaimBootServicesMemory();
        KernelConsole.Write("reclaimed ");
        KernelConsole.WriteDecimal((uint)(freed / 256));
        KernelConsole.Write(" MiB of boot services memory\n");

        if (LocalApic.Initialize())
        {
            Processor.IsTimerDead = false;
            KernelConsole.Write("apic: lapic ");
            KernelConsole.WriteHex(LocalApic.BaseAddress);
            KernelConsole.Write(", tsc ");
            KernelConsole.WriteDecimal((uint)(LocalApic.TscFrequencyKilohertz / 1000));
            KernelConsole.Write(" MHz\n");

            if (Processor.CheckTimer())
            {
                KernelConsole.Write("lapic timer ok, ticks = ");
                KernelConsole.WriteDecimal((uint)Processor.Ticks);
                KernelConsole.Write("\n");
            }
            else
            {
                KernelConsole.Write("WARNING: LAPIC timer interrupt not arriving\n");
            }
        }
        else
        {
            KernelConsole.Write("apic init failed, staying on PIC\n");
        }

        XhciController.AutoStart();

        if (!Scheduler.Initialize())
        {
            KernelConsole.Write("scheduler initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        Scheduler.Create((void*)(delegate*<ulong, void>)&KeyboardDriver.InputThread, 0);

        if (!RingDispatcher.Initialize())
        {
            KernelConsole.Write("ring dispatcher initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        if (!Process.InitializeSubsystem())
        {
            KernelConsole.Write("process subsystem initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        if (!DeviceManager.Initialize())
        {
            KernelConsole.Write("device manager initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        if (!InterruptObject.Initialize())
        {
            KernelConsole.Write("interrupt object pool initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        KernelConsole.Write("scheduler running, input thread started\n");
        SystemClock.Initialize();
        PageTableManager.EnablePcid();

        KernelConsole.Write(LocalApic.StartTickless()
            ? (LocalApic.UsesTscDeadline ? "timer: tickless, TSC-deadline\n" : "timer: tickless, one-shot\n")
            : "timer: periodic 100 Hz\n");

        KernelConsole.Write(PageTableManager.IsPcidEnabled ? "tlb: PGE + PCID\n" : "tlb: PGE\n");
        Smp.Start();

        if (!XhciController.IsKeyboardActive)
        {
            KeyboardDriver.LiveTest(10);
        }

        InitLauncher.Run();
        Shell.Run();
    }
}
