// Client interface for blkd block slices.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace UserSpace;

public enum BlockOperation : uint
{
    Info = 1,
    Register = 2,
    Unregister = 3,
    Read = 4,
    Write = 5,
    Flush = 6,
    Slice = 7,
}

[StructLayout(LayoutKind.Sequential, Size = 40)]
public struct BlockRequest
{
    public uint Tag;
    public uint BufferId;
    public ulong Lba;
    public uint Count;
    public uint Offset;
    public ulong Arg0;
    public ulong Arg1;
}

[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct BlockReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

public unsafe struct BlockClient
{
    public const ulong DefaultBufferVa = KernelMemoryLayout.MapRangeStart + (1UL << 36);
    public const uint MaxInflightRequests = 8;
    public const uint SliceWritableFlag = 1;

    private static uint s_nextTag;

    public int Channel;
    public uint BlockSize;
    public bool IsWritable;
    public uint MaxBlocksPerRequest;
    public ulong BlockCount;

    public int BufferId;
    public int BufferHandle;
    public byte* BufferVa;
    public uint BufferPages;

    public static int Open(int channel, out BlockClient client)
    {
        client = default;
        client.Channel = channel;
        client.BufferId = -1;
        client.BufferHandle = -1;

        var req = new BlockRequest { Tag = ++s_nextTag };
        int rc = RpcChannel.Call(channel, (uint)BlockOperation.Info, in req, out BlockReply rep);
        if (rc < 0) return rc;
        if (rep.Status < 0) return rep.Status;

        client.BlockSize = (uint)rep.Arg0;
        client.IsWritable = (rep.Arg0 >> 32) != 0;
        client.BlockCount = rep.Arg1;
        client.MaxBlocksPerRequest = (uint)rep.Arg2;
        return 0;
    }

    public int RegisterBuffer(uint pages, ulong virtualAddress = DefaultBufferVa)
    {
        int handle = Syscall.CreateMemory(pages);
        if (handle < 0) return handle;

        int rc = Syscall.MapMemory(handle, virtualAddress, writable: true);
        if (rc < 0)
        {
            Syscall.Close(handle);
            return rc;
        }

        var req = new BlockRequest { Tag = ++s_nextTag };
        rc = RpcChannel.Call(Channel, (uint)BlockOperation.Register, in req, handle, out BlockReply rep, out int extra);
        if (extra >= 0) Syscall.Close(extra);

        if (rc < 0 || rep.Status < 0)
        {
            Syscall.Close(handle);
            return rc < 0 ? rc : rep.Status;
        }

        BufferHandle = handle;
        BufferId = (int)rep.Arg0;
        BufferVa = (byte*)virtualAddress;
        BufferPages = pages;
        return 0;
    }

    public int UnregisterBuffer()
    {
        if (BufferId < 0) return 0;

        var req = new BlockRequest { Tag = ++s_nextTag, BufferId = (uint)BufferId };
        int rc = RpcChannel.Call(Channel, (uint)BlockOperation.Unregister, in req, out BlockReply rep);
        if (rc < 0) return rc;
        if (rep.Status < 0) return rep.Status;

        Syscall.Close(BufferHandle);
        BufferId = -1;
        BufferHandle = -1;
        BufferVa = null;
        BufferPages = 0;
        return 0;
    }

    public int Read(ulong lba, uint count, uint byteOffset) =>
        ExecuteTransfer(BlockOperation.Read, lba, count, byteOffset);

    public int Write(ulong lba, uint count, uint byteOffset) =>
        ExecuteTransfer(BlockOperation.Write, lba, count, byteOffset);

    public int Flush()
    {
        var req = new BlockRequest { Tag = ++s_nextTag };
        int rc = RpcChannel.Call(Channel, (uint)BlockOperation.Flush, in req, out BlockReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    public int CreateSlice(ulong startLba, ulong count, bool writable, out int sliceChannel)
    {
        sliceChannel = -1;
        var req = new BlockRequest
        {
            Tag = ++s_nextTag,
            Arg0 = startLba,
            Arg1 = count,
            Offset = writable ? SliceWritableFlag : 0u,
        };

        int rc = RpcChannel.Call(Channel, (uint)BlockOperation.Slice, in req, sendHandle: -1, out BlockReply rep, out int handle);
        if (rc < 0) return rc;
        if (rep.Status < 0)
        {
            if (handle >= 0) Syscall.Close(handle);
            return rep.Status;
        }

        if (handle < 0) return (int)KernelStatus.Invalid;
        sliceChannel = handle;
        return 0;
    }

    private int ExecuteTransfer(BlockOperation op, ulong lba, uint count, uint byteOffset)
    {
        var req = new BlockRequest
        {
            Tag = ++s_nextTag,
            BufferId = (uint)BufferId,
            Lba = lba,
            Count = count,
            Offset = byteOffset,
        };

        int rc = RpcChannel.Call(Channel, (uint)op, in req, out BlockReply rep);
        return rc < 0 ? rc : rep.Status;
    }
}
