// Client interface for netd: shared slot buffer, control RPCs, batched RX events, batched RX release.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

public enum NetOperation : uint
{
    Info = 1,
    Attach = 2,
    Send = 3,       // Length == 0 is a poll: returns the TX-busy mask without sending
    Release = 4,    // Arg0 = bitmask of RX slots to give back
    RxPacket = 5,   // event: up to 12 words, each (slot | length << 16)
    LinkChange = 6, // event: word 0 = 1 (up) / 0 (down)
    Connect = 7,    // hands out a new control channel (only one client may Attach at a time)
}

[StructLayout(LayoutKind.Sequential, Size = 24)]
public struct NetRequest
{
    public uint Tag;
    public uint Slot;
    public uint Length;
    public uint Reserved;
    public ulong Arg0;
}

[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct NetReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

public unsafe struct NetClient
{
    public const ulong DefaultBufferVa = MemoryLayout.MapRangeStart + (1UL << 36);
    public const uint SlotSize = 2048;
    public const uint MaxRxBatch = 12;
    private const uint ReleaseBatch = 8;

    private static uint s_nextTag;

    public int Channel;
    public int EventChannel;
    public int BufferHandle;
    public byte* BufferVa;
    public uint BufferPages;
    public uint RxSlots;
    public uint TxSlots;
    public uint MaxFrame;
    public bool LinkUp;
    public ulong TxCompleted;
    public ulong TxBusy;          // conservative: bit j set = TX slot j may still be owned by the device
    public uint NextTx;
    public ulong PendingRelease;  // RX slots consumed but not yet returned
    public uint BatchCount;
    public uint BatchIndex;
    public fixed uint Batch[12];
    public fixed byte Mac[6];

    /// <summary>Asks <paramref name="channel"/> (any netd channel) for a new control channel.</summary>
    public static int Connect(int channel, out int newChannel)
    {
        newChannel = -1;
        var req = new NetRequest { Tag = ++s_nextTag };
        int rc = ChannelRPC.Call(channel, (uint)NetOperation.Connect, in req, sendHandle: -1, out NetReply rep, out int handle);
        if (rc < 0) return rc;
        if (rep.Status < 0)
        {
            if (handle >= 0) Syscall.Close(handle);
            return rep.Status;
        }

        if (handle < 0) return (int)KernelResult.Invalid;
        newChannel = handle;
        return 0;
    }

    public static int Open(int channel, out NetClient client)
    {
        client = default;
        client.Channel = channel;
        client.EventChannel = -1;
        client.BufferHandle = -1;

        var req = new NetRequest { Tag = ++s_nextTag };
        int rc = ChannelRPC.Call(channel, (uint)NetOperation.Info, in req, out NetReply rep);
        if (rc < 0) return rc;
        if (rep.Status < 0) return rep.Status;

        for (int i = 0; i < 6; i++) client.Mac[i] = (byte)(rep.Arg0 >> (8 * i));
        client.LinkUp = ((rep.Arg0 >> 48) & 1) != 0;
        client.MaxFrame = (uint)rep.Arg1;
        client.TxCompleted = rep.Arg2;
        return 0;
    }

    public int Attach(uint pages, ulong virtualAddress = DefaultBufferVa)
    {
        int handle = Syscall.CreateMemory(pages);
        if (handle < 0) return handle;

        int rc = Syscall.MapMemory(handle, virtualAddress, writable: true);
        if (rc < 0)
        {
            Syscall.Close(handle);
            return rc;
        }

        var req = new NetRequest { Tag = ++s_nextTag };
        rc = ChannelRPC.Call(Channel, (uint)NetOperation.Attach, in req, handle, out NetReply rep, out int eventChannel);
        if (rc < 0 || rep.Status < 0 || eventChannel < 0)
        {
            if (eventChannel >= 0) Syscall.Close(eventChannel);
            Syscall.Close(handle);
            return rc < 0 ? rc : (rep.Status < 0 ? rep.Status : (int)KernelResult.Invalid);
        }

        BufferHandle = handle;
        EventChannel = eventChannel;
        BufferVa = (byte*)virtualAddress;
        BufferPages = pages;
        RxSlots = (uint)rep.Arg0;
        TxSlots = (uint)rep.Arg1;
        TxBusy = 0;
        NextTx = 0;
        PendingRelease = 0;
        BatchCount = 0;
        BatchIndex = 0;
        return 0;
    }

    public byte* TxBuffer(uint index) => BufferVa + (ulong)(RxSlots + index) * SlotSize;
    public byte* RxBuffer(uint slot) => BufferVa + (ulong)slot * SlotSize;

    /// <summary>Copies <paramref name="frame"/> into a free TX slot and queues it. Returns 0 or a negative error.</summary>
    public int SendFrame(byte* frame, uint length)
    {
        if (TxSlots == 0 || length == 0 || length > MaxFrame) return (int)KernelResult.OutOfRange;

        for (int attempt = 0; attempt < 200; attempt++)
        {
            uint index = 0;
            bool found = false;
            for (uint k = 0; k < TxSlots; k++)
            {
                uint candidate = NextTx + k;
                if (candidate >= TxSlots) candidate -= TxSlots;
                if (((TxBusy >> (int)candidate) & 1) == 0)
                {
                    index = candidate;
                    found = true;
                    break;
                }
            }

            if (!found)
            {
                int pr = SendSlot(0, 0); // poll: refresh the busy mask
                if (pr < 0) return pr;
                if (TxBusy == ~0UL || BusyCount() >= TxSlots) Syscall.Sleep(1);
                continue;
            }

            MemoryOperations.Copy(TxBuffer(index), frame, length);
            int rc = SendSlot(index, length);
            if (rc == (int)KernelResult.Busy)
            {
                TxBusy |= 1UL << (int)index;
                continue;
            }

            NextTx = index + 1 >= TxSlots ? 0 : index + 1;
            return rc;
        }

        return (int)KernelResult.Busy;
    }

    private uint BusyCount()
    {
        uint n = 0;
        for (uint i = 0; i < TxSlots; i++)
        {
            if (((TxBusy >> (int)i) & 1) != 0) n++;
        }
        return n;
    }

    private int SendSlot(uint index, uint length)
    {
        var req = new NetRequest { Tag = ++s_nextTag, Slot = RxSlots + index, Length = length };
        int rc = ChannelRPC.Call(Channel, (uint)NetOperation.Send, in req, out NetReply rep);
        if (rc < 0) return rc;

        TxCompleted = rep.Arg0;
        TxBusy = rep.Arg1;
        return rep.Status;
    }

    /// <summary>Returns 1 with a received frame, 0 if none is pending, or a negative error if netd is gone.</summary>
    public int TryReceive(out uint slot, out uint length)
    {
        slot = 0;
        length = 0;

        while (true)
        {
            if (BatchIndex < BatchCount)
            {
                uint word = Batch[BatchIndex++];
                slot = word & 0xFFFF;
                length = word >> 16;
                return 1;
            }

            BatchIndex = 0;
            BatchCount = 0;

            ChannelMessageRecord record = default;
            int r = Syscall.ReceiveChannel(EventChannel, &record);
            if (r != 1) return r;

            if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);

            uint* words = (uint*)record.Data;
            if (record.Type == (uint)NetOperation.LinkChange)
            {
                if (record.Length >= 4) LinkUp = words[0] != 0;
                continue;
            }

            if (record.Type != (uint)NetOperation.RxPacket) continue;

            uint count = record.Length / 4;
            if (count > MaxRxBatch) count = MaxRxBatch;
            for (uint i = 0; i < count; i++) Batch[i] = words[i];
            BatchCount = count;
        }
    }

    /// <summary>Marks an RX slot as consumed; slots are returned to the device in batches.</summary>
    public int Release(uint slot)
    {
        PendingRelease |= 1UL << (int)slot;

        uint pending = 0;
        for (uint i = 0; i < RxSlots; i++)
        {
            if (((PendingRelease >> (int)i) & 1) != 0) pending++;
        }

        return pending >= ReleaseBatch ? FlushReleases() : 0;
    }

    public int FlushReleases()
    {
        if (PendingRelease == 0) return 0;

        var req = new NetRequest { Tag = ++s_nextTag, Arg0 = PendingRelease };
        PendingRelease = 0;
        int rc = ChannelRPC.Call(Channel, (uint)NetOperation.Release, in req, out NetReply rep);
        return rc < 0 ? rc : rep.Status;
    }
}
