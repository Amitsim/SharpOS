// Input.cs - Phase 7: keyboard input as events on a channel, instead of a byte stream.
//
// A program that wants the keyboard is launched with `@:input` (see Elf.cs). The kernel creates a channel,
// the program gets the receive end as a startup handle, the kernel keeps the send end and gives the
// program the FOCUS: while it runs, key events go to its channel and the shell receives nothing.
//
// Message: Type = EvKeyDown / EvKeyUp, Len = 16, payload { u32 key, u32 mods, i32 x, i32 y } (x, y are
// reserved for a mouse, 0 for keys).
//   key  : printable keys are their ASCII character after shift ('A', '!', '\n', '\b', '\t', ' ');
//          the rest are Keyboard.KeyEsc, KeyUp, KeyDown, KeyLeft, KeyRight, KeyHome, KeyEnd, KeyPgUp,
//          KeyPgDn, KeyIns, KeyDel, KeyF1 + n.
//   mods : Keyboard.ModShift | ModCtrl | ModAlt
// Key repeat arrives as repeated KeyDown.
//
// Ctrl+C is taken by the kernel: it kills the process that holds the focus (so a program that never reads
// its events cannot lock the keyboard). The shell takes the focus back when `run` returns.
//
// Producer side: the IRQ / USB poll code only fills Keyboard's event ring (cheap, no locks that sleep).
// Pump() runs in the input thread, moves events into the channel under RingMutex and wakes a parked reader.

static unsafe class Input
{
    public const uint EvKeyDown = 1, EvKeyUp = 2;

    public static Channel* Focus;      // guarded by RingMutex: the kernel's send end of the focused channel
    public static uint Active;         // read from IRQ context (Keyboard): 1 while an app owns the keyboard

    // Thread context. Takes over the keyboard. c = the channel's kernel end (from Channels.CreateKernel);
    // the previous focus, if any, is released.
    public static void SetFocus(Channel* c)
    {
        Keyboard.FlushEvents();
        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        Channel* old = Focus;
        Focus = c;
        Active = 1;
        if (old != null) Channels.CloseEnd(null, old, 0);
        Mutex.Release(m);
    }

    // Thread context. Gives the keyboard back to the shell.
    public static void ClearFocus()
    {
        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        Active = 0;
        Channel* old = Focus;
        Focus = null;
        if (old != null) Channels.CloseEnd(null, old, 0);
        Mutex.Release(m);
        Keyboard.FlushEvents();
    }

    // Thread context. The channel was created but the process never started: nobody will take the focus.
    public static void ReleaseUnused(Channel* c)
    {
        if (c != null) Channels.CloseKernelEnd(c);
    }

    // Keyboard.InputThread calls this every tick.
    public static void Pump()
    {
        if (Active == 0) return;

        uint* ev = stackalloc uint[5 * 16];                        // 16 events of { type, key, mods, x, y }
        uint n = 0;
        while (n < 16 && Keyboard.PopEvent(ev + n * 5)) n++;
        if (n == 0) return;

        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        Channel* c = Focus;
        if (c != null)
        {
            for (uint i = 0; i < n; i++)
            {
                uint* e = ev + i * 5;
                if (e[0] == EvKeyDown && e[1] == (uint)'c' && (e[2] & Keyboard.ModCtrl) != 0) { Kill(c); continue; }
                Channels.KernelSend(c, e[0], e + 1, 4);
            }
        }
        Mutex.Release(m);
    }

    // RingMutex held.
    static void Kill(Channel* c)
    {
        Proc* p = Rings.HolderOf(c);
        if (p == null || p->Main == null || p->Main->State == ThreadState.Dead) return;
        Efi.Print("  [input] ctrl-c: killing process "); Efi.PrintDec((uint)p->Id); Efi.Print("\n");
        Sched.Complete(&p->Done, p->Main, true, 0);
    }
}