namespace UserSpace;

/// <summary>
/// Allocation-free ASCII string, hex, and integer helpers for user-space tools and drivers.
/// </summary>
public static unsafe class Ascii
{
    public static bool Equals(byte* a, string b)
    {
        int i = 0;
        for (; i < b.Length; i++)
        {
            if (a[i] != (byte)b[i])
            {
                return false;
            }
        }
        return a[i] == 0;
    }

    public static bool StartsWith(byte* text, string prefix)
    {
        for (int i = 0; i < prefix.Length; i++)
        {
            if (text[i] != (byte)prefix[i])
            {
                return false;
            }
        }
        return true;
    }

    public static int Copy(string source, byte* destination, int maxBytes)
    {
        int count = source.Length < maxBytes - 1 ? source.Length : maxBytes - 1;
        for (int i = 0; i < count; i++)
        {
            destination[i] = (byte)source[i];
        }
        destination[count] = 0;
        return count;
    }

    public static uint ParseUInt32(byte* text)
    {
        uint value = 0;
        while (*text == (byte)' ')
        {
            text++;
        }

        while (*text >= (byte)'0' && *text <= (byte)'9')
        {
            value = value * 10 + (uint)(*text - (byte)'0');
            text++;
        }

        return value;
    }

    public static void FormatHex(ulong value, byte* destination, int digits = 16)
    {
        destination[0] = (byte)'0';
        destination[1] = (byte)'x';
        for (int i = 0; i < digits; i++)
        {
            int nibble = (int)((value >> ((digits - 1 - i) * 4)) & 0xF);
            destination[2 + i] = (byte)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
        }
        destination[2 + digits] = 0;
    }

    public static void FormatByteHex(byte value, byte* destination)
    {
        int hi = value >> 4;
        int lo = value & 0xF;
        destination[0] = (byte)(hi < 10 ? '0' + hi : 'a' + (hi - 10));
        destination[1] = (byte)(lo < 10 ? '0' + lo : 'a' + (lo - 10));
        destination[2] = 0;
    }

    public static byte* FormatInt64(long value, byte* buffer, int bufferLength)
    {
        int pos = bufferLength - 1;
        buffer[pos] = 0;

        bool negative = value < 0;
        ulong unsigned = negative ? (ulong)(-value) : (ulong)value;
        if (unsigned == 0)
        {
            buffer[--pos] = (byte)'0';
        }

        while (unsigned > 0)
        {
            buffer[--pos] = (byte)('0' + (unsigned % 10));
            unsigned /= 10;
        }

        if (negative)
        {
            buffer[--pos] = (byte)'-';
        }

        return buffer + pos;
    }
}
