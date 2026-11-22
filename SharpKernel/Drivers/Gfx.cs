// Gfx.cs - step 4: GOP framebuffer, bitmap font, text console.
//
// Font: classic 8x8 public-domain glyphs (ASCII 0x20..0x7E), 8 bytes each, bit0 = leftmost
// pixel, stored as a hex string (16 hex chars per glyph) so it needs no static array init.
// Each font row is drawn SY pixels tall, so SY=2 gives 8x16 cells (SX=2,SY=2 gives 16x16).
// The data was typed from memory: if one glyph looks wrong, fix its 16-char line below.

static unsafe class Gfx
{
    public const int SX = 1, SY = 2;
    public const int CellW = 8, CellH = 16;

    public static ulong FbBase, FbSize;

    public static bool Enabled;
    public static int Cols, Rows, Col, Row;
    public static uint Fg, Bg;

    static uint* fb;
    static uint* sh;                 // drawing target: the RAM shadow, or fb itself until InitShadow()
    static int dirtyLo, dirtyHi;     // dirty scanline range [lo, hi) in the shadow; hi <= lo = clean
    static uint stride;     // pixels per scanline
    static uint width, height, format;
    static bool cursorOn;

    // ------------------------------------------------------------ setup

    public static bool Init()
    {
        EfiGuid g = EfiGuids.GraphicsOutput();
        EfiGraphicsOutput* gop = null;
        ulong st = Efi.ST->BootServices->LocateProtocol(&g, null, (void**)&gop);
        if (EfiStatus.IsError(st) || gop == null) return false;

        EfiGopMode* m = gop->Mode;
        if (m->Info->PixelFormat == EfiPixelFormat.BltOnly) return false;

        fb = (uint*)m->FrameBufferBase;
        sh = fb;
        FbBase = m->FrameBufferBase;
        FbSize = m->FrameBufferSize;
        stride = m->Info->PixelsPerScanLine;
        width = m->Info->HorizontalResolution;
        height = m->Info->VerticalResolution;
        format = m->Info->PixelFormat;

        Cols = (int)width / CellW;
        Rows = (int)height / CellH;
        Fg = Color(204, 204, 204);
        Bg = Color(0, 0, 0);

        Enabled = true;
        Clear();
        return true;
    }

    // Packs r,g,b into a pixel for whichever format the firmware gave us.
    public static uint Color(byte r, byte g, byte b)
    {
        if (format == EfiPixelFormat.RedGreenBlueReserved8)
            return (uint)r | ((uint)g << 8) | ((uint)b << 16);
        return (uint)b | ((uint)g << 8) | ((uint)r << 16);   // BGRx (also our fallback for bitmask)
    }

    public static uint ScreenWidth() => width;
    public static uint ScreenHeight() => height;
    public static uint PixelFormat() => format;

    static void Mark(int y0, int y1)
    {
        if (sh == fb) return;
        if (y0 < 0) y0 = 0;
        if (y1 > (int)height) y1 = (int)height;
        if (y1 <= y0) return;
        if (dirtyHi <= dirtyLo) { dirtyLo = y0; dirtyHi = y1; }
        else { if (y0 < dirtyLo) dirtyLo = y0; if (y1 > dirtyHi) dirtyHi = y1; }
    }

    // Copies the dirty scanlines shadow -> framebuffer (write-only to VRAM). Caller holds ConsoleLock if one is in use.
    static void Flush()
    {
        if (sh != fb && dirtyHi > dirtyLo)
        {
            ulong off = (ulong)dirtyLo * stride;
            ulong bytes = (ulong)(dirtyHi - dirtyLo) * stride * 4;
            Heap.Copy(fb + off, sh + off, bytes);
        }
        dirtyLo = 0; dirtyHi = 0;
    }

    // Call after Heap.Init (needs Pmm, Locks and Cpu.Ready). Same stride as the framebuffer, so offsets are identical.
    public static bool InitShadow()
    {
        if (!Enabled) return false;
        if (sh != fb) return true;
        ulong bytes = (ulong)stride * height * 4;
        ulong a = Pmm.AllocPages((bytes + 4095) / 4096);
        if (a == 0) return false;

        SpinLock* l = Locks.ConsoleLock();
        ulong f = Lock.Acquire(l);
        Heap.Copy((void*)a, fb, bytes);          // one-time read of VRAM keeps the boot text on screen
        sh = (uint*)a;
        dirtyLo = 0; dirtyHi = 0;
        Lock.Release(l, f);
        return true;
    }

    public static void Blit(int x, int y, int w, int h, uint* src, uint srcStride)
    {
        if (!Enabled || w <= 0 || h <= 0) return;
        SpinLock* l = Locks.ConsoleLock();
        ulong f = Lock.Acquire(l);
        ShowCursor(false);
        Flush();
        Lock.Release(l, f);

        int x0 = x < 0 ? 0 : x;
        int x1 = x + w > (int)width ? (int)width : x + w;
        if (x1 > x0)
        {
            for (int j = 0; j < h; j++)
            {
                if ((uint)(y + j) >= height) break;
                f = Lock.Acquire(l);                                   // per row: keeps IF-off time short
                ulong off = (ulong)(y + j) * stride + (ulong)x0;
                uint* s = src + (ulong)j * srcStride + (ulong)(x0 - x);
                ulong bytes = (ulong)(x1 - x0) * 4;
                Heap.Copy(sh + off, s, bytes);                         // keep the shadow in sync...
                if (sh != fb) Heap.Copy(fb + off, s, bytes);           // ...and write the screen straight from the source
                Lock.Release(l, f);
            }
        }

        f = Lock.Acquire(l);
        ShowCursor(true);
        Flush();
        Lock.Release(l, f);
    }
    // ------------------------------------------------------------ primitives

    public static void PutPixel(int x, int y, uint c)
    {
        if ((uint)x >= width || (uint)y >= height) return;
        ulong i = (ulong)y * stride + (ulong)x;
        sh[i] = c;
        if (sh != fb) fb[i] = c;
    }

    static void FillRectSh(int x, int y, int w, int h, uint c)
    {
        for (int j = 0; j < h; j++)
        {
            int yy = y + j;
            if ((uint)yy >= height) continue;
            uint* row = sh + (ulong)yy * stride;
            for (int i = 0; i < w; i++)
            {
                int xx = x + i;
                if ((uint)xx < width) row[xx] = c;
            }
        }
        Mark(y, y + h);
    }

    public static void FillRect(int x, int y, int w, int h, uint c)
    {
        FillRectSh(x, y, w, h, c);
        Flush();
    }
    // ------------------------------------------------------------ text

    static int Hex(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    // cx, cy are in character cells.
    public static void DrawChar(int cx, int cy, char ch)
    {
        int g = ch - 32;
        if (g < 0 || g > 94) g = '?' - 32;

        int x0 = cx * CellW;
        int y0 = cy * CellH;

        for (int r = 0; r < 16; r++)
        {
            int bits = (Hex(Font8x16.Data[g * 32 + r * 2]) << 4) | Hex(Font8x16.Data[g * 32 + r * 2 + 1]);
            uint* row = sh + (ulong)(y0 + r) * stride + (ulong)x0;
            for (int col = 0; col < 8; col++)
                row[col] = ((bits >> (7 - col)) & 1) != 0 ? Fg : Bg;
        }
        Mark(y0, y0 + 16);
    }

    static void ShowCursor(bool on)
    {
        if (on == cursorOn) return;
        cursorOn = on;
        int x0 = Col * CellW;
        int y0 = Row * CellH;
        for (int j = CellH - 2; j < CellH; j++)
        {
            uint* row = sh + (ulong)(y0 + j) * stride + (ulong)x0;
            for (int i = 0; i < CellW; i++) row[i] ^= 0x00FFFFFFu;    // RAM read-modify-write now, not VRAM
        }
        Mark(y0 + CellH - 2, y0 + CellH);
    }

    public static void Clear()
    {
        cursorOn = false;
        FillRectSh(0, 0, (int)width, (int)height, Bg);
        Col = 0; Row = 0;
        ShowCursor(true);
        Flush();
    }

    public static void Print(string s)
    {
        ShowCursor(false);
        for (int i = 0; i < s.Length; i++) PutChar(s[i]);
        ShowCursor(true);
        Flush();
    }

    static void Scroll()
    {
        int rowsToCopy = (Rows - 1) * CellH;
        // One memmove (forward, dst < src, so overlap is safe). In the shadow this never touches VRAM.
        Heap.Copy(sh, sh + (ulong)CellH * stride, (ulong)rowsToCopy * stride * 4);
        FillRectSh(0, rowsToCopy, (int)width, (int)height - rowsToCopy, Bg);
        Mark(0, (int)height);
    }
    static void NewLine()
    {
        Col = 0;
        Row++;
        if (Row >= Rows) { Scroll(); Row = Rows - 1; }
    }

    static void PutChar(char c)
    {
        if (c == '\r') { Col = 0; return; }
        if (c == '\n') { NewLine(); return; }
        if (c == '\b') { if (Col > 0) Col--; return; }   // move left only; caller overwrites

        DrawChar(Col, Row, c);
        Col++;
        if (Col >= Cols) NewLine();
    }

    // Null-terminated UTF-16, same contract as ConOut->OutputString.
    public static void Write(char* s)
    {
        ShowCursor(false);
        while (*s != '\0') { PutChar(*s); s++; }
        ShowCursor(true);
        Flush();
    }
    // ------------------------------------------------------------ demo

    static uint Bar(int i)
    {
        switch (i)
        {
            case 0: return Color(255, 255, 255);
            case 1: return Color(255, 0, 0);
            case 2: return Color(0, 255, 0);
            case 3: return Color(0, 0, 255);
            case 4: return Color(255, 255, 0);
            case 5: return Color(0, 255, 255);
            case 6: return Color(255, 0, 255);
            default: return Color(128, 128, 128);
        }
    }

    // Draws 8 color bars across the screen, one text row tall, at the cursor row, then moves down.
    public static void ColorBars()
    {
        ShowCursor(false);

        int barW = (int)width / 8;
        int y = Row * CellH;

        for (int i = 0; i < 8; i++)
            FillRectSh(i * barW, y, barW, CellH, Bar(i));

        NewLine();
        ShowCursor(true);
        Flush();
    }
}

// generated by bdf2cs.py from Spleen 8x16 (BSD 2-Clause, (c) Frederic Cambus).
// ASCII 0x20..0x7E, 16 bytes per glyph (32 hex chars), bit 7 = leftmost pixel.
static class Font8x16
{
    public const string Data =
        "00000000000000000000000000000000" + // 20  
        "00001818181818181800181800000000" + // 21 !
        "00666666660000000000000000000000" + // 22 dquote
        "00006C6CFE6C6C6C6CFE6C6C00000000" + // 23 #
        "00107ED0D0D07C16161616FC10000000" + // 24 $
        "000006666C0C18183036666000000000" + // 25 %
        "0000386C6C6C3870DACCCC7A00000000" + // 26 &
        "00181818180000000000000000000000" + // 27 '
        "000E183030606060603030180E000000" + // 28 (
        "0070180C0C060606060C0C1870000000" + // 29 )
        "00000000663C18FF183C660000000000" + // 2A *
        "000000000018187E1818000000000000" + // 2B +
        "00000000000000000000181830000000" + // 2C ,
        "000000000000007E0000000000000000" + // 2D -
        "00000000000000000000181800000000" + // 2E .
        "0006060C0C181830306060C0C0000000" + // 2F /
        "00007CC6C6CEDEF6E6C6C67C00000000" + // 30 0
        "00001838785818181818187E00000000" + // 31 1
        "00007CC606060C183060C6FE00000000" + // 32 2
        "00007CC606063C060606C67C00000000" + // 33 3
        "0000C0C0CCCCCCCCFE0C0C0C00000000" + // 34 4
        "0000FEC6C0C0FC060606C67C00000000" + // 35 5
        "00007CC6C0C0FCC6C6C6C67C00000000" + // 36 6
        "0000FEC606060C183030303000000000" + // 37 7
        "00007CC6C6C67CC6C6C6C67C00000000" + // 38 8
        "00007CC6C6C6C67E0606C67C00000000" + // 39 9
        "00000000001818000000181800000000" + // 3A :
        "00000000001818000000181830000000" + // 3B ;
        "0000060C1830606030180C0600000000" + // 3C <
        "00000000007E00007E00000000000000" + // 3D =
        "00006030180C06060C18306000000000" + // 3E >
        "00007CC6060C18303000303000000000" + // 3F ?
        "0000007CC2DADADADADEC07C00000000" + // 40 @
        "00007CC6C6C6FEC6C6C6C6C600000000" + // 41 A
        "0000FCC6C6C6FCC6C6C6C6FC00000000" + // 42 B
        "00007EC0C0C0C0C0C0C0C07E00000000" + // 43 C
        "0000FCC6C6C6C6C6C6C6C6FC00000000" + // 44 D
        "00007EC0C0C0F8C0C0C0C07E00000000" + // 45 E
        "00007EC0C0C0F8C0C0C0C0C000000000" + // 46 F
        "00007EC0C0C0DEC6C6C6C67E00000000" + // 47 G
        "0000C6C6C6C6FEC6C6C6C6C600000000" + // 48 H
        "00007E18181818181818187E00000000" + // 49 I
        "00007E1818181818181818F000000000" + // 4A J
        "0000C6C6C6CCF8CCC6C6C6C600000000" + // 4B K
        "0000C0C0C0C0C0C0C0C0C07E00000000" + // 4C L
        "0000C6EEFED6C6C6C6C6C6C600000000" + // 4D M
        "0000C6C6E6E6D6D6CECEC6C600000000" + // 4E N
        "00007CC6C6C6C6C6C6C6C67C00000000" + // 4F O
        "0000FCC6C6C6FCC0C0C0C0C000000000" + // 50 P
        "00007CC6C6C6C6C6C6D6D67C180C0000" + // 51 Q
        "0000FCC6C6C6FCC6C6C6C6C600000000" + // 52 R
        "00007EC0C0C07C06060606FC00000000" + // 53 S
        "0000FF18181818181818181800000000" + // 54 T
        "0000C6C6C6C6C6C6C6C6C67E00000000" + // 55 U
        "0000C6C6C6C6C6C6C66C381000000000" + // 56 V
        "0000C6C6C6C6C6C6D6FEEEC600000000" + // 57 W
        "0000C6C6C66C386CC6C6C6C600000000" + // 58 X
        "0000C6C6C6C67E06060606FC00000000" + // 59 Y
        "0000FE06060C183060C0C0FE00000000" + // 5A Z
        "003E303030303030303030303E000000" + // 5B [
        "00C0C06060303018180C0C0606000000" + // 5C bslash
        "007C0C0C0C0C0C0C0C0C0C0C7C000000" + // 5D ]
        "0010386CC60000000000000000000000" + // 5E ^
        "0000000000000000000000000000FE00" + // 5F _
        "0030180C000000000000000000000000" + // 60 `
        "00000000007C067EC6C6C67E00000000" + // 61 a
        "0000C0C0C0FCC6C6C6C6C6FC00000000" + // 62 b
        "00000000007EC0C0C0C0C07E00000000" + // 63 c
        "00000606067EC6C6C6C6C67E00000000" + // 64 d
        "00000000007EC6C6FEC0C07E00000000" + // 65 e
        "00001E3030307C303030303000000000" + // 66 f
        "00000000007EC6C6C6C6C67C0606FC00" + // 67 g
        "0000C0C0C0FCC6C6C6C6C6C600000000" + // 68 h
        "00001818003818181818181C00000000" + // 69 i
        "00001818001818181818181818187000" + // 6A j
        "0000C0C0C0CCD8F0F0D8CCC600000000" + // 6B k
        "00003030303030303030301C00000000" + // 6C l
        "0000000000ECD6D6D6D6C6C600000000" + // 6D m
        "0000000000FCC6C6C6C6C6C600000000" + // 6E n
        "00000000007CC6C6C6C6C67C00000000" + // 6F o
        "0000000000FCC6C6C6C6C6FCC0C0C000" + // 70 p
        "00000000007EC6C6C6C6C67E06060600" + // 71 q
        "00000000007EC6C0C0C0C0C000000000" + // 72 r
        "00000000007EC0C07C0606FC00000000" + // 73 s
        "00003030307C30303030301E00000000" + // 74 t
        "0000000000C6C6C6C6C6C67E00000000" + // 75 u
        "0000000000C6C6C6C66C381000000000" + // 76 v
        "0000000000C6C6D6D6D6D66E00000000" + // 77 w
        "0000000000C66C38386CC6C600000000" + // 78 x
        "0000000000C6C6C6C6C6C67E0606FC00" + // 79 y
        "0000000000FE060C183060FE00000000" + // 7A z
        "000E181818187070181818180E000000" + // 7B {
        "00181818181818181818181818000000" + // 7C |
        "0070181818180E0E1818181870000000" + // 7D }
        "000000000000327E4C00000000000000"; // 7E ~
}