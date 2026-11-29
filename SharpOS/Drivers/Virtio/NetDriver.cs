// virtio-net daemon (userspace). Slot 0 = Device handle, slot 1 = master channel (held by init).
// Usage: netd.elf [-p]   (-p forces polling instead of MSI-X)
//
// Long-lived service. Clients obtain control channels with the Connect op; exactly one client at a time may Attach a
// shared buffer (it then owns the NIC). When the owner disappears the device is reset (so it stops DMA) before the
// buffer is unpinned, and the next client can Attach. RX frames are announced in batches on an event channel;
// Send is answered as soon as the frame is queued, with the cumulative TX completion count and the busy-slot mask.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netd;

internal enum ReceiveSlotState : byte
{
    Posted = 0,
    Pending = 1,
    OwnedByClient = 2,
}

internal enum ClientSessionState : uint
{
    Free = 0,
    Active = 1,
    Closing = 2,
}

[StructLayout(LayoutKind.Sequential)]
internal struct ClientSession
{
    public int Slot;
    public ClientSessionState State;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct NetworkDaemonState
{
    public fixed ulong DmaFrames[(int)VirtioNet.MaxBufferPages];
    public fixed byte TxBusy[128];
    public fixed byte RxState[128];
    public fixed ushort RxLength[128];
    public fixed byte RxFifo[128];
}

internal static unsafe class Program
{
    private const int MaxClients = 4;
    private const int MasterSlot = 1;
    private const uint FifoMask = 127;
    private const uint MaxBatch = 12;

    private static VirtioNet s_net;
    private static NetworkDaemonState* s_state;
    private static ClientSession* s_clients;
    private static uint s_fifoHead, s_fifoTail;

    private static int s_owner = -1;
    private static int s_bufferHandle = -1;
    private static int s_event = -1;
    private static ulong s_txCompleted;
    private static bool s_linkUp;
    private static bool s_linkDirty;

    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("netd: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static KernelResult SendReply(int ci, uint op, uint tag, KernelResult status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, int attachedHandle = -1) =>
        SendReplyRaw(ci, op, tag, (int)status, a0, a1, a2, attachedHandle);

    private static KernelResult SendReplyRaw(int ci, uint op, uint tag, int status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, int attachedHandle = -1)
    {
        if (s_clients[ci].State != ClientSessionState.Active) return KernelResult.Closed;

        var reply = new NetworkReply { Tag = tag, Status = status, Arg0 = a0, Arg1 = a1, Arg2 = a2 };
        int rc = Syscall.SendChannel(
            s_clients[ci].Slot,
            &reply,
            sizeof(NetworkReply),
            op | ChannelRpc.ReplyFlag,
            attachedHandle,
            rightsMask: 0);

        if (rc < 0) s_clients[ci].State = ClientSessionState.Closing; // dead or non-draining client
        return (KernelResult)rc;
    }

    private static ulong TxBusyMask()
    {
        ulong mask = 0;
        for (uint j = 0; j < s_net.TxSlots && j < 64; j++)
        {
            if (s_state->TxBusy[s_net.RxSlots + j] != 0) mask |= 1UL << (int)j;
        }
        return mask;
    }

    // ------------------------------------------------------------ Request handlers

    private static void HandleInfo(int ci, NetworkRequest* request)
    {
        byte* mac = stackalloc byte[6];
        s_net.CopyMac(mac);

        ulong packed = 0;
        for (int i = 0; i < 6; i++) packed |= (ulong)mac[i] << (8 * i);
        if (s_linkUp) packed |= 1UL << 48;

        SendReply(ci, (uint)NetworkOperation.Info, request->Tag, KernelResult.Ok, packed, VirtioNet.MaxFrameLength, s_txCompleted);
    }

    private static void HandleConnect(int ci, NetworkRequest* request)
    {
        uint op = (uint)NetworkOperation.Connect;

        int fresh = -1;
        for (int i = 0; i < MaxClients; i++)
        {
            if (s_clients[i].State == ClientSessionState.Free) { fresh = i; break; }
        }

        if (fresh < 0) { SendReply(ci, op, request->Tag, KernelResult.Full); return; }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { SendReply(ci, op, request->Tag, (KernelResult)pair); return; }

        int serverSlot = pair & 0xFFFF;
        int clientSlot = pair >> 16;
        s_clients[fresh].Slot = serverSlot;
        s_clients[fresh].State = ClientSessionState.Active;

        if (SendReply(ci, op, request->Tag, KernelResult.Ok, 0, 0, 0, clientSlot) != KernelResult.Ok)
        {
            Syscall.Close(clientSlot);
            Syscall.Close(serverSlot);
            s_clients[fresh].State = ClientSessionState.Free;
        }
    }

    private static void HandleAttach(int ci, NetworkRequest* request, int handle)
    {
        uint tag = request->Tag;
        uint op = (uint)NetworkOperation.Attach;

        if (handle < 0) { SendReply(ci, op, tag, KernelResult.Invalid); return; }
        if (s_owner >= 0)
        {
            Syscall.Close(handle);
            SendReply(ci, op, tag, KernelResult.Busy);
            return;
        }

        HandleInfoRecord info = default;
        if (Syscall.HandleInfo(handle, &info) < 0 || info.Kind != HandleKind.Memory ||
            info.Data0 == 0 || info.Data0 > VirtioNet.MaxBufferPages)
        {
            Syscall.Close(handle);
            SendReply(ci, op, tag, KernelResult.WrongType);
            return;
        }

        int pair = Syscall.CreateChannel();
        if (pair < 0)
        {
            Syscall.Close(handle);
            SendReply(ci, op, tag, (KernelResult)pair);
            return;
        }

        int serverSlot = pair & 0xFFFF;
        int clientSlot = pair >> 16;

        int pages = Syscall.MapDma(0, handle, s_state->DmaFrames, VirtioNet.MaxBufferPages);
        if (pages <= 0 || pages > (int)VirtioNet.MaxBufferPages)
        {
            if (pages > 0) Syscall.UnmapDma(0, handle);
            Syscall.Close(handle);
            Syscall.Close(serverSlot);
            Syscall.Close(clientSlot);
            SendReply(ci, op, tag, pages < 0 ? (KernelResult)pages : KernelResult.OutOfRange);
            return;
        }

        KernelResult rc = s_net.AttachBuffers(s_state->DmaFrames, (uint)pages);
        if (rc != KernelResult.Ok)
        {
            Syscall.UnmapDma(0, handle);
            Syscall.Close(handle);
            Syscall.Close(serverSlot);
            Syscall.Close(clientSlot);
            SendReply(ci, op, tag, rc);
            return;
        }

        ClearTables();
        s_bufferHandle = handle;
        s_event = serverSlot;
        s_owner = ci;
        s_linkDirty = false;

        if (SendReply(ci, op, tag, KernelResult.Ok, s_net.RxSlots, s_net.TxSlots, s_txCompleted, clientSlot) != KernelResult.Ok)
        {
            Syscall.Close(clientSlot); // not transferred; the owner is torn down by the closing state
        }
    }

    private static void HandleSend(int ci, NetworkRequest* request)
    {
        uint op = (uint)NetworkOperation.Send;
        uint slot = request->Slot;

        if (ci != s_owner) { SendReply(ci, op, request->Tag, KernelResult.Invalid); return; }

        ReapTransmits();

        if (request->Length == 0) // poll
        {
            SendReply(ci, op, request->Tag, KernelResult.Ok, s_txCompleted, TxBusyMask());
            return;
        }

        if (slot < s_net.RxSlots || slot >= s_net.RxSlots + s_net.TxSlots)
        {
            SendReply(ci, op, request->Tag, KernelResult.OutOfRange, s_txCompleted, TxBusyMask());
            return;
        }

        if (s_state->TxBusy[slot] != 0)
        {
            SendReply(ci, op, request->Tag, KernelResult.Busy, s_txCompleted, TxBusyMask());
            return;
        }

        KernelResult rc = s_net.Transmit(slot, request->Length);
        if (rc == KernelResult.Ok) s_state->TxBusy[slot] = 1;
        SendReply(ci, op, request->Tag, rc, s_txCompleted, TxBusyMask());
    }

    private static void HandleRelease(int ci, NetworkRequest* request)
    {
        uint op = (uint)NetworkOperation.Release;
        if (ci != s_owner) { SendReply(ci, op, request->Tag, KernelResult.Invalid); return; }

        ulong mask = request->Arg0;
        uint released = 0;
        for (uint slot = 0; slot < s_net.RxSlots && slot < 64; slot++)
        {
            if (((mask >> (int)slot) & 1) == 0 || s_state->RxState[slot] != (byte)ReceiveSlotState.OwnedByClient) continue;

            s_state->RxState[slot] = (byte)ReceiveSlotState.Posted;
            s_net.PostReceive(slot);
            released++;
        }

        if (released != 0) s_net.KickReceive();
        SendReplyRaw(ci, op, request->Tag, (int)released);
    }

    private static void Dispatch(int ci, in ChannelMessageRecord record)
    {
        uint op = record.Type;
        int handle = record.HandleSlot;

        fixed (byte* dataPtr = record.Data)
        {
            var request = (NetworkRequest*)dataPtr;

            if (record.Length < (uint)sizeof(NetworkRequest))
            {
                SendReply(ci, op, record.Length >= 4 ? request->Tag : 0, KernelResult.Invalid);
                if (handle >= 0) Syscall.Close(handle);
                return;
            }

            if (op == (uint)NetworkOperation.Attach)
            {
                HandleAttach(ci, request, handle);
                return;
            }

            if (handle >= 0) Syscall.Close(handle);

            if (op == (uint)NetworkOperation.Info) HandleInfo(ci, request);
            else if (op == (uint)NetworkOperation.Connect) HandleConnect(ci, request);
            else if (op == (uint)NetworkOperation.Send) HandleSend(ci, request);
            else if (op == (uint)NetworkOperation.Release) HandleRelease(ci, request);
            else SendReply(ci, op, request->Tag, KernelResult.Invalid);
        }
    }

    // ------------------------------------------------------------ Device servicing

    private static void ClearTables()
    {
        for (int i = 0; i < 128; i++)
        {
            s_state->TxBusy[i] = 0;
            s_state->RxState[i] = (byte)ReceiveSlotState.Posted;
            s_state->RxLength[i] = 0;
            s_state->RxFifo[i] = 0;
        }

        s_fifoHead = 0;
        s_fifoTail = 0;
    }

    private static void ReapTransmits()
    {
        while (s_net.TryReapTransmit(out uint txSlot))
        {
            if (s_state->TxBusy[txSlot] == 0) continue;
            s_state->TxBusy[txSlot] = 0;
            s_txCompleted++;
        }
    }

    private static void ReapCompletions()
    {
        ReapTransmits();

        while (s_net.TryReceive(out uint rxSlot, out uint length))
        {
            if (rxSlot >= s_net.RxSlots || s_state->RxState[rxSlot] != (byte)ReceiveSlotState.Posted) continue;

            if (length == 0)
            {
                s_net.PostReceive(rxSlot);
                s_net.KickReceive();
                continue;
            }

            s_state->RxState[rxSlot] = (byte)ReceiveSlotState.Pending;
            s_state->RxLength[rxSlot] = (ushort)length;
            s_state->RxFifo[s_fifoTail & FifoMask] = (byte)rxSlot;
            s_fifoTail++;
        }
    }

    private static void MarkOwnerClosing()
    {
        if (s_owner >= 0 && s_clients[s_owner].State == ClientSessionState.Active)
        {
            s_clients[s_owner].State = ClientSessionState.Closing;
        }
    }

    private static void DeliverPending()
    {
        if (s_owner < 0 || s_event < 0 || s_clients[s_owner].State != ClientSessionState.Active) return;

        uint* words = stackalloc uint[(int)MaxBatch];

        while (s_fifoHead != s_fifoTail)
        {
            uint count = 0;
            uint head = s_fifoHead;
            while (head != s_fifoTail && count < MaxBatch)
            {
                uint slot = s_state->RxFifo[head & FifoMask];
                words[count++] = slot | ((uint)s_state->RxLength[slot] << 16);
                head++;
            }

            int rc = Syscall.SendChannel(s_event, words, (int)(count * 4), (uint)NetworkOperation.RxPacket);
            if (rc == (int)KernelResult.Full) return; // client is behind; frames stay queued
            if (rc < 0) { MarkOwnerClosing(); return; }

            for (uint i = 0; i < count; i++)
            {
                s_state->RxState[s_state->RxFifo[s_fifoHead & FifoMask]] = (byte)ReceiveSlotState.OwnedByClient;
                s_fifoHead++;
            }
        }

        if (s_linkDirty)
        {
            uint up = s_linkUp ? 1u : 0u;
            int rc = Syscall.SendChannel(s_event, &up, 4, (uint)NetworkOperation.LinkChange);
            if (rc == 0) s_linkDirty = false;
            else if (rc != (int)KernelResult.Full) MarkOwnerClosing();
        }
    }

    private static void CheckLink()
    {
        bool up = s_net.IsLinkUp;
        if (up != s_linkUp)
        {
            s_linkUp = up;
            s_linkDirty = true;
        }
    }

    private static void PollEvent()
    {
        if (s_event < 0) return;

        ChannelMessageRecord record = default;
        int r = Syscall.ReceiveChannel(s_event, &record); // clients never send here; this detects closure
        if (r == 1) { if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot); }
        else if (r < 0) MarkOwnerClosing();
    }

    /// <summary>Resets the device first (it must stop DMA), then unpins the client buffer.</summary>
    private static void DetachOwner()
    {
        if (s_owner < 0) return;

        KernelResult rc = s_net.Reset();
        if (rc != KernelResult.Ok) Fail("VirtioNet.Reset", (int)rc);

        Syscall.UnmapDma(0, s_bufferHandle);
        Syscall.Close(s_bufferHandle);
        s_bufferHandle = -1;

        if (s_event >= 0) { Syscall.Close(s_event); s_event = -1; }

        s_owner = -1;
        ClearTables();
    }

    private static void TeardownClient(int ci)
    {
        if (ci == s_owner) DetachOwner();
        Syscall.Close(s_clients[ci].Slot);
        s_clients[ci].State = ClientSessionState.Free;
        s_clients[ci].Slot = -1;
    }

    private static void PrintMac()
    {
        byte* mac = stackalloc byte[6];
        byte* hex = stackalloc byte[3];
        s_net.CopyMac(mac);

        for (int i = 0; i < 6; i++)
        {
            Ascii.FormatByteHex(mac[i], hex);
            Syscall.Print(hex);
            if (i < 5) Syscall.Print(":");
        }
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.HandleCount < 2)
        {
            Fail("requires Device handle in slot 0 and master channel in slot 1", -1);
        }

        bool forcePolling = Syscall.Argc >= 2 && Syscall.Argv[1][0] == (byte)'-' && Syscall.Argv[1][1] == (byte)'p';

        byte* rawState = stackalloc byte[sizeof(NetworkDaemonState)];
        MemoryOperations.Zero(rawState, (ulong)sizeof(NetworkDaemonState));
        s_state = (NetworkDaemonState*)rawState;

        byte* rawClients = stackalloc byte[sizeof(ClientSession) * MaxClients];
        MemoryOperations.Zero(rawClients, (ulong)(sizeof(ClientSession) * MaxClients));
        s_clients = (ClientSession*)rawClients;
        s_clients[0].Slot = MasterSlot;
        s_clients[0].State = ClientSessionState.Active;

        KernelResult rc = VirtioNet.Initialize(out s_net, deviceHandle: 0, allowInterrupts: !forcePolling);
        if (rc != KernelResult.Ok) Fail("VirtioNet.Initialize", (int)rc);

        s_linkUp = s_net.IsLinkUp;

        Syscall.Print("netd: virtio-net ");
        PrintMac();
        Syscall.Print(s_linkUp ? ", link up" : ", link down");
        Syscall.Print(s_net.IrqHandle < 0 ? ", polled" : (s_net.ConfigIrqHandle >= 0 ? ", MSI-X + config irq" : ", MSI-X"));
        Syscall.Print("\n");

        ChannelMessageRecord record = default;
        while (true)
        {
            if (s_net.IrqHandle >= 0) Syscall.AcknowledgeInterrupt(s_net.IrqHandle);
            if (s_net.ConfigIrqHandle >= 0) Syscall.AcknowledgeInterrupt(s_net.ConfigIrqHandle);

            CheckLink();
            if (s_owner >= 0) ReapCompletions();
            PollEvent();

            int live = 0;
            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State == ClientSessionState.Closing) TeardownClient(ci);
                if (s_clients[ci].State == ClientSessionState.Free) continue;
                live++;

                while (s_clients[ci].State == ClientSessionState.Active)
                {
                    int r = Syscall.ReceiveChannel(s_clients[ci].Slot, &record);
                    if (r == 1)
                    {
                        Dispatch(ci, in record);
                        continue;
                    }

                    if (r == (int)KernelResult.Closed) s_clients[ci].State = ClientSessionState.Closing;
                    break;
                }

                if (s_clients[ci].State == ClientSessionState.Closing) { TeardownClient(ci); live--; }
            }

            if (live == 0) break;

            DeliverPending();

            if (s_net.IrqHandle < 0 || s_fifoHead != s_fifoTail)
            {
                Syscall.Sleep(1);
                continue;
            }

            ulong waitMask = 1UL << s_net.IrqHandle;
            if (s_net.ConfigIrqHandle >= 0) waitMask |= 1UL << s_net.ConfigIrqHandle;
            if (s_event >= 0) waitMask |= 1UL << s_event;
            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State == ClientSessionState.Active) waitMask |= 1UL << s_clients[ci].Slot;
            }

            Syscall.WaitAny(waitMask);
        }

        s_net.Dispose();
        Syscall.Print("netd: no clients remaining, exit\n");
        Syscall.Exit(0);
    }
}
