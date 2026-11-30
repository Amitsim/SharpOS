// Client interface for netd: shared slot buffer, control RPCs, batched RX events, batched RX release.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

public readonly unsafe struct IPv4Address
{
    public static readonly IPv4Address None = new(0);
    public static readonly IPv4Address Loopback = new(0x7F000001u);
    public static readonly IPv4Address Broadcast = new(0xFFFFFFFFu);

    public readonly uint RawValue;

    public IPv4Address(uint rawValue) => RawValue = rawValue;

    public IPv4Address(byte octet0, byte octet1, byte octet2, byte octet3) =>
        RawValue = ((uint)octet0 << 24) | ((uint)octet1 << 16) | ((uint)octet2 << 8) | octet3;

    public bool IsNone => RawValue == 0;
    public byte Octet0 => (byte)(RawValue >> 24);
    public byte Octet1 => (byte)(RawValue >> 16);
    public byte Octet2 => (byte)(RawValue >> 8);
    public byte Octet3 => (byte)RawValue;

    public static bool TryParse(byte* text, uint length, out IPv4Address address)
    {
        address = None;
        uint packed = 0;
        uint octets = 0, value = 0, digits = 0;

        for (uint i = 0; i <= length; i++)
        {
            byte ch = i < length ? text[i] : (byte)'.';
            if (ch >= (byte)'0' && ch <= (byte)'9')
            {
                value = value * 10 + (uint)(ch - (byte)'0');
                digits++;
                if (value > 255 || digits > 3) return false;
            }
            else if (ch == (byte)'.')
            {
                if (digits == 0) return false;
                packed = (packed << 8) | value;
                octets++;
                value = 0;
                digits = 0;
            }
            else
            {
                return false;
            }
        }

        if (octets != 4) return false;
        address = new IPv4Address(packed);
        return true;
    }

    public void Print()
    {
        Syscall.PrintInt64(Octet0); Syscall.Print(".");
        Syscall.PrintInt64(Octet1); Syscall.Print(".");
        Syscall.PrintInt64(Octet2); Syscall.Print(".");
        Syscall.PrintInt64(Octet3);
    }
}

public enum NetworkOperation : uint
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
public struct NetworkRequest
{
    public uint Tag;
    public uint Slot;
    public uint Length;
    public uint Reserved;
    public ulong Arg0;
}

[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct NetworkReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

public unsafe struct NetworkClient
{
    public const ulong DefaultBufferVirtualAddress = MemoryLayout.MapRangeStart + (1UL << 36);
    public const uint SlotSize = 2048;
    public const uint MaxReceiveBatch = 12;
    private const uint ReleaseBatchThreshold = 8;

    private uint _nextTag;
    public int Channel;
    public int EventChannel;
    public int BufferHandle;
    public byte* BufferVirtualAddress;
    public uint BufferPages;
    public bool BufferVaOwned;
    public uint RxSlots;
    public uint TxSlots;
    public uint MaxFrame;
    public bool IsLinkUp;
    public ulong TxCompleted;
    public ulong TxBusy;          // conservative: bit j set = TX slot j may still be owned by the device
    public uint NextTx;
    public ulong PendingRelease;  // RX slots consumed but not yet returned
    public uint BatchCount;
    public uint BatchIndex;
    public fixed uint Batch[12];
    public fixed byte Mac[6];

    /// <summary>Asks <paramref name="channel"/> (any netd channel) for a new control channel.</summary>
    public static KernelResult Connect(int channel, out int newChannel)
    {
        newChannel = -1;
        var req = new NetworkRequest { Tag = 1 };
        int rc = ChannelRpc.Call(channel, (uint)NetworkOperation.Connect, in req, sendHandle: -1, out NetworkReply rep, out int handle);
        if (rc < 0) return (KernelResult)rc;
        if (rep.Status < 0)
        {
            if (handle >= 0) Syscall.Close(handle);
            return (KernelResult)rep.Status;
        }

        if (handle < 0) return KernelResult.Invalid;
        newChannel = handle;
        return KernelResult.Ok;
    }

    public static KernelResult Open(int channel, out NetworkClient client)
    {
        client = default;
        client.Channel = channel;
        client.EventChannel = -1;
        client.BufferHandle = -1;

        var req = new NetworkRequest { Tag = ++client._nextTag };
        int rc = ChannelRpc.Call(channel, (uint)NetworkOperation.Info, in req, out NetworkReply rep);
        if (rc < 0) return (KernelResult)rc;
        if (rep.Status < 0) return (KernelResult)rep.Status;

        for (int i = 0; i < 6; i++) client.Mac[i] = (byte)(rep.Arg0 >> (8 * i));
        client.IsLinkUp = ((rep.Arg0 >> 48) & 1) != 0;
        client.MaxFrame = (uint)rep.Arg1;
        client.TxCompleted = rep.Arg2;
        return KernelResult.Ok;
    }

    public KernelResult Attach(uint pages, ulong virtualAddress = 0)
    {
        bool owned = virtualAddress == 0;
        int handle;
        if (owned)
        {
            int mrc = VaSpace.CreateAndMap(pages, writable: true, out handle, out virtualAddress);
            if (mrc < 0) return (KernelResult)mrc;
        }
        else
        {
            handle = Syscall.CreateMemory(pages);
            if (handle < 0) return (KernelResult)handle;
            int mrc = Syscall.MapMemory(handle, virtualAddress, writable: true);
            if (mrc < 0) { Syscall.Close(handle); return (KernelResult)mrc; }
        }

        var req = new NetworkRequest { Tag = ++_nextTag };
        int rc = ChannelRpc.Call(Channel, (uint)NetworkOperation.Attach, in req, handle, out NetworkReply rep, out int eventChannel);
        if (rc < 0 || rep.Status < 0 || eventChannel < 0)
        {
            if (eventChannel >= 0) Syscall.Close(eventChannel);
            VaSpace.CloseAndRelease(handle, virtualAddress, pages, owned);
            return rc < 0 ? (KernelResult)rc : (rep.Status < 0 ? (KernelResult)rep.Status : KernelResult.Invalid);
        }

        BufferHandle = handle;
        BufferVaOwned = owned;
        EventChannel = eventChannel;
        BufferVirtualAddress = (byte*)virtualAddress;
        BufferPages = pages;
        RxSlots = (uint)rep.Arg0;
        TxSlots = (uint)rep.Arg1;
        TxBusy = 0;
        NextTx = 0;
        PendingRelease = 0;
        BatchCount = 0;
        BatchIndex = 0;
        return KernelResult.Ok;
    }

    public readonly byte* GetTransmitBuffer(uint index) => BufferVirtualAddress + (ulong)(RxSlots + index) * SlotSize;
    public readonly byte* GetReceiveBuffer(uint slot) => BufferVirtualAddress + (ulong)slot * SlotSize;

    /// <summary>Copies <paramref name="frame"/> into a free TX slot and queues it.</summary>
    public KernelResult SendFrame(byte* frame, uint length)
    {
        if (TxSlots == 0 || length == 0 || length > MaxFrame) return KernelResult.OutOfRange;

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
                KernelResult pollResult = SendSlot(0, 0); // poll: refresh the busy mask
                if (pollResult != KernelResult.Ok) return pollResult;
                if (TxBusy == ~0UL || CountBusySlots() >= TxSlots) Syscall.Sleep(1);
                continue;
            }

            MemoryOperations.Copy(GetTransmitBuffer(index), frame, length);
            KernelResult rc = SendSlot(index, length);
            if (rc == KernelResult.Busy)
            {
                TxBusy |= 1UL << (int)index;
                continue;
            }

            NextTx = index + 1 >= TxSlots ? 0 : index + 1;
            return rc;
        }

        return KernelResult.Busy;
    }

    private readonly uint CountBusySlots()
    {
        uint n = 0;
        for (uint i = 0; i < TxSlots; i++)
        {
            if (((TxBusy >> (int)i) & 1) != 0) n++;
        }
        return n;
    }

    private KernelResult SendSlot(uint index, uint length)
    {
        var req = new NetworkRequest { Tag = ++_nextTag, Slot = RxSlots + index, Length = length };
        int rc = ChannelRpc.Call(Channel, (uint)NetworkOperation.Send, in req, out NetworkReply rep);
        if (rc < 0) return (KernelResult)rc;

        TxCompleted = rep.Arg0;
        TxBusy = rep.Arg1;
        return (KernelResult)rep.Status;
    }

    /// <summary>
    /// Attempts to dequeue a received frame. Returns <c>true</c> if a frame was dequeued;
    /// otherwise <c>false</c>, with <paramref name="status"/> set to <see cref="KernelResult.Ok"/> if empty or an error if closed.
    /// </summary>
    public bool TryReceive(out uint slot, out uint length, out KernelResult status)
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
                status = KernelResult.Ok;
                return true;
            }

            BatchIndex = 0;
            BatchCount = 0;

            ChannelMessageRecord record = default;
            int r = Syscall.ReceiveChannel(EventChannel, &record);
            if (r == 0)
            {
                status = KernelResult.Ok;
                return false;
            }
            if (r < 0)
            {
                status = (KernelResult)r;
                return false;
            }

            if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);

            uint* words = (uint*)record.Data;
            if (record.Type == (uint)NetworkOperation.LinkChange)
            {
                if (record.Length >= 4) IsLinkUp = words[0] != 0;
                continue;
            }

            if (record.Type != (uint)NetworkOperation.RxPacket) continue;

            uint count = record.Length / 4;
            if (count > MaxReceiveBatch) count = MaxReceiveBatch;
            for (uint i = 0; i < count; i++) Batch[i] = words[i];
            BatchCount = count;
        }
    }

    /// <summary>Marks an RX slot as consumed; slots are returned to the device in batches.</summary>
    public KernelResult Release(uint slot)
    {
        PendingRelease |= 1UL << (int)slot;

        uint pending = 0;
        for (uint i = 0; i < RxSlots; i++)
        {
            if (((PendingRelease >> (int)i) & 1) != 0) pending++;
        }

        return pending >= ReleaseBatchThreshold ? FlushReleases() : KernelResult.Ok;
    }

    public KernelResult FlushReleases()
    {
        if (PendingRelease == 0) return KernelResult.Ok;

        var req = new NetworkRequest { Tag = ++_nextTag, Arg0 = PendingRelease };
        PendingRelease = 0;
        int rc = ChannelRpc.Call(Channel, (uint)NetworkOperation.Release, in req, out NetworkReply rep);
        return rc < 0 ? (KernelResult)rc : (KernelResult)rep.Status;
    }

    public void Dispose()
    {
        FlushReleases();
        if (EventChannel >= 0) { Syscall.Close(EventChannel); EventChannel = -1; }
        VaSpace.CloseAndRelease(BufferHandle, (ulong)BufferVirtualAddress, BufferPages, BufferVaOwned);
        BufferHandle = -1;
        BufferVaOwned = false;
        if (Channel >= 0) { Syscall.Close(Channel); Channel = -1; }
        BufferVirtualAddress = null;
        BufferPages = 0;
        RxSlots = 0;
        TxSlots = 0;
    }
}
