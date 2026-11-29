using System.Runtime.InteropServices;
using SharpKernel.Cpu;

namespace SharpKernel.Memory;

/// <summary>
/// Low-level unmanaged memory fill, zero, and copy helpers.
/// </summary>
internal static unsafe class MemoryOperations
{
    /// <summary>Zeros the memory at <paramref name="destination"/> for the size of <typeparamref name="T"/>.</summary>
    public static void Zero<T>(T* destination) where T : unmanaged =>
        Fill(destination, 0, (ulong)sizeof(T));

    /// <summary>Copies the memory from <paramref name="source"/> to <paramref name="destination"/> for the size of <typeparamref name="T"/>.</summary>
    public static void Copy<T>(T* destination, T* source) where T : unmanaged =>
        Copy(destination, source, (ulong)sizeof(T));

    /// <summary>Fills <paramref name="byteCount"/> bytes at <paramref name="destination"/> with zeros.</summary>
    public static void Zero(void* destination, ulong byteCount) => Fill(destination, 0, byteCount);

    /// <summary>Fills <paramref name="byteCount"/> bytes at <paramref name="destination"/> with <paramref name="value"/>.</summary>
    public static void Fill(void* destination, byte value, ulong byteCount)
    {
        if (byteCount == 0)
        {
            return;
        }

        if (Processor.IsReady)
        {
            Processor.Memset(destination, value, byteCount);
            return;
        }

        byte* d = (byte*)destination;
        for (ulong i = 0; i < byteCount; i++)
        {
            d[i] = value;
        }
    }

    /// <summary>Copies <paramref name="byteCount"/> non-overlapping bytes from <paramref name="source"/> to <paramref name="destination"/>.</summary>
    public static void Copy(void* destination, void* source, ulong byteCount)
    {
        if (byteCount == 0)
        {
            return;
        }

        if (Processor.IsReady)
        {
            Processor.Memcpy(destination, source, byteCount);
            return;
        }

        byte* d = (byte*)destination;
        byte* s = (byte*)source;
        for (ulong i = 0; i < byteCount; i++)
        {
            d[i] = s[i];
        }
    }

    [UnmanagedCallersOnly(EntryPoint = "memset")]
    internal static void* Memset(void* dst, int c, nuint n)
    {
        byte* d = (byte*)dst;
        byte val = (byte)c;
        while (n > 0) { *d++ = val; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memcpy")]
    internal static void* Memcpy(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        while (n > 0) { *d++ = *s++; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memmove")]
    internal static void* Memmove(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        if (d < s)
        {
            while (n > 0) { *d++ = *s++; n--; }
        }
        else
        {
            while (n > 0) { n--; d[n] = s[n]; }
        }
        return dst;
    }
}