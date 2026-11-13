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

    // ------------------------------------------------------------ primitives

    public static void PutPixel(int x, int y, uint c)
    {
        if ((uint)x >= width || (uint)y >= height) return;
        fb[(ulong)y * stride + (ulong)x] = c;
    }

    public static void FillRect(int x, int y, int w, int h, uint c)
    {
        for (int j = 0; j < h; j++)
        {
            int yy = y + j;
            if ((uint)yy >= height) continue;
            uint* row = fb + (ulong)yy * stride;
            for (int i = 0; i < w; i++)
            {
                int xx = x + i;
                if ((uint)xx < width) row[xx] = c;
            }
        }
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
            uint* row = fb + (ulong)(y0 + r) * stride + (ulong)x0;
            for (int col = 0; col < 8; col++)
                row[col] = ((bits >> (7 - col)) & 1) != 0 ? Fg : Bg;
        }
    }

    // Underline cursor, drawn by XOR so it erases itself exactly.
    static void ShowCursor(bool on)
    {
        if (on == cursorOn) return;
        cursorOn = on;
        int x0 = Col * CellW;
        int y0 = Row * CellH;
        for (int j = CellH - 2; j < CellH; j++)
        {
            uint* row = fb + (ulong)(y0 + j) * stride + (ulong)x0;
            for (int i = 0; i < CellW; i++) row[i] ^= 0x00FFFFFFu;
        }
    }

    public static void Clear()
    {
        cursorOn = false;
        FillRect(0, 0, (int)width, (int)height, Bg);
        Col = 0; Row = 0;
        ShowCursor(true);
    }

    public static void Print(string s)
    {
        ShowCursor(false);
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            PutChar(c);
        }
        ShowCursor(true);
    }

    static void Scroll()
    {
        // Move everything up by one text row (forward copy is safe: dst < src).
        int rowsToCopy = (Rows - 1) * CellH;
        for (int y = 0; y < rowsToCopy; y++)
        {
            uint* dst = fb + (ulong)y * stride;
            uint* src = fb + (ulong)(y + CellH) * stride;
            for (uint x = 0; x < width; x++) dst[x] = src[x];
        }
        FillRect(0, rowsToCopy, (int)width, (int)height - rowsToCopy, Bg);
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
            FillRect(i * barW, y, barW, CellH, Bar(i));

        NewLine();
        ShowCursor(true);
    }
}