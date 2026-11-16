// Input.cs - Phase 7: keyboard input as events on a channel, instead of a byte stream.

static unsafe class Input
{
    public const uint EvKeyDown = 1, EvKeyUp = 2;

    public static Channel* Focus;      // guarded by RingMutex: the kernel's send end of the focused channel
    public static uint Active;         // read from IRQ context (Keyboard): 1 while an app owns the keyboard

    // RingMutex held.
    public static void SetFocusLocked(Channel* c)
    {
        Keyboard.FlushEvents();
        Channel* old = Focus;
        Focus = c;
        Active = 1;
        if (old != null) Channels.CloseEnd(null, old, 0);
    }

    // Thread context. Takes over the keyboard. c = the channel's kernel end (from Channels.CreateKernel);
    // the previous focus, if any, is released.
    public static void SetFocus(Channel* c)
    {
        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        SetFocusLocked(c);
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

    // OpInputOpen (no args) -> slot of the receive end. Ring worker, RingMutex held. Trusted processes only.
    public static int DoOpen(Proc* p)
    {
        if (p->Trusted == 0) return Rings.ENoCap;
        if (p->Handles == null) return Rings.EInval;
        int slot = Handles.Alloc(p);
        if (slot < 0) return Rings.EBusy;
        Channel* c = Channels.CreateKernel(p->Handles + slot);
        if (c == null) return Rings.ENoMem;
        p->Handles[slot].Rights |= Handles.RTransfer;      // init can hand it to a child
        SetFocusLocked(c);
        return slot;
    }

    // Keyboard.InputThread calls this every tick.
    public static void Pump()
    {
        if (Active == 0) return;

        Mutex* m = Locks.RingMutex();
        Mutex.Acquire(m);
        Channel* c = Focus;
        if (c != null && c->Open1 == 0)                     // the holder died: give the keyboard back
        {
            Focus = null; Active = 0;
            Channels.CloseEnd(null, c, 0);
            c = null;
        }
        if (c != null)
        {
            uint* ev = stackalloc uint[5 * 16];
            uint n = 0;
            while (n < 16 && Keyboard.PopEvent(ev + n * 5)) n++;
            for (uint i = 0; i < n; i++)
            {
                uint* e = ev + i * 5;
                if (e[0] == EvKeyDown && e[1] == (uint)'c' && (e[2] & Keyboard.ModCtrl) != 0 && Kill(c)) continue;
                Channels.KernelSend(c, e[0], e + 1, 4);
            }
        }
        Mutex.Release(m);
    }

    // RingMutex held. true = the key was consumed.
    static bool Kill(Channel* c)
    {
        Proc* p = Rings.HolderOf(c);
        if (p == null || p->Main == null || p->Main->State == ThreadState.Dead) return true;
        if (p->Trusted != 0) return false;                  // init sees ctrl-c as an ordinary key
        Efi.Print("  [input] ctrl-c: killing process "); Efi.PrintDec((uint)p->Id); Efi.Print("\n");
        Sched.Complete(&p->Done, p->Main, true, 0);
        return true;
    }
}