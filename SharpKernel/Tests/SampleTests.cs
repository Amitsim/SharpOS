using SharpKernel.Abi;
using SharpKernel.Cpu;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpOS.TestKit;

namespace SharpKernel.Tests;

internal static unsafe class TestProcess
{
    public static Process* Create() => Process.Create();
    public static void Destroy(Process* p) { if (p != null) { p->MainThread = null; p->Destroy(); } }
    public static byte* MapUserPage(Process* p, ulong va) =>
        p->MapNewPage(new VirtualAddress(va), writable: true, executable: false).ToPointer<byte>();

    public static SubmissionQueueEntry SendEntry(int slot, ulong payloadVa, ulong length) =>
        new() { Arg0 = (ulong)slot, Arg1 = payloadVa, Arg2 = length, Arg4 = 0xFFFF /* no handle attached */ };
}

public static unsafe partial class AbiLayoutTests
{
    [Fact]
    public static void Struct_sizes_match_the_ABI()
    {
        Assert.Equal(56, sizeof(Handle));
        Assert.Equal(112, sizeof(ChannelMessage));
        Assert.Equal(64, sizeof(SubmissionQueueEntry));
        Assert.Equal(16, sizeof(CompletionQueueEntry));
        Assert.Equal(64, sizeof(ChannelMessageRecord));
        Assert.Equal(272, sizeof(DirectoryEntryRecord));
    }
}

public static unsafe partial class HeapTests
{
    [Fact]
    public static void Free_in_scattered_order_keeps_heap_consistent()
    {
        ulong* rawBlocks = stackalloc ulong[32]; void** blocks = (void**)rawBlocks;
        for (int i = 0; i < 32; i++) { blocks[i] = KernelHeap.Allocate((ulong)(16 + i * 24)); Assert.NotNull(blocks[i]); }
        for (int i = 1; i < 32; i += 2) KernelHeap.Free(blocks[i]);
        Assert.True(KernelHeap.VerifyIntegrity());
        for (int i = 0; i < 32; i += 2) KernelHeap.Free(blocks[i]);
        Assert.True(KernelHeap.VerifyIntegrity());
    }
}

public unsafe partial struct ChannelTests
{
    private Process* _proc;

    public ChannelTests() { _proc = TestProcess.Create(); Assert.NotNull(_proc); }
    public void Dispose() => TestProcess.Destroy(_proc);        // also runs when an Assert aborts the test

    [Fact]
    public void Send_on_full_queue_returns_Full()
    {
        int a = Channel.Create(_proc) & 0xFFFF;
        var sqe = TestProcess.SendEntry(a, 0, 0);
        for (uint i = 0; i < Channel.QueueCapacity; i++)
            Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in sqe));
        Assert.Status(KernelResult.Full, (int)Channel.Send(_proc, in sqe));
    }

    [Theory]
    [InlineData(0, KernelResult.Ok)]
    [InlineData(48, KernelResult.Ok)]
    [InlineData(49, KernelResult.TooBig)]
    public void Send_validates_payload_length(int length, KernelResult expected)
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        int a = Channel.Create(_proc) & 0xFFFF;
        var sqe = TestProcess.SendEntry(a, MemoryLayout.UserLow, (ulong)length);
        Assert.Status(expected, (int)Channel.Send(_proc, in sqe));
    }

    [Fact]
    public void Send_to_closed_peer_returns_Closed()
    {
        int pair = Channel.Create(_proc);
        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, (ulong)(pair >> 16)));
        var sqe = TestProcess.SendEntry(pair & 0xFFFF, 0, 0);
        Assert.Status(KernelResult.Closed, (int)Channel.Send(_proc, in sqe));
    }

    [OomSweep]
    public void Create_rolls_back_on_oom()
    {
        int rc = Channel.Create(_proc);
        if (Oom.Injected) Assert.Status(KernelResult.OutOfMemory, rc);
        else Assert.True(rc >= 0);
    }

    [Fact, Cpus(Min = 2), NoLeakCheck]
    public void Waiter_is_woken_cross_cpu()
    {
        Assert.True(Processor.Count >= 2);
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        int c1 = pair >> 16;

        ulong* state = Scope.Allocate<ulong>();
        Assert.NotNull(state);
        state[0] = (ulong)_proc->Handles[c1].AsChannel();
        state[1] = 0;

        _proc->MainThread = Scheduler.Current;
        Thread* waker = Scheduler.Create((void*)(delegate*<ulong, void>)&CrossCpuWaker, (ulong)state);
        Assert.NotNull(waker);

        int parked = Channel.Wait(_proc, (ulong)c1);
        if (parked == 1)
        {
            if (Scheduler.ParkIf(&_proc->DoneQueue, &_proc->WaitMask))
                Scheduler.Yield();
            _proc->UnparkAllWaiters();
        }
        else
        {
            Assert.Equal(0, parked);
        }

        Assert.Equal(1, Channel.Receive(_proc, (ulong)c1, new VirtualAddress(MemoryLayout.UserLow)));
        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.Equal(77u, rec.Type);

        while (Processor.Xadd((uint*)(state + 1), 0u) == 0) Scheduler.Sleep(1);
        _proc->MainThread = null;
        while (Scheduler.Reap()) Scheduler.Sleep(1);
    }

    private static void CrossCpuWaker(ulong rawState)
    {
        ulong* state = (ulong*)rawState;
        Channel* ch = (Channel*)state[0];
        Scheduler.Sleep(10);
        uint word = 0xCAFEBABEu;
        ch->SendFromKernel(side: 0, messageType: 77, &word, 1);
        Processor.Xchg((uint*)(state + 1), 1u);
    }
}
