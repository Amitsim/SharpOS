// virtio-net daemon (userspace). Slot 0 = Device handle, slot 1 = client control channel.
// Usage: netd.elf [-p]   (-p forces polling instead of MSI-X)
//
// Single client. The client attaches a shared memory object (see VirtioNet slot model); RX frames are announced on a
// separate event channel so that control RPCs (ChannelRPC.Call) never swallow them. Exits when the client goes away.

using SharpKernel.Abi;

namespace SharpOS.Netd;

internal static unsafe class Program
{
    private const int ControlSlot = 1;
    private const uint FifoMask = 127;

    private const byte RxPosted = 0, RxPending = 1, RxClient = 2;

    private static VirtioNet s_net;
    private static ulong* s_frames;

    private static byte* s_rxState;     // per RX slot
    private static ushort* s_rxLength;  // per RX slot, valid while RxPending
    private static byte* s_rxFifo;      // delivery order of pending RX slots
    private static byte* s_txBusy;      // per global slot
    private static uint* s_txTag;       // per global slot
    private static uint s_fifoHead, s_fifoTail;

    private static int s_bufferHandle = -1;
    private static int s_event = -1;
    private static bool s_attached;
    private static bool s_closing;

    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("netd: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static int SendReply(uint op, uint tag, int status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, int attachedHandle = -1)
    {
        if (s_closing) return (int)KernelResult.Closed;

        var reply = new NetReply { Tag = tag, Status = status, Arg0 = a0, Arg1 = a1, Arg2 = a2 };
        int rc = Syscall.SendChannel(
            ControlSlot,
            &reply,
            sizeof(NetReply),
            op | ChannelRPC.ReplyFlag,
            attachedHandle,
            rightsMask: 0);

        if (rc < 0) s_closing = true; // dead or non-draining client
        return rc;
    }

    private static void HandleInfo(NetRequest* request)
    {
        byte* mac = stackalloc byte[6];
        VirtioNet.CopyMac(ref s_net, mac);

        ulong packed = 0;
        for (int i = 0; i < 6; i++) packed |= (ulong)mac[i] << (8 * i);
        if (VirtioNet.IsLinkUp(ref s_net)) packed |= 1UL << 48;

        SendReply((uint)NetOperation.Info, request->Tag, 0, packed, VirtioNet.MaxFrameLength);
    }

    private static void HandleAttach(NetRequest* request, int handle)
    {
        uint tag = request->Tag;
        uint op = (uint)NetOperation.Attach;

        if (handle < 0) { SendReply(op, tag, (int)KernelResult.Invalid); return; }
        if (s_attached)
        {
            Syscall.Close(handle);
            SendReply(op, tag, (int)KernelResult.Busy);
            return;
        }

        HandleInfoRecord info = default;
        if (Syscall.HandleInfo(handle, &info) < 0 || info.Kind != HandleKind.Memory ||
            info.Data0 == 0 || info.Data0 > VirtioNet.MaxBufferPages)
        {
            Syscall.Close(handle);
            SendReply(op, tag, (int)KernelResult.WrongType);
            return;
        }

        int pair = Syscall.CreateChannel();
        if (pair < 0)
        {
            Syscall.Close(handle);
            SendReply(op, tag, pair);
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
            SendReply(op, tag, pages < 0 ? pages : (int)KernelResult.OutOfRange);
            return;
        }

        int rc = VirtioNet.AttachBuffers(ref s_net, s_frames, (uint)pages);
        if (rc < 0)
        {
            Syscall.UnmapDma(0, handle);
            Syscall.Close(handle);
            Syscall.Close(serverSlot);
            Syscall.Close(clientSlot);
            SendReply(op, tag, rc);
            return;
        }

        s_bufferHandle = handle;
        s_event = serverSlot;
        s_attached = true;

        if (SendReply(op, tag, 0, s_net.RxSlots, s_net.TxSlots, 0, clientSlot) < 0)
        {
            Syscall.Close(clientSlot); // not transferred
        }
    }

    private static void HandleSend(NetRequest* request)
    {
        uint op = (uint)NetOperation.Send;
        uint slot = request->Slot;

        if (!s_attached) { SendReply(op, request->Tag, (int)KernelResult.Invalid); return; }
        if (slot < s_net.RxSlots || slot >= s_net.RxSlots + s_net.TxSlots)
        {
            SendReply(op, request->Tag, (int)KernelResult.OutOfRange);
            return;
        }

        if (s_txBusy[slot] != 0) { SendReply(op, request->Tag, (int)KernelResult.Busy); return; }

        int rc = VirtioNet.Transmit(ref s_net, slot, request->Length);
        if (rc < 0) { SendReply(op, request->Tag, rc); return; }

        s_txBusy[slot] = 1;
        s_txTag[slot] = request->Tag; // reply is sent when the device completes the transmit
    }

    private static void HandleRelease(NetRequest* request)
    {
        uint op = (uint)NetOperation.Release;
        uint slot = request->Slot;

        if (!s_attached || slot >= s_net.RxSlots || s_rxState[slot] != RxClient)
        {
            SendReply(op, request->Tag, (int)KernelResult.BadObject);
            return;
        }

        s_rxState[slot] = RxPosted;
        VirtioNet.RepostReceive(ref s_net, slot);
        SendReply(op, request->Tag, 0);
    }

    private static void Dispatch(in ChannelMessageRecord record)
    {
        uint op = record.Type;
        int handle = record.HandleSlot;

        fixed (byte* dataPtr = record.Data)
        {
            var request = (NetRequest*)dataPtr;

            if (record.Length < (uint)sizeof(NetRequest))
            {
                SendReply(op, record.Length >= 4 ? request->Tag : 0, (int)KernelResult.Invalid);
                if (handle >= 0) Syscall.Close(handle);
                return;
            }

            if (op == (uint)NetOperation.Attach)
            {
                HandleAttach(request, handle);
                return;
            }

            if (handle >= 0) Syscall.Close(handle);

            if (op == (uint)NetOperation.Info) HandleInfo(request);
            else if (op == (uint)NetOperation.Send) HandleSend(request);
            else if (op == (uint)NetOperation.Release) HandleRelease(request);
            else SendReply(op, request->Tag, (int)KernelResult.Invalid);
        }
    }

    private static void ReapCompletions()
    {
        while (VirtioNet.TryReapTransmit(ref s_net, out uint txSlot))
        {
            if (s_txBusy[txSlot] == 0) continue;
            s_txBusy[txSlot] = 0;
            SendReply((uint)NetOperation.Send, s_txTag[txSlot], 0);
        }

        while (VirtioNet.TryReceive(ref s_net, out uint rxSlot, out uint length))
        {
            if (rxSlot >= s_net.RxSlots || s_rxState[rxSlot] != RxPosted) continue;

            if (length == 0)
            {
                VirtioNet.RepostReceive(ref s_net, rxSlot);
                continue;
            }

            s_rxState[rxSlot] = RxPending;
            s_rxLength[rxSlot] = (ushort)length;
            s_rxFifo[s_fifoTail & FifoMask] = (byte)rxSlot;
            s_fifoTail++;
        }
    }

    private static void DeliverPending()
    {
        while (s_fifoHead != s_fifoTail && s_event >= 0 && !s_closing)
        {
            uint slot = s_rxFifo[s_fifoHead & FifoMask];
            uint* words = stackalloc uint[2];
            words[0] = slot;
            words[1] = s_rxLength[slot];

            int rc = Syscall.SendChannel(s_event, words, 8, (uint)NetOperation.RxPacket);
            if (rc == (int)KernelResult.Full) return; // client is behind; the frame stays queued
            if (rc < 0) { s_closing = true; return; }

            s_rxState[slot] = RxClient;
            s_fifoHead++;
        }
    }

    private static void PollClient()
    {
        ChannelMessageRecord record = default;

        while (!s_closing)
        {
            int r = Syscall.ReceiveChannel(ControlSlot, &record);
            if (r == 1) { Dispatch(in record); continue; }
            if (r < 0) s_closing = true;
            break;
        }

        if (s_event >= 0 && !s_closing)
        {
            int r = Syscall.ReceiveChannel(s_event, &record); // clients never send here; this detects closure
            if (r == 1 && record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);
            else if (r < 0) s_closing = true;
        }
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
            Fail("requires Device handle in slot 0 and client channel in slot 1", -1);
        }

        bool forcePolling = Syscall.Argc >= 2 && Syscall.Argv[1][0] == (byte)'-' && Syscall.Argv[1][1] == (byte)'p';

        ulong* frames = stackalloc ulong[(int)VirtioNet.MaxBufferPages];
        s_frames = frames;

        byte* block = stackalloc byte[1152];
        for (int i = 0; i < 1152; i++) block[i] = 0;
        s_txBusy = block;                       // 0   .. 128
        s_rxState = block + 128;                // 128 .. 256
        s_rxLength = (ushort*)(block + 256);    // 256 .. 512
        s_rxFifo = block + 512;                 // 512 .. 640
        s_txTag = (uint*)(block + 640);         // 640 .. 1152

        int rc = VirtioNet.Initialize(out s_net, deviceHandle: 0, allowInterrupts: !forcePolling);
        if (rc < 0) Fail("VirtioNet.Initialize", rc);

        bool polled = s_net.IrqHandle < 0;

        Syscall.Print("netd: virtio-net ");
        PrintMac();
        Syscall.Print(VirtioNet.IsLinkUp(ref s_net) ? ", link up" : ", link down");
        Syscall.Print(polled ? ", polled\n" : ", MSI-X\n");

        while (!s_closing)
        {
            if (!polled) Syscall.AcknowledgeInterrupt(s_net.IrqHandle);

            ReapCompletions();
            DeliverPending();
            PollClient();
            if (s_closing) break;

            if (polled || s_fifoHead != s_fifoTail)
            {
                Syscall.Sleep(1);
                continue;
            }

            ulong waitMask = (1UL << ControlSlot) | (1UL << s_net.IrqHandle);
            if (s_event >= 0) waitMask |= 1UL << s_event;
            Syscall.WaitAny(waitMask);
        }

        VirtioNet.Stop(ref s_net); // reset first: the device must stop DMA before client pages are unpinned

        if (s_attached)
        {
            Syscall.UnmapDma(0, s_bufferHandle);
            Syscall.Close(s_bufferHandle);
        }

        if (s_event >= 0) Syscall.Close(s_event);
        Syscall.Close(ControlSlot);

        Syscall.Print("netd: client gone, exit\n");
        Syscall.Exit(0);
    }
}