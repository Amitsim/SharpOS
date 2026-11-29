// netstack TCP.
//
// Implemented: full state machine (active/passive open, close from both sides, TIME_WAIT), MSS option, 16-bit
// windows (no scaling), cumulative ACKs, retransmission with RFC 6298-style RTO, slow start / congestion avoidance,
// fast retransmit after 3 duplicate ACKs (go-back-N), zero-window probing, orphaned sockets after Close.
// Not implemented: out-of-order reassembly (out-of-order segments are dropped and duplicate-ACKed), SACK, timestamps,
// window scaling, urgent data, delayed ACKs, keep-alive.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Socket
{
    public uint InUse, Kind, Owner, State;
    public uint Parent;                 // listener index + 1 for connections not yet accepted
    public uint Orphan, Accepted;
    public int Error;
    public uint LocalPort, RemotePort, RemoteIp, Backlog;

    public uint Iss, SndUna, SndNxt, SndMax, SndWnd, Irs, RcvNxt, Mss;
    public uint Cwnd, Ssthresh, DupAcks;
    public uint SndPos, SndCount, RcvPos, RcvCount;
    public uint FinQueued, FinAcked, FinRecv, AckNow, RttActive;
    public uint RttSeq, Srtt, Rttvar, Rto, Retries;
    public ulong RttStart, RtxDeadline, TimeoutAt;

    public uint UdpHead, UdpCount;
    public byte* SndBuf;
    public byte* RcvBuf;
}

internal static unsafe partial class Program
{
    private const uint KindUdp = 1, KindTcp = 2;
    private const uint NoOwner = 0xFFFFFFFFu;

    private const uint TcpClosed = 0, TcpListen = 1, TcpSynSent = 2, TcpSynRcvd = 3, TcpEstablished = 4,
                       TcpFinWait1 = 5, TcpFinWait2 = 6, TcpCloseWait = 7, TcpClosing = 8, TcpLastAck = 9, TcpTimeWait = 10;

    private const uint FlagFin = 0x01, FlagSyn = 0x02, FlagRst = 0x04, FlagPsh = 0x08, FlagAck = 0x10;

    private const uint SndBufSize = 8192, RcvBufSize = 8192, SndMask = 8191, RcvMask = 8191;
    private const uint DefaultMss = 1460;

    private static uint s_nextPort = 49152;
    private static uint s_isn = 0x1000;

    // ------------------------------------------------------------ Sequence arithmetic

    private static bool SeqLt(uint a, uint b) => unchecked((int)(a - b)) < 0;
    private static bool SeqLe(uint a, uint b) => unchecked((int)(a - b)) <= 0;
    private static bool SeqGt(uint a, uint b) => unchecked((int)(a - b)) > 0;
    private static bool SeqGe(uint a, uint b) => unchecked((int)(a - b)) >= 0;

    // ------------------------------------------------------------ Socket table

    private static Socket* AllocSocket(uint kind, uint owner)
    {
        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse != 0) continue;

            byte* buffer = s_sockBuffers + (ulong)i * 0x4000;
            MemoryOperations.Zero(s, (ulong)sizeof(Socket));
            s->InUse = 1;
            s->Kind = kind;
            s->Owner = owner;
            s->SndBuf = buffer;
            s->RcvBuf = buffer + 0x2000;
            s->Rto = 1000;
            s->Mss = 536;
            return s;
        }

        return null;
    }

    private static bool PortInUse(uint kind, uint port)
    {
        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse != 0 && s->Kind == kind && s->LocalPort == port) return true;
        }
        return false;
    }

    private static uint AllocPort(uint kind)
    {
        for (uint tries = 0; tries < 16384; tries++)
        {
            uint port = s_nextPort++;
            if (s_nextPort > 65535) s_nextPort = 49152;
            if (!PortInUse(kind, port)) return port;
        }
        return 0;
    }

    private static void FreeSocket(Socket* s)
    {
        if (s->Kind == KindTcp && s->State == TcpListen)
        {
            uint listener = (uint)(s - s_sockets) + 1;
            for (int i = 0; i < MaxSockets; i++)
            {
                Socket* c = s_sockets + i;
                if (c->InUse != 0 && c->Parent == listener && c->Accepted == 0) c->InUse = 0;
            }
        }

        s->InUse = 0;
    }

    private static uint NewIss()
    {
        s_isn += 64097 + (uint)NowMs();
        return s_isn;
    }

    private static uint RcvWindow(Socket* s)
    {
        uint w = RcvBufSize - s->RcvCount;
        return w > 65535 ? 65535 : w;
    }

    private static Socket* AcceptReady(Socket* listener)
    {
        uint id = (uint)(listener - s_sockets) + 1;
        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* c = s_sockets + i;
            if (c->InUse != 0 && c->Parent == id && c->Accepted == 0 && c->State >= TcpEstablished)
            {
                c->Accepted = 1;
                c->Parent = 0;
                return c;
            }
        }
        return null;
    }

    // ------------------------------------------------------------ Segment output

    private static int TcpSegment(uint dstIp, uint sourcePort, uint destinationPort, uint seq, uint ack, uint flags, uint window,
                                  bool mssOption, Socket* data, uint dataOffset, uint dataLength)
    {
        byte* t = s_tx + 34;
        uint header = mssOption ? 24u : 20u;

        Put16(t, sourcePort);
        Put16(t + 2, destinationPort);
        Put32(t + 4, seq);
        Put32(t + 8, ack);
        t[12] = (byte)((header / 4) << 4);
        t[13] = (byte)flags;
        Put16(t + 14, window);
        Put16(t + 16, 0);
        Put16(t + 18, 0);

        if (mssOption)
        {
            t[20] = 2;
            t[21] = 4;
            Put16(t + 22, DefaultMss);
        }

        for (uint i = 0; i < dataLength; i++)
        {
            t[header + i] = data->SndBuf[(data->SndPos + dataOffset + i) & SndMask];
        }

        uint total = header + dataLength;
        Put16(t + 16, Finish(PartialSum(t, total, PseudoSum(s_localIp, dstIp, 6, total))));
        return SendIpv4(dstIp, 6, total);
    }

    private static void TcpEmit(Socket* s, uint seq, uint flags, uint dataOffset, uint dataLength)
    {
        TcpSegment(
            s->RemoteIp, s->LocalPort, s->RemotePort,
            seq,
            (flags & FlagAck) != 0 ? s->RcvNxt : 0,
            flags,
            RcvWindow(s),
            (flags & FlagSyn) != 0,
            s, dataOffset, dataLength);
    }

    /// <summary>RFC 793 reset for a segment that matches no connection.</summary>
    private static void SendRstFor(uint remoteIp, uint remotePort, uint localPort, uint seq, uint ack, uint flags, uint dataLength)
    {
        if ((flags & FlagAck) != 0)
        {
            TcpSegment(remoteIp, localPort, remotePort, ack, 0, FlagRst, 0, false, null, 0, 0);
        }
        else
        {
            uint next = seq + dataLength + ((flags & FlagSyn) != 0 ? 1u : 0u) + ((flags & FlagFin) != 0 ? 1u : 0u);
            TcpSegment(remoteIp, localPort, remotePort, 0, next, FlagRst | FlagAck, 0, false, null, 0, 0);
        }
    }

    private static void TcpOutput(Socket* s)
    {
        ulong now = NowMs();
        uint state = s->State;

        bool canSend = state == TcpEstablished || state == TcpCloseWait || state == TcpFinWait1 ||
                       state == TcpLastAck || state == TcpClosing;

        if (canSend)
        {
            uint window = s->SndWnd < s->Cwnd ? s->SndWnd : s->Cwnd;

            while (true)
            {
                uint inFlight = s->SndNxt - s->SndUna;
                bool finSent = s->FinQueued != 0 && SeqGt(s->SndNxt, s->SndUna + s->SndCount);
                uint dataSent = finSent ? inFlight - 1 : inFlight;
                uint unsent = s->SndCount - dataSent;

                if (unsent != 0)
                {
                    if (inFlight >= window)
                    {
                        if (inFlight == 0 && s->RtxDeadline == 0) s->RtxDeadline = now + s->Rto; // persist timer
                        break;
                    }

                    uint chunk = unsent;
                    uint room = window - inFlight;
                    if (chunk > room) chunk = room;
                    if (chunk > s->Mss) chunk = s->Mss;

                    TcpEmit(s, s->SndNxt, FlagAck | (chunk == unsent ? FlagPsh : 0u), dataSent, chunk);

                    if (s->RttActive == 0)
                    {
                        s->RttActive = 1;
                        s->RttSeq = s->SndNxt + chunk;
                        s->RttStart = now;
                    }

                    s->SndNxt += chunk;
                    if (SeqGt(s->SndNxt, s->SndMax)) s->SndMax = s->SndNxt;
                    if (s->RtxDeadline == 0) s->RtxDeadline = now + s->Rto;
                    s->AckNow = 0;
                    continue;
                }

                if (s->FinQueued != 0 && s->FinAcked == 0 && !finSent)
                {
                    TcpEmit(s, s->SndNxt, FlagFin | FlagAck, 0, 0);
                    s->SndNxt++;
                    if (SeqGt(s->SndNxt, s->SndMax)) s->SndMax = s->SndNxt;
                    if (s->RtxDeadline == 0) s->RtxDeadline = now + s->Rto;
                    s->AckNow = 0;
                }

                break;
            }
        }

        if (s->AckNow != 0)
        {
            TcpEmit(s, s->SndNxt, FlagAck, 0, 0);
            s->AckNow = 0;
        }
    }

    // ------------------------------------------------------------ Open / close / abort

    private static void InitCongestion(Socket* s)
    {
        s->Cwnd = 4 * s->Mss;
        s->Ssthresh = 65535;
        s->DupAcks = 0;
        s->RttActive = 0;
    }

    private static void TcpConnect(Socket* s, uint ip, uint port, ulong now)
    {
        s->RemoteIp = ip;
        s->RemotePort = port;
        s->Iss = NewIss();
        s->SndUna = s->Iss;
        s->SndNxt = s->Iss + 1;
        s->SndMax = s->SndNxt;
        s->Mss = DefaultMss;
        s->SndWnd = 1;
        InitCongestion(s);
        s->State = TcpSynSent;
        s->Rto = 1000;
        s->Retries = 0;
        s->RtxDeadline = now + s->Rto;
        TcpEmit(s, s->Iss, FlagSyn, 0, 0);
    }

    private static void TcpEnterClosed(Socket* s)
    {
        s->State = TcpClosed;
        s->RtxDeadline = 0;
        s->TimeoutAt = 0;
        if (s->Orphan != 0 || (s->Parent != 0 && s->Accepted == 0)) FreeSocket(s);
    }

    private static void TcpEnterTimeWait(Socket* s, ulong now)
    {
        s->State = TcpTimeWait;
        s->RtxDeadline = 0;
        s->TimeoutAt = now + 4000;
    }

    private static void TcpAbort(Socket* s, int error, ulong now)
    {
        s->Error = error;
        TcpEnterClosed(s);
    }

    /// <summary>Application close. Data already written is still delivered; the connection finishes in the background.</summary>
    private static void CloseSocket(Socket* s, ulong now)
    {
        if (s->Kind == KindUdp)
        {
            FreeSocket(s);
            return;
        }

        uint state = s->State;
        if (state == TcpClosed || state == TcpListen || state == TcpSynSent || state == TcpSynRcvd)
        {
            FreeSocket(s);
            return;
        }

        s->Orphan = 1;
        s->Owner = NoOwner;
        s->RcvCount = 0;

        if (state == TcpEstablished || state == TcpCloseWait)
        {
            s->FinQueued = 1;
            s->State = state == TcpEstablished ? TcpFinWait1 : TcpLastAck;
            TcpOutput(s);
        }
        else if (s->TimeoutAt == 0 && state != TcpTimeWait)
        {
            s->TimeoutAt = now + 30000; // do not wait forever for a silent peer
        }
    }

    // ------------------------------------------------------------ Application data

    private static uint TcpWrite(Socket* s, byte* source, uint length, ulong now)
    {
        uint space = SndBufSize - s->SndCount;
        uint n = length < space ? length : space;
        for (uint i = 0; i < n; i++)
        {
            s->SndBuf[(s->SndPos + s->SndCount + i) & SndMask] = source[i];
        }

        s->SndCount += n;
        TcpOutput(s);
        return n;
    }

    private static uint TcpRead(Socket* s, byte* destination, uint maxLength)
    {
        uint n = maxLength < s->RcvCount ? maxLength : s->RcvCount;
        uint before = RcvWindow(s);
        for (uint i = 0; i < n; i++)
        {
            destination[i] = s->RcvBuf[(s->RcvPos + i) & RcvMask];
        }

        s->RcvPos = (s->RcvPos + n) & RcvMask;
        s->RcvCount -= n;

        if (before < s->Mss && RcvWindow(s) >= s->Mss && s->State >= TcpEstablished && s->State != TcpClosed)
        {
            s->AckNow = 1; // window update
            TcpOutput(s);
        }

        return n;
    }

    // ------------------------------------------------------------ Timers

    private static void TcpTimer(Socket* s, ulong now)
    {
        if (s->TimeoutAt != 0 && now >= s->TimeoutAt)
        {
            s->TimeoutAt = 0;
            if (s->State == TcpTimeWait || s->Orphan != 0)
            {
                TcpEnterClosed(s);
                return;
            }
        }

        if (s->RtxDeadline == 0 || now < s->RtxDeadline) return;

        if (s->State == TcpSynSent || s->State == TcpSynRcvd)
        {
            if (++s->Retries > 5)
            {
                TcpAbort(s, ErrTimeout, now);
                return;
            }

            if (s->State == TcpSynSent) TcpEmit(s, s->Iss, FlagSyn, 0, 0);
            else TcpEmit(s, s->Iss, FlagSyn | FlagAck, 0, 0);

            if (s->Rto < 8000) s->Rto *= 2;
            s->RtxDeadline = now + s->Rto;
            return;
        }

        uint flight = s->SndNxt - s->SndUna;

        if (flight == 0 && s->SndCount != 0 && s->SndWnd == 0)
        {
            // Zero-window probe: push one byte; it either gets accepted or answered with the current window.
            TcpEmit(s, s->SndNxt, FlagAck, 0, 1);
            s->SndNxt++;
            if (SeqGt(s->SndNxt, s->SndMax)) s->SndMax = s->SndNxt;
            s->RtxDeadline = now + s->Rto;
            return;
        }

        if (++s->Retries > 8)
        {
            TcpAbort(s, ErrTimeout, now);
            return;
        }

        uint half = flight / 2;
        s->Ssthresh = half > 2 * s->Mss ? half : 2 * s->Mss;
        s->Cwnd = s->Mss;
        s->DupAcks = 0;
        s->RttActive = 0; // Karn: no samples from retransmissions
        s->SndNxt = s->SndUna;
        if (s->Rto < 8000) s->Rto *= 2;

        s->RtxDeadline = 0;
        TcpOutput(s); // go-back-N: resends from SndUna and re-arms the timer
        if (s->RtxDeadline == 0 && s->SndUna != s->SndNxt) s->RtxDeadline = now + s->Rto;
    }

    // ------------------------------------------------------------ Input

    private static Socket* FindTcp(uint localPort, uint remoteIp, uint remotePort)
    {
        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse != 0 && s->Kind == KindTcp && s->State != TcpClosed && s->State != TcpListen &&
                s->LocalPort == localPort && s->RemoteIp == remoteIp && s->RemotePort == remotePort)
            {
                return s;
            }
        }
        return null;
    }

    private static Socket* FindListener(uint localPort)
    {
        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse != 0 && s->Kind == KindTcp && s->State == TcpListen && s->LocalPort == localPort) return s;
        }
        return null;
    }

    private static uint ParseMss(byte* segment, uint headerLength)
    {
        uint mss = 536;
        uint i = 20;
        while (i < headerLength)
        {
            uint kind = segment[i];
            if (kind == 0) break;
            if (kind == 1) { i++; continue; }
            if (i + 1 >= headerLength) break;

            uint len = segment[i + 1];
            if (len < 2 || i + len > headerLength) break;
            if (kind == 2 && len == 4) mss = Get16(segment + i + 2);
            i += len;
        }

        if (mss > DefaultMss) mss = DefaultMss;
        if (mss < 88) mss = 88;
        return mss;
    }

    private static void TcpPassiveOpen(Socket* listener, uint srcIp, uint srcPort, uint seq, uint window, byte* segment, uint headerLength, ulong now)
    {
        uint id = (uint)(listener - s_sockets) + 1;
        uint waiting = 0;
        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* c = s_sockets + i;
            if (c->InUse != 0 && c->Parent == id && c->Accepted == 0) waiting++;
        }

        if (waiting >= listener->Backlog) return; // drop the SYN; the peer will retry

        Socket* child = AllocSocket(KindTcp, listener->Owner);
        if (child == null) return;

        child->State = TcpSynRcvd;
        child->Parent = id;
        child->LocalPort = listener->LocalPort;
        child->RemoteIp = srcIp;
        child->RemotePort = srcPort;
        child->Irs = seq;
        child->RcvNxt = seq + 1;
        child->Iss = NewIss();
        child->SndUna = child->Iss;
        child->SndNxt = child->Iss + 1;
        child->SndMax = child->SndNxt;
        child->SndWnd = window;
        child->Mss = ParseMss(segment, headerLength);
        InitCongestion(child);
        child->Rto = 1000;
        child->RtxDeadline = now + child->Rto;
        TcpEmit(child, child->Iss, FlagSyn | FlagAck, 0, 0);
    }

    private static void HandleTcp(uint src, uint dst, byte* p, uint length)
    {
        if (length < 20) return;
        if (Finish(PartialSum(p, length, PseudoSum(src, dst, 6, length))) != 0) return;

        uint sourcePort = Get16(p);
        uint destinationPort = Get16(p + 2);
        uint seq = Get32(p + 4);
        uint ack = Get32(p + 8);
        uint headerLength = (uint)(p[12] >> 4) * 4;
        uint flags = p[13];
        uint window = Get16(p + 14);
        if (headerLength < 20 || headerLength > length) return;

        byte* data = p + headerLength;
        uint dataLength = length - headerLength;
        ulong now = NowMs();

        Socket* s = FindTcp(destinationPort, src, sourcePort);
        if (s == null)
        {
            Socket* listener = FindListener(destinationPort);
            if (listener != null && (flags & FlagSyn) != 0 && (flags & (FlagAck | FlagRst)) == 0)
            {
                TcpPassiveOpen(listener, src, sourcePort, seq, window, p, headerLength, now);
                return;
            }

            if ((flags & FlagRst) == 0) SendRstFor(src, sourcePort, destinationPort, seq, ack, flags, dataLength);
            return;
        }

        // ---- SYN_SENT
        if (s->State == TcpSynSent)
        {
            if ((flags & FlagAck) != 0 && ack != s->SndNxt)
            {
                if ((flags & FlagRst) == 0) SendRstFor(src, sourcePort, destinationPort, seq, ack, flags, dataLength);
                return;
            }

            if ((flags & FlagRst) != 0)
            {
                if ((flags & FlagAck) != 0) TcpAbort(s, ErrClosed, now);
                return;
            }

            if ((flags & FlagSyn) != 0 && (flags & FlagAck) != 0)
            {
                s->Irs = seq;
                s->RcvNxt = seq + 1;
                s->SndUna = ack;
                s->SndWnd = window;
                s->Mss = ParseMss(p, headerLength);
                InitCongestion(s);
                s->State = TcpEstablished;
                s->RtxDeadline = 0;
                s->Retries = 0;
                s->AckNow = 1;
                TcpOutput(s);
            }

            return;
        }

        // ---- synchronized states
        if ((flags & FlagRst) != 0)
        {
            if (SeqGe(seq, s->RcvNxt) && SeqLt(seq, s->RcvNxt + RcvWindow(s) + 1)) TcpAbort(s, ErrClosed, now);
            return;
        }

        if ((flags & FlagSyn) != 0)
        {
            if (s->State == TcpSynRcvd) TcpEmit(s, s->Iss, FlagSyn | FlagAck, 0, 0);
            else { s->AckNow = 1; TcpOutput(s); }
            return;
        }

        if ((flags & FlagAck) == 0) return;

        if (s->State == TcpSynRcvd)
        {
            if (ack != s->SndNxt)
            {
                SendRstFor(src, sourcePort, destinationPort, seq, ack, flags, dataLength);
                return;
            }

            s->SndUna = ack;
            s->SndWnd = window;
            s->State = TcpEstablished;
            s->RtxDeadline = 0;
            s->Retries = 0;
            s->Cwnd = 4 * s->Mss;
        }

        // ---- ACK processing
        bool finAcked = false;

        if (SeqGt(ack, s->SndMax))
        {
            s->AckNow = 1;
            TcpOutput(s);
            return;
        }

        if (SeqGe(ack, s->SndUna))
        {
            uint newly = ack - s->SndUna;
            if (newly != 0)
            {
                if (s->FinQueued != 0 && s->FinAcked == 0 && SeqGt(ack, s->SndUna + s->SndCount))
                {
                    finAcked = true;
                    s->FinAcked = 1;
                }

                uint dataAcked = newly < s->SndCount ? newly : s->SndCount;
                s->SndPos = (s->SndPos + dataAcked) & SndMask;
                s->SndCount -= dataAcked;
                s->SndUna = ack;
                if (SeqLt(s->SndNxt, ack)) s->SndNxt = ack;
                s->DupAcks = 0;
                s->Retries = 0;

                if (s->RttActive != 0 && SeqGe(ack, s->RttSeq))
                {
                    uint sample = (uint)(now - s->RttStart);
                    if (sample == 0) sample = 1;
                    if (s->Srtt == 0)
                    {
                        s->Srtt = sample;
                        s->Rttvar = sample / 2;
                    }
                    else
                    {
                        uint diff = sample > s->Srtt ? sample - s->Srtt : s->Srtt - sample;
                        s->Rttvar = (3 * s->Rttvar + diff) / 4;
                        s->Srtt = (7 * s->Srtt + sample) / 8;
                    }

                    uint rto = s->Srtt + 4 * s->Rttvar;
                    s->Rto = rto < 200 ? 200 : (rto > 8000 ? 8000 : rto);
                    s->RttActive = 0;
                }

                if (s->Cwnd < s->Ssthresh)
                {
                    s->Cwnd += dataAcked < s->Mss ? dataAcked : s->Mss;
                }
                else if (s->Cwnd != 0)
                {
                    uint inc = s->Mss * s->Mss / s->Cwnd;
                    s->Cwnd += inc == 0 ? 1 : inc;
                }

                s->RtxDeadline = s->SndUna == s->SndNxt ? 0 : now + s->Rto;
            }
            else if (dataLength == 0 && (flags & FlagFin) == 0 && s->SndNxt != s->SndUna && window == s->SndWnd)
            {
                if (++s->DupAcks == 3)
                {
                    uint flight = s->SndNxt - s->SndUna;
                    uint half = flight / 2;
                    s->Ssthresh = half > 2 * s->Mss ? half : 2 * s->Mss;
                    s->Cwnd = s->Ssthresh;
                    s->RttActive = 0;
                    s->SndNxt = s->SndUna;
                    TcpOutput(s);
                }
            }

            s->SndWnd = window;
        }

        if (finAcked)
        {
            if (s->State == TcpFinWait1)
            {
                s->State = TcpFinWait2;
                if (s->Orphan != 0 && s->TimeoutAt == 0) s->TimeoutAt = now + 30000;
            }
            else if (s->State == TcpClosing)
            {
                TcpEnterTimeWait(s, now);
            }
            else if (s->State == TcpLastAck)
            {
                TcpEnterClosed(s);
                return;
            }
        }

        // ---- data and FIN
        bool canReceive = s->State == TcpEstablished || s->State == TcpFinWait1 || s->State == TcpFinWait2;
        bool fin = (flags & FlagFin) != 0;
        uint segSeq = seq;

        if (SeqLt(segSeq, s->RcvNxt))
        {
            uint skip = s->RcvNxt - segSeq;
            if (skip < dataLength)
            {
                data += skip;
                dataLength -= skip;
                segSeq = s->RcvNxt;
            }
            else
            {
                bool finIsNew = fin && (segSeq + dataLength) == s->RcvNxt;
                dataLength = 0;
                segSeq = s->RcvNxt;
                if (!finIsNew) { fin = false; s->AckNow = 1; }
            }
        }

        if (segSeq != s->RcvNxt)
        {
            s->AckNow = 1; // out of order: duplicate ACK, the peer retransmits
            TcpOutput(s);
            return;
        }

        if (dataLength != 0)
        {
            if (!canReceive)
            {
                s->AckNow = 1;
                fin = false;
            }
            else if (s->Orphan != 0)
            {
                s->RcvNxt += dataLength;
                s->AckNow = 1;
            }
            else
            {
                uint space = RcvBufSize - s->RcvCount;
                uint n = dataLength < space ? dataLength : space;
                for (uint i = 0; i < n; i++)
                {
                    s->RcvBuf[(s->RcvPos + s->RcvCount + i) & RcvMask] = data[i];
                }

                s->RcvCount += n;
                s->RcvNxt += n;
                s->AckNow = 1;
                if (n < dataLength) fin = false;
            }
        }

        if (fin && canReceive)
        {
            s->RcvNxt++;
            s->FinRecv = 1;
            s->AckNow = 1;

            if (s->State == TcpEstablished) s->State = TcpCloseWait;
            else if (s->State == TcpFinWait1) s->State = TcpClosing;
            else if (s->State == TcpFinWait2) TcpEnterTimeWait(s, now);
        }

        TcpOutput(s);
    }
}
