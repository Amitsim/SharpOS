using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.FileSystem;
using SharpKernel.Graphics;
using SharpKernel.Handles;
using SharpKernel.Ipc;
using SharpKernel.Memory;
using SharpKernel.Processes;

public static unsafe class HandleTests
{
    private const ulong DataVa = 0x0000008000001000UL;

    private static uint s_fails;
    private static uint s_checks;
    private static Process* s_procA;
    private static Process* s_procB;
    private static PhysicalAddress s_dataPhysA;
    private static PhysicalAddress s_dataPhysB;
    private static ulong s_baselinePages;

    public static bool Dispatch(char* cmd, int n)
    {
        if (Stress.MatchArg(cmd, n, "handletest") < 0)
        {
            return false;
        }

        Run();
        return true;
    }

    private static void WriteSigned(int value)
    {
        if (value < 0)
        {
            KernelConsole.Write("-");
            KernelConsole.WriteDecimal((uint)(-value));
        }
        else
        {
            KernelConsole.WriteDecimal((uint)value);
        }
    }

    private static void Check(string name, bool condition)
    {
        s_checks++;
        if (condition) return;

        s_fails++;
        KernelConsole.Write("  FAIL: ");
        KernelConsole.WriteLine(name);
    }

    private static void Expect(string name, int got, int want)
    {
        s_checks++;
        if (got == want) return;

        s_fails++;
        KernelConsole.Write("  FAIL: ");
        KernelConsole.Write(name);
        KernelConsole.Write(" (got ");
        WriteSigned(got);
        KernelConsole.Write(", want ");
        WriteSigned(want);
        KernelConsole.Write(")\n");
    }

    private static void Expect(string name, KernelStatus got, KernelStatus want) =>
        Expect(name, (int)got, (int)want);

    private static void Section(string name)
    {
        KernelConsole.Write("  - ");
        KernelConsole.WriteLine(name);
    }

    private static PhysicalAddress TranslateUser(Process* process, ulong va, out ulong flags)
    {
        if (!PageTableManager.Translate(process->PageMapAddress, new VirtualAddress(va), out PhysicalAddress phys, out flags))
        {
            flags = 0;
            return PhysicalAddress.Zero;
        }
        return phys;
    }

    private static PhysicalAddress TranslateUser(Process* process, ulong va) =>
        TranslateUser(process, va, out _);

    private static SubmissionQueueEntry MakeSendEntry(
        ulong slot,
        ulong payloadVa,
        ulong length,
        ulong messageType,
        ulong handleSlot,
        ulong rightsMask) => new()
        {
            Arg0 = slot,
            Arg1 = payloadVa,
            Arg2 = length,
            Arg3 = messageType,
            Arg4 = handleSlot,
            Arg5 = rightsMask,
        };

    private static void Run()
    {
        s_fails = 0;
        s_checks = 0;

        ulong framesBefore = PhysicalMemoryAllocator.FreeFrames;
        ulong heapBefore = KernelHeap.UsedBytes;
        ulong procsBefore = Process.LiveCount;

        s_procA = Process.Create();
        s_procB = Process.Create();
        if (s_procA == null || s_procB == null)
        {
            KernelConsole.Write("  out of memory\n");
            if (s_procA != null) s_procA->Destroy();
            if (s_procB != null) s_procB->Destroy();
            return;
        }

        s_dataPhysA = s_procA->MapNewPage(new VirtualAddress(DataVa), writable: true, executable: true);
        s_dataPhysB = s_procB->MapNewPage(new VirtualAddress(DataVa), writable: true, executable: true);

        Handle h0 = default, h1 = default;
        if (s_dataPhysA.IsZero || s_dataPhysB.IsZero || !Channel.CreatePair(&h0, &h1))
        {
            KernelConsole.Write("  setup failed\n");
            s_procA->Destroy();
            s_procB->Destroy();
            return;
        }

        s_procA->Handles[0] = h0;
        s_procB->Handles[0] = h1;
        s_baselinePages = s_procA->ChargedPages;

        Section("channel queue limits"); QueueLimits();
        Section("memory objects: share + rights"); MemoryShare();
        Section("channel end moves"); ChannelMove();
        Section("surfaces are memory objects"); Surface();
        Section("authority + table limits"); Authority();
        Section("closing + hostile slots"); ClosingAndHostile();

        s_procA->Destroy();
        s_procB->Destroy();

        Check("no frame leak", PhysicalMemoryAllocator.FreeFrames == framesBefore);
        Check("no heap leak", KernelHeap.UsedBytes == heapBefore);
        Check("process count back", Process.LiveCount == procsBefore);

        KernelConsole.Write("  ");
        KernelConsole.WriteDecimal(s_checks);
        KernelConsole.Write(" checks, ");
        KernelConsole.WriteDecimal(s_fails);
        KernelConsole.Write(" failed\n");
        KernelConsole.Write(s_fails == 0 ? "  handletest PASS\n" : "  handletest FAIL\n");
    }

    private static void QueueLimits()
    {
        SubmissionQueueEntry send = MakeSendEntry(0, 0, 0, 1, 16, 0);
        uint sent = 0;
        for (int i = 0; i < 16; i++)
        {
            if (Channel.Send(s_procA, in send) == KernelStatus.Ok) sent++;
        }
        Expect("16 sends fit", (int)sent, 16);
        Expect("17th send is Full", Channel.Send(s_procA, in send), KernelStatus.Full);

        uint received = 0;
        var recvVa = new VirtualAddress(DataVa + 0x100);
        for (int i = 0; i < 16; i++)
        {
            if (Channel.Receive(s_procB, 0, recvVa) == 1) received++;
        }
        Expect("16 recvs", (int)received, 16);
        Expect("queue empty", Channel.Receive(s_procB, 0, recvVa), 0);
    }

    private static void MemoryShare()
    {
        var mapBase = new VirtualAddress(KernelMemoryLayout.MapRangeStart);

        Expect("mem create slot", MemoryObject.Create(s_procA, 4, 0), 1);
        Expect("map in A", MemoryObject.Map(s_procA, 1, mapBase, 1), KernelStatus.Ok);

        for (uint i = 0; i < 4; i++)
        {
            PhysicalAddress phys = TranslateUser(s_procA, mapBase.Value + i * 4096UL);
            if (phys.IsZero)
            {
                Check("A mapping present", false);
                continue;
            }
            byte* page = phys.ToPointer<byte>();
            page[0] = (byte)(0xA0 + i);
            page[4095] = 0x5A;
        }

        Expect("second object slot", MemoryObject.Create(s_procA, 1, 0), 2);
        Expect("map below MapRangeStart", MemoryObject.Map(s_procA, 2, new VirtualAddress(0x1000), 1), KernelStatus.OutOfRange);
        Expect("map overlapping", MemoryObject.Map(s_procA, 2, mapBase, 1), KernelStatus.Busy);
        Expect("bad map flags", MemoryObject.Map(s_procA, 2, mapBase + 0x100000, 2), KernelStatus.Invalid);
        Expect("unmap never-mapped", MemoryObject.Unmap(s_procA, 2), KernelStatus.Invalid);
        Expect("close throwaway", HandleTable.Close(s_procA, 2), KernelStatus.Ok);
        Expect("object too big", MemoryObject.Create(s_procA, 9000, 0), (int)KernelStatus.TooBig);
        Expect("zero pages", MemoryObject.Create(s_procA, 0, 0), (int)KernelStatus.Invalid);

        // flags=1 creates a contiguous object; flags=2 is reserved/invalid
        Expect("reserved create flags", MemoryObject.Create(s_procA, 1, 2), (int)KernelStatus.Invalid);

        ulong savedQuota = s_procA->PageQuota;
        s_procA->PageQuota = s_procA->ChargedPages + 2;
        Expect("over quota (memory object)", MemoryObject.Create(s_procA, 8, 0), (int)KernelStatus.QuotaExceeded);
        s_procA->PageQuota = s_procA->ChargedPages;
        Check("over quota (MapNewPage)", s_procA->MapNewPage(new VirtualAddress(DataVa + 0x1000), writable: true, executable: true).IsZero);
        s_procA->PageQuota = savedQuota;

        byte* pa = s_dataPhysA.ToPointer<byte>();
        pa[0] = (byte)'p'; pa[1] = (byte)'i'; pa[2] = (byte)'n'; pa[3] = (byte)'g';

        SubmissionQueueEntry send = MakeSendEntry(0, DataVa, 4, 7, 1, (ulong)(HandleRights.Read | HandleRights.Transfer));
        Expect("send mem handle", Channel.Send(s_procA, in send), KernelStatus.Ok);

        MemoryObject* obj = s_procA->Handles[1].AsMemory();
        Check("refs = 2 while in flight", obj->RefCount == 2);

        Expect("recv", Channel.Receive(s_procB, 0, new VirtualAddress(DataVa + 0x100)), 1);
        var record = (ChannelMessageRecord*)(s_dataPhysB.Value + 0x100);
        int newSlot = record->HandleSlot;

        Check("type 7", record->Type == 7);
        Check("len 4", record->Length == 4);
        Check("payload", record->Data[0] == (byte)'p' && record->Data[1] == (byte)'i' && record->Data[2] == (byte)'n' && record->Data[3] == (byte)'g');
        Check("handle slot valid", newSlot >= 0 && (uint)newSlot < HandleTable.MaxHandles);

        Expect("info", HandleTable.GetInfo(s_procB, (ulong)newSlot, new VirtualAddress(DataVa + 0x200)), KernelStatus.Ok);
        var info = (HandleInfoRecord*)(s_dataPhysB.Value + 0x200);
        Check("info kind = Memory", info->Kind == HandleKind.Memory);
        Check("info rights = R|T", info->Rights == (HandleRights.Read | HandleRights.Transfer));
        Check("info pages = 4", info->Data0 == 4);

        Expect("write map refused", MemoryObject.Map(s_procB, (ulong)newSlot, mapBase, 1), KernelStatus.NoCapability);
        Expect("read-only map", MemoryObject.Map(s_procB, (ulong)newSlot, mapBase, 0), KernelStatus.Ok);
        Expect("second map of one handle", MemoryObject.Map(s_procB, (ulong)newSlot, mapBase + 0x100000, 0), KernelStatus.Busy);

        for (uint i = 0; i < 4; i++)
        {
            PhysicalAddress physA = TranslateUser(s_procA, mapBase.Value + i * 4096UL, out ulong flagsA);
            PhysicalAddress physB = TranslateUser(s_procB, mapBase.Value + i * 4096UL, out ulong flagsB);
            Check("same frame in both", !physA.IsZero && physA == physB);
            Check("A writable", (flagsA & 2) != 0);
            Check("B read-only", (flagsB & 2) == 0);
            Check("B sees A's pattern", !physB.IsZero && physB.ToPointer<byte>()[0] == (byte)(0xA0 + i) && physB.ToPointer<byte>()[4095] == 0x5A);
        }

        Expect("A closes its handle", HandleTable.Close(s_procA, 1), KernelStatus.Ok);
        Check("refs = 1", obj->RefCount == 1);
        PhysicalAddress stillMapped = TranslateUser(s_procB, mapBase.Value);
        Check("B still reads after A closed", !stillMapped.IsZero && stillMapped.ToPointer<byte>()[0] == 0xA0);

        Expect("B closes (last ref)", HandleTable.Close(s_procB, (ulong)newSlot), KernelStatus.Ok);
        Check("B mapping gone", TranslateUser(s_procB, mapBase.Value).IsZero);
        Check("quota refunded to A", s_procA->ChargedPages == s_baselinePages);
    }

    private static void ChannelMove()
    {
        Expect("new channel slots", Channel.Create(s_procA), 1 | (2 << 16));

        SubmissionQueueEntry send = MakeSendEntry(0, 0, 0, 8, 2, 0);
        Expect("send channel end", Channel.Send(s_procA, in send), KernelStatus.Ok);
        Check("sender's slot emptied", s_procA->Handles[2].IsNone);

        Expect("recv channel end", Channel.Receive(s_procB, 0, new VirtualAddress(DataVa + 0x100)), 1);
        int newSlot = ((ChannelMessageRecord*)(s_dataPhysB.Value + 0x100))->HandleSlot;
        Check("B holds side 1", newSlot == 1 && s_procB->Handles[newSlot].IsKind(HandleKind.Channel) && s_procB->Handles[newSlot].Side == 1);

        byte* pb = s_dataPhysB.ToPointer<byte>();
        pb[0] = (byte)'p'; pb[1] = (byte)'o'; pb[2] = (byte)'n'; pb[3] = (byte)'g';

        send = MakeSendEntry((ulong)newSlot, DataVa, 4, 9, HandleTable.MaxHandles, 0);
        Expect("send on moved end", Channel.Send(s_procB, in send), KernelStatus.Ok);
        Expect("recv on kept end", Channel.Receive(s_procA, 1, new VirtualAddress(DataVa + 0x100)), 1);

        var reply = (ChannelMessageRecord*)(s_dataPhysA.Value + 0x100);
        Check("reply type 9", reply->Type == 9);
        Check("reply payload", reply->Data[0] == (byte)'p' && reply->Data[1] == (byte)'o' && reply->Data[2] == (byte)'n' && reply->Data[3] == (byte)'g');
    }

    private static void Surface()
    {
        int slot = SurfaceManager.Create(s_procA, 16, 16);
        Expect("surface slot", slot, 2);
        Check("surface mapped at GetSlotAddress(slot)", slot >= 0 && !TranslateUser(s_procA, SurfaceManager.GetSlotAddress((uint)slot).Value).IsZero);
        Check("quota charged", s_procA->ChargedPages == s_baselinePages + 1);

        Expect("info", HandleTable.GetInfo(s_procA, (ulong)slot, new VirtualAddress(DataVa + 0x200)), KernelStatus.Ok);
        var info = (HandleInfoRecord*)(s_dataPhysA.Value + 0x200);
        Check("info is Memory", info->Kind == HandleKind.Memory);
        Check("info W|H<<16", info->Data1 == (16u | (16u << 16)));

        int plain = MemoryObject.Create(s_procA, 1, 0);
        Expect("plain object slot", plain, 3);
        Expect("destroy on a non-surface", SurfaceManager.Destroy(s_procA, 3), KernelStatus.WrongType);
        Expect("destroy surface", SurfaceManager.Destroy(s_procA, 2), KernelStatus.Ok);
        Check("surface unmapped", TranslateUser(s_procA, SurfaceManager.GetSlotAddress(2).Value).IsZero);
        Check("quota back", s_procA->ChargedPages == s_baselinePages + 1);
        Expect("close plain object", HandleTable.Close(s_procA, 3), KernelStatus.Ok);
        Check("quota back", s_procA->ChargedPages == s_baselinePages);
        Expect("bad size", SurfaceManager.Create(s_procA, 0, 10), (int)KernelStatus.Invalid);
        Expect("too wide", SurfaceManager.Create(s_procA, 5000, 10), (int)KernelStatus.Invalid);
    }

    private static void Authority()
    {
        Expect("mem object slot", MemoryObject.Create(s_procA, 1, 0), 2);
        Expect("OpenAt on a memory handle", InitrdFiles.OpenAt(s_procA, 2, new VirtualAddress(DataVa), 1, 0), (int)KernelStatus.WrongType);
        Expect("Read on a memory handle", InitrdFiles.Read(s_procA, 2, new VirtualAddress(DataVa), 1), (int)KernelStatus.WrongType);

        s_procA->Handles[2].Rights = HandleRights.Read | HandleRights.Write;
        SubmissionQueueEntry send = MakeSendEntry(0, 0, 0, 1, 2, 0);
        Expect("send without Transfer", Channel.Send(s_procA, in send), KernelStatus.NoCapability);

        send = MakeSendEntry(0, 0, 0, 1, 0, 0);
        Expect("send own channel end through itself", Channel.Send(s_procA, in send), KernelStatus.Invalid);

        send = MakeSendEntry(0, 0, 0, 1, 77, 0);
        Expect("handle slot >= MaxHandles means none", Channel.Send(s_procA, in send), KernelStatus.Ok);
        Expect("receiver gets it", Channel.Receive(s_procB, 0, new VirtualAddress(DataVa + 0x100)), 1);
        Check("no handle attached", ((ChannelMessageRecord*)(s_dataPhysB.Value + 0x100))->HandleSlot == -1);
        Expect("close mem", HandleTable.Close(s_procA, 2), KernelStatus.Ok);

        uint made = 0;
        for (int i = 0; i < (int)HandleTable.MaxHandles; i++)
        {
            if (MemoryObject.Create(s_procA, 1, 0) >= 0) made++;
        }
        Expect("fill the handle table", (int)made, (int)(HandleTable.MaxHandles - 2));
        Expect("table full -> Busy", MemoryObject.Create(s_procA, 1, 0), (int)KernelStatus.Busy);
        Expect("channel create needs 2 free slots", Channel.Create(s_procA), (int)KernelStatus.Busy);

        for (uint i = 2; i < HandleTable.MaxHandles; i++)
        {
            HandleTable.Close(s_procA, i);
        }
        Check("quota back after table test", s_procA->ChargedPages == s_baselinePages);
    }

    private static void ClosingAndHostile()
    {
        SubmissionQueueEntry send = MakeSendEntry(1, 0, 0, 1, HandleTable.MaxHandles, 0);
        Expect("A closes kept end", HandleTable.Close(s_procA, 1), KernelStatus.Ok);
        Expect("recv after peer closed", Channel.Receive(s_procB, 1, new VirtualAddress(DataVa + 0x100)), (int)KernelStatus.Closed);
        Expect("send after peer closed", Channel.Send(s_procB, in send), KernelStatus.Closed);
        Expect("A closes pair end", HandleTable.Close(s_procA, 0), KernelStatus.Ok);
        Expect("pair: recv after close", Channel.Receive(s_procB, 0, new VirtualAddress(DataVa + 0x100)), (int)KernelStatus.Closed);

        Expect("close empty slot", HandleTable.Close(s_procA, 15), KernelStatus.BadObject);
        Expect("close slot out of range", HandleTable.Close(s_procA, 99), KernelStatus.BadObject);
        Expect("recv on empty slot", Channel.Receive(s_procA, 5, new VirtualAddress(DataVa + 0x100)), (int)KernelStatus.BadObject);
        Expect("map on a channel handle", MemoryObject.Map(s_procB, 0, new VirtualAddress(KernelMemoryLayout.MapRangeStart), 0), KernelStatus.WrongType);
        Expect("recv with bad buffer", Channel.Receive(s_procB, 0, new VirtualAddress(0x1000)), (int)KernelStatus.Closed);
    }
}