using SharpKernel.Boot;

namespace SharpKernel.Console;

/// <summary>
/// Bridge that maps legacy Efi.Print / Efi.WaitKey calls from Shell.cs to KernelConsole.
/// </summary>
public static unsafe class EfiCompat
{
    public static EfiSystemTable* ST => KernelConsole.SystemTable;

    public static void Print(string s) => KernelConsole.Write(s);
    public static void Print(char* s) => KernelConsole.WriteRaw(s);
    public static void PrintRaw(char* s) => KernelConsole.WriteRaw(s);
    public static void PrintHex(ulong v) => KernelConsole.WriteHex(v);
    public static void PrintDec(uint v) => KernelConsole.WriteDecimal(v);
    public static void Clear() => KernelConsole.Clear();
    public static EfiInputKey WaitKey() => KernelConsole.ReadKeyBlocking();
    public static void Halt() => KernelConsole.HaltForever();
}
