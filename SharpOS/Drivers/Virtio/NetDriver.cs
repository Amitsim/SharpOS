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

internal static unsafe class Program
{
    private const int MaxClients = 4;
    private const int MasterSlot = 1;
    private const uint FifoMask = 127;
    private const uint MaxBatch = 12;

    private const byte RxPosted = 0, RxPending = 1, RxClient = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Session
    {
        public int Slot;
        public uint State; // 0 free, 1 live, 2 closing
    }

    private static VirtioNet s_net;
    private static ulong* s_frames;

    private static byte* s_rxState;
    private static ushort* s_rxLength;
    private static byte* s_rxFifo;
    private static byte* s_txBusy;
    private static Session* s_clients;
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

    private static int SendReply(int ci, uint op, uint tag, int status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, int attachedHandle = -1)
    {
        if (s_clients[ci].State != 1) return (int)KernelResult.Closed;

        var reply = new NetReply { Tag = tag, Status = status, Arg0 = a0, Arg1 = a1, Arg2 = a2 };
        int rc = Syscall.SendChannel(
            s_clients[ci].Slot,
            &reply,
            sizeof(NetReply),
            op | ChannelRPC.ReplyFlag,
            attachedHandle,
            rightsMask: 0);

        if (rc < 0) s_clients[ci].State = 2; // dead or non-draining client
        return rc;
    }

    private static ulong TxBusyMask()
    {
        ulong mask = 0;
        for (uint j = 0; j < s_net.TxSlots && j < 64; j++)
        {
            if (s_txBusy[s_net.RxSlots + j] != 0) mask |= 1UL << (int)j;
        }
        return mask;
    }

    // ------------------------------------------------------------ Request handlers

    private static void HandleInfo(int ci, NetRequest* request)
    {
        byte* mac = stackalloc byte[6];
        VirtioNet.CopyMac(ref s_net, mac);

        ulong packed = 0;
        for (int i = 0; i < 6; i++) packed |= (ulong)mac[i] << (8 * i);
        if (s_linkUp) packed |= 1UL << 48;

        SendReply(ci, (uint)NetOperation.Info, request->Tag, 0, packed, VirtioNet.MaxFrameLength, s_txCompleted);
    }

    private static void HandleConnect(int ci, NetRequest* request)
    {
        uint op = (uint)NetOperation.Connect;

        int fresh = -1;
        for (int i = 0; i < MaxClients; i++)
        {
            if (s_clients[i].State == 0) { fresh = i; break; }
        }

        if (fresh < 0) { SendReply(ci, op, request->Tag, (int)KernelResult.Full); return; }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { SendReply(ci, op, request->Tag, pair); return; }

        int serverSlot = pair & 0xFFFF;
        int clientSlot = pair >> 16;
        s_clients[fresh].Slot = serverSlot;
        s_clients[fresh].State = 1;

        if (SendReply(ci, op, request->Tag, 0, 0, 0, 0, clientSlot) < 0)
        {
            Syscall.Close(clientSlot);
            Syscall.Close(serverSlot);
            s_clients[fresh].State = 0;
        }
    }

    private static void HandleAttach(int ci, NetRequest* request, int handle)
    {
        uint tag = request->Tag;
        uint op = (uint)NetOperation.Attach;

        if (handle < 0) { SendReply(ci, op, tag, (int)KernelResult.Invalid); return; }
        if (s_owner >= 0)
        {
            Syscall.Close(handle);
            SendReply(ci, op, tag, (int)KernelResult.Busy);
            return;
        }

        HandleInfoRecord info = default;
        if (Syscall.HandleInfo(handle, &info) < 0 || info.Kind != HandleKind.Memory ||
            info.Data0 == 0 || info.Data0 > VirtioNet.MaxBufferPages)
        {
            Syscall.Close(handle);
            SendReply(ci, op, tag, (int)KernelResult.WrongType);
            return;
        }

        int pair = Syscall.CreateChannel();
        if (pair < 0)
        {
            Syscall.Close(handle);
            SendReply(ci, op, tag, pair);
            return;
        }

        int serverSlot = pair & 0xFFFF;
        int clientSlot = pair >> 16;

        int pages = Syscall.MapDma(0, handle, s_frames, VirtioNet.MaxBufferPages);
        if (pages <= 0 || pages > (int)VirtioNet.MaxBufferPages)
        {
            if (pages > 0) Syscall.UnmapDma(0, handle);
            Syscall.Close(handle);
            Syscall.Close(serverSlot);
            Syscall.Close(clientSlot);
            SendReply(ci, op, tag, pages < 0 ? pages : (int)KernelResult.OutOfRange);
            return;
        }

        int rc = VirtioNet.AttachBuffers(ref s_net, s_frames, (uint)pages);
        if (rc < 0)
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

        if (SendReply(ci, op, tag, 0, s_net.RxSlots, s_net.TxSlots, s_txCompleted, clientSlot) < 0)
        {
            Syscall.Close(clientSlot); // not transferred; the owner is torn down by the closing state
        }
    }

    private static void HandleSend(int ci, NetRequest* request)
    {
        uint op = (uint)NetOperation.Send;
        uint slot = request->Slot;

        if (ci != s_owner) { SendReply(ci, op, request->Tag, (int)KernelResult.Invalid); return; }

        ReapTransmits();

        if (request->Length == 0) // poll
        {
            SendReply(ci, op, request->Tag, 0, s_txCompleted, TxBusyMask());
            return;
        }

        if (slot < s_net.RxSlots || slot >= s_net.RxSlots + s_net.TxSlots)
        {
            SendReply(ci, op, request->Tag, (int)KernelResult.OutOfRange, s_txCompleted, TxBusyMask());
            return;
        }

        if (s_txBusy[slot] != 0)
        {
            SendReply(ci, op, request->Tag, (int)KernelResult.Busy, s_txCompleted, TxBusyMask());
            return;
        }

        int rc = VirtioNet.Transmit(ref s_net, slot, request->Length);
        if (rc == 0) s_txBusy[slot] = 1;
        SendReply(ci, op, request->Tag, rc, s_txCompleted, TxBusyMask());
    }

    private static void HandleRelease(int ci, NetRequest* request)
    {
        uint op = (uint)NetOperation.Release;
        if (ci != s_owner) { SendReply(ci, op, request->Tag, (int)KernelResult.Invalid); return; }

        ulong mask = request->Arg0;
        uint released = 0;
        for (uint slot = 0; slot < s_net.RxSlots && slot < 64; slot++)
        {
            if (((mask >> (int)slot) & 1) == 0 || s_rxState[slot] != RxClient) continue;

            s_rxState[slot] = RxPosted;
            VirtioNet.PostReceive(ref s_net, slot);
            released++;
        }

        if (released != 0) VirtioNet.KickReceive(ref s_net);
        SendReply(ci, op, request->Tag, (int)released);
    }

    private static void Dispatch(int ci, in ChannelMessageRecord record)
    {
        uint op = record.Type;
        int handle = record.HandleSlot;

        fixed (byte* dataPtr = record.Data)
        {
            var request = (NetRequest*)dataPtr;

            if (record.Length < (uint)sizeof(NetRequest))
            {
                SendReply(ci, op, record.Length >= 4 ? request->Tag : 0, (int)KernelResult.Invalid);
                if (handle >= 0) Syscall.Close(handle);
                return;
            }

            if (op == (uint)NetOperation.Attach)
            {
                HandleAttach(ci, request, handle);
                return;
            }

            if (handle >= 0) Syscall.Close(handle);

            if (op == (uint)NetOperation.Info) HandleInfo(ci, request);
            else if (op == (uint)NetOperation.Connect) HandleConnect(ci, request);
            else if (op == (uint)NetOperation.Send) HandleSend(ci, request);
            else if (op == (uint)NetOperation.Release) HandleRelease(ci, request);
            else SendReply(ci, op, request->Tag, (int)KernelResult.Invalid);
        }
    }

    // ------------------------------------------------------------ Device servicing

    private static void ClearTables()
    {
        for (int i = 0; i < 128; i++)
        {
            s_txBusy[i] = 0;
            s_rxState[i] = RxPosted;
            s_rxLength[i] = 0;
            s_rxFifo[i] = 0;
        }

        s_fifoHead = 0;
        s_fifoTail = 0;
    }

    private static void ReapTransmits()
    {
        while (VirtioNet.TryReapTransmit(ref s_net, out uint txSlot))
        {
            if (s_txBusy[txSlot] == 0) continue;
            s_txBusy[txSlot] = 0;
            s_txCompleted++;
        }
    }

    private static void ReapCompletions()
    {
        ReapTransmits();

        while (VirtioNet.TryReceive(ref s_net, out uint rxSlot, out uint length))
        {
            if (rxSlot >= s_net.RxSlots || s_rxState[rxSlot] != RxPosted) continue;

            if (length == 0)
            {
                VirtioNet.PostReceive(ref s_net, rxSlot);
                VirtioNet.KickReceive(ref s_net);
                continue;
            }

            s_rxState[rxSlot] = RxPending;
            s_rxLength[rxSlot] = (ushort)length;
            s_rxFifo[s_fifoTail & FifoMask] = (byte)rxSlot;
            s_fifoTail++;
        }
    }

    private static void MarkOwnerClosing()
    {
        if (s_owner >= 0 && s_clients[s_owner].State == 1) s_clients[s_owner].State = 2;
    }

    private static void DeliverPending()
    {
        if (s_owner < 0 || s_event < 0 || s_clients[s_owner].State != 1) return;

        uint* words = stackalloc uint[(int)MaxBatch];

        while (s_fifoHead != s_fifoTail)
        {
            uint count = 0;
            uint head = s_fifoHead;
            while (head != s_fifoTail && count < MaxBatch)
            {
                uint slot = s_rxFifo[head & FifoMask];
                words[count++] = slot | ((uint)s_rxLength[slot] << 16);
                head++;
            }

            int rc = Syscall.SendChannel(s_event, words, (int)(count * 4), (uint)NetOperation.RxPacket);
            if (rc == (int)KernelResult.Full) return; // client is behind; frames stay queued
            if (rc < 0) { MarkOwnerClosing(); return; }

            for (uint i = 0; i < count; i++)
            {
                s_rxState[s_rxFifo[s_fifoHead & FifoMask]] = RxClient;
                s_fifoHead++;
            }
        }

        if (s_linkDirty)
        {
            uint up = s_linkUp ? 1u : 0u;
            int rc = Syscall.SendChannel(s_event, &up, 4, (uint)NetOperation.LinkChange);
            if (rc == 0) s_linkDirty = false;
            else if (rc != (int)KernelResult.Full) MarkOwnerClosing();
        }
    }

    private static void CheckLink()
    {
        bool up = VirtioNet.IsLinkUp(ref s_net);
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

        int rc = VirtioNet.Reset(ref s_net);
        if (rc < 0) Fail("VirtioNet.Reset", rc);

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
        s_clients[ci].State = 0;
        s_clients[ci].Slot = -1;
    }

    private static void PrintMac()
    {
        byte* mac = stackalloc byte[6];
        byte* hex = stackalloc byte[3];
        VirtioNet.CopyMac(ref s_net, mac);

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

        ulong* frames = stackalloc ulong[(int)VirtioNet.MaxBufferPages];
        s_frames = frames;
        
        byte* block = stackalloc byte[704];
        for (int i = 0; i < 704; i++) block[i] = 0;
        s_txBusy = block;                       // 0   .. 128
        s_rxState = block + 128;                // 128 .. 256
        s_rxLength = (ushort*)(block + 256);    // 256 .. 512
        s_rxFifo = block + 512;                 // 512 .. 640
        s_clients = (Session*)(block + 640);    // 640 .. 672

        s_clients[0].Slot = MasterSlot;
        s_clients[0].State = 1;

        int rc = VirtioNet.Initialize(out s_net, deviceHandle: 0, allowInterrupts: !forcePolling);
        if (rc < 0) Fail("VirtioNet.Initialize", rc);

        s_linkUp = VirtioNet.IsLinkUp(ref s_net);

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
                if (s_clients[ci].State == 2) TeardownClient(ci);
                if (s_clients[ci].State == 0) continue;
                live++;

                while (s_clients[ci].State == 1)
                {
                    int r = Syscall.ReceiveChannel(s_clients[ci].Slot, &record);
                    if (r == 1)
                    {
                        Dispatch(ci, in record);
                        continue;
                    }

                    if (r == (int)KernelResult.Closed) s_clients[ci].State = 2;
                    break;
                }

                if (s_clients[ci].State == 2) { TeardownClient(ci); live--; }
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
                if (s_clients[ci].State == 1) waitMask |= 1UL << s_clients[ci].Slot;
            }

            Syscall.WaitAny(waitMask);
        }

        VirtioNet.Stop(ref s_net);
        Syscall.Print("netd: no clients remaining, exit\n");
        Syscall.Exit(0);
    }
}
