// Keyboard.cs - IRQ1 handler feeds a ring buffer; main code polls TryRead().

static unsafe class Keyboard
{
    // Index = scancode (0x00..0x39). \0 = no character.
    const string Lower = "\0\01234567890-=\b\tqwertyuiop[]\n\0asdfghjkl;'`\0\\zxcvbnm,./\0*\0 ";
    const string Upper = "\0\0!@#$%^&*()_+\b\tQWERTYUIOP{}\n\0ASDFGHJKL:\"~\0|ZXCVBNM<>?\0*\0 ";

    static byte* buf;
    static uint head, tail;      // head: written by IRQ, tail: written by main
    static bool shift, ext;

    public static bool Init()
    {
        ulong p = Pmm.AllocPage();
        if (p == 0) return false;
        buf = (byte*)p;
        return true;
    }

    public static void OnScanCode(byte sc)
    {
        if (sc == 0xE0) { ext = true; return; }
        if (ext) { ext = false; return; }          // arrows etc.: ignored for now

        bool brk = (sc & 0x80) != 0;
        int code = sc & 0x7F;

        if (code == 0x2A || code == 0x36) { shift = !brk; return; }
        if (brk || code >= 58) return;

        char c = shift ? Upper[code] : Lower[code];
        if (c == '\0') return;

        buf[head & 4095] = (byte)c;
        head++;
    }

    // Returns -1 if empty.
    public static int TryRead()
    {
        if (head == tail) return -1;
        byte c = buf[tail & 4095];
        tail++;
        return c;
    }
}