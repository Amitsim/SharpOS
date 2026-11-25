// Phase 3a acceptance test: validates multi-object waiting across Channels and Processes.

using SharpKernel.Abi;

namespace UserSpace.WaitAny;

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

    private static void RunPeer()
    {
        Syscall.Sleep(50);
        uint* message = stackalloc uint[1];
        message[0] = 1;
        Syscall.ChannelSend(channelHandle: 1, message, sizeof(uint), messageType: 77);
        Syscall.Sleep(50);
        Syscall.Exit(0);
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.Argc >= 2)
        {
            RunPeer();
            return;
        }

        HandleInfoRecord rootInfo = default;
        if (Syscall.HandleInfo(0, &rootInfo) < 0 || rootInfo.Kind != HandleKind.Directory)
        {
            Syscall.Print("waitany: must be run from init (slot 0 must be volume root)\n");
            Syscall.Exit(1);
        }

        Syscall.Print("waitany: validation\n");
        int chanA = Syscall.ChannelCreate();
        int chanB = Syscall.ChannelCreate();
        Check("ChannelCreate", chanA >= 0 && chanB >= 0);

        int a0 = chanA & 0xFFFF, a1 = chanA >> 16;
        int b0 = chanB & 0xFFFF, b1 = chanB >> 16;

        Check("empty mask rejected", Syscall.Call(RingOperation.WaitAny, 0) == (int)KernelStatus.Invalid);
        Check("unallocated slot rejected", Syscall.Call(RingOperation.WaitAny, 1UL << 63) == (int)KernelStatus.BadObject);

        uint* sendMsg = stackalloc uint[1];
        sendMsg[0] = 5;
        Syscall.ChannelSend(a0, sendMsg, sizeof(uint), messageType: 11);

        ulong startTicks = Deadline.CurrentTicks;
        int readySlot = Syscall.WaitAny((1UL << a1) | (1UL << b1));
        Check("immediate ready returns endpoint A", readySlot == a1 && Deadline.CurrentTicks - startTicks < 3);

        ChannelMessageRecord record = default;
        Check("receive delivered message", Syscall.ChannelReceive(a1, &record) == 1 && record.Type == 11);

        byte* elfName = stackalloc byte[16];
        string name = "waitany.elf";
        Ascii.Copy(name, elfName, 16);

        int execFile = Syscall.OpenAt(0, elfName, name.Length);
        Check("open waitany.elf", execFile >= 0);

        byte* args = stackalloc byte[32];
        int argBytes = 0;
        argBytes += Ascii.Copy(name, args + argBytes, 16);
        args[argBytes++] = 0;
        argBytes += Ascii.Copy("peer", args + argBytes, 8);
        args[argBytes++] = 0;

        byte* rawSpawnHandles = stackalloc byte[16];
        var spawnHandles = (SpawnHandleEntry*)rawSpawnHandles;
        spawnHandles[0].Slot = (uint)a0; spawnHandles[0].RightsMask = 0;
        spawnHandles[1].Slot = (uint)b0; spawnHandles[1].RightsMask = 0;

        int peerProcess = Syscall.ProcessSpawn(execFile, args, argBytes, spawnHandles, handleCount: 2, quotaPages: 256);
        Syscall.Close(execFile);
        Check("spawn peer process", peerProcess >= 0);

        startTicks = Deadline.CurrentTicks;
        readySlot = Syscall.WaitAny((1UL << a1) | (1UL << b1) | (1UL << peerProcess));
        ulong elapsedMs = (Deadline.CurrentTicks - startTicks) * 10;

        Syscall.Print("  woke after ");
        Syscall.PrintInt64((long)elapsedMs);
        Syscall.Print(" ms\n");

        Check("parked and woken by peer on channel B", readySlot == b1 && elapsedMs >= 30);
        Check("received payload from peer", Syscall.ChannelReceive(b1, &record) == 1 && record.Type == 77);

        readySlot = Syscall.WaitAny(1UL << peerProcess);
        Check("process termination wakes waiter", readySlot == peerProcess);

        readySlot = Syscall.WaitAny(1UL << a1);
        Check("closed peer channel reports ready", readySlot == a1 && Syscall.ChannelReceive(a1, &record) == (int)KernelStatus.Closed);

        Syscall.Close(peerProcess);
        Syscall.Print(s_failures == 0 ? "waitany PASS\n" : "waitany FAIL\n");
        Syscall.Exit(s_failures == 0 ? 0UL : 1UL);
    }
}
