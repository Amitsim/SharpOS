// Client interface for netstack: BSD-like sockets over channels + one shared payload buffer.
//
// One request is in flight per connection (blocking calls are answered when they complete). Use Connect to get
// more connections. Timeouts are in milliseconds, 0 = wait forever (Connect/Resolve/Ping fall back to a default).

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

public readonly struct SocketHandle
{
    public static readonly SocketHandle Invalid = new(0xFFFFFFFFu);

    public readonly uint Value;

    public SocketHandle(uint value) => Value = value;

    public bool IsValid => Value != 0xFFFFFFFFu;
}

public enum SocketKind : uint
{
    Udp = 1,
    Tcp = 2,
}

public enum SocketOperation : uint
{
    Info = 1,
    Attach = 2,
    Socket = 3,        // Arg0 = kind (1 UDP, 2 TCP) -> status = socket id
    Bind = 4,          // Arg0 = port (0 = ephemeral) -> Arg0 = port
    Connect = 5,       // Arg0 = ip, Arg1 = port, Arg2 = timeout
    Listen = 6,        // Arg0 = backlog
    Accept = 7,        // Arg2 = timeout -> status = new socket id, Arg0 = peer ip, Arg1 = peer port
    Send = 8,          // BufferOffset/Length (+ Arg0 = ip, Arg1 = port for UDP sendto) -> status = bytes
    Recieve = 9,          // BufferOffset/Length, Arg2 = timeout -> status = bytes (0 = EOF), Arg0/Arg1 = UDP source
    Close = 10,
    Resolve = 11,      // name at BufferOffset/Length, Arg2 = timeout -> Arg0 = ip
    Ping = 12,         // Arg0 = ip, Arg1 = sequence, Arg2 = timeout, Length = payload bytes -> Arg0 = rtt ms, Arg1 = ttl
    NewConnection = 13 // hands out a new connection channel
}

[StructLayout(LayoutKind.Sequential, Size = 40)]
public struct SocketRequest
{
    public uint Tag;
    public uint SocketId;
    public uint BufferOffset;
    public uint Length;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

[StructLayout(LayoutKind.Sequential, Size = 32)]
public struct SocketReply
{
    public uint Tag;
    public int Status;
    public ulong Arg0;
    public ulong Arg1;
    public ulong Arg2;
}

public unsafe struct SocketClient
{
    public const ulong DefaultBufferVirtualAddress = MemoryLayout.MapRangeStart + (1UL << 36);

    private uint _nextTag;
    public int Channel;
    public int BufferHandle;
    public byte* BufferVirtualAddress;
    public uint BufferBytes;
    public bool BufferVaOwned;

    public IPv4Address LocalIp;
    public IPv4Address Netmask;
    public IPv4Address Gateway;
    public IPv4Address Dns;
    public bool IsConfigured;

    public static KernelResult Connect(int channel, out int newChannel)
    {
        newChannel = -1;
        var req = new SocketRequest { Tag = 1 };
        int rc = ChannelRpc.Call(channel, (uint)SocketOperation.NewConnection, in req, sendHandle: -1, out SocketReply rep, out int handle);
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

    public static KernelResult Open(int channel, uint bufferPages, out SocketClient client)
    {
        client = default;
        client.Channel = channel;
        client.BufferHandle = -1;

        int mrc = VaSpace.CreateAndMap(bufferPages, writable: true, out int handle, out ulong va);
        if (mrc < 0) return (KernelResult)mrc;

        var req = new SocketRequest { Tag = ++client._nextTag };
        int rc = ChannelRpc.Call(channel, (uint)SocketOperation.Attach, in req, handle, out SocketReply rep, out int extra);
        if (extra >= 0) Syscall.Close(extra);
        if (rc < 0 || rep.Status < 0)
        {
            VaSpace.CloseAndRelease(handle, va, bufferPages, owned: true);
            return rc < 0 ? (KernelResult)rc : (KernelResult)rep.Status;
        }

        client.BufferHandle = handle;
        client.BufferVirtualAddress = (byte*)va;
        client.BufferBytes = bufferPages * 4096;
        client.BufferVaOwned = true;
        return client.Refresh();
    }

    /// <summary>Reloads the interface configuration (address, mask, gateway, DNS).</summary>
    public KernelResult Refresh()
    {
        int rc = RpcRaw(SocketOperation.Info, 0, 0, 0, 0, 0, 0, out SocketReply rep);
        if (rc < 0) return (KernelResult)rc;

        LocalIp = new IPv4Address((uint)rep.Arg0);
        Gateway = new IPv4Address((uint)rep.Arg1);
        Netmask = new IPv4Address((uint)(rep.Arg1 >> 32));
        Dns = new IPv4Address((uint)rep.Arg2);
        IsConfigured = (rep.Arg2 >> 32) != 0;
        return KernelResult.Ok;
    }

    private int RpcRaw(SocketOperation op, uint sock, uint offset, uint length, ulong a0, ulong a1, ulong a2, out SocketReply rep)
    {
        var req = new SocketRequest
        {
            Tag = ++_nextTag,
            SocketId = sock,
            BufferOffset = offset,
            Length = length,
            Arg0 = a0,
            Arg1 = a1,
            Arg2 = a2,
        };

        int rc = ChannelRpc.Call(Channel, (uint)op, in req, out rep);
        return rc < 0 ? rc : rep.Status;
    }

    public KernelResult CreateSocket(SocketKind kind, out SocketHandle socket)
    {
        socket = SocketHandle.Invalid;
        int rc = RpcRaw(SocketOperation.Socket, 0, 0, 0, (ulong)kind, 0, 0, out _);
        if (rc < 0) return (KernelResult)rc;
        socket = new SocketHandle((uint)rc);
        return KernelResult.Ok;
    }

    public KernelResult Bind(SocketHandle socket, uint port) =>
        Bind(socket, port, out _);

    public KernelResult Bind(SocketHandle socket, uint port, out uint assignedPort)
    {
        int rc = RpcRaw(SocketOperation.Bind, socket.Value, 0, 0, port, 0, 0, out SocketReply rep);
        assignedPort = rc < 0 ? 0u : (uint)rep.Arg0;
        return rc < 0 ? (KernelResult)rc : KernelResult.Ok;
    }

    public KernelResult Connect(SocketHandle socket, IPv4Address address, uint port, uint timeoutMilliseconds) =>
        (KernelResult)RpcRaw(SocketOperation.Connect, socket.Value, 0, 0, address.RawValue, port, timeoutMilliseconds, out _);

    public KernelResult Listen(SocketHandle socket, uint backlog) =>
        (KernelResult)RpcRaw(SocketOperation.Listen, socket.Value, 0, 0, backlog, 0, 0, out _);

    public KernelResult Accept(
        SocketHandle socket,
        uint timeoutMilliseconds,
        out SocketHandle clientSocket,
        out IPv4Address peerAddress,
        out uint peerPort)
    {
        clientSocket = SocketHandle.Invalid;
        int rc = RpcRaw(SocketOperation.Accept, socket.Value, 0, 0, 0, 0, timeoutMilliseconds, out SocketReply rep);
        peerAddress = new IPv4Address((uint)rep.Arg0);
        peerPort = (uint)rep.Arg1;
        if (rc < 0) return (KernelResult)rc;
        clientSocket = new SocketHandle((uint)rc);
        return KernelResult.Ok;
    }

    /// <summary>Sends all bytes (TCP) or one datagram to the connected peer (UDP).</summary>
    public KernelResult Send(SocketHandle socket, byte* data, uint length, out uint bytesSent)
    {
        bytesSent = 0;
        while (bytesSent < length)
        {
            uint chunk = length - bytesSent;
            if (chunk > BufferBytes) chunk = BufferBytes;
            MemoryOperations.Copy(BufferVirtualAddress, data + bytesSent, chunk);

            int rc = RpcRaw(SocketOperation.Send, socket.Value, 0, chunk, 0, 0, 0, out _);
            if (rc < 0) return (KernelResult)rc;
            if (rc == 0) break;
            bytesSent += (uint)rc;
        }

        return KernelResult.Ok;
    }

    public KernelResult SendTo(SocketHandle socket, IPv4Address address, uint port, byte* data, uint length, out uint bytesSent)
    {
        bytesSent = 0;
        if (length > BufferBytes) return KernelResult.TooBig;
        MemoryOperations.Copy(BufferVirtualAddress, data, length);
        int rc = RpcRaw(SocketOperation.Send, socket.Value, 0, length, address.RawValue, port, 0, out _);
        if (rc < 0) return (KernelResult)rc;
        bytesSent = (uint)rc;
        return KernelResult.Ok;
    }

    public KernelResult Receive(SocketHandle socket, byte* destination, uint maxLength, uint timeoutMilliseconds, out uint bytesReceived) =>
        Receive(socket, destination, maxLength, timeoutMilliseconds, out bytesReceived, out _, out _);

    /// <summary>Receives up to <paramref name="maxLength"/> bytes. <paramref name="bytesReceived"/> == 0 indicates TCP EOF.</summary>
    public KernelResult Receive(
        SocketHandle socket,
        byte* destination,
        uint maxLength,
        uint timeoutMilliseconds,
        out uint bytesReceived,
        out IPv4Address peerAddress,
        out uint peerPort)
    {
        bytesReceived = 0;
        if (maxLength > BufferBytes) maxLength = BufferBytes;

        int rc = RpcRaw(SocketOperation.Recieve, socket.Value, 0, maxLength, 0, 0, timeoutMilliseconds, out SocketReply rep);
        peerAddress = new IPv4Address((uint)rep.Arg0);
        peerPort = (uint)rep.Arg1;
        if (rc < 0) return (KernelResult)rc;

        bytesReceived = (uint)rc;
        if (bytesReceived > 0) MemoryOperations.Copy(destination, BufferVirtualAddress, bytesReceived);
        return KernelResult.Ok;
    }

    public KernelResult Close(SocketHandle socket) =>
        (KernelResult)RpcRaw(SocketOperation.Close, socket.Value, 0, 0, 0, 0, 0, out _);

    /// <summary>Resolves a host name (or dotted quad) to an IPv4 address.</summary>
    public KernelResult Resolve(byte* hostName, uint timeoutMilliseconds, out IPv4Address address)
    {
        address = IPv4Address.None;
        uint length = 0;
        while (hostName[length] != 0 && length < 255) length++;
        if (length == 0) return KernelResult.Invalid;

        MemoryOperations.Copy(BufferVirtualAddress, hostName, length);
        int rc = RpcRaw(SocketOperation.Resolve, 0, 0, length, 0, 0, timeoutMilliseconds, out SocketReply rep);
        if (rc < 0) return (KernelResult)rc;
        address = new IPv4Address((uint)rep.Arg0);
        return KernelResult.Ok;
    }

    public KernelResult Ping(
        IPv4Address address,
        uint sequence,
        uint payloadBytes,
        uint timeoutMilliseconds,
        out uint roundTripMilliseconds,
        out uint timeToLive)
    {
        int rc = RpcRaw(SocketOperation.Ping, 0, 0, payloadBytes, address.RawValue, sequence, timeoutMilliseconds, out SocketReply rep);
        roundTripMilliseconds = (uint)rep.Arg0;
        timeToLive = (uint)rep.Arg1;
        return rc < 0 ? (KernelResult)rc : KernelResult.Ok;
    }

    public void Dispose()
    {
        VaSpace.CloseAndRelease(BufferHandle, (ulong)BufferVirtualAddress, BufferBytes / 4096, BufferVaOwned);
        BufferHandle = -1;
        BufferVaOwned = false;
        if (Channel >= 0) { Syscall.Close(Channel); Channel = -1; }
        BufferVirtualAddress = null;
        BufferBytes = 0;
    }
}
