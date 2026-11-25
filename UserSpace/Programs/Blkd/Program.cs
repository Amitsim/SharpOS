// Block server daemon: assigns exclusive NVMe controller (slot 0) and serves disk slices over IPC channels.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace UserSpace.Blkd;

[StructLayout(LayoutKind.Sequential)]
internal struct ClientSession
{
    public int Slot;
    public uint State; // 0 = free, 1 = live, 2 = closing
    public uint OutCount;
    public uint BufferCount;
    public uint IsWritable;
    public ulong SliceStartLba;
    public ulong SliceBlockCount;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RegisteredBuffer
{
    public uint InUse;
    public uint OwnerIndex;
    public uint BusyCount;
    public uint PageCount;
    public int HandleSlot;
}

[StructLayout(LayoutKind.Sequential)]
internal struct InflightRequest
{
    public uint InUse;
    public uint ClientIndex;
    public uint Tag;
    public uint Operation;
    public uint BufferId;
}

internal static unsafe class Program
{
    private const int MaxClients = 8;
    private const int MaxBuffers = 24;
    private const int BufferPages = 64;
    private const uint MaxBuffersPerClient = 4;
    private const uint NoBufferId = 0xFFFFFFFFu;

    private static NvmeController s_controller;
    private static ClientSession* s_clients;
    private static RegisteredBuffer* s_buffers;
    private static InflightRequest* s_requests;
    private static ulong* s_dmaFrameList;

    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("blkd: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static int SendReply(int clientIndex, uint op, uint tag, int status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, int attachedHandle = -1)
    {
        if (s_clients[clientIndex].State != 1) return (int)KernelStatus.Closed;

        var reply = new BlockReply
        {
            Tag = tag,
            Status = status,
            Arg0 = a0,
            Arg1 = a1,
            Arg2 = a2,
        };

        int rc = Syscall.SendChannel(
            s_clients[clientIndex].Slot,
            &reply,
            sizeof(BlockReply),
            op | RpcChannel.ReplyFlag,
            attachedHandle,
            rightsMask: 0);

        if (rc < 0)
        {
            s_clients[clientIndex].State = 2; // Cut off dead or non-draining client
        }
        return rc;
    }

    private static void SendErrorReply(int clientIndex, uint op, uint tag, int status) =>
        SendReply(clientIndex, op, tag, status, 0, 0, 0, -1);

    private static RegisteredBuffer* GetClientBuffer(int clientIndex, uint bufferId)
    {
        if (bufferId >= MaxBuffers || s_buffers[bufferId].InUse == 0 || s_buffers[bufferId].OwnerIndex != (uint)clientIndex)
        {
            return null;
        }
        return s_buffers + bufferId;
    }

    private static void HandleRegister(int clientIndex, BlockRequest* request, int attachedHandle)
    {
        ClientSession* client = s_clients + clientIndex;
        uint tag = request->Tag;

        if (attachedHandle < 0)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Register, tag, (int)KernelStatus.Invalid);
            return;
        }

        if (client->BufferCount >= MaxBuffersPerClient)
        {
            Syscall.Close(attachedHandle);
            SendErrorReply(clientIndex, (uint)BlockOperation.Register, tag, (int)KernelStatus.QuotaExceeded);
            return;
        }

        int bufferId = -1;
        for (int i = 0; i < MaxBuffers; i++)
        {
            if (s_buffers[i].InUse == 0)
            {
                bufferId = i;
                break;
            }
        }

        if (bufferId < 0)
        {
            Syscall.Close(attachedHandle);
            SendErrorReply(clientIndex, (uint)BlockOperation.Register, tag, (int)KernelStatus.Full);
            return;
        }

        int rc = Syscall.MapDma(0, attachedHandle, s_dmaFrameList + (ulong)bufferId * BufferPages, BufferPages);
        if (rc < 0)
        {
            Syscall.Close(attachedHandle);
            SendErrorReply(clientIndex, (uint)BlockOperation.Register, tag, rc);
            return;
        }

        if (rc == 0 || rc > BufferPages)
        {
            Syscall.UnmapDma(0, attachedHandle);
            Syscall.Close(attachedHandle);
            SendErrorReply(clientIndex, (uint)BlockOperation.Register, tag, (int)KernelStatus.OutOfRange);
            return;
        }

        s_buffers[bufferId].InUse = 1;
        s_buffers[bufferId].OwnerIndex = (uint)clientIndex;
        s_buffers[bufferId].BusyCount = 0;
        s_buffers[bufferId].PageCount = (uint)rc;
        s_buffers[bufferId].HandleSlot = attachedHandle;
        client->BufferCount++;

        SendReply(clientIndex, (uint)BlockOperation.Register, tag, 0, (ulong)bufferId, (ulong)rc);
    }

    private static void HandleUnregister(int clientIndex, BlockRequest* request)
    {
        RegisteredBuffer* buf = GetClientBuffer(clientIndex, request->BufferId);
        if (buf == null)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Unregister, request->Tag, (int)KernelStatus.BadObject);
            return;
        }

        if (buf->BusyCount != 0)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Unregister, request->Tag, (int)KernelStatus.Busy);
            return;
        }

        Syscall.UnmapDma(0, buf->HandleSlot);
        Syscall.Close(buf->HandleSlot);
        buf->InUse = 0;
        s_clients[clientIndex].BufferCount--;
        SendErrorReply(clientIndex, (uint)BlockOperation.Unregister, request->Tag, 0);
    }

    private static void HandleIo(int clientIndex, BlockRequest* request, uint op)
    {
        ClientSession* client = s_clients + clientIndex;
        uint tag = request->Tag;
        bool isWrite = op == (uint)BlockOperation.Write;

        if (isWrite && client->IsWritable == 0)
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.NoCapability);
            return;
        }

        RegisteredBuffer* buf = GetClientBuffer(clientIndex, request->BufferId);
        if (buf == null)
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.BadObject);
            return;
        }

        if (request->Count == 0 || request->Count > NvmeController.GetMaxBlocks(in s_controller))
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.OutOfRange);
            return;
        }

        if (request->Lba >= client->SliceBlockCount || request->Count > client->SliceBlockCount - request->Lba)
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.OutOfRange);
            return;
        }

        if ((request->Offset & 0xFFF) != 0)
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.Invalid);
            return;
        }

        ulong byteLength = (ulong)request->Count * s_controller.BlockSize;
        if ((ulong)request->Offset + byteLength > (ulong)buf->PageCount * 4096)
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.OutOfRange);
            return;
        }

        if (client->OutCount >= BlockClient.MaxInflightRequests)
        {
            SendErrorReply(clientIndex, op, tag, (int)KernelStatus.Busy);
            return;
        }

        int tagSlot = NvmeController.StartScatterGather(
            ref s_controller,
            op: isWrite ? 0x01u : 0x02u,
            lba: client->SliceStartLba + request->Lba,
            count: request->Count,
            frames: s_dmaFrameList + (ulong)request->BufferId * BufferPages,
            firstFrameIndex: request->Offset / 4096);

        if (tagSlot < 0)
        {
            SendErrorReply(clientIndex, op, tag, tagSlot);
            return;
        }

        InflightRequest* req = s_requests + tagSlot;
        req->InUse = 1;
        req->ClientIndex = (uint)clientIndex;
        req->Tag = tag;
        req->Operation = op;
        req->BufferId = request->BufferId;

        client->OutCount++;
        buf->BusyCount++;
    }

    private static void HandleFlush(int clientIndex, BlockRequest* request)
    {
        ClientSession* client = s_clients + clientIndex;
        if (client->IsWritable == 0)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Flush, request->Tag, 0);
            return;
        }

        if (client->OutCount >= BlockClient.MaxInflightRequests)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Flush, request->Tag, (int)KernelStatus.Busy);
            return;
        }

        int tagSlot = NvmeController.StartFlush(ref s_controller);
        if (tagSlot < 0)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Flush, request->Tag, tagSlot);
            return;
        }

        InflightRequest* req = s_requests + tagSlot;
        req->InUse = 1;
        req->ClientIndex = (uint)clientIndex;
        req->Tag = request->Tag;
        req->Operation = (uint)BlockOperation.Flush;
        req->BufferId = NoBufferId;
        client->OutCount++;
    }

    private static void HandleSlice(int clientIndex, BlockRequest* request)
    {
        ClientSession* client = s_clients + clientIndex;
        ulong lba = request->Arg0;
        ulong count = request->Arg1;

        if (lba > client->SliceBlockCount)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Slice, request->Tag, (int)KernelStatus.OutOfRange);
            return;
        }

        if (count == 0) count = client->SliceBlockCount - lba;
        if (count > client->SliceBlockCount - lba)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Slice, request->Tag, (int)KernelStatus.OutOfRange);
            return;
        }

        int newClientIndex = -1;
        for (int i = 0; i < MaxClients; i++)
        {
            if (s_clients[i].State == 0)
            {
                newClientIndex = i;
                break;
            }
        }

        if (newClientIndex < 0)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Slice, request->Tag, (int)KernelStatus.Full);
            return;
        }

        int channelPair = Syscall.CreateChannel();
        if (channelPair < 0)
        {
            SendErrorReply(clientIndex, (uint)BlockOperation.Slice, request->Tag, channelPair);
            return;
        }

        int serverSlot = channelPair & 0xFFFF;
        int clientSlot = channelPair >> 16;

        ClientSession* newClient = s_clients + newClientIndex;
        newClient->Slot = serverSlot;
        newClient->State = 1;
        newClient->OutCount = 0;
        newClient->BufferCount = 0;
        newClient->SliceStartLba = client->SliceStartLba + lba;
        newClient->SliceBlockCount = count;
        newClient->IsWritable = (client->IsWritable != 0 && (request->Offset & BlockClient.SliceWritableFlag) != 0) ? 1u : 0u;

        int rc = SendReply(clientIndex, (uint)BlockOperation.Slice, request->Tag, 0, count, (ulong)newClient->IsWritable, 0, clientSlot);
        if (rc < 0)
        {
            Syscall.Close(clientSlot);
            Syscall.Close(serverSlot);
            newClient->State = 0;
        }
    }

    private static void Dispatch(int clientIndex, in ChannelMessageRecord record)
    {
        uint op = record.Type;
        int handle = record.HandleSlot;
        fixed (byte* dataPtr = record.Data)
        {
            var request = (BlockRequest*)dataPtr;

        if (record.Length < (uint)sizeof(BlockRequest))
        {
            SendErrorReply(clientIndex, op, record.Length >= 4 ? request->Tag : 0, (int)KernelStatus.Invalid);
            if (handle >= 0) Syscall.Close(handle);
            return;
        }

        if (op == (uint)BlockOperation.Register)
        {
            HandleRegister(clientIndex, request, handle);
            return;
        }

        if (handle >= 0) Syscall.Close(handle);

        if (op == (uint)BlockOperation.Info)
        {
            SendReply(
                clientIndex,
                op,
                request->Tag,
                0,
                (ulong)s_controller.BlockSize | ((ulong)s_clients[clientIndex].IsWritable << 32),
                s_clients[clientIndex].SliceBlockCount,
                NvmeController.GetMaxBlocks(in s_controller));
        }
        else if (op == (uint)BlockOperation.Unregister) HandleUnregister(clientIndex, request);
        else if (op == (uint)BlockOperation.Read || op == (uint)BlockOperation.Write) HandleIo(clientIndex, request, op);
        else if (op == (uint)BlockOperation.Flush) HandleFlush(clientIndex, request);
        else if (op == (uint)BlockOperation.Slice) HandleSlice(clientIndex, request);
        else SendErrorReply(clientIndex, op, request->Tag, (int)KernelStatus.Invalid);
    }
        }

    private static void CompleteRequests()
    {
        while (NvmeController.TryReap(ref s_controller, out int tag, out int status))
        {
            InflightRequest* req = s_requests + tag;
            if (req->InUse == 0) continue;

            int clientIdx = (int)req->ClientIndex;
            req->InUse = 0;

            if (req->BufferId < MaxBuffers)
            {
                s_buffers[req->BufferId].BusyCount--;
            }

            s_clients[clientIdx].OutCount--;
            SendErrorReply(clientIdx, req->Operation, req->Tag, status == 0 ? 0 : (int)KernelStatus.IOError);
        }
    }

    private static void CleanupClient(int clientIndex)
    {
        for (int i = 0; i < MaxBuffers; i++)
        {
            if (s_buffers[i].InUse == 0 || s_buffers[i].OwnerIndex != (uint)clientIndex) continue;
            Syscall.UnmapDma(0, s_buffers[i].HandleSlot);
            Syscall.Close(s_buffers[i].HandleSlot);
            s_buffers[i].InUse = 0;
        }

        Syscall.Close(s_clients[clientIndex].Slot);
        s_clients[clientIndex].State = 0;
        s_clients[clientIndex].BufferCount = 0;
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        bool enableWrites = Syscall.Argc >= 2 && Syscall.Argv[1][0] == (byte)'-' && Syscall.Argv[1][1] == (byte)'w';
        if (Syscall.HandleCount < 2)
        {
            Fail("requires Device handle in slot 0 and master channel in slot 1", -1);
        }

        const ulong ServerMemoryVa = KernelMemoryLayout.MapRangeStart + (1UL << 35);
        int memHandle = Syscall.CreateMemory(4, contiguous: false);
        if (memHandle < 0) Fail("MemoryCreate server state", memHandle);

        int rc = Syscall.MapMemory(memHandle, ServerMemoryVa, writable: true);
        if (rc < 0) Fail("MemoryMap server state", rc);

        byte* p = (byte*)ServerMemoryVa;
        s_clients = (ClientSession*)p;
        s_buffers = (RegisteredBuffer*)(p + 512);
        s_requests = (InflightRequest*)(p + 1024);
        s_dmaFrameList = (ulong*)(p + 2048);

        rc = NvmeController.Initialize(out s_controller, deviceHandle: 0);
        if (rc < 0) Fail("NvmeController.Initialize", rc);

        s_clients[0].Slot = 1;
        s_clients[0].State = 1;
        s_clients[0].SliceStartLba = 0;
        s_clients[0].SliceBlockCount = s_controller.BlockCount;
        s_clients[0].IsWritable = enableWrites ? 1u : 0u;

        Syscall.Print("blkd: ");
        fixed (byte* model = s_controller.Model)
        {
            Syscall.Print(model);
        }
        Syscall.Print(", ");
        Syscall.PrintInt64((long)s_controller.BlockCount);
        Syscall.Print(" blocks of ");
        Syscall.PrintInt64(s_controller.BlockSize);
        Syscall.Print(s_controller.IrqHandle >= 0 ? ", MSI-X" : ", polled");
        Syscall.Print(enableWrites ? ", writes ENABLED\n" : ", read-only\n");

        ChannelMessageRecord record = default;
        while (true)
        {
            if (s_controller.IrqHandle >= 0)
            {
                Syscall.AcknowledgeInterrupt(s_controller.IrqHandle);
            }

            CompleteRequests();

            int liveClients = 0;
            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State == 2 && s_clients[ci].OutCount == 0)
                {
                    CleanupClient(ci);
                }

                if (s_clients[ci].State == 0) continue;
                liveClients++;
                if (s_clients[ci].State != 1) continue;

                while (s_controller.InflightCount < s_controller.Depth)
                {
                    int r = Syscall.ReceiveChannel(s_clients[ci].Slot, &record);
                    if (r == 1)
                    {
                        Dispatch(ci, in record);
                        if (s_clients[ci].State != 1) break;
                        continue;
                    }
                    if (r == (int)KernelStatus.Closed)
                    {
                        s_clients[ci].State = 2;
                    }
                    break;
                }
            }

            if (liveClients == 0) break;

            if (s_controller.IrqHandle < 0 && s_controller.InflightCount != 0)
            {
                Syscall.Sleep(1);
                continue;
            }

            ulong waitMask = 0;
            if (s_controller.IrqHandle >= 0 && s_controller.InflightCount != 0)
            {
                waitMask |= 1UL << s_controller.IrqHandle;
            }

            if (s_controller.InflightCount < s_controller.Depth)
            {
                for (int ci = 0; ci < MaxClients; ci++)
                {
                    if (s_clients[ci].State == 1)
                    {
                        waitMask |= 1UL << s_clients[ci].Slot;
                    }
                }
            }

            if (waitMask == 0)
            {
                Syscall.Sleep(1);
                continue;
            }

            Syscall.WaitAny(waitMask);
        }

        NvmeController.Stop(ref s_controller);
        Syscall.Print("blkd: no clients remaining, exit\n");
        Syscall.Exit(0);
    }
}
