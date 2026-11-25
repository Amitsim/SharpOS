using System;
using System.Runtime.CompilerServices;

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

// All UEFI struct/constant definitions live in Uefi.cs.

// ---- Output helpers ----

static unsafe class Efi
{
    public static EfiSystemTable* ST;
    public static bool Exited;

    static void Write(char* s)
    {
        bool lk = Locks.Ready && Cpu.Ready && !Cpu.Panicking;
        SpinLock* l = Locks.ConsoleLock();
        ulong f = lk ? Lock.Acquire(l) : 0;
        if (Gfx.Enabled) Gfx.Write(s);
        else if (!Exited) ST->ConOut->OutputString(ST->ConOut, s);
        if (lk) Lock.Release(l, f);
    }

    public static void Clear()
    {
        bool lk = Locks.Ready && Cpu.Ready && !Cpu.Panicking;
        SpinLock* l = Locks.ConsoleLock();
        ulong f = lk ? Lock.Acquire(l) : 0;
        if (Gfx.Enabled) Gfx.Clear();
        else if (!Exited) ST->ConOut->ClearScreen(ST->ConOut);
        if (lk) Lock.Release(l, f);
    }

    public static void Print(string s)
    {
        char* buf = stackalloc char[256];
        int n = 0;
        for (int i = 0; i < s.Length && n < 254; i++)
        {
            if (s[i] == '\n') buf[n++] = '\r';   // UEFI wants CRLF
            buf[n++] = s[i];
        }
        buf[n] = '\0';
        Write(buf);
    }

    public static void PrintHex(ulong v)
    {
        char* buf = stackalloc char[19];
        buf[0] = '0'; buf[1] = 'x';
        for (int i = 0; i < 16; i++)
        {
            int nibble = (int)((v >> (60 - i * 4)) & 0xF);
            buf[2 + i] = (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
        }
        buf[18] = '\0';
        Write(buf);
    }

    public static void PrintDec(uint v)
    {
        char* buf = stackalloc char[12];
        int pos = 11;
        buf[pos] = '\0';
        if (v == 0) buf[--pos] = '0';
        while (v != 0) { buf[--pos] = (char)('0' + (int)(v % 10)); v /= 10; }
        Write(buf + pos);
    }

    public static void PrintRaw(char* utf16) => Write(utf16);

    public static void PrintStatus(string label, ulong status)
    {
        Print(label);
        PrintHex(status);
        Print(EfiStatus.IsError(status) ? "  (ERROR)\n" : "  (ok)\n");
    }

    // Blocks until a key is pressed, then returns it (no busy loop).
    public static EfiInputKey WaitKey()
    {
        EfiInputKey key = default;
        if (Exited)
        {
            key.UnicodeChar = (char)Keyboard.ReadBlocking();
            return key;
        }

        void* ev = ST->ConIn->WaitForKey;
        ulong idx;
        while (true)
        {
            ST->BootServices->WaitForEvent(1, &ev, &idx);
            ulong st = ST->ConIn->ReadKeyStroke(ST->ConIn, &key);
            if (!EfiStatus.IsError(st))
                return key;
        }
    }

    public static void Halt()
    {
        while (true) { if (Cpu.Ready) Cpu.Hlt(); }
    }
}

unsafe class Program
{
    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "s_efiSystemTable")]
    static extern ref void* GetEfiSystemTable(object? _);

    static void Main()
    {
        void* raw = GetEfiSystemTable(null);
        if (raw == null) { Console.WriteLine("FAIL: system table pointer is NULL"); Efi.Halt(); }

        Efi.ST = (EfiSystemTable*)raw;
        EfiSystemTable* st = Efi.ST;
        st->BootServices->SetWatchdogTimer(0, 0, 0, null);

        // ---- sanity checks (still using ConOut or the framebuffer) ----
        Efi.Print("SharpKernel\n");
        Efi.Print("  table sig : ");
        Efi.Print(st->Hdr.Signature == 0x5453595320494249UL ? "OK\n" : "BAD\n");
        Efi.Print("  UEFI spec : ");
        Efi.PrintDec(st->Hdr.Revision >> 16); Efi.Print("."); Efi.PrintDec(st->Hdr.Revision & 0xFFFF);
        Efi.Print("\n");

        // ---- framebuffer: mandatory, it's our only display after exit ----
        if (!Gfx.Init())
        {
            Efi.Print("no usable GOP, refusing to exit boot services\n");
            Shell.Run();                       // never returns
        }
        Gfx.Print("Framebuffer console online.\n");
        Gfx.ColorBars();

        // ---- page allocator (claims its arena from firmware, needs boot services) ----
        if (!Pmm.Init())
        {
            Efi.Print("pmm init FAILED, refusing to exit\n");
            Shell.Run();
        }
        Efi.Print("pmm arena: "); Efi.PrintHex(Pmm.ArenaBase); Efi.Print("\n");
        Efi.Print("free before exit: "); Efi.PrintDec((uint)(Pmm.FreeFrames / 256)); Efi.Print(" MiB\n");

        if (!Locks.Init()) { Efi.Print("locks init FAILED\n"); Shell.Run(); }

        if (!Cpu.Prepare()) { Efi.Print("cpu prepare FAILED\n"); Shell.Run(); }

        if (!Heap.Init(4096)) { Efi.Print("heap init FAILED\n"); Shell.Run(); }   // 16 MiB
        Efi.Print("heap: "); Efi.PrintDec((uint)(Heap.Total / 1024)); Efi.Print(" KiB\n");
        Gfx.InitShadow();

        if (Acpi.Init())
        {
            Efi.Print("acpi: rev "); Efi.PrintDec(Acpi.Revision);
            Efi.Print(", "); Efi.PrintDec(Acpi.TableCount); Efi.Print(" tables\n");
        }
        else Efi.Print("acpi: not found\n");

        Pci.Init();
        Efi.Print("pci: "); Efi.Print(Pci.UseEcam ? "ECAM" : "legacy");
        Efi.Print(", "); Efi.PrintDec(Pci.Scan()); Efi.Print(" functions, ");
        Efi.PrintDec(Pci.XhciCount); Efi.Print(" xHCI\n");

        if (Initrd.Load())
        {
            Efi.Print("initrd: "); Efi.PrintDec(Initrd.Count); Efi.Print(" files (");
            Efi.PrintDec((uint)(Initrd.Size / 1024)); Efi.Print(" KiB)\n");
        }
        else Efi.Print("initrd: none\n");
        // ---- last chance to use the shell / keyboard ----
        Efi.Print("\nPress any key to ExitBootServices (Esc = shell instead)...\n");
        EfiInputKey k = Efi.WaitKey();
        if (k.ScanCode == EfiScanCode.Escape) Shell.Run();   // never returns

        Efi.Print("exiting boot services...\n");           // LAST print before Exit()
        if (!Boot.Exit())
        {
            Efi.Print("ExitBootServices FAILED\n");
            Shell.Run();                                   // still in boot services, so safe
        }

        // ================= boot services are gone from here =================
        // No ConOut, ConIn, AllocatePool, WaitForEvent, Stall. Only Gfx, Pmm, ResetSystem.

        Boot.ClaimMemory();                  // Conventional memory only; BootServices* is reclaimed later
        Cpu.Install();
        Efi.Print("GDT + IDT + PIC + PIT installed\n");

        Keyboard.InitHw();
        Efi.Print("i8042: ctrl="); Efi.Print(Keyboard.Present ? "yes" : "NO");
        Efi.Print(" reset="); Efi.Print(Keyboard.ResetOk ? "ok" : "fail");
        Efi.Print(" translated="); Efi.Print(Keyboard.Translated ? "yes" : "NO");
        Efi.Print("\n");

        Cpu.Sti();
        Cpu.Int3();                                   // expect "#BP at 0x..." and execution continues

        if (Cpu.CheckTimer())
        {
            ulong t0 = Cpu.Ticks;
            while (Cpu.Ticks - t0 < 100) Cpu.Hlt();   // ~1 second
            Efi.Print("timer ok, ticks = "); Efi.PrintDec((uint)Cpu.Ticks); Efi.Print("\n");
        }
        else
        {
            Efi.Print("WARNING: PIT IRQ0 never arrived (PIC not wired to CPU) - APIC needed\n");
        }

        if (!Paging.Init()) { Efi.Print("paging FAILED\n"); Efi.Halt(); }
        Efi.Print("own page tables, cr3 = "); Efi.PrintHex(Cpu.Cr3()); Efi.Print("\n");

        // ---- our own kernel stack, with an unmapped guard page below it ----
        if (!KStack.Setup()) { Efi.Print("kernel stack FAILED\n"); Efi.Halt(); }
        Efi.Print("kernel stack: "); Efi.PrintHex(KStack.Base); Efi.Print(" - ");
        Efi.PrintHex(KStack.Top); Efi.Print(" (guard page unmapped)\n");

        // Switch RSP and continue in Kernel(). Never returns; the firmware stack is abandoned.
        Cpu.CallOnStack(KStack.Top, (void*)(delegate*<void>)&Kernel);
    }

    static void Kernel()
    {
        ulong freed = Boot.ReclaimBootServices();
        Efi.Print("reclaimed "); Efi.PrintDec((uint)(freed / 256)); Efi.Print(" MiB of boot services memory\n");

        if (Apic.Init())
        {
            Cpu.TimerDead = false;
            Efi.Print("apic: lapic "); Efi.PrintHex(Apic.Base);
            Efi.Print(", tsc "); Efi.PrintDec((uint)(Apic.TscKhz / 1000)); Efi.Print(" MHz\n");
            if (Cpu.CheckTimer()) { Efi.Print("lapic timer ok, ticks = "); Efi.PrintDec((uint)Cpu.Ticks); Efi.Print("\n"); }
            else Efi.Print("WARNING: LAPIC timer interrupt not arriving\n");
        }
        else Efi.Print("apic init failed, staying on PIC\n");

        Efi.Print("ps/2: i8042 "); Efi.Print(Keyboard.Present ? "present" : "absent");
        Efi.Print(", FADT 8042 flag ");
        Efi.Print(Acpi.HasBootArch ? ((Acpi.IapcBootArch & 2) != 0 ? "yes" : "NO") : "n/a");
        Efi.Print("\n");

        Xhci.AutoStart();

        if (!Sched.Init()) { Efi.Print("scheduler init FAILED\n"); Efi.Halt(); }
        Sched.Create((void*)(delegate*<ulong, void>)&Keyboard.InputThread, 0);
        if (!Rings.Init()) { Efi.Print("rings init FAILED\n"); Efi.Halt(); }
        if (!Procs.Init()) { Efi.Print("procs init FAILED\n"); Efi.Halt(); }
        if (!Devices.Init()) { Efi.Print("devices init FAILED\n"); Efi.Halt(); }
        if (!Irqs.Init()) { Efi.Print("irqs init FAILED\n"); Efi.Halt(); }
        Efi.Print("scheduler: running, input thread started\n");
        Clock.Init();
        Paging.EnablePcid();
        Efi.Print(Apic.StartTickless() ? (Apic.TscDeadline ? "timer: tickless, TSC-deadline\n" : "timer: tickless, one-shot\n") : "timer: periodic 100 Hz\n");
        Efi.Print(Paging.PcidOn ? "tlb: PGE + PCID\n" : "tlb: PGE\n");
        Smp.Start();

        if (!Xhci.KbdActive) Keyboard.LiveTest(10);      // QEMU has a USB keyboard, so it skips this
        InitLauncher.Run();
        Shell.Run();                                     // never returns
    }
}
