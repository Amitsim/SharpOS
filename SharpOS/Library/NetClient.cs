// Client interface for netd: shared slot buffer, synchronous control RPCs, asynchronous RX events.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

public enum NetOperation : uint
{
    Info = 1,
    Attach = 2,
    Send = 3,
    Release = 4,
    RxPacket = 5, // event on the event channel (no reply flag)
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
    public fixed byte Mac[6];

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
        return 0;
    }

    /// <summary>Frame buffer of TX slot <paramref name="index"/> (0..TxSlots-1). Write the Ethernet frame at offset 0.</summary>
    public byte* TxBuffer(uint index) => BufferVa + (ulong)(RxSlots + index) * SlotSize;

    /// <summary>Frame buffer of an RX slot as reported by <see cref="TryReceive"/>.</summary>
    public byte* RxBuffer(uint slot) => BufferVa + (ulong)slot * SlotSize;

    /// <summary>Transmits <paramref name="length"/> bytes from TX slot <paramref name="index"/>; returns after the device consumed it.</summary>
    public int Send(uint index, uint length)
    {
        var req = new NetRequest { Tag = ++s_nextTag, Slot = RxSlots + index, Length = length };
        int rc = ChannelRPC.Call(Channel, (uint)NetOperation.Send, in req, out NetReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    /// <summary>Returns an RX slot to the device once the frame has been consumed.</summary>
    public int Release(uint slot)
    {
        var req = new NetRequest { Tag = ++s_nextTag, Slot = slot };
        int rc = ChannelRPC.Call(Channel, (uint)NetOperation.Release, in req, out NetReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    /// <summary>Returns 1 with a received frame, 0 if none is pending, or a negative error if netd is gone.</summary>
    public int TryReceive(out uint slot, out uint length)
    {
        slot = 0;
        length = 0;

        ChannelMessageRecord record = default;
        int r = Syscall.ReceiveChannel(EventChannel, &record);
        if (r != 1) return r;

        if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);
        if (record.Type != (uint)NetOperation.RxPacket || record.Length < 8) return 0;

        uint* words = (uint*)record.Data;
        slot = words[0];
        length = words[1];
        return 1;
    }

    public int WaitForPacket() => Syscall.WaitForChannel(EventChannel);
}