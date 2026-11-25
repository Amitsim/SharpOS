namespace SharpKernel.Text;

/// <summary>
/// Allocation-free ASCII formatting and conversion helpers.
/// </summary>
public static unsafe class Ascii
{
    public static void FormatHex(ulong value, char* destination, int digits = 16)
    {
        destination[0] = '0';
        destination[1] = 'x';
        for (int i = 0; i < digits; i++)
        {
            int nibble = (int)((value >> ((digits - 1 - i) * 4)) & 0xF);
            destination[2 + i] = (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
        }
        destination[2 + digits] = '\0';
    }

    public static void FormatHexDigits(uint value, char* destination, int digits)
    {
        for (int i = 0; i < digits; i++)
        {
            int nibble = (int)((value >> ((digits - 1 - i) * 4)) & 0xF);
            destination[i] = (char)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10));
        }
        destination[digits] = '\0';
    }

    public static char* FormatUInt32(uint value, char* buffer, int bufferLength)
    {
        int pos = bufferLength - 1;
        buffer[pos] = '\0';
        if (value == 0)
        {
            buffer[--pos] = '0';
            return buffer + pos;
        }

        while (value != 0)
        {
            buffer[--pos] = (char)('0' + (int)(value % 10));
            value /= 10;
        }

        return buffer + pos;
    }

    public static int CopyToBytes(string source, byte* destination, int maxBytes)
    {
        int count = source.Length < maxBytes - 1 ? source.Length : maxBytes - 1;
        for (int i = 0; i < count; i++)
        {
            destination[i] = (byte)source[i];
        }
        destination[count] = 0;
        return count;
    }
}
