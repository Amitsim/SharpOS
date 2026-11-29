// netstack: userspace TCP/IP stack. Slot 0 = netd client channel, slot 1 = master channel (held by init).
//
//   NetCore.cs  Ethernet, big-endian encoding, checksums, ARP (cache + pending queue)
//   NetUdp.cs   DHCP client, DNS resolver
//   NetTcp.cs   TCP (state machine, retransmit, congestion window, fast retransmit)
//   NetStack.cs this file: NetworkStackServer, IPv4/ICMP/UDP dispatch, socket service & Program.Main

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

internal enum ClientSessionState : uint
{
    Free = 0,
    Active = 1,
    Closing = 2,
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ClientSession
{
    public int Slot;
    public ClientSessionState State;
    public int BufferHandle;
    public uint Pages;
    public byte* Buffer;

    public SocketOperation PendingOperation; // 0 = nothing pending
    public uint PendingTag;
    public uint PendingSocket;
    public uint PendingOffset;
    public uint PendingLength;
    public uint PendingKey;                  // ping key / DNS query id
    public uint PendingAttempt;
    public IPv4Address PendingIp;
    public ulong PendingDeadlineMs;          // absolute ms, 0 = none
    public ulong PendingNextTryMs;           // absolute ms of next DNS retransmit
    public ulong PendingStartMs;
}

internal unsafe struct NetworkStackServer
{
    public const int NicChannelSlot = 0;
    public const int MasterSlot = 1;
    public const int MaxClients = 8;
    public const int MaxSockets = 16;
    public const ulong StateVirtualAddress = MemoryLayout.MapRangeStart + (1UL << 35);
    public const ulong ClientBufferBaseVirtualAddress = MemoryLayout.MapRangeStart + (1UL << 38);
    public const uint StatePages = 80;
    public const uint NicBufferPages = 32;

    public NetworkClient Nic;
    public int TimerHandle;
    public bool PreviousLinkUp;

    public IPv4Address LocalIp;
    public IPv4Address Netmask;
    public IPv4Address Gateway;
    public IPv4Address DnsServer;
    public ulong MacAddress;
    private uint _ipPacketId;

    public byte* TransmitFrame;
    public ClientSession* Clients;
    public ArpTable Arp;
    public DhcpClient Dhcp;
    public DnsResolver Dns;
    public TcpEngine Tcp;

    public static ulong NowMs() => Deadline.CurrentTicks * 10;

    private static void Soonest(ref ulong best, ulong candidate)
    {
        if (candidate != 0 && (best == 0 || candidate < best)) best = candidate;
    }

    private static ulong DeadlineFrom(ulong nowMs, ulong timeoutMs) => timeoutMs == 0 ? 0 : nowMs + timeoutMs;

    private static bool IsInBuffer(ClientSession* session, uint offset, uint length) =>
        session->Buffer != null && (ulong)offset + length <= (ulong)session->Pages * 4096;

    private readonly Socket* GetSocket(int clientIndex, uint socketId, SocketKind requiredKind)
    {
        if (socketId >= MaxSockets) return null;
        Socket* socket = Tcp.Sockets + socketId;
        if (!socket->IsInUse || socket->Owner != (uint)clientIndex) return null;
        if (requiredKind != 0 && socket->Kind != requiredKind) return null;
        return socket;
    }

    // ------------------------------------------------------------ Replies

    private KernelResult SendReply(int clientIndex, uint operation, uint tag, KernelResult status, ulong arg0 = 0, ulong arg1 = 0, ulong arg2 = 0, int attachedHandle = -1) =>
        SendReplyRaw(clientIndex, operation, tag, (int)status, arg0, arg1, arg2, attachedHandle);

    private KernelResult SendReplyRaw(int clientIndex, uint operation, uint tag, int status, ulong arg0 = 0, ulong arg1 = 0, ulong arg2 = 0, int attachedHandle = -1)
    {
        if (Clients[clientIndex].State != ClientSessionState.Active) return KernelResult.Closed;

        var reply = new SocketReply { Tag = tag, Status = status, Arg0 = arg0, Arg1 = arg1, Arg2 = arg2 };
        int result = Syscall.SendChannel(
            Clients[clientIndex].Slot,
            &reply,
            sizeof(SocketReply),
            operation | ChannelRpc.ReplyFlag,
            attachedHandle,
            rightsMask: 0);

        if (result < 0) Clients[clientIndex].State = ClientSessionState.Closing;
        return (KernelResult)result;
    }

    public void CompletePending(int clientIndex, ClientSession* session, KernelResult status, ulong arg0 = 0, ulong arg1 = 0, ulong arg2 = 0) =>
        CompletePendingRaw(clientIndex, session, (int)status, arg0, arg1, arg2);

    private void CompletePendingRaw(int clientIndex, ClientSession* session, int status, ulong arg0 = 0, ulong arg1 = 0, ulong arg2 = 0)
    {
        uint operation = (uint)session->PendingOperation;
        uint tag = session->PendingTag;
        session->PendingOperation = 0;
        session->PendingDeadlineMs = 0;
        session->PendingNextTryMs = 0;
        SendReplyRaw(clientIndex, operation, tag, status, arg0, arg1, arg2);
    }

    // ------------------------------------------------------------ Packet I/O (Ethernet / IPv4 / ICMP / UDP)

    public KernelResult SendRawFrame(byte* frame, uint length)
    {
        if (length < 60)
        {
            for (uint index = length; index < 60; index++) frame[index] = 0;
            length = 60;
        }

        return Nic.SendFrame(frame, length);
    }

    private readonly IPv4Address NextHop(IPv4Address destination)
    {
        if (!Netmask.IsNone && ((destination.RawValue ^ LocalIp.RawValue) & Netmask.RawValue) == 0) return destination;
        return !Gateway.IsNone ? Gateway : destination;
    }

    /// <summary>Sends an IPv4 datagram whose payload already sits at <c>TransmitFrame + 34</c>.</summary>
    public KernelResult SendIpv4(IPv4Address destination, uint protocol, uint payloadLength)
    {
        uint totalLength = 20 + payloadLength;
        if (totalLength > 1500) return KernelResult.TooBig;

        byte* frame = TransmitFrame;
        byte* ipHeader = frame + 14;
        ipHeader[0] = 0x45;
        ipHeader[1] = 0;
        NetworkEncoding.WriteUInt16(ipHeader + 2, totalLength);
        NetworkEncoding.WriteUInt16(ipHeader + 4, _ipPacketId++);
        NetworkEncoding.WriteUInt16(ipHeader + 6, 0x4000);
        ipHeader[8] = 64;
        ipHeader[9] = (byte)protocol;
        NetworkEncoding.WriteUInt16(ipHeader + 10, 0);
        NetworkEncoding.WriteUInt32(ipHeader + 12, LocalIp.RawValue);
        NetworkEncoding.WriteUInt32(ipHeader + 16, destination.RawValue);
        NetworkEncoding.WriteUInt16(ipHeader + 10, NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(ipHeader, 20, 0)));

        NetworkEncoding.WriteUInt16(frame + 12, 0x0800);
        NetworkEncoding.WriteMac(frame + 6, MacAddress);

        bool isBroadcast = destination.RawValue == 0xFFFFFFFFu ||
                           (!LocalIp.IsNone && !Netmask.IsNone && destination.RawValue == (LocalIp.RawValue | ~Netmask.RawValue));
        if (isBroadcast)
        {
            NetworkEncoding.WriteMac(frame, 0xFFFFFFFFFFFFUL);
            return SendRawFrame(frame, 14 + totalLength);
        }

        ulong nowMs = NowMs();
        IPv4Address hop = NextHop(destination);
        if (Arp.Lookup(hop, nowMs, out ulong mac))
        {
            NetworkEncoding.WriteMac(frame, mac);
            return SendRawFrame(frame, 14 + totalLength);
        }

        Arp.QueuePacket(hop, frame, 14 + totalLength, nowMs);
        fixed (NetworkStackServer* self = &this)
        {
            Arp.SendArp(self, 1, 0, hop);
        }
        return KernelResult.Ok;
    }

    public KernelResult SendUdpData(IPv4Address destination, uint sourcePort, uint destinationPort, uint dataLength)
    {
        byte* udpHeader = TransmitFrame + 34;
        uint totalLength = 8 + dataLength;
        NetworkEncoding.WriteUInt16(udpHeader, sourcePort);
        NetworkEncoding.WriteUInt16(udpHeader + 2, destinationPort);
        NetworkEncoding.WriteUInt16(udpHeader + 4, totalLength);
        NetworkEncoding.WriteUInt16(udpHeader + 6, 0);

        uint checksum = NetworkEncoding.ChecksumFinish(
            NetworkEncoding.ChecksumPartial(udpHeader, totalLength, NetworkEncoding.PseudoHeaderSum(LocalIp, destination, 17, totalLength)));
        if (checksum == 0) checksum = 0xFFFF;
        NetworkEncoding.WriteUInt16(udpHeader + 6, checksum);
        return SendIpv4(destination, 17, totalLength);
    }

    private KernelResult SendIcmpEchoRequest(IPv4Address destination, uint identifier, uint sequence, uint payloadBytes)
    {
        byte* icmpHeader = TransmitFrame + 34;
        icmpHeader[0] = 8;
        icmpHeader[1] = 0;
        NetworkEncoding.WriteUInt16(icmpHeader + 2, 0);
        NetworkEncoding.WriteUInt16(icmpHeader + 4, identifier);
        NetworkEncoding.WriteUInt16(icmpHeader + 6, sequence);
        for (uint index = 0; index < payloadBytes; index++) icmpHeader[8 + index] = (byte)(0x61 + (index % 23));
        NetworkEncoding.WriteUInt16(icmpHeader + 2, NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(icmpHeader, 8 + payloadBytes, 0)));
        return SendIpv4(destination, 1, 8 + payloadBytes);
    }

    private void HandleFrame(byte* frame, uint length, ulong nowMs)
    {
        if (length < 14) return;

        fixed (NetworkStackServer* self = &this)
        {
            uint etherType = NetworkEncoding.ReadUInt16(frame + 12);
            if (etherType == 0x0806) Arp.HandlePacket(self, frame, length, nowMs);
            else if (etherType == 0x0800) HandleIpv4(self, frame + 14, length - 14, nowMs);
        }
    }

    private void HandleIpv4(NetworkStackServer* self, byte* ipHeader, uint length, ulong nowMs)
    {
        if (length < 20 || (ipHeader[0] >> 4) != 4) return;

        uint headerLength = (uint)(ipHeader[0] & 15) * 4;
        if (headerLength < 20 || headerLength > length) return;

        uint totalLength = NetworkEncoding.ReadUInt16(ipHeader + 2);
        if (totalLength < headerLength || totalLength > length) return;
        if (NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(ipHeader, headerLength, 0)) != 0) return;
        if ((NetworkEncoding.ReadUInt16(ipHeader + 6) & 0x3FFF) != 0) return; // fragments are not reassembled

        var sourceIp = new IPv4Address(NetworkEncoding.ReadUInt32(ipHeader + 12));
        var destinationIp = new IPv4Address(NetworkEncoding.ReadUInt32(ipHeader + 16));

        bool isForUs = LocalIp.IsNone ||
                       destinationIp.RawValue == LocalIp.RawValue ||
                       destinationIp.RawValue == 0xFFFFFFFFu ||
                       (!Netmask.IsNone && destinationIp.RawValue == (LocalIp.RawValue | ~Netmask.RawValue));
        if (!isForUs) return;

        uint protocol = ipHeader[9];
        byte* payload = ipHeader + headerLength;
        uint payloadLength = totalLength - headerLength;

        if (protocol == 17) HandleUdp(self, sourceIp, destinationIp, payload, payloadLength, nowMs);
        else if (LocalIp.IsNone) return;
        else if (protocol == 1) HandleIcmp(sourceIp, destinationIp, ipHeader[8], payload, payloadLength, nowMs);
        else if (protocol == 6) Tcp.HandleSegment(self, sourceIp, destinationIp, payload, payloadLength, nowMs);
    }

    private void HandleIcmp(IPv4Address sourceIp, IPv4Address destinationIp, uint timeToLive, byte* icmpHeader, uint length, ulong nowMs)
    {
        if (length < 8 || NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(icmpHeader, length, 0)) != 0) return;

        if (icmpHeader[0] == 8 && icmpHeader[1] == 0)
        {
            if (destinationIp.RawValue != LocalIp.RawValue || length > 1400) return;

            byte* replyBuffer = TransmitFrame + 34;
            MemoryOperations.Copy(replyBuffer, icmpHeader, length);
            replyBuffer[0] = 0;
            NetworkEncoding.WriteUInt16(replyBuffer + 2, 0);
            NetworkEncoding.WriteUInt16(replyBuffer + 2, NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(replyBuffer, length, 0)));
            SendIpv4(sourceIp, 1, length);
        }
        else if (icmpHeader[0] == 0 && icmpHeader[1] == 0)
        {
            uint pingKey = (NetworkEncoding.ReadUInt16(icmpHeader + 4) << 16) | NetworkEncoding.ReadUInt16(icmpHeader + 6);

            for (int clientIndex = 0; clientIndex < MaxClients; clientIndex++)
            {
                ClientSession* session = Clients + clientIndex;
                if (session->State != ClientSessionState.Active ||
                    session->PendingOperation != SocketOperation.Ping ||
                    session->PendingKey != pingKey ||
                    session->PendingIp.RawValue != sourceIp.RawValue) continue;

                CompletePending(clientIndex, session, KernelResult.Ok, nowMs - session->PendingStartMs, timeToLive);
                return;
            }
        }
    }

    private void HandleUdp(NetworkStackServer* self, IPv4Address sourceIp, IPv4Address destinationIp, byte* udpHeader, uint length, ulong nowMs)
    {
        if (length < 8) return;

        uint sourcePort = NetworkEncoding.ReadUInt16(udpHeader);
        uint destinationPort = NetworkEncoding.ReadUInt16(udpHeader + 2);
        uint udpLength = NetworkEncoding.ReadUInt16(udpHeader + 4);
        if (udpLength < 8 || udpLength > length) return;

        if (NetworkEncoding.ReadUInt16(udpHeader + 6) != 0 &&
            NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(udpHeader, udpLength, NetworkEncoding.PseudoHeaderSum(sourceIp, destinationIp, 17, udpLength))) != 0)
        {
            return;
        }

        byte* payload = udpHeader + 8;
        uint payloadLength = udpLength - 8;

        if (destinationPort == 68)
        {
            Dhcp.HandlePacket(self, payload, payloadLength, nowMs);
            return;
        }

        if (LocalIp.IsNone) return;

        if (destinationPort == DnsResolver.LocalPort && sourcePort == 53)
        {
            Dns.HandleResponse(self, payload, payloadLength, nowMs);
            return;
        }

        for (int index = 0; index < MaxSockets; index++)
        {
            Socket* socket = Tcp.Sockets + index;
            if (!socket->IsInUse || socket->Kind != SocketKind.Udp || socket->LocalPort != destinationPort) continue;
            if (!socket->RemoteIp.IsNone && (socket->RemoteIp.RawValue != sourceIp.RawValue || socket->RemotePort != sourcePort)) continue;

            if (socket->UdpCount >= 4 || payloadLength > 2040) return; // queue full: drop
            byte* datagramSlot = socket->ReceiveBuffer + ((socket->UdpHead + socket->UdpCount) & 3) * 2048;
            *(uint*)datagramSlot = sourceIp.RawValue;
            *(ushort*)(datagramSlot + 4) = (ushort)sourcePort;
            *(ushort*)(datagramSlot + 6) = (ushort)payloadLength;
            MemoryOperations.Copy(datagramSlot + 8, payload, payloadLength);
            socket->UdpCount++;
            return;
        }
    }

    // ------------------------------------------------------------ Request handlers

    private void HandleAttach(int clientIndex, SocketRequest* request, int memoryHandle)
    {
        ClientSession* session = Clients + clientIndex;
        uint operation = (uint)SocketOperation.Attach;

        if (memoryHandle < 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }
        if (session->Buffer != null)
        {
            Syscall.Close(memoryHandle);
            SendReply(clientIndex, operation, request->Tag, KernelResult.Busy);
            return;
        }

        HandleInfoRecord info = default;
        if (Syscall.HandleInfo(memoryHandle, &info) < 0 || info.Kind != HandleKind.Memory || info.Data0 == 0 || info.Data0 > 256)
        {
            Syscall.Close(memoryHandle);
            SendReply(clientIndex, operation, request->Tag, KernelResult.WrongType);
            return;
        }

        ulong virtualAddress = ClientBufferBaseVirtualAddress + (ulong)clientIndex * (1UL << 24);
        int mapResult = Syscall.MapMemory(memoryHandle, virtualAddress, writable: true);
        if (mapResult < 0)
        {
            Syscall.Close(memoryHandle);
            SendReplyRaw(clientIndex, operation, request->Tag, mapResult);
            return;
        }

        session->BufferHandle = memoryHandle;
        session->Buffer = (byte*)virtualAddress;
        session->Pages = info.Data0;
        SendReply(clientIndex, operation, request->Tag, KernelResult.Ok, (ulong)info.Data0 * 4096);
    }

    private void HandleNewConnection(int clientIndex, SocketRequest* request)
    {
        uint operation = (uint)SocketOperation.NewConnection;

        int freeIndex = -1;
        for (int index = 0; index < MaxClients; index++)
        {
            if (Clients[index].State == ClientSessionState.Free) { freeIndex = index; break; }
        }

        if (freeIndex < 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Full); return; }

        int channelPair = Syscall.CreateChannel();
        if (channelPair < 0) { SendReplyRaw(clientIndex, operation, request->Tag, channelPair); return; }

        ClientSession* newSession = Clients + freeIndex;
        MemoryOperations.Zero(newSession, (ulong)sizeof(ClientSession));
        newSession->Slot = channelPair & 0xFFFF;
        newSession->State = ClientSessionState.Active;
        newSession->BufferHandle = -1;

        int clientChannelSlot = channelPair >> 16;
        if (SendReply(clientIndex, operation, request->Tag, KernelResult.Ok, 0, 0, 0, clientChannelSlot) != KernelResult.Ok)
        {
            Syscall.Close(clientChannelSlot);
            Syscall.Close(newSession->Slot);
            newSession->State = ClientSessionState.Free;
        }
    }

    private void HandleInfo(int clientIndex, SocketRequest* request)
    {
        SendReply(
            clientIndex,
            (uint)SocketOperation.Info,
            request->Tag,
            KernelResult.Ok,
            LocalIp.RawValue,
            ((ulong)Netmask.RawValue << 32) | Gateway.RawValue,
            ((ulong)(!LocalIp.IsNone ? 1u : 0u) << 32) | DnsServer.RawValue);
    }

    private void HandleSocket(int clientIndex, SocketRequest* request)
    {
        var kind = (SocketKind)(uint)request->Arg0;
        if (kind != SocketKind.Udp && kind != SocketKind.Tcp)
        {
            SendReply(clientIndex, (uint)SocketOperation.Socket, request->Tag, KernelResult.Invalid);
            return;
        }

        Socket* socket = Tcp.AllocateSocket(kind, (uint)clientIndex);
        if (socket == null)
        {
            SendReply(clientIndex, (uint)SocketOperation.Socket, request->Tag, KernelResult.Full);
            return;
        }

        SendReplyRaw(clientIndex, (uint)SocketOperation.Socket, request->Tag, (int)(socket - Tcp.Sockets));
    }

    private void HandleBind(int clientIndex, SocketRequest* request)
    {
        uint operation = (uint)SocketOperation.Bind;
        Socket* socket = GetSocket(clientIndex, request->SocketId, 0);
        if (socket == null) { SendReply(clientIndex, operation, request->Tag, KernelResult.BadObject); return; }
        if (socket->LocalPort != 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Busy); return; }

        uint port = (uint)request->Arg0;
        if (port > 65535) { SendReply(clientIndex, operation, request->Tag, KernelResult.OutOfRange); return; }

        if (port == 0)
        {
            port = Tcp.AllocatePort(socket->Kind);
            if (port == 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Full); return; }
        }
        else if (Tcp.PortInUse(socket->Kind, port))
        {
            SendReply(clientIndex, operation, request->Tag, KernelResult.AlreadyExists);
            return;
        }

        socket->LocalPort = port;
        SendReply(clientIndex, operation, request->Tag, KernelResult.Ok, port);
    }

    private void HandleConnect(int clientIndex, ClientSession* session, SocketRequest* request, ulong nowMs)
    {
        uint operation = (uint)SocketOperation.Connect;
        Socket* socket = GetSocket(clientIndex, request->SocketId, 0);
        if (socket == null) { SendReply(clientIndex, operation, request->Tag, KernelResult.BadObject); return; }

        var address = new IPv4Address((uint)request->Arg0);
        uint port = (uint)request->Arg1;
        if (port == 0 || port > 65535 || address.IsNone) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }

        if (socket->Kind == SocketKind.Udp)
        {
            if (socket->LocalPort == 0) socket->LocalPort = Tcp.AllocatePort(SocketKind.Udp);
            socket->RemoteIp = address;
            socket->RemotePort = port;
            SendReply(clientIndex, operation, request->Tag, KernelResult.Ok);
            return;
        }

        if (LocalIp.IsNone) { SendReply(clientIndex, operation, request->Tag, KernelResult.Unsupported); return; }
        if (socket->State != TcpState.Closed || socket->Error != KernelResult.Ok) { SendReply(clientIndex, operation, request->Tag, KernelResult.Busy); return; }

        if (socket->LocalPort == 0)
        {
            socket->LocalPort = Tcp.AllocatePort(SocketKind.Tcp);
            if (socket->LocalPort == 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Full); return; }
        }

        fixed (NetworkStackServer* self = &this)
        {
            Tcp.Connect(self, socket, address, port, nowMs);
        }

        session->PendingOperation = SocketOperation.Connect;
        session->PendingTag = request->Tag;
        session->PendingSocket = request->SocketId;
        session->PendingDeadlineMs = DeadlineFrom(nowMs, request->Arg2);
        TryComplete(clientIndex, session, nowMs);
    }

    private void HandleListen(int clientIndex, SocketRequest* request)
    {
        uint operation = (uint)SocketOperation.Listen;
        Socket* socket = GetSocket(clientIndex, request->SocketId, SocketKind.Tcp);
        if (socket == null) { SendReply(clientIndex, operation, request->Tag, KernelResult.BadObject); return; }
        if (socket->State != TcpState.Closed || socket->LocalPort == 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }

        uint backlog = (uint)request->Arg0;
        if (backlog == 0) backlog = 1;
        if (backlog > 4) backlog = 4;

        socket->State = TcpState.Listen;
        socket->Backlog = backlog;
        SendReply(clientIndex, operation, request->Tag, KernelResult.Ok);
    }

    private void HandleAccept(int clientIndex, ClientSession* session, SocketRequest* request, ulong nowMs)
    {
        uint operation = (uint)SocketOperation.Accept;
        Socket* listener = GetSocket(clientIndex, request->SocketId, SocketKind.Tcp);
        if (listener == null || listener->State != TcpState.Listen) { SendReply(clientIndex, operation, request->Tag, KernelResult.BadObject); return; }

        session->PendingOperation = SocketOperation.Accept;
        session->PendingTag = request->Tag;
        session->PendingSocket = request->SocketId;
        session->PendingDeadlineMs = DeadlineFrom(nowMs, request->Arg2);
        TryComplete(clientIndex, session, nowMs);
    }

    private void HandleSend(int clientIndex, ClientSession* session, SocketRequest* request, ulong nowMs)
    {
        uint operation = (uint)SocketOperation.Send;
        Socket* socket = GetSocket(clientIndex, request->SocketId, 0);
        if (socket == null) { SendReply(clientIndex, operation, request->Tag, KernelResult.BadObject); return; }
        if (!IsInBuffer(session, request->BufferOffset, request->Length)) { SendReply(clientIndex, operation, request->Tag, KernelResult.OutOfRange); return; }

        if (socket->Kind == SocketKind.Udp)
        {
            IPv4Address address = request->Arg0 != 0 ? new IPv4Address((uint)request->Arg0) : socket->RemoteIp;
            uint port = request->Arg0 != 0 ? (uint)request->Arg1 : socket->RemotePort;
            if (address.IsNone || port == 0 || port > 65535) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }
            if (LocalIp.IsNone) { SendReply(clientIndex, operation, request->Tag, KernelResult.Unsupported); return; }
            if (request->Length > 1472) { SendReply(clientIndex, operation, request->Tag, KernelResult.TooBig); return; }

            if (socket->LocalPort == 0) socket->LocalPort = Tcp.AllocatePort(SocketKind.Udp);
            MemoryOperations.Copy(TransmitFrame + 42, session->Buffer + request->BufferOffset, request->Length);
            KernelResult sendResult = SendUdpData(address, socket->LocalPort, port, request->Length);
            SendReplyRaw(clientIndex, operation, request->Tag, sendResult != KernelResult.Ok ? (int)sendResult : (int)request->Length);
            return;
        }

        session->PendingOperation = SocketOperation.Send;
        session->PendingTag = request->Tag;
        session->PendingSocket = request->SocketId;
        session->PendingOffset = request->BufferOffset;
        session->PendingLength = request->Length;
        session->PendingDeadlineMs = 0;
        TryComplete(clientIndex, session, nowMs);
    }

    private void HandleRecv(int clientIndex, ClientSession* session, SocketRequest* request, ulong nowMs)
    {
        uint operation = (uint)SocketOperation.Recv;
        Socket* socket = GetSocket(clientIndex, request->SocketId, 0);
        if (socket == null) { SendReply(clientIndex, operation, request->Tag, KernelResult.BadObject); return; }
        if (!IsInBuffer(session, request->BufferOffset, request->Length) || request->Length == 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.OutOfRange); return; }
        if (socket->Kind == SocketKind.Tcp && socket->State == TcpState.Listen) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }
        if (socket->Kind == SocketKind.Udp && socket->LocalPort == 0) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }

        session->PendingOperation = SocketOperation.Recv;
        session->PendingTag = request->Tag;
        session->PendingSocket = request->SocketId;
        session->PendingOffset = request->BufferOffset;
        session->PendingLength = request->Length;
        session->PendingDeadlineMs = DeadlineFrom(nowMs, request->Arg2);
        TryComplete(clientIndex, session, nowMs);
    }

    private void HandleClose(int clientIndex, SocketRequest* request, ulong nowMs)
    {
        Socket* socket = GetSocket(clientIndex, request->SocketId, 0);
        if (socket == null) { SendReply(clientIndex, (uint)SocketOperation.Close, request->Tag, KernelResult.BadObject); return; }

        fixed (NetworkStackServer* self = &this)
        {
            Tcp.CloseSocket(self, socket, nowMs);
        }
        SendReply(clientIndex, (uint)SocketOperation.Close, request->Tag, KernelResult.Ok);
    }

    private void HandleResolve(int clientIndex, ClientSession* session, SocketRequest* request, ulong nowMs)
    {
        uint operation = (uint)SocketOperation.Resolve;
        if (!IsInBuffer(session, request->BufferOffset, request->Length) || request->Length == 0 || request->Length > 253)
        {
            SendReply(clientIndex, operation, request->Tag, KernelResult.OutOfRange);
            return;
        }

        byte* hostName = session->Buffer + request->BufferOffset;
        if (IPv4Address.TryParse(hostName, request->Length, out IPv4Address literal))
        {
            SendReply(clientIndex, operation, request->Tag, KernelResult.Ok, literal.RawValue);
            return;
        }

        if (Dns.TryLookupCache(hostName, request->Length, nowMs, out IPv4Address cached))
        {
            SendReply(clientIndex, operation, request->Tag, KernelResult.Ok, cached.RawValue);
            return;
        }

        if (LocalIp.IsNone || DnsServer.IsNone) { SendReply(clientIndex, operation, request->Tag, KernelResult.Unsupported); return; }

        session->PendingOperation = SocketOperation.Resolve;
        session->PendingTag = request->Tag;
        session->PendingOffset = request->BufferOffset;
        session->PendingLength = request->Length;
        session->PendingKey = Dns.GenerateId(nowMs);
        session->PendingAttempt = 0;
        session->PendingNextTryMs = 0;
        session->PendingStartMs = nowMs;
        session->PendingDeadlineMs = DeadlineFrom(nowMs, request->Arg2 != 0 ? request->Arg2 : 8000);
        TryComplete(clientIndex, session, nowMs);
    }

    private void HandlePing(int clientIndex, ClientSession* session, SocketRequest* request, ulong nowMs)
    {
        uint operation = (uint)SocketOperation.Ping;
        var address = new IPv4Address((uint)request->Arg0);
        uint payloadBytes = request->Length == 0 ? 32 : request->Length;
        if (address.IsNone || payloadBytes > 1400) { SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid); return; }
        if (LocalIp.IsNone) { SendReply(clientIndex, operation, request->Tag, KernelResult.Unsupported); return; }

        uint identifier = 0x4000u + (uint)clientIndex;
        uint sequence = (uint)request->Arg1 & 0xFFFF;
        KernelResult sendResult = SendIcmpEchoRequest(address, identifier, sequence, payloadBytes);
        if (sendResult != KernelResult.Ok) { SendReply(clientIndex, operation, request->Tag, sendResult); return; }

        session->PendingOperation = SocketOperation.Ping;
        session->PendingTag = request->Tag;
        session->PendingKey = (identifier << 16) | sequence;
        session->PendingIp = address;
        session->PendingStartMs = nowMs;
        session->PendingDeadlineMs = nowMs + (request->Arg2 != 0 ? request->Arg2 : 4000);
    }

    private void Dispatch(int clientIndex, in ChannelMessageRecord record, ulong nowMs)
    {
        uint operation = record.Type;
        int attachedHandle = record.HandleSlot;

        fixed (byte* dataPtr = record.Data)
        {
            var request = (SocketRequest*)dataPtr;

            if (record.Length < (uint)sizeof(SocketRequest))
            {
                SendReply(clientIndex, operation, record.Length >= 4 ? request->Tag : 0, KernelResult.Invalid);
                if (attachedHandle >= 0) Syscall.Close(attachedHandle);
                return;
            }

            if (operation == (uint)SocketOperation.Attach)
            {
                HandleAttach(clientIndex, request, attachedHandle);
                return;
            }

            if (attachedHandle >= 0) Syscall.Close(attachedHandle);

            ClientSession* session = Clients + clientIndex;
            if (session->PendingOperation != 0)
            {
                SendReply(clientIndex, operation, request->Tag, KernelResult.Busy); // one request in flight per connection
                return;
            }

            if (operation == (uint)SocketOperation.Info) HandleInfo(clientIndex, request);
            else if (operation == (uint)SocketOperation.NewConnection) HandleNewConnection(clientIndex, request);
            else if (operation == (uint)SocketOperation.Socket) HandleSocket(clientIndex, request);
            else if (operation == (uint)SocketOperation.Bind) HandleBind(clientIndex, request);
            else if (operation == (uint)SocketOperation.Connect) HandleConnect(clientIndex, session, request, nowMs);
            else if (operation == (uint)SocketOperation.Listen) HandleListen(clientIndex, request);
            else if (operation == (uint)SocketOperation.Accept) HandleAccept(clientIndex, session, request, nowMs);
            else if (operation == (uint)SocketOperation.Send) HandleSend(clientIndex, session, request, nowMs);
            else if (operation == (uint)SocketOperation.Recv) HandleRecv(clientIndex, session, request, nowMs);
            else if (operation == (uint)SocketOperation.Close) HandleClose(clientIndex, request, nowMs);
            else if (operation == (uint)SocketOperation.Resolve) HandleResolve(clientIndex, session, request, nowMs);
            else if (operation == (uint)SocketOperation.Ping) HandlePing(clientIndex, session, request, nowMs);
            else SendReply(clientIndex, operation, request->Tag, KernelResult.Invalid);
        }
    }

    // ------------------------------------------------------------ Pending (blocking) requests

    private bool TryComplete(int clientIndex, ClientSession* session, ulong nowMs)
    {
        SocketOperation operation = session->PendingOperation;
        if (operation == 0) return true;

        if (operation == SocketOperation.Connect)
        {
            Socket* socket = Tcp.Sockets + session->PendingSocket;
            if (socket->State >= TcpState.Established) { CompletePending(clientIndex, session, KernelResult.Ok); return true; }
            if (socket->State == TcpState.Closed)
            {
                CompletePending(clientIndex, session, socket->Error != KernelResult.Ok ? socket->Error : KernelResult.Closed);
                return true;
            }

            if (session->PendingDeadlineMs != 0 && nowMs >= session->PendingDeadlineMs)
            {
                Tcp.Abort(socket, KernelResult.Timeout);
                CompletePending(clientIndex, session, KernelResult.Timeout);
                return true;
            }

            return false;
        }

        if (operation == SocketOperation.Accept)
        {
            Socket* listener = Tcp.Sockets + session->PendingSocket;
            Socket* child = Tcp.AcceptReady(listener);
            if (child != null)
            {
                CompletePendingRaw(clientIndex, session, (int)(child - Tcp.Sockets), child->RemoteIp.RawValue, child->RemotePort);
                return true;
            }
        }
        else if (operation == SocketOperation.Send)
        {
            Socket* socket = Tcp.Sockets + session->PendingSocket;
            if (socket->State != TcpState.Established && socket->State != TcpState.CloseWait)
            {
                CompletePending(clientIndex, session, socket->Error != KernelResult.Ok ? socket->Error : KernelResult.Closed);
                return true;
            }

            if (TcpEngine.SendBufferSize - socket->SendCount != 0 && session->PendingLength != 0)
            {
                fixed (NetworkStackServer* self = &this)
                {
                    uint bytesWritten = Tcp.Write(self, socket, session->Buffer + session->PendingOffset, session->PendingLength, nowMs);
                    CompletePendingRaw(clientIndex, session, (int)bytesWritten);
                }
                return true;
            }

            if (session->PendingLength == 0) { CompletePendingRaw(clientIndex, session, 0); return true; }
        }
        else if (operation == SocketOperation.Recv)
        {
            Socket* socket = Tcp.Sockets + session->PendingSocket;
            if (socket->Kind == SocketKind.Udp)
            {
                if (socket->UdpCount != 0)
                {
                    byte* datagram = socket->ReceiveBuffer + (socket->UdpHead & 3) * 2048;
                    uint sourceIp = *(uint*)datagram;
                    uint sourcePort = *(ushort*)(datagram + 4);
                    uint datagramLength = *(ushort*)(datagram + 6);
                    uint bytesCopied = datagramLength < session->PendingLength ? datagramLength : session->PendingLength;
                    MemoryOperations.Copy(session->Buffer + session->PendingOffset, datagram + 8, bytesCopied);
                    socket->UdpHead = (socket->UdpHead + 1) & 3;
                    socket->UdpCount--;
                    CompletePendingRaw(clientIndex, session, (int)bytesCopied, sourceIp, sourcePort);
                    return true;
                }
            }
            else
            {
                if (socket->ReceiveCount != 0)
                {
                    fixed (NetworkStackServer* self = &this)
                    {
                        uint bytesRead = Tcp.Read(self, socket, session->Buffer + session->PendingOffset, session->PendingLength, nowMs);
                        CompletePendingRaw(clientIndex, session, (int)bytesRead);
                    }
                    return true;
                }

                if (socket->HasReceivedFin || socket->State == TcpState.Closed)
                {
                    CompletePendingRaw(clientIndex, session, socket->Error != KernelResult.Ok ? (int)socket->Error : 0);
                    return true;
                }
            }
        }
        else if (operation == SocketOperation.Resolve)
        {
            if (session->PendingNextTryMs == 0 || nowMs >= session->PendingNextTryMs)
            {
                if (session->PendingAttempt >= 3)
                {
                    CompletePending(clientIndex, session, KernelResult.Timeout);
                    return true;
                }

                session->PendingAttempt++;
                fixed (NetworkStackServer* self = &this)
                {
                    if (!Dns.SendQuery(self, session))
                    {
                        CompletePending(clientIndex, session, KernelResult.Invalid);
                        return true;
                    }
                }

                session->PendingNextTryMs = nowMs + 1500;
            }
        }

        if (session->PendingDeadlineMs != 0 && nowMs >= session->PendingDeadlineMs)
        {
            CompletePending(clientIndex, session, KernelResult.Timeout);
            return true;
        }

        return false;
    }

    private void PollPending(ulong nowMs)
    {
        for (int clientIndex = 0; clientIndex < MaxClients; clientIndex++)
        {
            ClientSession* session = Clients + clientIndex;
            if (session->State == ClientSessionState.Active && session->PendingOperation != 0)
            {
                TryComplete(clientIndex, session, nowMs);
            }
        }
    }

    private void CleanupClient(int clientIndex, ulong nowMs)
    {
        ClientSession* session = Clients + clientIndex;

        fixed (NetworkStackServer* self = &this)
        {
            for (int index = 0; index < MaxSockets; index++)
            {
                Socket* socket = Tcp.Sockets + index;
                if (socket->IsInUse && socket->Owner == (uint)clientIndex) Tcp.CloseSocket(self, socket, nowMs);
            }
        }

        if (session->BufferHandle >= 0) Syscall.Close(session->BufferHandle);
        Syscall.Close(session->Slot);
        MemoryOperations.Zero(session, (ulong)sizeof(ClientSession));
    }

    // ------------------------------------------------------------ Event loop & Timers

    private void PumpNic(ulong nowMs)
    {
        for (int budget = 0; budget < 64; budget++)
        {
            if (!Nic.TryReceive(out uint slot, out uint length, out KernelResult status))
            {
                if (status != KernelResult.Ok)
                {
                    Syscall.Print("netstack: lost netd, exit\n");
                    Syscall.Exit(1);
                }
                break;
            }

            HandleFrame(Nic.GetReceiveBuffer(slot), length, nowMs);
            Nic.Release(slot);
        }
    }

    private void RunTimers(ulong nowMs)
    {
        fixed (NetworkStackServer* self = &this)
        {
            Dhcp.Tick(self, nowMs);
            Arp.Tick(nowMs);

            for (int index = 0; index < MaxSockets; index++)
            {
                Socket* socket = Tcp.Sockets + index;
                if (socket->IsInUse && socket->Kind == SocketKind.Tcp) Tcp.OnTimer(self, socket, nowMs);
            }
        }
    }

    private readonly ulong NextDeadline()
    {
        ulong earliest = 0;
        Soonest(ref earliest, Dhcp.NextDeadline());

        for (int clientIndex = 0; clientIndex < MaxClients; clientIndex++)
        {
            ClientSession* session = Clients + clientIndex;
            if (session->State != ClientSessionState.Active || session->PendingOperation == 0) continue;
            Soonest(ref earliest, session->PendingDeadlineMs);
            Soonest(ref earliest, session->PendingNextTryMs);
        }

        for (int index = 0; index < MaxSockets; index++)
        {
            Socket* socket = Tcp.Sockets + index;
            if (!socket->IsInUse || socket->Kind != SocketKind.Tcp) continue;
            Soonest(ref earliest, socket->RetransmitDeadlineMs);
            Soonest(ref earliest, socket->TimeoutAtMs);
        }

        return earliest;
    }

    public void Run()
    {
        for (int index = 0; index < 6; index++) MacAddress |= (ulong)Nic.Mac[index] << (8 * (5 - index));

        Clients[0].Slot = MasterSlot;
        Clients[0].State = ClientSessionState.Active;
        Clients[0].BufferHandle = -1;

        Syscall.Print("netstack: up, ");
        Syscall.Print(Nic.IsLinkUp ? "link up\n" : "link down\n");

        PreviousLinkUp = Nic.IsLinkUp;
        fixed (NetworkStackServer* self = &this)
        {
            Dhcp.Start(self, NowMs());
        }

        ChannelMessageRecord record = default;
        while (true)
        {
            ulong nowMs = NowMs();
            PumpNic(nowMs);

            if (Nic.IsLinkUp && !PreviousLinkUp)
            {
                fixed (NetworkStackServer* self = &this)
                {
                    Dhcp.Start(self, nowMs);
                }
            }
            PreviousLinkUp = Nic.IsLinkUp;

            for (int clientIndex = 0; clientIndex < MaxClients; clientIndex++)
            {
                ClientSession* session = Clients + clientIndex;
                while (session->State == ClientSessionState.Active)
                {
                    int receiveResult = Syscall.ReceiveChannel(session->Slot, &record);
                    if (receiveResult == 1)
                    {
                        Dispatch(clientIndex, in record, nowMs);
                        continue;
                    }

                    if (receiveResult == (int)KernelResult.Closed) session->State = ClientSessionState.Closing;
                    break;
                }
            }

            nowMs = NowMs();
            RunTimers(nowMs);
            PollPending(nowMs);

            int liveCount = 0;
            for (int clientIndex = 0; clientIndex < MaxClients; clientIndex++)
            {
                if (Clients[clientIndex].State == ClientSessionState.Closing) CleanupClient(clientIndex, nowMs);
                if (Clients[clientIndex].State != ClientSessionState.Free) liveCount++;
            }

            if (liveCount == 0) break;

            Nic.FlushReleases();

            nowMs = NowMs();
            ulong nextDeadline = NextDeadline();
            ulong waitMilliseconds = nextDeadline == 0 ? 0 : (nextDeadline > nowMs ? nextDeadline - nowMs : 1);
            Syscall.SetTimer(TimerHandle, waitMilliseconds);

            ulong waitMask = (1UL << TimerHandle) | (1UL << Nic.EventChannel);
            for (int clientIndex = 0; clientIndex < MaxClients; clientIndex++)
            {
                if (Clients[clientIndex].State == ClientSessionState.Active) waitMask |= 1UL << Clients[clientIndex].Slot;
            }

            Syscall.WaitAny(waitMask);
        }
    }
}

internal static unsafe class Program
{
    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("netstack: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static T* AllocateRegion<T>(ref byte* cursor, byte* limit) where T : unmanaged =>
        AllocateRegion<T>(ref cursor, 1, limit);

    private static T* AllocateRegion<T>(ref byte* cursor, int count, byte* limit) where T : unmanaged
    {
        ulong aligned = ((ulong)cursor + 15UL) & ~15UL;
        ulong next = aligned + (ulong)sizeof(T) * (ulong)count;
        if (next > (ulong)limit) Fail("state layout", -1);
        cursor = (byte*)next;
        return (T*)aligned;
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.HandleCount < 2)
        {
            Fail("requires netd channel in slot 0 and master channel in slot 1", -1);
        }

        int memoryHandle = Syscall.CreateMemory(NetworkStackServer.StatePages, contiguous: false);
        if (memoryHandle < 0) Fail("MemoryCreate server state", memoryHandle);

        int mapResult = Syscall.MapMemory(memoryHandle, NetworkStackServer.StateVirtualAddress, writable: true);
        if (mapResult < 0) Fail("MemoryMap server state", mapResult);

        byte* slabBase = (byte*)NetworkStackServer.StateVirtualAddress;
        byte* cursor = slabBase;
        byte* limit = slabBase + (ulong)NetworkStackServer.StatePages * 4096UL;

        NetworkStackServer* server = AllocateRegion<NetworkStackServer>(ref cursor, limit);
        Socket* sockets = AllocateRegion<Socket>(ref cursor, NetworkStackServer.MaxSockets, limit);
        ClientSession* clients = AllocateRegion<ClientSession>(ref cursor, NetworkStackServer.MaxClients, limit);
        ArpEntry* arpEntries = AllocateRegion<ArpEntry>(ref cursor, ArpTable.EntryCount, limit);
        PendingPacket* arpQueue = AllocateRegion<PendingPacket>(ref cursor, ArpTable.QueueCapacity, limit);
        DnsCacheEntry* dnsCache = AllocateRegion<DnsCacheEntry>(ref cursor, DnsResolver.CacheCapacity, limit);
        byte* transmitFrame = AllocateRegion<byte>(ref cursor, 2048, limit);
        byte* socketBuffers = AllocateRegion<byte>(ref cursor, NetworkStackServer.MaxSockets * 0x4000, limit);

        server->TransmitFrame = transmitFrame;
        server->Clients = clients;
        server->Arp.Initialize(arpEntries, arpQueue);
        server->Dns.Initialize(dnsCache);
        server->Tcp.Initialize(sockets, socketBuffers);

        KernelResult netResult = NetworkClient.Open(NetworkStackServer.NicChannelSlot, out server->Nic);
        if (netResult != KernelResult.Ok) Fail("NetworkClient.Open", (int)netResult);

        // A restarted netstack can race the old owner's teardown inside netd: retry while netd says Busy.
        netResult = KernelResult.Busy;
        for (int attempt = 0; attempt < 40 && netResult == KernelResult.Busy; attempt++)
        {
            netResult = server->Nic.Attach(NetworkStackServer.NicBufferPages);
            if (netResult == KernelResult.Busy) Syscall.Sleep(50);
        }

        if (netResult != KernelResult.Ok) Fail("NetworkClient.Attach", (int)netResult);

        server->TimerHandle = Syscall.CreateTimer();
        if (server->TimerHandle < 0) Fail("CreateTimer", server->TimerHandle);

        server->Run();

        Syscall.Print("netstack: no clients remaining, exit\n");
        Syscall.Exit(0);
    }
}
