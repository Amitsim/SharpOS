namespace SharpOS.TestKit;

internal static unsafe class Out
{
    public static void Chr(char c) => TestPlatform.PutChar(c);

    public static void Str(string s)
    {
        for (int i = 0; i < s.Length; i++) TestPlatform.PutChar(s[i]);
    }

    public static void UDec(ulong v)
    {
        char* b = stackalloc char[20];
        int p = 20;
        if (v == 0) b[--p] = '0';
        while (v != 0) { b[--p] = (char)('0' + (int)(v % 10)); v /= 10; }
        for (; p < 20; p++) TestPlatform.PutChar(b[p]);
    }

    public static void Dec(long v)
    {
        if (v < 0) { Chr('-'); UDec((ulong)(-(v + 1)) + 1); }
        else UDec((ulong)v);
    }

    public static void Hex(ulong v)
    {
        Str("0x");
        int top = 15;
        while (top > 0 && ((v >> (top * 4)) & 0xF) == 0) top--;
        for (int i = top; i >= 0; i--)
        {
            int n = (int)((v >> (i * 4)) & 0xF);
            Chr((char)(n < 10 ? '0' + n : 'A' + n - 10));
        }
    }
}
