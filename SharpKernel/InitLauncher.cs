static unsafe class InitLauncher
{
    const string Prog = "init.elf";
    const string Line = "init.elf @+/";                   // slot 0 = the volume root

    static void ToChars(string s, char* d)
    {
        for (int i = 0; i < s.Length; i++) d[i] = s[i];
        d[s.Length] = '\0';
    }

    static bool RunInitrd()
    {
        Handle fh = default, root = default;
        if (!Initrd.OpenName(Prog, &fh)) { Efi.Print("init: initrd has no init.elf\n"); return false; }
        Initrd.FillRoot(&root);

        byte* strs = stackalloc byte[16];
        for (int i = 0; i < Prog.Length; i++) strs[i] = (byte)Prog[i];
        strs[Prog.Length] = 0;
        uint off = 0;
        byte kind = 0;

        ElfLaunch l = default;
        l.Fh = &fh;
        l.Strs = strs;
        l.Off = &off;
        l.Argc = 1;
        l.ArgBytes = (uint)(Prog.Length + 1);
        l.Handles = &root;
        l.Kinds = &kind;
        l.HandleCount = 1;
        l.InputSlot = -1;
        l.Ambient = false;

        Elf.PendingInit = true;
        Channel* ic = null;
        uint er = 0;
        ulong id = Elf.Build(&l, &ic, null, &er);
        Elf.PendingInit = false;
        if (id == 0) { Elf.Err = er; Efi.Print("init: start failed: "); Efi.Print(Elf.ErrText()); Efi.Print("\n"); return false; }

        Efi.Print("init: process "); Efi.PrintDec((uint)id); Efi.Print(" (from initrd)\n");
        ulong code = 0;
        while (Procs.TakeExit(id, &code) == 0) Sched.Sleep(50);
        Input.ClearFocus();
        Efi.Print("init exited, kernel shell\n");
        return true;
    }

#if !USERDISK
    // Thread context. Mounts the first FAT32 partition that has init.elf in its root.
    static bool FindVolume()
    {
        if (!Nvme.Ready && !Nvme.Init(0)) return false;
        if (!Gpt.Valid && !Gpt.Load()) return false;

        char* path = stackalloc char[16];
        ToChars(Prog, path);
        for (uint part = 1; part <= Gpt.Entries; part++)
        {
            byte* e = Gpt.Entry(part - 1);
            if (e == null || !Gpt.IsUsed(e)) continue;
            if (!Fat.Mount(part)) continue;
            Handle h = default;
            if (Files.OpenPath(path, Prog.Length, &h) == 0 && h.Is(HandleKind.File)) return true;
        }
        return false;
    }
#endif

    // Runs init and returns when it exits (or at once if there is none).
    public static void Run()
    {
        if (Initrd.Ready && RunInitrd()) return;
#if USERDISK
        Efi.Print("init: no initrd and this kernel has no disk driver\n");
        return;
#else
        if (!FindVolume()) { Efi.Print("init: no volume with init.elf, kernel shell only\n"); return; }

        char* cmd = stackalloc char[32];
        ToChars(Line, cmd);
        Elf.PendingInit = true;
        ulong id = Elf.Start(cmd, Line.Length, ambient: false);
        Elf.PendingInit = false;
        if (id == 0) { Efi.Print("init: start failed: "); Efi.Print(Elf.ErrText()); Efi.Print("\n"); return; }

        Efi.Print("init: process "); Efi.PrintDec((uint)id); Efi.Print("\n");
        ulong code = 0;
        while (Procs.TakeExit(id, &code) == 0) Sched.Sleep(50);
        Input.ClearFocus();
        Efi.Print("init exited, kernel shell\n");
#endif
    }
}