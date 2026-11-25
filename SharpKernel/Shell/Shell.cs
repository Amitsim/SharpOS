using SharpKernel.Boot;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Drivers;
using SharpKernel.Execution;
using SharpKernel.Memory;

public static unsafe partial class Shell
{
    private const int MaxLineLength = 128;

    public static void Run()
    {
        char* line = stackalloc char[MaxLineLength];
        KernelConsole.Write("\nSharpKernel shell. Type 'help'.\n");

        while (true)
        {
            KernelConsole.Write("> ");
            int n = ReadLine(line, MaxLineLength);
            Execute(line, n);
        }
    }

    public static void Run(string command)
    {
        Execute(command);
        Run();
    }

    public static void Execute(string command)
    {
        int n = command.Length < MaxLineLength - 1 ? command.Length : MaxLineLength - 1;
        char* line = stackalloc char[MaxLineLength];
        for (int i = 0; i < n; i++)
        {
            line[i] = command[i];
        }
        line[n] = '\0';
        Execute(line, n);
    }

    private static void PutChar(char c)
    {
        char* buffer = stackalloc char[2];
        buffer[0] = c;
        buffer[1] = '\0';
        KernelConsole.WriteRaw(buffer);
    }

    private static int ReadLine(char* line, int max)
    {
        int n = 0;
        while (true)
        {
            char c = KernelConsole.ReadKeyBlocking().UnicodeChar;
            if (c == '\r' || c == '\n')
            {
                KernelConsole.Write("\n");
                line[n] = '\0';
                return n;
            }

            if (c == '\b')
            {
                if (n > 0)
                {
                    n--;
                    KernelConsole.Write("\b \b");
                }
                continue;
            }

            if (c >= ' ' && c <= '~' && n < max - 1)
            {
                line[n++] = c;
                PutChar(c);
            }
        }
    }

    private static bool Equals(char* buffer, int length, string expected)
    {
        if (length != expected.Length) return false;
        for (int i = 0; i < length; i++)
        {
            if (buffer[i] != expected[i]) return false;
        }
        return true;
    }

    private static void Execute(char* line, int n)
    {
        while (n > 0 && line[n - 1] == ' ') n--;
        int start = 0;
        while (start < n && line[start] == ' ') start++;

        char* cmd = line + start;
        n -= start;
        if (n == 0) return;

        if (Equals(cmd, n, "help")) PrintHelp();
        else if (Equals(cmd, n, "clear")) KernelConsole.Clear();
        else if (Equals(cmd, n, "mem")) PrintMemorySummary();
        else if (Equals(cmd, n, "memmap")) PrintMemoryMap();
        else if (Equals(cmd, n, "pmm")) PrintPmmStats();
        else if (Equals(cmd, n, "pmmtest")) RunPmmTest();
        else if (Equals(cmd, n, "gop")) PrintGopInfo();
        else if (Equals(cmd, n, "heap")) PrintHeapStats();
        else if (Equals(cmd, n, "heaptest")) RunHeapTest();
        else if (Equals(cmd, n, "acpi")) Acpi.Dump();
        else if (Equals(cmd, n, "madt")) Acpi.DumpMadt();
        else if (Equals(cmd, n, "apic")) PrintApicInfo();
        else if (Equals(cmd, n, "pci")) PciBus.Dump();
        else if (Equals(cmd, n, "pciusb")) PciBus.DumpUsb();
        else if (Equals(cmd, n, "xhci")) RunXhciInit();
        else if (Equals(cmd, n, "xhcirun")) RunXhciStart();
        else if (Equals(cmd, n, "stack")) PrintStackInfo();
        else if (Equals(cmd, n, "paging")) PrintPagingInfo();
        else if (Equals(cmd, n, "pagetest")) RunPagingTest();
        else if (Equals(cmd, n, "ps")) PrintThreadList();
        else if (Equals(cmd, n, "ipitest")) RunIpiTest();
        else if (Equals(cmd, n, "smp")) PrintSmpInfo();
        else if (Equals(cmd, n, "tlbtest")) RunTlbTest();
        else if (Equals(cmd, n, "freq")) SystemClock.MeasureEffectiveFrequency();
        else if (Equals(cmd, n, "ticktest")) RunTickTest();
        else if (Equals(cmd, n, "pcidtest")) RunPcidTest();
        else if (Equals(cmd, n, "threadtest")) RunThreadTest();
        else if (Equals(cmd, n, "reboot"))
        {
            KernelConsole.SystemTable->RuntimeServices->ResetSystem(EfiResetType.Cold, 0, 0, null);
        }
        else if (Equals(cmd, n, "shutdown"))
        {
            KernelConsole.SystemTable->RuntimeServices->ResetSystem(EfiResetType.Shutdown, 0, 0, null);
        }
        else if (Equals(cmd, n, "scan")) ScanRawScancodes();
        else if (Equals(cmd, n, "init")) InitLauncher.Run();
        else if (Equals(cmd, n, "ring3test")) RunRing3Test();
        else if (Equals(cmd, n, "ring3crash")) RunRing3Crash();
        else if (Equals(cmd, n, "ring3two")) RunRing3Two(killSecond: false);
        else if (Equals(cmd, n, "ring3kill")) RunRing3Two(killSecond: true);
        else if (Equals(cmd, n, "ring3io")) RunRing3Io();
        else if (Equals(cmd, n, "ring3rings")) RunRing3Rings();
        else if (Ring3Tests.Handle(cmd, n)) { }
        else if (HandleTests.Dispatch(cmd, n)) { }
        else if (Stress.Handle(cmd, n)) { }
        else if (Perf.Handle(cmd, n)) { }
        else
        {
            KernelConsole.Write("  unknown command (try 'help')\n");
        }
    }

    private static void PrintHelp()
    {
        KernelConsole.Write("  help       clear     mem       memmap    pmm       pmmtest   gop\n");
        KernelConsole.Write("  scan       reboot    shutdown  heap      heaptest  acpi      madt\n");
        KernelConsole.Write("  apic       pci       pciusb    xhci      xhcirun   stack     paging\n");
        KernelConsole.Write("  pagetest   ps        ipitest   smp       tlbtest   freq      ticktest\n");
        KernelConsole.Write("  pcidtest   stress    burn      storm     killall   faulttest panictest\n");
        KernelConsole.Write("  threadtest ring3test ring3crash ring3two ring3kill ring3io   ring3rings\n");
        KernelConsole.Write("  init       perf [fb|con|all]\n");
    }

    private static void PrintGopInfo()
    {
        if (BootManager.HasBootServicesExited)
        {
            KernelConsole.Write("  (needs boot services)\n");
            return;
        }

        EfiGuid guid = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        ulong status = KernelConsole.SystemTable->BootServices->LocateProtocol(&guid, null, (void**)&gop);
        if (EfiStatus.IsError(status))
        {
            KernelConsole.WriteStatus("  GOP failed: ", status);
            return;
        }

        EfiGopMode* mode = gop->Mode;
        KernelConsole.Write("  res    : "); KernelConsole.WriteDecimal(mode->Info->HorizontalResolution);
        KernelConsole.Write("x"); KernelConsole.WriteDecimal(mode->Info->VerticalResolution); KernelConsole.Write("\n");
        KernelConsole.Write("  stride : "); KernelConsole.WriteDecimal(mode->Info->PixelsPerScanLine); KernelConsole.Write(" px\n");
        KernelConsole.Write("  format : "); KernelConsole.WriteDecimal(mode->Info->PixelFormat); KernelConsole.Write("\n");
        KernelConsole.Write("  base   : "); KernelConsole.WriteHex(mode->FrameBufferBase); KernelConsole.Write("\n");
        KernelConsole.Write("  size   : "); KernelConsole.WriteHex(mode->FrameBufferSize); KernelConsole.Write("\n");
    }

    private static void ScanRawScancodes()
    {
        if (!BootManager.HasBootServicesExited || KeyboardDriver.IsIrqMode)
        {
            KernelConsole.Write("  (needs polling mode after exit)\n");
            return;
        }

        KernelConsole.Write("  raw scancodes, Esc to quit\n");
        while (true)
        {
            byte status = Processor.In(0x64);
            if ((status & 1) == 0)
            {
                Processor.Pause();
                continue;
            }

            byte code = Processor.In(0x60);
            KernelConsole.Write("  ");
            KernelConsole.WriteHex(code);
            KernelConsole.Write((status & 0x20) != 0 ? "  (aux)\n" : "\n");
            if (code == 0x01) return;
        }
    }

    private static void PrintApicInfo()
    {
        KernelConsole.Write("  mode    : ");
        KernelConsole.Write(LocalApic.IsActive ? "APIC (8259 masked)\n" : "legacy PIC\n");
        if (!LocalApic.IsActive) return;

        KernelConsole.Write("  lapic   : "); KernelConsole.WriteHex(LocalApic.BaseAddress);
        KernelConsole.Write("  id "); KernelConsole.WriteDecimal(LocalApic.BootstrapApicId); KernelConsole.Write("\n");
        KernelConsole.Write("  timer   : "); KernelConsole.WriteDecimal((uint)LocalApic.TimerCountsPerMs);
        KernelConsole.Write(" counts/ms (divide 16)\n");
        KernelConsole.Write("  tsc     : "); KernelConsole.WriteDecimal((uint)(LocalApic.TscFrequencyKilohertz / 1000)); KernelConsole.Write(" MHz\n");
        KernelConsole.Write("  kbd irq : "); KernelConsole.Write(LocalApic.IsKeyboardIrqActive ? "via IOAPIC, on\n" : "off (polling)\n");
        KernelConsole.Write("  ticks   : "); KernelConsole.WriteDecimal((uint)Processor.Ticks); KernelConsole.Write("\n");
    }

    private static void RunXhciInit()
    {
        if (XhciController.IsKeyboardActive)
        {
            KernelConsole.Write("  (xHCI is running the USB keyboard; reboot to rerun)\n");
            return;
        }

        if (!BootManager.HasBootServicesExited)
        {
            KernelConsole.Write("  (boot normally, not via Esc: needs our page tables)\n");
            return;
        }

        PciBus.Scan();
        if (!PciBus.HasXhciController)
        {
            KernelConsole.Write("  no xHCI controller\n");
            return;
        }

        if (!XhciController.IsReady && !XhciController.Initialize(PciBus.FirstXhciAddress))
        {
            KernelConsole.Write("  init failed: ");
            KernelConsole.WriteLine(XhciController.GetErrorText(XhciController.LastError));
            return;
        }

        XhciController.DumpCaps();
        if (XhciController.Reset())
        {
            KernelConsole.Write("  reset ok\n");
        }
        else
        {
            KernelConsole.Write("  reset FAILED: ");
            KernelConsole.WriteLine(XhciController.GetErrorText(XhciController.LastError));
        }
        XhciController.DumpOp();
    }

    private static void RunXhciStart()
    {
        if (XhciController.IsKeyboardActive)
        {
            KernelConsole.Write("  (xHCI is running the USB keyboard; reboot to rerun)\n");
            return;
        }

        if (!BootManager.HasBootServicesExited)
        {
            KernelConsole.Write("  (boot normally, not via Esc)\n");
            return;
        }

        PciBus.Scan();
        if (!PciBus.HasXhciController)
        {
            KernelConsole.Write("  no xHCI controller\n");
            return;
        }

        if (!XhciController.IsReady && !XhciController.Initialize(PciBus.FirstXhciAddress))
        {
            KernelConsole.Write("  init failed: ");
            KernelConsole.WriteLine(XhciController.GetErrorText(XhciController.LastError));
            return;
        }

        if (!XhciController.IsResetDone && !XhciController.Reset())
        {
            KernelConsole.Write("  reset failed: ");
            KernelConsole.WriteLine(XhciController.GetErrorText(XhciController.LastError));
            return;
        }

        if (!XhciController.Start())
        {
            KernelConsole.Write("  start failed: ");
            KernelConsole.WriteLine(XhciController.GetErrorText(XhciController.LastError));
            return;
        }

        KernelConsole.Write("  controller running\n");
        XhciController.DumpRings();

        if (XhciController.NoOp())
        {
            KernelConsole.Write("  No-Op completed, code ");
            KernelConsole.WriteDecimal(XhciController.LastCompletionCode);
            KernelConsole.Write(XhciController.LastCompletionCode == 1 ? " (success)\n" : " (unexpected)\n");
        }
        else
        {
            KernelConsole.Write("  No-Op FAILED: ");
            KernelConsole.WriteLine(XhciController.GetErrorText(XhciController.LastError));
            return;
        }

        XhciController.ScanPorts();
        KernelConsole.Write("  events skipped/drained: ");
        KernelConsole.WriteDecimal(XhciController.SkippedEventCount);
        KernelConsole.Write("/");
        KernelConsole.WriteDecimal(XhciController.DrainEvents());
        KernelConsole.Write("\n");
    }

    private static void PrintStackInfo()
    {
        ulong here = 0;
        ulong sp = (ulong)&here;
        KernelConsole.Write("  guard   : "); KernelConsole.WriteHex(KernelStack.BootGuard.Value); KernelConsole.Write("\n");
        KernelConsole.Write("  guard is: ");
        KernelConsole.Write(PageTableManager.IsMapped(new VirtualAddress(KernelStack.BootGuard.Value)) ? "MAPPED (bad!)\n" : "unmapped\n");
        KernelConsole.Write("  range   : "); KernelConsole.WriteHex(KernelStack.BootBase.Value);
        KernelConsole.Write(" - "); KernelConsole.WriteHex(KernelStack.BootTop.Value); KernelConsole.Write("\n");
        KernelConsole.Write("  sp      : "); KernelConsole.WriteHex(sp);
        KernelConsole.Write(sp >= KernelStack.BootBase.Value && sp < KernelStack.BootTop.Value ? "  (on kernel stack)\n" : "  (NOT on kernel stack!)\n");
        KernelConsole.Write("  used    : "); KernelConsole.WriteDecimal((uint)(KernelStack.BootTop.Value - sp)); KernelConsole.Write(" bytes\n");
    }
}