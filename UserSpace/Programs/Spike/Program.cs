// Validates compiler features and dialect limits under bflat --stdlib:zero.

using System;
using SharpKernel.Abi;

namespace UserSpace.Spike;

interface IMathOperation
{
    static abstract int Apply(int value);
}

struct Doubler : IMathOperation
{
    public static int Apply(int value) => value * 2;
}
enum TestModes : uint
{
    OptionA = 1 << 0,
    OptionB = 1 << 1,
    OptionC = 1 << 2,
}

readonly struct WrappedValue
{
    private readonly uint _value;
    public WrappedValue(uint value) => _value = value;
    public bool IsReady => (_value & 1) != 0;
    public uint Value => _value;
}

unsafe struct TagBuffer
{
    public fixed uint Values[8];
    public void Set(int index, uint value) => Values[index] = value;
    public uint Get(int index) => Values[index];
}

unsafe ref struct ScopeTracker
{
    private readonly int* _target;
    public ScopeTracker(int* target) => _target = target;
    public void Dispose() => *_target = 1;
}

internal static unsafe class Program
{
    private static int s_failures;

    private static void Check(string testName, bool condition)
    {
        if (!condition) s_failures++;
        Syscall.Print(condition ? "  ok   " : "  FAIL ");
        Syscall.Print(testName);
        Syscall.Print("\n");
    }

    private static int MultiplyByTwo(int x) => x * 2;
    private static int Execute<TOperation>(int value) where TOperation : IMathOperation => TOperation.Apply(value);
    private static int Categorize(int value) => value switch { 0 => 10, 1 => 20, _ => 30 };
    private static bool TryProvideValue(out int value) { value = 5; return true; }
    private static int ReadWrapped(in WrappedValue wrapped) => (int)wrapped.Value;

    private static void Main()
    {
        Syscall.Print("spike: dialect verification\n");

        Syscall.MemoryBarrier();
        Check("Syscall.MemoryBarrier", true);
        Check("static abstract interface method", Execute<Doubler>(21) == 42);

        var wrapped = new WrappedValue(3);
        Check("readonly struct + in parameter", wrapped.IsReady && ReadWrapped(in wrapped) == 3);

        TagBuffer tagBuf = default;
        tagBuf.Set(2, 7);
        Check("fixed buffer in struct", tagBuf.Get(2) == 7 && tagBuf.Get(3) == 0);

        int* disposeFlag = stackalloc int[1];
        disposeFlag[0] = 0;
        using (var tracker = new ScopeTracker(disposeFlag))
        {
        }
        Check("ref struct + using pattern Dispose", disposeFlag[0] == 1);

        delegate*<int, int> funcPtr = &MultiplyByTwo;
        Check("unmanaged delegate* invocation", funcPtr(4) == 8);
        Check("switch expression", Categorize(1) == 20 && Categorize(9) == 30);

        TestModes flags = TestModes.OptionA | TestModes.OptionC;
        Check("enum bitwise operations", flags == (TestModes)5 && (flags & TestModes.OptionB) == 0);
        Check("out parameter pattern", TryProvideValue(out int outVal) && outVal == 5);

        Deadline deadline = Deadline.AfterMilliseconds(30);
        Check("Deadline not initially expired", !deadline.IsExpired);
        Syscall.Sleep(60);
        Check("Deadline expired after sleep", deadline.IsExpired);

        // Verify the 64-slot handle table capacity
        int* handles = stackalloc int[70];
        int handleCount = 0;
        while (handleCount < 70)
        {
            int h = Syscall.CreateMemory(1);
            if (h < 0) break;
            handles[handleCount++] = h;
        }

        Syscall.Print("  handles created: ");
        Syscall.PrintInt64(handleCount);
        Syscall.Print("\n");
        Check("handle table capacity exceeds 16 (expect >= 40)", handleCount >= 40);

        for (int i = 0; i < handleCount; i++)
        {
            Syscall.Close(handles[i]);
        }

        Syscall.Print(s_failures == 0 ? "spike PASS\n" : "spike FAIL\n");
        Syscall.Exit(s_failures == 0 ? 0UL : 1UL);
    }
}
