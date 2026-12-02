// UEFI GOP framebuffer console with 8x16 bitmap font, dirty-rect tracking, and RAM shadow buffering.

using SharpKernel.Boot;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Console;

/// <summary>UEFI GOP linear framebuffer text console with 8x16 bitmap glyphs, dirty-line tracking, and RAM shadow buffering.</summary>
internal static unsafe class FramebufferConsole
{
    public const int CellWidth = 8;
    public const int CellHeight = 16;

    private static uint* s_framebuffer;
    private static uint* s_shadowBuffer;
    private static int s_dirtyLineStart;
    private static int s_dirtyLineEnd;
    private static uint s_scanlineStride;
    private static bool s_cursorVisible;

    public static PhysicalAddress FrameBufferBase { get; private set; }
    public static ulong FrameBufferSize { get; private set; }
    public static bool IsEnabled { get; private set; }
    public static bool IsSuspended { get; private set; }
    public static int Columns { get; private set; }
    public static int Rows { get; private set; }
    public static int CursorColumn { get; set; }
    public static int CursorRow { get; set; }
    public static uint Width { get; private set; }
    public static uint Height { get; private set; }
    public static uint PixelFormat { get; private set; }
    public static uint ForegroundColor { get; set; }
    public static uint BackgroundColor { get; set; }

    /// <summary>Initializes the framebuffer console from the UEFI Graphics Output Protocol mode info and clears the screen.</summary>
    public static bool Initialize(EfiGraphicsOutput* gop)
    {
        if (gop == null || gop->Mode == null || gop->Mode->Info == null)
        {
            return false;
        }

        EfiGopMode* mode = gop->Mode;
        if (mode->Info->PixelFormat == EfiPixelFormat.BltOnly)
        {
            return false;
        }

        s_framebuffer = (uint*)mode->FrameBufferBase;
        s_shadowBuffer = s_framebuffer;
        FrameBufferBase = new PhysicalAddress(mode->FrameBufferBase);
        FrameBufferSize = mode->FrameBufferSize;
        s_scanlineStride = mode->Info->PixelsPerScanLine;
        Width = mode->Info->HorizontalResolution;
        Height = mode->Info->VerticalResolution;
        PixelFormat = mode->Info->PixelFormat;

        Columns = (int)Width / CellWidth;
        Rows = (int)Height / CellHeight;
        ForegroundColor = PackColor(204, 204, 204);
        BackgroundColor = PackColor(0, 0, 0);

        IsEnabled = true;
        Clear();
        return true;
    }

    /// <summary>Packs 8-bit RGB channels into a 32-bit pixel value matching the active framebuffer pixel format.</summary>
    public static uint PackColor(byte r, byte g, byte b)
    {
        if (PixelFormat == EfiPixelFormat.RedGreenBlueReserved8)
        {
            return (uint)r | ((uint)g << 8) | ((uint)b << 16);
        }

        return (uint)b | ((uint)g << 8) | ((uint)r << 16);
    }

    /// <summary>Allocates a write-back RAM shadow buffer for the framebuffer to accelerate scrolling and text rendering.</summary>
    public static bool InitializeShadowBuffer()
    {
        if (!IsEnabled || s_shadowBuffer != s_framebuffer)
        {
            return IsEnabled;
        }

        ulong byteCount = (ulong)s_scanlineStride * Height * sizeof(uint);
        PhysicalAddress shadow = PhysicalMemoryAllocator.AllocateContiguousPages((byteCount + 4095) / 4096);
        if (shadow.IsZero)
        {
            return false;
        }

        using (Locks.Console.Enter())
        {
            MemoryOperations.Copy(shadow.ToPointer<byte>(), s_framebuffer, byteCount);
            s_shadowBuffer = shadow.ToPointer<uint>();
            s_dirtyLineStart = 0;
            s_dirtyLineEnd = 0;
        }

        return true;
    }

    /// <summary>Copies a 32-bit pixel rectangle from <paramref name="source"/> to screen coordinates (<paramref name="x"/>, <paramref name="y"/>).</summary>
    public static void Blit(int x, int y, int width, int height, uint* source, uint sourceStride)
    {
        if (!IsEnabled || width <= 0 || height <= 0) return;

        using (Locks.Console.Enter())
        {
            SetCursorVisibility(false);
            FlushDirtyRect();
        }

        int x0 = x < 0 ? 0 : x;
        int x1 = x + width > (int)Width ? (int)Width : x + width;

        if (x1 > x0)
        {
            ulong rowBytes = (ulong)(x1 - x0) * sizeof(uint);
            for (int line = 0; line < height; line++)
            {
                int currentY = y + line;
                if ((uint)currentY >= Height) break;

                using (Locks.Console.Enter())
                {
                    ulong targetOffset = (ulong)currentY * s_scanlineStride + (ulong)x0;
                    uint* srcRow = source + (ulong)line * sourceStride + (ulong)(x0 - x);

                    MemoryOperations.Copy(s_shadowBuffer + targetOffset, srcRow, rowBytes);
                    if (s_shadowBuffer != s_framebuffer)
                    {
                        MemoryOperations.Copy(s_framebuffer + targetOffset, srcRow, rowBytes);
                    }
                }
            }
        }

        using (Locks.Console.Enter())
        {
            SetCursorVisibility(true);
            FlushDirtyRect();
        }
    }

    /// <summary>Fills the framebuffer with <see cref="BackgroundColor"/> and resets the cursor to (0, 0).</summary>
    public static void Clear()
    {
        if (IsSuspended) return;
        s_cursorVisible = false;
        FillRectangle(0, 0, (int)Width, (int)Height, BackgroundColor);
        CursorColumn = 0;
        CursorRow = 0;
        SetCursorVisibility(true);
        FlushDirtyRect();
    }

    /// <summary>Writes a null-terminated UTF-16 string to the framebuffer console.</summary>
    public static void WriteRaw(char* utf16NullTerminated)
    {
        if (IsSuspended) return;
        SetCursorVisibility(false);
        while (*utf16NullTerminated != '\0')
        {
            PutChar(*utf16NullTerminated);
            utf16NullTerminated++;
        }
        SetCursorVisibility(true);
        FlushDirtyRect();
    }

    /// <summary>Stops all text output to the screen (graphics mode). Kernel logs continue on serial.</summary>
    public static void Suspend()
    {
        if (!IsEnabled || IsSuspended) return;

        using (Locks.Console.Enter())
        {
            SetCursorVisibility(false);
            FlushDirtyRect();
            IsSuspended = true;
        }
    }

    /// <summary>Leaves graphics mode and repaints the text console from the RAM shadow buffer.</summary>
    public static void Resume()
    {
        if (!IsEnabled || !IsSuspended) return;

        using (Locks.Console.Enter())
        {
            IsSuspended = false;
            RefreshFromShadow();
        }
    }

    /// <summary>Lock-free resume for panic paths, so the panic message is visible.</summary>
    public static void ResumeForPanic()
    {
        if (!IsEnabled || !IsSuspended) return;
        IsSuspended = false;
        RefreshFromShadow();
    }

    private static void RefreshFromShadow()
    {
        if (s_shadowBuffer != s_framebuffer)
        {
            s_dirtyLineStart = 0;
            s_dirtyLineEnd = (int)Height;
            FlushDirtyRect();
        }
        SetCursorVisibility(true);
        FlushDirtyRect();
    }

    private static void MarkDirty(int y0, int y1)
    {
        if (s_shadowBuffer == s_framebuffer) return;
        if (y0 < 0) y0 = 0;
        if (y1 > (int)Height) y1 = (int)Height;
        if (y1 <= y0) return;

        if (s_dirtyLineEnd <= s_dirtyLineStart)
        {
            s_dirtyLineStart = y0;
            s_dirtyLineEnd = y1;
        }
        else
        {
            if (y0 < s_dirtyLineStart) s_dirtyLineStart = y0;
            if (y1 > s_dirtyLineEnd) s_dirtyLineEnd = y1;
        }
    }

    private static void FlushDirtyRect()
    {
        if (s_shadowBuffer != s_framebuffer && s_dirtyLineEnd > s_dirtyLineStart)
        {
            ulong offset = (ulong)s_dirtyLineStart * s_scanlineStride;
            ulong bytes = (ulong)(s_dirtyLineEnd - s_dirtyLineStart) * s_scanlineStride * sizeof(uint);
            MemoryOperations.Copy(s_framebuffer + offset, s_shadowBuffer + offset, bytes);
        }
        s_dirtyLineStart = 0;
        s_dirtyLineEnd = 0;
    }

    private static void FillRectangle(int x, int y, int width, int height, uint color)
    {
        for (int j = 0; j < height; j++)
        {
            int yy = y + j;
            if ((uint)yy >= Height) continue;
            uint* row = s_shadowBuffer + (ulong)yy * s_scanlineStride;
            for (int i = 0; i < width; i++)
            {
                int xx = x + i;
                if ((uint)xx < Width) row[xx] = color;
            }
        }
        MarkDirty(y, y + height);
    }

    private static int ParseHexNibble(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    private static void DrawChar(int column, int row, char ch)
    {
        int glyphIndex = ch - 32;
        if (glyphIndex < 0 || glyphIndex > 94) glyphIndex = '?' - 32;

        int x0 = column * CellWidth;
        int y0 = row * CellHeight;

        for (int r = 0; r < 16; r++)
        {
            int bits = (ParseHexNibble(Font8x16.Data[glyphIndex * 32 + r * 2]) << 4) |
                        ParseHexNibble(Font8x16.Data[glyphIndex * 32 + r * 2 + 1]);

            uint* targetRow = s_shadowBuffer + (ulong)(y0 + r) * s_scanlineStride + (ulong)x0;
            for (int col = 0; col < 8; col++)
            {
                targetRow[col] = ((bits >> (7 - col)) & 1) != 0 ? ForegroundColor : BackgroundColor;
            }
        }

        MarkDirty(y0, y0 + CellHeight);
    }

    private static void SetCursorVisibility(bool visible)
    {
        if (IsSuspended) return;
        if (visible == s_cursorVisible) return;
        s_cursorVisible = visible;

        int x0 = CursorColumn * CellWidth;
        int y0 = CursorRow * CellHeight;

        for (int j = CellHeight - 2; j < CellHeight; j++)
        {
            uint* row = s_shadowBuffer + (ulong)(y0 + j) * s_scanlineStride + (ulong)x0;
            for (int i = 0; i < CellWidth; i++)
            {
                row[i] ^= 0x00FFFFFFu;
            }
        }

        MarkDirty(y0 + CellHeight - 2, y0 + CellHeight);
    }

    private static void Scroll()
    {
        int linesToMove = (Rows - 1) * CellHeight;
        MemoryOperations.Copy(s_shadowBuffer, s_shadowBuffer + (ulong)CellHeight * s_scanlineStride, (ulong)linesToMove * s_scanlineStride * sizeof(uint));
        FillRectangle(0, linesToMove, (int)Width, (int)Height - linesToMove, BackgroundColor);
        MarkDirty(0, (int)Height);
    }

    private static void NewLine()
    {
        CursorColumn = 0;
        CursorRow++;
        if (CursorRow >= Rows)
        {
            Scroll();
            CursorRow = Rows - 1;
        }
    }

    private static void PutChar(char c)
    {
        if (c == '\r') { CursorColumn = 0; return; }
        if (c == '\n') { NewLine(); return; }
        if (c == '\b') { if (CursorColumn > 0) CursorColumn--; return; }

        DrawChar(CursorColumn, CursorRow, c);
        CursorColumn++;
        if (CursorColumn >= Columns) NewLine();
    }
}
