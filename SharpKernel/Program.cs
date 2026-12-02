// SharpKernel kernel entry point: initial UEFI bootstrap, hardware takeover, and service launch.

using System;
using System.Runtime.CompilerServices;
using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.Processes;
using SharpKernel.FileSystem;
using SharpKernel.Memory;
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
            KernelConsole.HaltForever();
        }

        KernelConsole.Write("Framebuffer console online.\n");

        // Physical memory allocator
        if (!PhysicalMemoryAllocator.Initialize(systemTable->BootServices))
        {
            KernelConsole.Write("physical memory allocator initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        KernelConsole.Write("pmm arena: ");
        KernelConsole.WriteHex(PhysicalMemoryAllocator.ArenaBase.Value);
        KernelConsole.Write("\nfree before exit: ");
        KernelConsole.WriteDecimal((uint)(PhysicalMemoryAllocator.FreeFrames / 256));
        KernelConsole.Write(" MiB\n");

        if (!Locks.Initialize())
        {
            KernelConsole.Write("locks initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        if (!Processor.Prepare(systemTable->BootServices))
        {
            KernelConsole.Write("cpu prepare FAILED\n");
            KernelConsole.HaltForever();
        }

        Serial.Initialize();
        if (Serial.IsPresent) KernelConsole.Write("serial: COM1 115200 8N1\n");

        if (!KernelHeap.Initialize(4096)) // 16 MiB
        {
            KernelConsole.Write("kernel heap initialization FAILED\n");
            KernelConsole.HaltForever();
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
        KernelConsole.Write(PciBus.UsesEcam ? "ECAM" : "legacy");
        KernelConsole.Write(", ");
        KernelConsole.WriteDecimal(PciBus.Scan());
        KernelConsole.Write(" functions, ");
        KernelConsole.WriteDecimal(PciBus.XhciControllerCount);
        KernelConsole.Write(" xHCI\n");

        if (Initrd.Load(systemTable->BootServices))
        {
            KernelConsole.Write("initrd: ");
            KernelConsole.WriteDecimal(Initrd.FileCount);
            KernelConsole.Write(" files (");
            KernelConsole.WriteDecimal((uint)(Initrd.TotalSize / 1024));
            KernelConsole.Write(" KiB)\n");
        }
        else
        {
            KernelConsole.Write("initrd: none\n");
        }


        KernelConsole.Write("exiting boot services...\n");
        if (!BootHandoff.ExitBootServices(systemTable))
        {
            KernelConsole.Write("ExitBootServices FAILED\n");
            KernelConsole.HaltForever();
        }

        // ================= UEFI boot services are gone =================
        BootHandoff.ClaimConventionalMemory();
        Processor.InstallBsp();
        KernelConsole.Write("GDT + IDT + PIC + PIT installed\n");

        Keyboard.InitializeHardware();
        KernelConsole.Write("i8042: ctrl=");
        KernelConsole.Write(Keyboard.IsPresent ? "yes" : "NO");
        KernelConsole.Write(" reset=");
        KernelConsole.Write(Keyboard.IsResetSuccessful ? "ok" : "fail");
        KernelConsole.Write(" translated=");
        KernelConsole.Write(Keyboard.IsTranslated ? "yes" : "NO");
        KernelConsole.Write("\n");

        Mouse.InitializeHardware();
        KernelConsole.Write("i8042 aux: mouse=");
        KernelConsole.Write(Mouse.IsPresent ? (Mouse.HasWheel ? "yes (wheel)" : "yes") : "NO");
        KernelConsole.Write("\n");

        Processor.Sti();

        if (Processor.CheckTimer())
        {
            ulong t0 = Processor.Ticks;
            while (Processor.Ticks - t0 < 100) Processor.Hlt();
            KernelConsole.WriteDecLine("timer ok, ticks = ", (uint)Processor.Ticks);
        }
        else
        {
            KernelConsole.Write("WARNING: PIT IRQ0 not arriving\n");
        }

        if (!PageTables.Initialize())
        {
            KernelConsole.Write("paging initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        KernelConsole.WriteHexLine("own page tables, cr3 = ", Processor.ReadCr3());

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
        if (!Processor.EnableIst())
            KernelConsole.Write("WARNING: IST stacks unavailable\n");

        ulong freed = BootHandoff.ReclaimBootServicesMemory();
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
                KernelConsole.WriteDecLine("lapic timer ok, ticks = ", (uint)Processor.Ticks);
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

        if (Mouse.IsPresent)
        {
            if (!Mouse.IsStarted) Mouse.Start(useIrq: false);
            KernelConsole.Write(Mouse.IsStarted ? (Mouse.IsIrqMode ? "mouse: IRQ12 via IOAPIC\n" : "mouse: polling\n") : "mouse: start failed\n");
        }

        if (!Scheduler.Initialize())
        {
            KernelConsole.Write("scheduler initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        Scheduler.Create((void*)(delegate*<ulong, void>)&Keyboard.InputThread, 0);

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

        if (!PciDevices.Initialize())
        {
            KernelConsole.Write("device manager initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        if (!InterruptObject.Initialize())
        {
            KernelConsole.Write("interrupt object pool initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        if (!TimerObject.Initialize())
        {
            KernelConsole.Write("timer object pool initialization FAILED\n");
            KernelConsole.HaltForever();
        }

        Scheduler.Create((void*)(delegate*<ulong, void>)&TimerObject.ThreadMain, 0);

        KernelConsole.Write("scheduler running, input thread started\n");
        Clock.Initialize();
        PageTables.EnablePcid();

        KernelConsole.Write(LocalApic.StartTickless()
            ? (LocalApic.UsesTscDeadline ? "timer: tickless, TSC-deadline\n" : "timer: tickless, one-shot\n")
            : "timer: periodic 100 Hz\n");

        KernelConsole.Write(PageTables.IsPcidEnabled ? "tlb: PGE + PCID\n" : "tlb: PGE\n");
        Smp.Start();

        #if KTEST
        SharpOS.TestKit.KernelBoot.Run();
        #else
        InitLauncher.Run();
        #endif
        Shell.Run();
    }
}
