// netstack TCP engine.
//
// Implemented: full state machine (active/passive open, close from both sides, TIME_WAIT), MSS option, 16-bit
// windows (no scaling), cumulative ACKs, retransmission with RFC 6298-style RTO, slow start / congestion avoidance,
// fast retransmit after 3 duplicate ACKs (go-back-N), zero-window probing, orphaned sockets after Close.
// Not implemented: out-of-order reassembly (out-of-order segments are dropped and duplicate-ACKed), SACK, timestamps,
// window scaling, urgent data, delayed ACKs, keep-alive.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

internal enum TcpState : uint
{
    Closed = 0,
    Listen = 1,
    SynSent = 2,
    SynRcvd = 3,
    Established = 4,
    FinWait1 = 5,
    FinWait2 = 6,
    CloseWait = 7,
    Closing = 8,
    LastAck = 9,
    TimeWait = 10,
}

internal enum TcpFlags : byte
{
    None = 0,
    Fin = 0x01,
    Syn = 0x02,
    Rst = 0x04,
    Psh = 0x08,
    Ack = 0x10,
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Socket
{
    public bool IsInUse;
    public bool IsOrphan;
    public bool IsAccepted;
    public bool HasQueuedFin;
    public bool IsFinAcknowledged;
    public bool HasReceivedFin;
    public bool ShouldAcknowledgeNow;
    public bool IsRttActive;

    public SocketKind Kind;
    public uint Owner;
    public TcpState State;
    public uint ParentListenerId;       // listener index + 1 for connections not yet accepted
    public KernelResult Error;
    public uint LocalPort, RemotePort, Backlog;
    public IPv4Address RemoteIp;

    public uint InitialSendSeq, SendUnacked, SendNext, SendMax, SendWindow;
    public uint InitialReceiveSeq, ReceiveNext, MaxSegmentSize;
    public uint CongestionWindow, SlowStartThreshold, DuplicateAcks;
    public uint SendHead, SendCount, ReceiveHead, ReceiveCount;
    public uint RttSeq, SmoothedRtt, RttVariance, RetransmitTimeout, Retries;
    public ulong RttStartMs, RetransmitDeadlineMs, TimeoutAtMs;

    public uint UdpHead, UdpCount;
    public byte* SendBuffer;
    public byte* ReceiveBuffer;

    public readonly uint ReceiveWindow
    {
        get
        {
            uint available = TcpEngine.ReceiveBufferSize - ReceiveCount;
            return available > 65535 ? 65535 : available;
        }
    }
}

internal unsafe struct TcpEngine
{
    public const uint NoOwner = 0xFFFFFFFFu;
    public const uint SendBufferSize = 8192;
    public const uint ReceiveBufferSize = 8192;
    public const uint SendMask = SendBufferSize - 1;
    public const uint ReceiveMask = ReceiveBufferSize - 1;
    public const uint DefaultMss = 1460;

    public Socket* Sockets;
    public byte* SocketBuffers;
    private uint _nextPort;
    private uint _nextInitialSequence;

    public void Initialize(Socket* sockets, byte* socketBuffers)
    {
        Sockets = sockets;
        SocketBuffers = socketBuffers;
        _nextPort = 49152;
        _nextInitialSequence = 0x1000;
    }

    // ------------------------------------------------------------ Sequence arithmetic

    private static bool SeqLt(uint a, uint b) => unchecked((int)(a - b)) < 0;
    private static bool SeqGt(uint a, uint b) => unchecked((int)(a - b)) > 0;
    private static bool SeqGe(uint a, uint b) => unchecked((int)(a - b)) >= 0;

    // ------------------------------------------------------------ Socket table

    public Socket* AllocateSocket(SocketKind kind, uint owner)
    {
        for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
        {
            Socket* socket = Sockets + index;
            if (socket->IsInUse) continue;

            byte* buffer = SocketBuffers + (ulong)index * 0x4000;
            MemoryOperations.Zero(socket, (ulong)sizeof(Socket));
            socket->IsInUse = true;
            socket->Kind = kind;
            socket->Owner = owner;
            socket->SendBuffer = buffer;
            socket->ReceiveBuffer = buffer + 0x2000;
            socket->RetransmitTimeout = 1000;
            socket->MaxSegmentSize = 536;
            return socket;
        }

        return null;
    }

    public readonly bool PortInUse(SocketKind kind, uint port)
    {
        for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
        {
            Socket* socket = Sockets + index;
            if (socket->IsInUse && socket->Kind == kind && socket->LocalPort == port) return true;
        }
        return false;
    }

    public uint AllocatePort(SocketKind kind)
    {
        for (uint attempt = 0; attempt < 16384; attempt++)
        {
            uint port = _nextPort++;
            if (_nextPort > 65535) _nextPort = 49152;
            if (!PortInUse(kind, port)) return port;
        }
        return 0;
    }

    public void FreeSocket(Socket* socket)
    {
        if (socket->Kind == SocketKind.Tcp && socket->State == TcpState.Listen)
        {
            uint listenerId = (uint)(socket - Sockets) + 1;
            for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
            {
                Socket* child = Sockets + index;
                if (child->IsInUse && child->ParentListenerId == listenerId && !child->IsAccepted) child->IsInUse = false;
            }
        }

        socket->IsInUse = false;
    }

    private uint NewInitialSequence(ulong nowMs)
    {
        _nextInitialSequence += 64097 + (uint)nowMs;
        return _nextInitialSequence;
    }

    public readonly Socket* AcceptReady(Socket* listener)
    {
        uint listenerId = (uint)(listener - Sockets) + 1;
        for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
        {
            Socket* child = Sockets + index;
            if (child->IsInUse && child->ParentListenerId == listenerId && !child->IsAccepted && child->State >= TcpState.Established)
            {
                child->IsAccepted = true;
                child->ParentListenerId = 0;
                return child;
            }
        }
        return null;
    }

    // ------------------------------------------------------------ Segment output

    private static KernelResult SendSegment(
        NetworkStackServer* server,
        IPv4Address destinationIp,
        uint sourcePort,
        uint destinationPort,
        uint sequence,
        uint acknowledgement,
        TcpFlags flags,
        uint window,
        bool includeMssOption,
        Socket* dataSocket,
        uint dataOffset,
        uint dataLength)
    {
        byte* tcpHeader = server->TransmitFrame + 34;
        uint headerLength = includeMssOption ? 24u : 20u;

        NetworkEncoding.WriteUInt16(tcpHeader, sourcePort);
        NetworkEncoding.WriteUInt16(tcpHeader + 2, destinationPort);
        NetworkEncoding.WriteUInt32(tcpHeader + 4, sequence);
        NetworkEncoding.WriteUInt32(tcpHeader + 8, acknowledgement);
        tcpHeader[12] = (byte)((headerLength / 4) << 4);
        tcpHeader[13] = (byte)flags;
        NetworkEncoding.WriteUInt16(tcpHeader + 14, window);
        NetworkEncoding.WriteUInt16(tcpHeader + 16, 0);
        NetworkEncoding.WriteUInt16(tcpHeader + 18, 0);

        if (includeMssOption)
        {
            tcpHeader[20] = 2;
            tcpHeader[21] = 4;
            NetworkEncoding.WriteUInt16(tcpHeader + 22, DefaultMss);
        }

        for (uint index = 0; index < dataLength; index++)
        {
            tcpHeader[headerLength + index] = dataSocket->SendBuffer[(dataSocket->SendHead + dataOffset + index) & SendMask];
        }

        uint totalLength = headerLength + dataLength;
        NetworkEncoding.WriteUInt16(
            tcpHeader + 16,
            NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(tcpHeader, totalLength, NetworkEncoding.PseudoHeaderSum(server->LocalIp, destinationIp, 6, totalLength))));
        return server->SendIpv4(destinationIp, 6, totalLength);
    }

    private static void Emit(NetworkStackServer* server, Socket* socket, uint sequence, TcpFlags flags, uint dataOffset, uint dataLength)
    {
        SendSegment(
            server,
            socket->RemoteIp, socket->LocalPort, socket->RemotePort,
            sequence,
            (flags & TcpFlags.Ack) != 0 ? socket->ReceiveNext : 0,
            flags,
            socket->ReceiveWindow,
            (flags & TcpFlags.Syn) != 0,
            socket, dataOffset, dataLength);
    }

    /// <summary>RFC 793 reset for a segment that matches no connection.</summary>
    private static void SendRstFor(
        NetworkStackServer* server,
        IPv4Address remoteIp,
        uint remotePort,
        uint localPort,
        uint sequence,
        uint acknowledgement,
        TcpFlags flags,
        uint dataLength)
    {
        if ((flags & TcpFlags.Ack) != 0)
        {
            SendSegment(server, remoteIp, localPort, remotePort, acknowledgement, 0, TcpFlags.Rst, 0, false, null, 0, 0);
        }
        else
        {
            uint nextSequence = sequence + dataLength + ((flags & TcpFlags.Syn) != 0 ? 1u : 0u) + ((flags & TcpFlags.Fin) != 0 ? 1u : 0u);
            SendSegment(server, remoteIp, localPort, remotePort, 0, nextSequence, TcpFlags.Rst | TcpFlags.Ack, 0, false, null, 0, 0);
        }
    }

    private static void FlushOutput(NetworkStackServer* server, Socket* socket, ulong nowMs)
    {
        TcpState state = socket->State;

        bool canSend = state == TcpState.Established || state == TcpState.CloseWait || state == TcpState.FinWait1 ||
                       state == TcpState.LastAck || state == TcpState.Closing;

        if (canSend)
        {
            uint window = socket->SendWindow < socket->CongestionWindow ? socket->SendWindow : socket->CongestionWindow;

            while (true)
            {
                uint inFlight = socket->SendNext - socket->SendUnacked;
                bool finSent = socket->HasQueuedFin && SeqGt(socket->SendNext, socket->SendUnacked + socket->SendCount);
                uint dataSent = finSent ? inFlight - 1 : inFlight;
                uint unsent = socket->SendCount - dataSent;

                if (unsent != 0)
                {
                    if (inFlight >= window)
                    {
                        if (inFlight == 0 && socket->RetransmitDeadlineMs == 0) socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
                        break;
                    }

                    uint chunk = unsent;
                    uint room = window - inFlight;
                    if (chunk > room) chunk = room;
                    if (chunk > socket->MaxSegmentSize) chunk = socket->MaxSegmentSize;

                    Emit(server, socket, socket->SendNext, TcpFlags.Ack | (chunk == unsent ? TcpFlags.Psh : TcpFlags.None), dataSent, chunk);

                    if (!socket->IsRttActive)
                    {
                        socket->IsRttActive = true;
                        socket->RttSeq = socket->SendNext + chunk;
                        socket->RttStartMs = nowMs;
                    }

                    socket->SendNext += chunk;
                    if (SeqGt(socket->SendNext, socket->SendMax)) socket->SendMax = socket->SendNext;
                    if (socket->RetransmitDeadlineMs == 0) socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
                    socket->ShouldAcknowledgeNow = false;
                    continue;
                }

                if (socket->HasQueuedFin && !socket->IsFinAcknowledged && !finSent)
                {
                    Emit(server, socket, socket->SendNext, TcpFlags.Fin | TcpFlags.Ack, 0, 0);
                    socket->SendNext++;
                    if (SeqGt(socket->SendNext, socket->SendMax)) socket->SendMax = socket->SendNext;
                    if (socket->RetransmitDeadlineMs == 0) socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
                    socket->ShouldAcknowledgeNow = false;
                }

                break;
            }
        }

        if (socket->ShouldAcknowledgeNow)
        {
            Emit(server, socket, socket->SendNext, TcpFlags.Ack, 0, 0);
            socket->ShouldAcknowledgeNow = false;
        }
    }

    // ------------------------------------------------------------ Open / close / abort

    private static void InitCongestion(Socket* socket)
    {
        socket->CongestionWindow = 4 * socket->MaxSegmentSize;
        socket->SlowStartThreshold = 65535;
        socket->DuplicateAcks = 0;
        socket->IsRttActive = false;
    }

    public void Connect(NetworkStackServer* server, Socket* socket, IPv4Address ip, uint port, ulong nowMs)
    {
        socket->RemoteIp = ip;
        socket->RemotePort = port;
        socket->InitialSendSeq = NewInitialSequence(nowMs);
        socket->SendUnacked = socket->InitialSendSeq;
        socket->SendNext = socket->InitialSendSeq + 1;
        socket->SendMax = socket->SendNext;
        socket->MaxSegmentSize = DefaultMss;
        socket->SendWindow = 1;
        InitCongestion(socket);
        socket->State = TcpState.SynSent;
        socket->RetransmitTimeout = 1000;
        socket->Retries = 0;
        socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
        Emit(server, socket, socket->InitialSendSeq, TcpFlags.Syn, 0, 0);
    }

    private void EnterClosed(Socket* socket)
    {
        socket->State = TcpState.Closed;
        socket->RetransmitDeadlineMs = 0;
        socket->TimeoutAtMs = 0;
        if (socket->IsOrphan || (socket->ParentListenerId != 0 && !socket->IsAccepted)) FreeSocket(socket);
    }

    private static void EnterTimeWait(Socket* socket, ulong nowMs)
    {
        socket->State = TcpState.TimeWait;
        socket->RetransmitDeadlineMs = 0;
        socket->TimeoutAtMs = nowMs + 4000;
    }

    public void Abort(Socket* socket, KernelResult error)
    {
        socket->Error = error;
        EnterClosed(socket);
    }

    /// <summary>Application close. Data already written is still delivered; the connection finishes in the background.</summary>
    public void CloseSocket(NetworkStackServer* server, Socket* socket, ulong nowMs)
    {
        if (socket->Kind == SocketKind.Udp)
        {
            FreeSocket(socket);
            return;
        }

        TcpState state = socket->State;
        if (state == TcpState.Closed || state == TcpState.Listen || state == TcpState.SynSent || state == TcpState.SynRcvd)
        {
            FreeSocket(socket);
            return;
        }

        socket->IsOrphan = true;
        socket->Owner = NoOwner;
        socket->ReceiveCount = 0;

        if (state == TcpState.Established || state == TcpState.CloseWait)
        {
            socket->HasQueuedFin = true;
            socket->State = state == TcpState.Established ? TcpState.FinWait1 : TcpState.LastAck;
            FlushOutput(server, socket, nowMs);
        }
        else if (socket->TimeoutAtMs == 0 && state != TcpState.TimeWait)
        {
            socket->TimeoutAtMs = nowMs + 30000; // do not wait forever for a silent peer
        }
    }

    // ------------------------------------------------------------ Application data

    public uint Write(NetworkStackServer* server, Socket* socket, byte* source, uint length, ulong nowMs)
    {
        uint space = SendBufferSize - socket->SendCount;
        uint bytesCopied = length < space ? length : space;
        for (uint index = 0; index < bytesCopied; index++)
        {
            socket->SendBuffer[(socket->SendHead + socket->SendCount + index) & SendMask] = source[index];
        }

        socket->SendCount += bytesCopied;
        FlushOutput(server, socket, nowMs);
        return bytesCopied;
    }

    public uint Read(NetworkStackServer* server, Socket* socket, byte* destination, uint maxLength, ulong nowMs)
    {
        uint bytesCopied = maxLength < socket->ReceiveCount ? maxLength : socket->ReceiveCount;
        uint windowBefore = socket->ReceiveWindow;
        for (uint index = 0; index < bytesCopied; index++)
        {
            destination[index] = socket->ReceiveBuffer[(socket->ReceiveHead + index) & ReceiveMask];
        }

        socket->ReceiveHead = (socket->ReceiveHead + bytesCopied) & ReceiveMask;
        socket->ReceiveCount -= bytesCopied;

        if (windowBefore < socket->MaxSegmentSize &&
            socket->ReceiveWindow >= socket->MaxSegmentSize &&
            socket->State >= TcpState.Established &&
            socket->State != TcpState.Closed)
        {
            socket->ShouldAcknowledgeNow = true; // window update
            FlushOutput(server, socket, nowMs);
        }

        return bytesCopied;
    }

    // ------------------------------------------------------------ Timers

    public void OnTimer(NetworkStackServer* server, Socket* socket, ulong nowMs)
    {
        if (socket->TimeoutAtMs != 0 && nowMs >= socket->TimeoutAtMs)
        {
            socket->TimeoutAtMs = 0;
            if (socket->State == TcpState.TimeWait || socket->IsOrphan)
            {
                EnterClosed(socket);
                return;
            }
        }

        if (socket->RetransmitDeadlineMs == 0 || nowMs < socket->RetransmitDeadlineMs) return;

        if (socket->State == TcpState.SynSent || socket->State == TcpState.SynRcvd)
        {
            if (++socket->Retries > 5)
            {
                Abort(socket, KernelResult.Timeout);
                return;
            }

            if (socket->State == TcpState.SynSent) Emit(server, socket, socket->InitialSendSeq, TcpFlags.Syn, 0, 0);
            else Emit(server, socket, socket->InitialSendSeq, TcpFlags.Syn | TcpFlags.Ack, 0, 0);

            if (socket->RetransmitTimeout < 8000) socket->RetransmitTimeout *= 2;
            socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
            return;
        }

        uint flight = socket->SendNext - socket->SendUnacked;

        if (flight == 0 && socket->SendCount != 0 && socket->SendWindow == 0)
        {
            // Zero-window probe: push one byte; it either gets accepted or answered with the current window.
            Emit(server, socket, socket->SendNext, TcpFlags.Ack, 0, 1);
            socket->SendNext++;
            if (SeqGt(socket->SendNext, socket->SendMax)) socket->SendMax = socket->SendNext;
            socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
            return;
        }

        if (++socket->Retries > 8)
        {
            Abort(socket, KernelResult.Timeout);
            return;
        }

        uint halfFlight = flight / 2;
        socket->SlowStartThreshold = halfFlight > 2 * socket->MaxSegmentSize ? halfFlight : 2 * socket->MaxSegmentSize;
        socket->CongestionWindow = socket->MaxSegmentSize;
        socket->DuplicateAcks = 0;
        socket->IsRttActive = false; // Karn: no samples from retransmissions
        socket->SendNext = socket->SendUnacked;
        if (socket->RetransmitTimeout < 8000) socket->RetransmitTimeout *= 2;

        socket->RetransmitDeadlineMs = 0;
        FlushOutput(server, socket, nowMs); // go-back-N: resends from SendUnacked and re-arms the timer
        if (socket->RetransmitDeadlineMs == 0 && socket->SendUnacked != socket->SendNext)
        {
            socket->RetransmitDeadlineMs = nowMs + socket->RetransmitTimeout;
        }
    }

    // ------------------------------------------------------------ Input

    private readonly Socket* FindConnection(uint localPort, IPv4Address remoteIp, uint remotePort)
    {
        for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
        {
            Socket* socket = Sockets + index;
            if (socket->IsInUse && socket->Kind == SocketKind.Tcp && socket->State != TcpState.Closed && socket->State != TcpState.Listen &&
                socket->LocalPort == localPort && socket->RemoteIp.RawValue == remoteIp.RawValue && socket->RemotePort == remotePort)
            {
                return socket;
            }
        }
        return null;
    }

    private readonly Socket* FindListener(uint localPort)
    {
        for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
        {
            Socket* socket = Sockets + index;
            if (socket->IsInUse && socket->Kind == SocketKind.Tcp && socket->State == TcpState.Listen && socket->LocalPort == localPort)
            {
                return socket;
            }
        }
        return null;
    }

    private static uint ParseMss(byte* segment, uint headerLength)
    {
        uint mss = 536;
        uint offset = 20;
        while (offset < headerLength)
        {
            uint optionKind = segment[offset];
            if (optionKind == 0) break;
            if (optionKind == 1) { offset++; continue; }
            if (offset + 1 >= headerLength) break;

            uint optionLength = segment[offset + 1];
            if (optionLength < 2 || offset + optionLength > headerLength) break;
            if (optionKind == 2 && optionLength == 4) mss = NetworkEncoding.ReadUInt16(segment + offset + 2);
            offset += optionLength;
        }

        if (mss > DefaultMss) mss = DefaultMss;
        if (mss < 88) mss = 88;
        return mss;
    }

    private void PassiveOpen(
        NetworkStackServer* server,
        Socket* listener,
        IPv4Address sourceIp,
        uint sourcePort,
        uint sequence,
        uint window,
        byte* segment,
        uint headerLength,
        ulong nowMs)
    {
        uint listenerId = (uint)(listener - Sockets) + 1;
        uint waitingCount = 0;
        for (int index = 0; index < NetworkStackServer.MaxSockets; index++)
        {
            Socket* existing = Sockets + index;
            if (existing->IsInUse && existing->ParentListenerId == listenerId && !existing->IsAccepted) waitingCount++;
        }

        if (waitingCount >= listener->Backlog) return; // drop the SYN; the peer will retry

        Socket* child = AllocateSocket(SocketKind.Tcp, listener->Owner);
        if (child == null) return;

        child->State = TcpState.SynRcvd;
        child->ParentListenerId = listenerId;
        child->LocalPort = listener->LocalPort;
        child->RemoteIp = sourceIp;
        child->RemotePort = sourcePort;
        child->InitialReceiveSeq = sequence;
        child->ReceiveNext = sequence + 1;
        child->InitialSendSeq = NewInitialSequence(nowMs);
        child->SendUnacked = child->InitialSendSeq;
        child->SendNext = child->InitialSendSeq + 1;
        child->SendMax = child->SendNext;
        child->SendWindow = window;
        child->MaxSegmentSize = ParseMss(segment, headerLength);
        InitCongestion(child);
        child->RetransmitTimeout = 1000;
        child->RetransmitDeadlineMs = nowMs + child->RetransmitTimeout;
        Emit(server, child, child->InitialSendSeq, TcpFlags.Syn | TcpFlags.Ack, 0, 0);
    }

    public void HandleSegment(NetworkStackServer* server, IPv4Address sourceIp, IPv4Address destinationIp, byte* segment, uint length, ulong nowMs)
    {
        if (length < 20) return;
        if (NetworkEncoding.ChecksumFinish(NetworkEncoding.ChecksumPartial(segment, length, NetworkEncoding.PseudoHeaderSum(sourceIp, destinationIp, 6, length))) != 0) return;

        uint sourcePort = NetworkEncoding.ReadUInt16(segment);
        uint destinationPort = NetworkEncoding.ReadUInt16(segment + 2);
        uint sequence = NetworkEncoding.ReadUInt32(segment + 4);
        uint acknowledgement = NetworkEncoding.ReadUInt32(segment + 8);
        uint headerLength = (uint)(segment[12] >> 4) * 4;
        var flags = (TcpFlags)segment[13];
        uint window = NetworkEncoding.ReadUInt16(segment + 14);
        if (headerLength < 20 || headerLength > length) return;

        byte* data = segment + headerLength;
        uint dataLength = length - headerLength;

        Socket* socket = FindConnection(destinationPort, sourceIp, sourcePort);
        if (socket == null)
        {
            Socket* listener = FindListener(destinationPort);
            if (listener != null && (flags & TcpFlags.Syn) != 0 && (flags & (TcpFlags.Ack | TcpFlags.Rst)) == 0)
            {
                PassiveOpen(server, listener, sourceIp, sourcePort, sequence, window, segment, headerLength, nowMs);
                return;
            }

            if ((flags & TcpFlags.Rst) == 0) SendRstFor(server, sourceIp, sourcePort, destinationPort, sequence, acknowledgement, flags, dataLength);
            return;
        }

        // ---- SYN_SENT
        if (socket->State == TcpState.SynSent)
        {
            if ((flags & TcpFlags.Ack) != 0 && acknowledgement != socket->SendNext)
            {
                if ((flags & TcpFlags.Rst) == 0) SendRstFor(server, sourceIp, sourcePort, destinationPort, sequence, acknowledgement, flags, dataLength);
                return;
            }

            if ((flags & TcpFlags.Rst) != 0)
            {
                if ((flags & TcpFlags.Ack) != 0) Abort(socket, KernelResult.Closed);
                return;
            }

            if ((flags & TcpFlags.Syn) != 0 && (flags & TcpFlags.Ack) != 0)
            {
                socket->InitialReceiveSeq = sequence;
                socket->ReceiveNext = sequence + 1;
                socket->SendUnacked = acknowledgement;
                socket->SendWindow = window;
                socket->MaxSegmentSize = ParseMss(segment, headerLength);
                InitCongestion(socket);
                socket->State = TcpState.Established;
                socket->RetransmitDeadlineMs = 0;
                socket->Retries = 0;
                socket->ShouldAcknowledgeNow = true;
                FlushOutput(server, socket, nowMs);
            }

            return;
        }

        // ---- synchronized states
        if ((flags & TcpFlags.Rst) != 0)
        {
            if (SeqGe(sequence, socket->ReceiveNext) && SeqLt(sequence, socket->ReceiveNext + socket->ReceiveWindow + 1))
            {
                Abort(socket, KernelResult.Closed);
            }
            return;
        }

        if ((flags & TcpFlags.Syn) != 0)
        {
            if (socket->State == TcpState.SynRcvd) Emit(server, socket, socket->InitialSendSeq, TcpFlags.Syn | TcpFlags.Ack, 0, 0);
            else { socket->ShouldAcknowledgeNow = true; FlushOutput(server, socket, nowMs); }
            return;
        }

        if ((flags & TcpFlags.Ack) == 0) return;

        if (socket->State == TcpState.SynRcvd)
        {
            if (acknowledgement != socket->SendNext)
            {
                SendRstFor(server, sourceIp, sourcePort, destinationPort, sequence, acknowledgement, flags, dataLength);
                return;
            }

            socket->SendUnacked = acknowledgement;
            socket->SendWindow = window;
            socket->State = TcpState.Established;
            socket->RetransmitDeadlineMs = 0;
            socket->Retries = 0;
            socket->CongestionWindow = 4 * socket->MaxSegmentSize;
        }

        // ---- ACK processing
        bool finAcknowledged = false;

        if (SeqGt(acknowledgement, socket->SendMax))
        {
            socket->ShouldAcknowledgeNow = true;
            FlushOutput(server, socket, nowMs);
            return;
        }

        if (SeqGe(acknowledgement, socket->SendUnacked))
        {
            uint newlyAcknowledged = acknowledgement - socket->SendUnacked;
            if (newlyAcknowledged != 0)
            {
                if (socket->HasQueuedFin && !socket->IsFinAcknowledged && SeqGt(acknowledgement, socket->SendUnacked + socket->SendCount))
                {
                    finAcknowledged = true;
                    socket->IsFinAcknowledged = true;
                }

                uint dataAcked = newlyAcknowledged < socket->SendCount ? newlyAcknowledged : socket->SendCount;
                socket->SendHead = (socket->SendHead + dataAcked) & SendMask;
                socket->SendCount -= dataAcked;
                socket->SendUnacked = acknowledgement;
                if (SeqLt(socket->SendNext, acknowledgement)) socket->SendNext = acknowledgement;
                socket->DuplicateAcks = 0;
                socket->Retries = 0;

                if (socket->IsRttActive && SeqGe(acknowledgement, socket->RttSeq))
                {
                    uint sample = (uint)(nowMs - socket->RttStartMs);
                    if (sample == 0) sample = 1;
                    if (socket->SmoothedRtt == 0)
                    {
                        socket->SmoothedRtt = sample;
                        socket->RttVariance = sample / 2;
                    }
                    else
                    {
                        uint diff = sample > socket->SmoothedRtt ? sample - socket->SmoothedRtt : socket->SmoothedRtt - sample;
                        socket->RttVariance = (3 * socket->RttVariance + diff) / 4;
                        socket->SmoothedRtt = (7 * socket->SmoothedRtt + sample) / 8;
                    }

                    uint rto = socket->SmoothedRtt + 4 * socket->RttVariance;
                    socket->RetransmitTimeout = rto < 200 ? 200 : (rto > 8000 ? 8000 : rto);
                    socket->IsRttActive = false;
                }

                if (socket->CongestionWindow < socket->SlowStartThreshold)
                {
                    socket->CongestionWindow += dataAcked < socket->MaxSegmentSize ? dataAcked : socket->MaxSegmentSize;
                }
                else if (socket->CongestionWindow != 0)
                {
                    uint increment = socket->MaxSegmentSize * socket->MaxSegmentSize / socket->CongestionWindow;
                    socket->CongestionWindow += increment == 0 ? 1 : increment;
                }

                socket->RetransmitDeadlineMs = socket->SendUnacked == socket->SendNext ? 0 : nowMs + socket->RetransmitTimeout;
            }
            else if (dataLength == 0 && (flags & TcpFlags.Fin) == 0 && socket->SendNext != socket->SendUnacked && window == socket->SendWindow)
            {
                if (++socket->DuplicateAcks == 3)
                {
                    uint flight = socket->SendNext - socket->SendUnacked;
                    uint halfFlight = flight / 2;
                    socket->SlowStartThreshold = halfFlight > 2 * socket->MaxSegmentSize ? halfFlight : 2 * socket->MaxSegmentSize;
                    socket->CongestionWindow = socket->SlowStartThreshold;
                    socket->IsRttActive = false;
                    socket->SendNext = socket->SendUnacked;
                    FlushOutput(server, socket, nowMs);
                }
            }

            socket->SendWindow = window;
        }

        if (finAcknowledged)
        {
            if (socket->State == TcpState.FinWait1)
            {
                socket->State = TcpState.FinWait2;
                if (socket->IsOrphan && socket->TimeoutAtMs == 0) socket->TimeoutAtMs = nowMs + 30000;
            }
            else if (socket->State == TcpState.Closing)
            {
                EnterTimeWait(socket, nowMs);
            }
            else if (socket->State == TcpState.LastAck)
            {
                EnterClosed(socket);
                return;
            }
        }

        // ---- data and FIN
        bool canReceive = socket->State == TcpState.Established || socket->State == TcpState.FinWait1 || socket->State == TcpState.FinWait2;
        bool hasFin = (flags & TcpFlags.Fin) != 0;
        uint segmentSeq = sequence;

        if (SeqLt(segmentSeq, socket->ReceiveNext))
        {
            uint skip = socket->ReceiveNext - segmentSeq;
            if (skip < dataLength)
            {
                data += skip;
                dataLength -= skip;
                segmentSeq = socket->ReceiveNext;
            }
            else
            {
                bool finIsNew = hasFin && (segmentSeq + dataLength) == socket->ReceiveNext;
                dataLength = 0;
                segmentSeq = socket->ReceiveNext;
                if (!finIsNew) { hasFin = false; socket->ShouldAcknowledgeNow = true; }
            }
        }

        if (segmentSeq != socket->ReceiveNext)
        {
            socket->ShouldAcknowledgeNow = true; // out of order: duplicate ACK, the peer retransmits
            FlushOutput(server, socket, nowMs);
            return;
        }

        if (dataLength != 0)
        {
            if (!canReceive)
            {
                socket->ShouldAcknowledgeNow = true;
                hasFin = false;
            }
            else if (socket->IsOrphan)
            {
                socket->ReceiveNext += dataLength;
                socket->ShouldAcknowledgeNow = true;
            }
            else
            {
                uint space = ReceiveBufferSize - socket->ReceiveCount;
                uint bytesToCopy = dataLength < space ? dataLength : space;
                for (uint index = 0; index < bytesToCopy; index++)
                {
                    socket->ReceiveBuffer[(socket->ReceiveHead + socket->ReceiveCount + index) & ReceiveMask] = data[index];
                }

                socket->ReceiveCount += bytesToCopy;
                socket->ReceiveNext += bytesToCopy;
                socket->ShouldAcknowledgeNow = true;
                if (bytesToCopy < dataLength) hasFin = false;
            }
        }

        if (hasFin && canReceive)
        {
            socket->ReceiveNext++;
            socket->HasReceivedFin = true;
            socket->ShouldAcknowledgeNow = true;

            if (socket->State == TcpState.Established) socket->State = TcpState.CloseWait;
            else if (socket->State == TcpState.FinWait1) socket->State = TcpState.Closing;
            else if (socket->State == TcpState.FinWait2) EnterTimeWait(socket, nowMs);
        }

        FlushOutput(server, socket, nowMs);
    }
}
