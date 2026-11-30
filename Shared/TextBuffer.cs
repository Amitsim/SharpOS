namespace SharpKernel.Abi;

public unsafe struct TextBuffer
{
    private byte* _data;
    private int _capacity;
    private int _length;
    private bool _truncated;

    public TextBuffer(byte* storage, int capacity)
    {
        _data = storage;
        _capacity = capacity;
        _length = 0;
        _truncated = false;
        if (capacity > 0) storage[0] = 0;
    }

    public byte* Data => _data;
    public int Length => _length;
    public bool Truncated => _truncated;

    public void Clear()
    {
        _length = 0;
        _truncated = false;
        if (_capacity > 0) _data[0] = 0;
    }

    public void AppendChar(byte c)
    {
        if (_capacity <= 0 || _length >= _capacity - 1) { _truncated = true; return; }
        _data[_length++] = c;
        _data[_length] = 0;
    }

    public void Append(string s)
    {
        for (int i = 0; i < s.Length; i++) AppendChar((byte)s[i]);
    }

    public void Append(byte* text)
    {
        if (text == null) return;
        while (*text != 0) AppendChar(*text++);
    }

    public void AppendUInt(ulong value)
    {
        byte* t = stackalloc byte[20];
        int n = 0;
        do { t[n++] = (byte)('0' + (int)(value % 10)); value /= 10; } while (value != 0);
        while (n > 0) AppendChar(t[--n]);
    }

    public void AppendInt(long value)
    {
        if (value < 0)
        {
            AppendChar((byte)'-');
            AppendUInt((ulong)(-(value + 1)) + 1);   // safe for long.MinValue
        }
        else
        {
            AppendUInt((ulong)value);
        }
    }

    /// <summary>Appends 0x-prefixed uppercase hex. <paramref name="digits"/> = 0 means minimal width.</summary>
    public void AppendHex(ulong value, int digits = 0)
    {
        Append("0x");
        if (digits <= 0)
        {
            digits = 1;
            for (ulong t = value >> 4; t != 0; t >>= 4) digits++;
        }
        if (digits > 16) digits = 16;

        for (int i = 0; i < digits; i++)
        {
            int nibble = (int)((value >> ((digits - 1 - i) * 4)) & 0xF);
            AppendChar((byte)(nibble < 10 ? '0' + nibble : 'A' + (nibble - 10)));
        }
    }

    /// <summary>Right-aligns a decimal number in <paramref name="width"/> columns.</summary>
    public void AppendPadded(ulong value, int width)
    {
        int digits = 1;
        for (ulong t = value / 10; t != 0; t /= 10) digits++;
        for (int i = digits; i < width; i++) AppendChar((byte)' ');
        AppendUInt(value);
    }

    public void AppendIPv4(uint raw)
    {
        AppendUInt((raw >> 24) & 0xFF); AppendChar((byte)'.');
        AppendUInt((raw >> 16) & 0xFF); AppendChar((byte)'.');
        AppendUInt((raw >> 8) & 0xFF); AppendChar((byte)'.');
        AppendUInt(raw & 0xFF);
    }
}
