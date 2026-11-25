static unsafe partial class Shell
{
    const int MaxLine = 128;

    // ------------------------------------------------------------ entry points

    public static void Run()
    {
        char* line = stackalloc char[MaxLine];
        Efi.Print("\nSharpKernel shell. Type 'help'.\n");

        while (true)
        {
            Efi.Print("> ");
            int n = ReadLine(line, MaxLine);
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
        int n = command.Length;
        if (n > MaxLine - 1) n = MaxLine - 1;

        char* line = stackalloc char[MaxLine];
        for (int i = 0; i < n; i++)
            line[i] = command[i];
        line[n] = '\0';

        Execute(line, n);
    }

    // ------------------------------------------------------------ line editing

    static void PutChar(char c)
    {
        char* b = stackalloc char[2];
        b[0] = c;
        b[1] = '\0';
        Efi.PrintRaw(b);
    }

    static int ReadLine(char* line, int max)
    {
        int n = 0;
        while (true)
        {
            char c = Efi.WaitKey().UnicodeChar;

            if (c == '\r' || c == '\n')
            {
                Efi.Print("\n");
                line[n] = '\0';
                return n;
            }

            if (c == (char)8) // backspace
            {
                if (n > 0) { n--; Efi.Print("\b \b"); }
                continue;
            }

            if (c >= ' ' && c <= '~' && n < max - 1)
            {
                line[n++] = c;
                PutChar(c);
            }
        }
    }

    static bool Eq(char* buf, int len, string s)
    {
        if (len != s.Length) return false;
        for (int i = 0; i < len; i++)
            if (buf[i] != s[i]) return false;
        return true;
    }

    // ------------------------------------------------------------ dispatch

    static void Execute(char* line, int n)
    {
        // trim spaces on both ends
        while (n > 0 && line[n - 1] == ' ') n--;
        int start = 0;
        while (start < n && line[start] == ' ') start++;
        char* cmd = line + start;
        n -= start;

        if (n == 0) return;

        if (Eq(cmd, n, "help"))
        {
            Efi.Print("  help      this list\n");
            Efi.Print("  clear     clear the screen\n");
            Efi.Print("  mem       memory map summary\n");
            Efi.Print("  memmap    list every memory region\n");
            Efi.Print("  pmm       page allocator stats\n");
            Efi.Print("  pmmtest   allocator self-test\n");
            Efi.Print("  gop       framebuffer info\n");
            Efi.Print("  scan      raw scancodes (polling mode only)\n");
            Efi.Print("  reboot    cold reset\n");
            Efi.Print("  shutdown  power off\n");
            Efi.Print("  heap      heap stats\n");
            Efi.Print("  heaptest  heap self-test\n");
            Efi.Print("  acpi      ACPI table summary\n");
            Efi.Print("  madt      CPUs, IOAPICs, IRQ overrides\n");
            Efi.Print("  apic      APIC / timer status\n");
            Efi.Print("  pci       list PCI devices\n");
            Efi.Print("  pciusb    USB controllers: BAR, caps, IRQ\n");
            Efi.Print("  xhci      init + reset the xHCI controller\n");
            Efi.Print("  xhcirun   start xHCI, No-Op command, scan ports\n");
            Efi.Print("  stack     kernel stack info\n");
            Efi.Print("  paging    page table stats\n");
            Efi.Print("  pagetest  4 KiB map/unmap self-test\n");
            Efi.Print("  ps        list threads\n");
            Efi.Print("  ipitest   per-CPU data + self-IPI test\n");
            Efi.Print("  smp       per-CPU status\n");
            Efi.Print("  tlbtest   TLB shootdown test\n");
            Efi.Print("  freq      measure effective CPU clock (APERF/MPERF)\n");
            Efi.Print("  ticktest  tickless idle, ms sleep, work stealing\n");
            Efi.Print("  pcidtest  PCID wrap-around + ring-3 PCID shootdown\n");
            Efi.Print("  stress    SMP stress gate: stress [secs]\n");
            Efi.Print("  burn      CPU burner processes: burn [n]\n");
            Efi.Print("  storm     doorbell-storm processes: storm [n]\n");
            Efi.Print("  killall   kill every process except init\n");
            Efi.Print("  faulttest 16 faulting processes under load\n");
            Efi.Print("  panictest kernel panic under load (halts all CPUs)\n");
            Efi.Print("  threadtest  mutex + sleep self-test\n");
            Efi.Print("  nvme [n]  init + info for NVMe controller\n");
            Efi.Print("  nvmeread  hexdump LBA: nvmeread <lba>\n");
            Efi.Print("  parts     list GPT partitions\n");
            Efi.Print("  fatls     list FAT32 dir: fatls <part#> [path]\n");
            Efi.Print("  fatcat    print FAT32 file: fatcat <part#> <path>\n");
            Efi.Print("  writeon   arm writes: writeon <part#> yes\n");
            Efi.Print("  writeoff  flush, mark clean, disarm writes\n");
            Efi.Print("  sync      flush disk write cache\n");
            Efi.Print("  fatwrite  write file: fatwrite <path> <text>\n");
            Efi.Print("  fatmkdir  create dir: fatmkdir <path>\n");
            Efi.Print("  fatrm     remove file: fatrm <path>\n");
            Efi.Print("  fatrmdir  remove empty dir: fatrmdir <path>\n");
            Efi.Print("  writetest FAT32 write self-test\n");
            Efi.Print("  ring3test run a ring 3 thread\n");
            Efi.Print("  ring3crash  run 6 faulting ring 3 threads\n");
            Efi.Print("  ring3two    two isolated ring 3 processes\n");
            Efi.Print("  ring3kill   two processes, one crashes\n");
            Efi.Print("  ring3io     ring write + bad-pointer rejections\n");
            Efi.Print("  ring3rings  50 ops: 1 doorbell vs 50 doorbells\n");
            Efi.Print("  ring3info   info page: 0-syscall reads + write faults\n");
            Efi.Print("  mount     set root volume: mount <part#>\n");
            Efi.Print("  fatls2    list dir via handles: fatls2 [path]\n");
            Efi.Print("  fatcat2   print file via handles: fatcat2 <path>\n");
            Efi.Print("  fattest   sequential read + seek check: fattest <path>\n");
            Efi.Print("  ring3file ring 3 reads a file: ring3file <path>\n");
            Efi.Print("  ring3dir  ring 3 lists a dir: ring3dir [path]\n");
            Efi.Print("  ring3filebad  hostile file ops, 17 rejections\n");
            Efi.Print("  ring3filekill process dies holding handles\n");
            Efi.Print("  handletest  handles, channels that carry handles, memory objects, quota\n");
            Efi.Print("  run       run an ELF: run [-r] <path> [args]  (@name = handle, @:input = keys, -r = ambient open)\n");
            Efi.Print("  link      link <A> @:link -- <B> @:link  (two programs joined by a channel)\n");
            Efi.Print("  init      start user-space init.elf\n");
            Efi.Print("  perf      micro-benchmarks: perf [fb|con|nvme|file <p>|run <p>|all]\n");
        }
        else if (Eq(cmd, n, "clear")) { Efi.Clear(); }
        else if (Eq(cmd, n, "mem")) { Mem(); }
        else if (Eq(cmd, n, "memmap")) { MemMap(); }
        else if (Eq(cmd, n, "pmm")) { PmmStats(); }
        else if (Eq(cmd, n, "pmmtest")) { PmmTest(); }
        else if (Eq(cmd, n, "gop")) { Gop(); }
        else if (Eq(cmd, n, "heap")) { HeapStats(); }
        else if (Eq(cmd, n, "heaptest")) { HeapTest(); }
        else if (Eq(cmd, n, "acpi")) { Acpi.Dump(); }
        else if (Eq(cmd, n, "madt")) { Acpi.DumpMadt(); }
        else if (Eq(cmd, n, "apic")) { ApicInfo(); }
        else if (Eq(cmd, n, "pci")) { Pci.Dump(); }
        else if (Eq(cmd, n, "pciusb")) { Pci.DumpUsb(); }
        else if (Eq(cmd, n, "xhci")) { XhciCmd(); }
        else if (Eq(cmd, n, "xhcirun")) { XhciRunCmd(); }
        else if (Eq(cmd, n, "stack")) { StackInfo(); }
        else if (Eq(cmd, n, "paging")) { PagingInfo(); }
        else if (Eq(cmd, n, "pagetest")) { PagingTest(); }
        else if (Eq(cmd, n, "ps")) { Ps(); }
        else if (Eq(cmd, n, "ipitest")) { IpiTest(); }
        else if (Eq(cmd, n, "smp")) { SmpInfo(); }
        else if (Eq(cmd, n, "tlbtest")) { TlbTest(); }
        else if (Eq(cmd, n, "freq")) { Clock.MeasureFreq(); }
        else if (Eq(cmd, n, "ticktest")) { TickTest(); }
        else if (Eq(cmd, n, "pcidtest")) { PcidTest(); }
        else if (Eq(cmd, n, "threadtest")) { ThreadTest(); }
        else if (Eq(cmd, n, "reboot"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Cold, 0, 0, null);
        }
        else if (Eq(cmd, n, "shutdown"))
        {
            Efi.ST->RuntimeServices->ResetSystem(EfiResetType.Shutdown, 0, 0, null);
        }
        else if (Eq(cmd, n, "scan")) { Scan(); }
        else if (Eq(cmd, n, "init")) { InitLauncher.Run(); }
        else if (Eq(cmd, n, "ring3test")) { Ring3Test(); }
        else if (Eq(cmd, n, "ring3crash")) { Ring3Crash(); }
        else if (Eq(cmd, n, "ring3two")) { Ring3Two(false); }
        else if (Eq(cmd, n, "ring3kill")) { Ring3Two(true); }
        else if (Eq(cmd, n, "ring3io")) { Ring3Io(); }
        else if (Eq(cmd, n, "ring3rings")) { Ring3Rings(); }
#if !USERDISK
        else if (FileTests.Handle(cmd, n)) { }
#endif
        else if (Elf.Handle(cmd, n)) { }
        else if (Ring3Tests.Handle(cmd, n)) { }
        else if (NvmeShell.Handle(cmd, n)) { }
        else if (HandleTests.Dispatch(cmd, n)) { }
        else if (Stress.Handle(cmd, n)) { }
#if !USERDISK
        else if (FatShell.Handle(cmd, n)) { }
#endif
        else if (Perf.Handle(cmd, n)) { }
        else
        {
            Efi.Print("  unknown command (try 'help')\n");
        }
    }

    // ------------------------------------------------------------ hardware info & polling

    static void Gop()
    {
        if (Efi.Exited) { Efi.Print("  (needs boot services)\n"); return; }

        EfiGuid g = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        ulong st = Efi.ST->BootServices->LocateProtocol(&g, null, (void**)&gop);
        if (EfiStatus.IsError(st)) { Efi.PrintStatus("  GOP failed: ", st); return; }

        EfiGopMode* m = gop->Mode;
        Efi.Print("  res    : "); Efi.PrintDec(m->Info->HorizontalResolution);
        Efi.Print("x"); Efi.PrintDec(m->Info->VerticalResolution); Efi.Print("\n");
        Efi.Print("  stride : "); Efi.PrintDec(m->Info->PixelsPerScanLine); Efi.Print(" px\n");
        Efi.Print("  format : "); Efi.PrintDec(m->Info->PixelFormat); Efi.Print("\n");
        Efi.Print("  base   : "); Efi.PrintHex(m->FrameBufferBase); Efi.Print("\n");
        Efi.Print("  size   : "); Efi.PrintHex(m->FrameBufferSize); Efi.Print("\n");
    }

    // Raw scancodes straight from the i8042, Esc (0x01) to quit. Polling mode only.
    static void Scan()
    {
        if (!Efi.Exited || Keyboard.IrqMode) { Efi.Print("  (needs polling mode after exit)\n"); return; }
        Efi.Print("  raw scancodes, Esc to quit\n");
        while (true)
        {
            byte st = Cpu.In(0x64);
            if ((st & 1) == 0) { Cpu.Pause(); continue; }
            byte b = Cpu.In(0x60);
            Efi.Print("  "); Efi.PrintHex(b); Efi.Print((st & 0x20) != 0 ? "  (aux)\n" : "\n");
            if (b == 0x01) return;
        }
    }

    static void ApicInfo()
    {
        Efi.Print("  mode    : "); Efi.Print(Apic.Active ? "APIC (8259 masked)\n" : "legacy PIC\n");
        if (!Apic.Active) return;
        Efi.Print("  lapic   : "); Efi.PrintHex(Apic.Base); Efi.Print("  id "); Efi.PrintDec(Apic.Id); Efi.Print("\n");
        Efi.Print("  timer   : "); Efi.PrintDec((uint)Apic.TimerPerMs); Efi.Print(" counts/ms (divide 16)\n");
        Efi.Print("  tsc     : "); Efi.PrintDec((uint)(Apic.TscKhz / 1000)); Efi.Print(" MHz\n");
        Efi.Print("  kbd irq : "); Efi.Print(Apic.KbdIrq ? "via IOAPIC, on\n" : "off (polling)\n");
        Efi.Print("  ticks   : "); Efi.PrintDec((uint)Cpu.Ticks); Efi.Print("\n");
    }

    static void XhciCmd()
    {
        if (Xhci.KbdActive) { Efi.Print("  (xHCI is running the USB keyboard; reboot to rerun)\n"); return; }

        if (!Efi.Exited) { Efi.Print("  (boot normally, not via Esc: needs our page tables)\n"); return; }

        Pci.Scan();
        if (!Pci.XhciFound) { Efi.Print("  no xHCI controller\n"); return; }

        if (!Xhci.Ready && !Xhci.Init(Pci.XhciBus, Pci.XhciDev, Pci.XhciFn))
        {
            Efi.Print("  init failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n");
            return;
        }

        Xhci.DumpCaps();

        if (Xhci.Reset()) Efi.Print("  reset ok\n");
        else { Efi.Print("  reset FAILED: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); }

        Xhci.DumpOp();
    }

    static void XhciRunCmd()
    {
        if (Xhci.KbdActive) { Efi.Print("  (xHCI is running the USB keyboard; reboot to rerun)\n"); return; }

        if (!Efi.Exited) { Efi.Print("  (boot normally, not via Esc)\n"); return; }

        Pci.Scan();
        if (!Pci.XhciFound) { Efi.Print("  no xHCI controller\n"); return; }

        if (!Xhci.Ready && !Xhci.Init(Pci.XhciBus, Pci.XhciDev, Pci.XhciFn))
        { Efi.Print("  init failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }

        if (!Xhci.ResetDone && !Xhci.Reset())
        { Efi.Print("  reset failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }

        if (!Xhci.Start())
        { Efi.Print("  start failed: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }
        Efi.Print("  controller running\n");
        Xhci.DumpRings();

        if (Xhci.NoOp())
        {
            Efi.Print("  No-Op completed, code "); Efi.PrintDec(Xhci.LastCode);
            Efi.Print(Xhci.LastCode == 1 ? " (success)\n" : " (unexpected)\n");
        }
        else { Efi.Print("  No-Op FAILED: "); Efi.Print(Xhci.ErrText()); Efi.Print("\n"); return; }

        Xhci.ScanPorts();
        Efi.Print("  events skipped/drained: "); Efi.PrintDec(Xhci.Skipped);
        Efi.Print("/"); Efi.PrintDec(Xhci.Drain()); Efi.Print("\n");
    }

    static void StackInfo()
    {
        ulong here = 0;
        ulong sp = (ulong)&here;
        Efi.Print("  guard : "); Efi.PrintHex(KStack.Guard); Efi.Print("\n");
        Efi.Print("  guard is: "); Efi.Print(Paging.IsMapped(KStack.Guard) ? "MAPPED (bad!)\n" : "unmapped\n");
        Efi.Print("  range : "); Efi.PrintHex(KStack.Base); Efi.Print(" - "); Efi.PrintHex(KStack.Top); Efi.Print("\n");
        Efi.Print("  sp    : "); Efi.PrintHex(sp);
        Efi.Print(sp >= KStack.Base && sp < KStack.Top ? "  (on kernel stack)\n" : "  (NOT on kernel stack!)\n");
        Efi.Print("  used  : "); Efi.PrintDec((uint)(KStack.Top - sp)); Efi.Print(" bytes\n");
    }
}