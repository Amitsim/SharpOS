// Client interface for fatd file server connections.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

public enum FileSystemOperation : uint
{
    Attach = 1,
    Lookup = 2,
    Read = 3,
    ReadDirectory = 4,
    Close = 5,
    Connect = 6,
    Create = 7,
    Write = 8,
    Truncate = 9,
    Unlink = 10,
    Sync = 11,
}

[StructLayout(LayoutKind.Sequential, Size = 24)]
public struct FileSystemRequest
{
    public uint Tag;
    public uint Node;
    public ulong Offset;
    public uint Length;
    public uint BufferOffset;
}

[StructLayout(LayoutKind.Sequential, Size = 24)]
public struct FileSystemReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
}

public unsafe struct FileSystemClient
{
    public const ulong DefaultBufferVa = MemoryLayout.MapRangeStart + (1UL << 37);

    public int Channel;
    public int BufferHandle;
    public byte* BufferVa;
    public uint BufferPages;
    public uint TagSequence;
    public bool IsWritable;
    public bool BufferVaOwned;

    public static int Open(int channel, uint bufferPages, out FileSystemClient client)
    {
        client = default;
        client.Channel = channel;
        client.BufferHandle = -1;

        int rc = VaSpace.CreateAndMap(bufferPages, writable: true, out int memHandle, out ulong va);
        if (rc < 0) return rc;

        var req = new FileSystemRequest { Tag = ++client.TagSequence };
        rc = ChannelRpc.Call(channel, (uint)FileSystemOperation.Attach, in req, memHandle, out FileSystemReply rep, out _);
        if (rc < 0 || rep.Status < 0)
        {
            VaSpace.CloseAndRelease(memHandle, va, bufferPages, owned: true);
            return rc < 0 ? rc : rep.Status;
        }

        client.BufferHandle = memHandle;
        client.BufferVa = (byte*)va;
        client.BufferPages = bufferPages;
        client.BufferVaOwned = true;
        client.IsWritable = rep.Arg0 != 0;
        return 0;
    }

    public void Dispose()
    {
        VaSpace.CloseAndRelease(BufferHandle, (ulong)BufferVa, BufferPages, BufferVaOwned);
        BufferHandle = -1;
        BufferVa = null;
        BufferPages = 0;
        BufferVaOwned = false;
    }

    public int Lookup(uint dirNode, byte* name, uint length, out ulong size, out uint attributes)
    {
        size = 0;
        attributes = 0;
        if (length == 0 || length > 255 || length > BufferPages * 4096)
        {
            return (int)KernelResult.OutOfRange;
        }

        for (uint i = 0; i < length; i++) BufferVa[i] = name[i];

        var req = new FileSystemRequest
        {
            Tag = ++TagSequence,
            Node = dirNode,
            BufferOffset = 0,
            Length = length,
        };

        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Lookup, in req, out FileSystemReply rep);
        if (rc < 0) return rc;
        if (rep.Status < 0) return rep.Status;

        size = rep.Arg0;
        attributes = (uint)rep.Arg1;
        return rep.Status;
    }

    public int CloseNode(uint node)
    {
        if (node == 0) return 0;
        var req = new FileSystemRequest { Tag = ++TagSequence, Node = node };
        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Close, in req, out FileSystemReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    public int OpenPath(byte* path, out ulong size, out uint attributes)
    {
        uint current = 0;
        size = 0;
        attributes = 0x10;
        byte* p = path;

        while (true)
        {
            while (*p == (byte)'/') p++;
            if (*p == 0) return (int)current;

            byte* start = p;
            while (*p != 0 && *p != (byte)'/') p++;

            int next = Lookup(current, start, (uint)(p - start), out size, out attributes);
            CloseNode(current);
            if (next < 0) return next;
            current = (uint)next;
        }
    }

    public int OpenParentPath(byte* path, out byte* leafName, out uint leafLength)
    {
        leafName = null;
        leafLength = 0;

        byte* end = path;
        while (*end != 0) end++;
        while (end > path && end[-1] == (byte)'/') end--;

        byte* leafStart = end;
        while (leafStart > path && leafStart[-1] != (byte)'/') leafStart--;
        if (end == leafStart) return (int)KernelResult.Invalid;

        leafName = leafStart;
        leafLength = (uint)(end - leafStart);

        uint current = 0;
        byte* p = path;
        while (p < leafStart)
        {
            while (p < leafStart && *p == (byte)'/') p++;
            if (p >= leafStart) break;

            byte* start = p;
            while (p < leafStart && *p != (byte)'/') p++;

            int next = Lookup(current, start, (uint)(p - start), out _, out _);
            CloseNode(current);
            if (next < 0) return next;
            current = (uint)next;
        }

        return (int)current;
    }

    public int Read(uint node, ulong offset, byte* destination, uint length)
    {
        uint chunkBytes = BufferPages * 4096;
        uint totalRead = 0;

        while (totalRead < length)
        {
            uint toRead = length - totalRead;
            if (toRead > chunkBytes) toRead = chunkBytes;

            var req = new FileSystemRequest
            {
                Tag = ++TagSequence,
                Node = node,
                Offset = offset + totalRead,
                Length = toRead,
                BufferOffset = 0,
            };

            int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Read, in req, out FileSystemReply rep);
            if (rc < 0) return totalRead > 0 ? (int)totalRead : rc;

            // Errors are reported as errors, not as EOF
            if (rep.Status < 0) return totalRead > 0 ? (int)totalRead : rep.Status;

            // 0 = real EOF
            if (rep.Status == 0) break;

            // Never trust the server's byte count: it must fit the request (and therefore the shared buffer)
            if ((uint)rep.Status > toRead) return (int)KernelResult.Invalid;

            for (int i = 0; i < rep.Status; i++)
            {
                destination[totalRead + (uint)i] = BufferVa[i];
            }

            totalRead += (uint)rep.Status;
            if ((uint)rep.Status < toRead) break;
        }

        return (int)totalRead;
    }

    public int ReadDirectory(uint node, ref ulong cookie, DirectoryEntryRecord* record)
    {
        var req = new FileSystemRequest
        {
            Tag = ++TagSequence,
            Node = node,
            Offset = cookie,
            BufferOffset = 0,
        };

        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.ReadDirectory, in req, out FileSystemReply rep);
        if (rc < 0) return rc;
        if (rep.Status <= 0) return rep.Status;

        MemoryOperations.Copy(record, BufferVa, (ulong)sizeof(DirectoryEntryRecord));
        cookie = rep.Arg0;
        return 1;
    }

    public int Create(uint dirNode, byte* name, uint length, bool isDirectory)
    {
        if (length == 0 || length > 255 || length > BufferPages * 4096) return (int)KernelResult.OutOfRange;
        for (uint i = 0; i < length; i++) BufferVa[i] = name[i];

        var req = new FileSystemRequest
        {
            Tag = ++TagSequence,
            Node = dirNode,
            BufferOffset = 0,
            Length = length,
            Offset = isDirectory ? 1UL : 0UL,
        };

        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Create, in req, out FileSystemReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    public int Write(uint node, ulong offset, byte* source, uint length)
    {
        uint chunkBytes = BufferPages * 4096;
        uint totalWritten = 0;

        while (totalWritten < length)
        {
            uint toWrite = length - totalWritten;
            if (toWrite > chunkBytes) toWrite = chunkBytes;

            for (uint i = 0; i < toWrite; i++) BufferVa[i] = source[totalWritten + i];

            var req = new FileSystemRequest
            {
                Tag = ++TagSequence,
                Node = node,
                Offset = offset + totalWritten,
                Length = toWrite,
                BufferOffset = 0,
            };

            int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Write, in req, out FileSystemReply rep);
            if (rc < 0) return totalWritten > 0 ? (int)totalWritten : rc;

            // A negative status must not be added to the byte count (it used to wrap to a huge uint)
            if (rep.Status < 0) return totalWritten > 0 ? (int)totalWritten : rep.Status;

            // Server can't claim to have written more than we sent
            if ((uint)rep.Status > toWrite) return totalWritten > 0 ? (int)totalWritten : (int)KernelResult.Invalid;

            totalWritten += (uint)rep.Status;
            if ((uint)rep.Status < toWrite) break;
        }

        return (int)totalWritten;
    }

    public int Truncate(uint node, ulong size)
    {
        var req = new FileSystemRequest
        {
            Tag = ++TagSequence,
            Node = node,
            Offset = size,
        };

        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Truncate, in req, out FileSystemReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    public int Unlink(uint dirNode, byte* name, uint length, bool isDirectory)
    {
        if (length == 0 || length > 255 || length > BufferPages * 4096) return (int)KernelResult.OutOfRange;
        for (uint i = 0; i < length; i++) BufferVa[i] = name[i];

        var req = new FileSystemRequest
        {
            Tag = ++TagSequence,
            Node = dirNode,
            BufferOffset = 0,
            Length = length,
            Offset = isDirectory ? 1UL : 0UL,
        };

        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Unlink, in req, out FileSystemReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    public int Sync()
    {
        var req = new FileSystemRequest { Tag = ++TagSequence };
        int rc = ChannelRpc.Call(Channel, (uint)FileSystemOperation.Sync, in req, out FileSystemReply rep);
        return rc < 0 ? rc : rep.Status;
    }

    public static int Connect(int masterChannel, out int newClientChannel)
    {
        newClientChannel = -1;
        var req = new FileSystemRequest { Tag = 1 };
        int rc = ChannelRpc.Call(masterChannel, (uint)FileSystemOperation.Connect, in req, sendHandle: -1, out FileSystemReply rep, out int handle);
        if (rc < 0) return rc;
        if (rep.Status < 0)
        {
            if (handle >= 0) Syscall.Close(handle);
            return rep.Status;
        }

        if (handle < 0) return (int)KernelResult.Invalid;
        newClientChannel = handle;
        return 0;
    }
}
