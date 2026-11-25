// InitLauncher.cs - starts init from the initrd. The kernel has no disk driver, so there is no other source.

static unsafe class InitLauncher
{
    // Runs init and returns when it exits (or at once if there is none).
    public static void Run()
    {
        if (!Initrd.Ready) { Efi.Print("init: no \\initrd.bin on the boot volume, kernel shell only\n"); return; }
        RunInitrd();
    }

    static bool RunInitrd()
    {
        Handle fh = default;
        if (!Initrd.OpenName("init.elf", &fh)) { Efi.Print("init: no init.elf in the initrd\n"); return false; }

        byte* strs = stackalloc byte[16];
        string nm = "init.elf";
        for (int i = 0; i < nm.Length; i++) strs[i] = (byte)nm[i];
        strs[nm.Length] = 0;
        uint* off = stackalloc uint[1];
        off[0] = 0;
        byte* ihb = stackalloc byte[56];
        Handle* ih = (Handle*)ihb;
        ih[0] = default;
        Initrd.FillRoot(ih);                          // slot 0 = the archive's directory
        byte* kind = stackalloc byte[1];
        kind[0] = 0;

        ElfLaunch l = default;
        l.Fh = &fh; l.Strs = strs; l.Off = off; l.Argc = 1; l.ArgBytes = (uint)nm.Length + 1;
        l.Handles = ih; l.Kinds = kind; l.HandleCount = 1; l.InputSlot = -1; l.Ambient = false;

        Elf.PendingInit = true;
        Channel* ic = null;
        ulong id = Elf.Build(&l, &ic, null, null);
        Elf.PendingInit = false;
        if (id == 0) { Efi.Print("init: start failed: "); Efi.Print(Elf.ErrText()); Efi.Print("\n"); return false; }

        Efi.Print("init: process "); Efi.PrintDec((uint)id); Efi.Print("\n");
        ulong code = 0;
        while (Procs.TakeExit(id, &code) == 0) Sched.Sleep(50);
        Input.ClearFocus();
        Efi.Print("init exited, kernel shell\n");
        return true;
    }
}