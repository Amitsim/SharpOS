namespace SharpOS;

/// <summary>
/// Unmanaged memory zero, fill, and copy utilities for user-space programs.
/// </summary>
public static unsafe class MemoryOperations
{
    public static void Zero<T>(T* destination) where T : unmanaged =>
    Fill(destination, 0, (ulong)sizeof(T));

    public static void Copy<T>(T* destination, T* source) where T : unmanaged =>
    Copy(destination, source, (ulong)sizeof(T));

    public static void Zero(void* destination, ulong byteCount) => Fill(destination, 0, byteCount);

    public static void Fill(void* destination, byte value, ulong byteCount)
    {
        byte* ptr = (byte*)destination;
        if (value == 0)
        {
            ulong words = byteCount / 8;
            ulong* wordPtr = (ulong*)ptr;

            for (ulong i = 0; i < words; i++)
            {
                wordPtr[i] = 0;
            }

            for (ulong i = words * 8; i < byteCount; i++)
            {
                ptr[i] = 0;
            }
            return;
        }

        for (ulong i = 0; i < byteCount; i++)
        {
            ptr[i] = value;
        }
    }

    public static void Copy(void* destination, void* source, ulong byteCount)
    {
        byte* d = (byte*)destination;
        byte* s = (byte*)source;
        for (ulong i = 0; i < byteCount; i++)
        {
            d[i] = s[i];
        }
    }
}