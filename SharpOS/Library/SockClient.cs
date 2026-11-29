// Client interface for netstack: BSD-like sockets over channels + one shared payload buffer.
//
// One request is in flight per connection (blocking calls are answered when they complete). Use NewConnection to get
// more connections. Timeouts are in milliseconds, 0 = wait forever (Connect/Resolve/Ping fall back to a default).

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

public enum SockOperation : uint
{
    Info = 1,
    Attach = 2,
    Socket = 3,        // Arg0 = kind (1 UDP, 2 TCP) -> status = socket id
    Bind = 4,          // Arg0 = port (0 = ephemeral) -> Arg0 = port
    Connect = 5,       // Arg0 = ip, Arg1 = port, Arg2 = timeout
    Listen = 6,        // Arg0 = backlog
    Accept = 7,        // Arg2 = timeout -> status = new socket id, Arg0 = peer ip, Arg1 = peer port
    Send = 8,          // BufferOffset/Length (+ Arg0 = ip, Arg1 = port for UDP sendto) -> status = bytes
    Recv = 9,          // BufferOffset/Length, Arg2 = timeout -> status = bytes (0 = EOF), Arg0/Arg1 = UDP source
    Close = 10,
    Resolve = 11,      // name at BufferOffset/Length, Arg2 = timeout -> Arg0 = ip
    Ping = 12,         // Arg0 = ip, Arg1 = sequence, Arg2 = timeout, Length = payload bytes -> Arg0 = rtt ms, Arg1 = ttl
    NewConnection = 13 // hands out a new connection channel
}

[StructLayout(LayoutKind.Sequential, Size = 40)]
public struct SockRequest
{
    public uint Tag;
    public uint Sock;
    public uint BufferOffset;
    public uint Length;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct SockReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

public unsafe struct SockClient
{
    public const ulong DefaultBufferVa = MemoryLayout.MapRangeStart + (1UL << 36);
    public const uint Udp = 1;
    public const uint Tcp = 2;

    private static uint s_nextTag;

    public int Channel;
    public int BufferHandle;
    public byte* BufferVa;
    public uint BufferBytes;

    public uint LocalIp;
    public uint Netmask;
    public uint Gateway;
    public uint Dns;
    public bool Configured;

    public static int NewConnection(int channel, out int newChannel)
    {
        newChannel = -1;
        var req = new SockRequest { Tag = ++s_nextTag };
        int rc = ChannelRPC.Call(channel, (uint)SockOperation.NewConnection, in req, sendHandle: -1, out SockReply rep, out int handle);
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

    public static int Open(int channel, uint bufferPages, out SockClient client)
    {
        client = default;
        client.Channel = channel;
        client.BufferHandle = -1;

        int handle = Syscall.CreateMemory(bufferPages);
        if (handle < 0) return handle;

        int rc = Syscall.MapMemory(handle, DefaultBufferVa, writable: true);
        if (rc < 0)
        {
            Syscall.Close(handle);
            return rc;
        }

        var req = new SockRequest { Tag = ++s_nextTag };
        rc = ChannelRPC.Call(channel, (uint)SockOperation.Attach, in req, handle, out SockReply rep, out int extra);
        if (extra >= 0) Syscall.Close(extra);
        if (rc < 0 || rep.Status < 0)
        {
            Syscall.Close(handle);
            return rc < 0 ? rc : rep.Status;
        }

        client.BufferHandle = handle;
        client.BufferVa = (byte*)DefaultBufferVa;
        client.BufferBytes = bufferPages * 4096;
        return client.Refresh();
    }

    /// <summary>Reloads the interface configuration (address, mask, gateway, DNS).</summary>
    public int Refresh()
    {
        int rc = Rpc(SockOperation.Info, 0, 0, 0, 0, 0, 0, out SockReply rep);
        if (rc < 0) return rc;

        LocalIp = (uint)rep.Arg0;
        Gateway = (uint)rep.Arg1;
        Netmask = (uint)(rep.Arg1 >> 32);
        Dns = (uint)rep.Arg2;
        Configured = (rep.Arg2 >> 32) != 0;
        return 0;
    }

    private int Rpc(SockOperation op, uint sock, uint offset, uint length, ulong a0, ulong a1, ulong a2, out SockReply rep)
    {
        var req = new SockRequest
        {
            Tag = ++s_nextTag,
            Sock = sock,
            BufferOffset = offset,
            Length = length,
            Arg0 = a0,
            Arg1 = a1,
            Arg2 = a2,
        };

        int rc = ChannelRPC.Call(Channel, (uint)op, in req, out rep);
        return rc < 0 ? rc : rep.Status;
    }

    /// <summary>Creates a socket; returns its id or a negative error.</summary>
    public int Socket(uint kind) =>
        Rpc(SockOperation.Socket, 0, 0, 0, kind, 0, 0, out _);

    public int Bind(uint sock, uint port) =>
        Rpc(SockOperation.Bind, sock, 0, 0, port, 0, 0, out _);

    public int Connect(uint sock, uint ip, uint port, uint timeoutMs) =>
        Rpc(SockOperation.Connect, sock, 0, 0, ip, port, timeoutMs, out _);

    public int Listen(uint sock, uint backlog) =>
        Rpc(SockOperation.Listen, sock, 0, 0, backlog, 0, 0, out _);

    /// <summary>Waits for a connection; returns the new socket id.</summary>
    public int Accept(uint sock, uint timeoutMs, out uint ip, out uint port)
    {
        int rc = Rpc(SockOperation.Accept, sock, 0, 0, 0, 0, timeoutMs, out SockReply rep);
        ip = (uint)rep.Arg0;
        port = (uint)rep.Arg1;
        return rc;
    }

    /// <summary>Sends all bytes (TCP) or one datagram to the connected peer (UDP). Returns bytes sent or an error.</summary>
    public int Send(uint sock, byte* data, uint length)
    {
        uint total = 0;
        while (total < length)
        {
            uint chunk = length - total;
            if (chunk > BufferBytes) chunk = BufferBytes;
            MemoryOperations.Copy(BufferVa, data + total, chunk);

            int rc = Rpc(SockOperation.Send, sock, 0, chunk, 0, 0, 0, out _);
            if (rc < 0) return total > 0 ? (int)total : rc;
            if (rc == 0) break;
            total += (uint)rc;
        }

        return (int)total;
    }

    public int SendTo(uint sock, uint ip, uint port, byte* data, uint length)
    {
        if (length > BufferBytes) return (int)KernelResult.TooBig;
        MemoryOperations.Copy(BufferVa, data, length);
        return Rpc(SockOperation.Send, sock, 0, length, ip, port, 0, out _);
    }

    /// <summary>Receives up to <paramref name="max"/> bytes. Returns the count, 0 on TCP EOF, or a negative error.</summary>
    public int Recv(uint sock, byte* destination, uint max, uint timeoutMs, out uint ip, out uint port)
    {
        if (max > BufferBytes) max = BufferBytes;
        int rc = Rpc(SockOperation.Recv, sock, 0, max, 0, 0, timeoutMs, out SockReply rep);
        ip = (uint)rep.Arg0;
        port = (uint)rep.Arg1;
        if (rc > 0) MemoryOperations.Copy(destination, BufferVa, (ulong)rc);
        return rc;
    }

    public int Close(uint sock) =>
        Rpc(SockOperation.Close, sock, 0, 0, 0, 0, 0, out _);

    /// <summary>Resolves a host name (or dotted quad) to an IPv4 address in host order (a.b.c.d = a &lt;&lt; 24 | ...).</summary>
    public int Resolve(byte* name, uint timeoutMs, out uint ip)
    {
        ip = 0;
        uint length = 0;
        while (name[length] != 0 && length < 255) length++;
        if (length == 0) return (int)KernelResult.Invalid;

        MemoryOperations.Copy(BufferVa, name, length);
        int rc = Rpc(SockOperation.Resolve, 0, 0, length, 0, 0, timeoutMs, out SockReply rep);
        ip = (uint)rep.Arg0;
        return rc;
    }

    public int Ping(uint ip, uint sequence, uint payloadBytes, uint timeoutMs, out uint rttMs, out uint ttl)
    {
        int rc = Rpc(SockOperation.Ping, 0, 0, payloadBytes, ip, sequence, timeoutMs, out SockReply rep);
        rttMs = (uint)rep.Arg0;
        ttl = (uint)rep.Arg1;
        return rc;
    }
}
