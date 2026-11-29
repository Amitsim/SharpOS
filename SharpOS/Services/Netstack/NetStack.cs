// netstack: userspace TCP/IP stack. Slot 0 = netd client channel, slot 1 = master channel (held by init).
//
//   NetCore.cs  Ethernet, ARP (cache + pending queue), IPv4, ICMP
//   NetUdp.cs   UDP, DHCP client, DNS resolver
//   NetTcp.cs   TCP (state machine, retransmit, congestion window, fast retransmit)
//   NetStack.cs this file: state, main loop, socket service for applications
//
// Applications call SockClient (Library/SockClient.cs). Each client has one in-flight request; blocking requests are
// parked in the client session and answered when they complete (see TryComplete). IPs are host-order numbers
// (a.b.c.d = a << 24 | b << 16 | c << 8 | d). Time is Deadline.CurrentTicks * 10 (10 ms resolution).

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct ClientSession
{
    public int Slot;
    public uint State;          // 0 free, 1 live, 2 closing
    public int BufferHandle;
    public uint Pages;
    public byte* Buffer;

    public uint PendOp;         // 0 = nothing pending
    public uint PendTag;
    public uint PendSock;
    public uint PendOffset;
    public uint PendLength;
    public uint PendAux;        // ping key / DNS query id
    public uint PendAttempt;
    public uint PendIp;
    public ulong PendDeadline;  // absolute ms, 0 = none
    public ulong PendNextTry;   // absolute ms of next DNS retransmit
    public ulong PendStart;
}

internal static unsafe partial class Program
{
    private const int NicChannelSlot = 0;
    private const int MasterSlot = 1;
    private const int MaxClients = 8;
    private const int MaxSockets = 16;
    private const int ArpEntries = 8;
    private const int ArpQueueLength = 4;
    private const int DnsCacheEntries = 4;

    private const ulong StateVa = MemoryLayout.MapRangeStart + (1UL << 35);
    private const ulong ClientBufferBaseVa = MemoryLayout.MapRangeStart + (1UL << 38);
    private const uint StatePages = 80;
    private const uint NicBufferPages = 32;

    private const int ErrInvalid = (int)KernelResult.Invalid;
    private const int ErrBusy = (int)KernelResult.Busy;
    private const int ErrFull = (int)KernelResult.Full;
    private const int ErrClosed = (int)KernelResult.Closed;
    private const int ErrRange = (int)KernelResult.OutOfRange;
    private const int ErrNotFound = (int)KernelResult.NotFound;
    private const int ErrTimeout = (int)KernelResult.Timeout;
    private const int ErrNoNetwork = (int)KernelResult.Unsupported;
    private const int ErrBadSocket = (int)KernelResult.BadObject;
    private const int ErrWrongType = (int)KernelResult.WrongType;
    private const int ErrInUse = (int)KernelResult.AlreadyExists;
    private const int ErrTooBig = (int)KernelResult.TooBig;

    private static NetClient s_nic;
    private static int s_timer = -1;
    private static bool s_previousLinkUp;

    private static byte* s_tx;                 // frame under construction
    private static byte* s_sockBuffers;
    private static ClientSession* s_clients;
    private static Socket* s_sockets;
    private static ArpEntry* s_arp;
    private static PendingPacket* s_arpQueue;
    private static DnsCacheEntry* s_dnsCache;

    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("netstack: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static ulong NowMs() => Deadline.CurrentTicks * 10;

    private static void Soonest(ref ulong best, ulong candidate)
    {
        if (candidate != 0 && (best == 0 || candidate < best)) best = candidate;
    }

    // ------------------------------------------------------------ Replies

    private static int SendReply(int ci, uint op, uint tag, int status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0, int attachedHandle = -1)
    {
        if (s_clients[ci].State != 1) return ErrClosed;

        var reply = new SockReply { Tag = tag, Status = status, Arg0 = a0, Arg1 = a1, Arg2 = a2 };
        int rc = Syscall.SendChannel(
            s_clients[ci].Slot,
            &reply,
            sizeof(SockReply),
            op | ChannelRPC.ReplyFlag,
            attachedHandle,
            rightsMask: 0);

        if (rc < 0) s_clients[ci].State = 2;
        return rc;
    }

    private static void CompletePending(int ci, ClientSession* c, int status, ulong a0 = 0, ulong a1 = 0, ulong a2 = 0)
    {
        uint op = c->PendOp;
        uint tag = c->PendTag;
        c->PendOp = 0;
        c->PendDeadline = 0;
        c->PendNextTry = 0;
        SendReply(ci, op, tag, status, a0, a1, a2);
    }

    private static bool IsInBuffer(ClientSession* c, uint offset, uint length) =>
        c->Buffer != null && (ulong)offset + length <= (ulong)c->Pages * 4096;

    private static Socket* GetSocket(int ci, uint id, uint kind)
    {
        if (id >= MaxSockets) return null;
        Socket* s = s_sockets + id;
        if (s->InUse == 0 || s->Owner != (uint)ci) return null;
        if (kind != 0 && s->Kind != kind) return null;
        return s;
    }

    private static ulong DeadlineFrom(ulong now, ulong timeoutMs) => timeoutMs == 0 ? 0 : now + timeoutMs;

    // ------------------------------------------------------------ Request handlers

    private static void HandleAttach(int ci, SockRequest* req, int handle)
    {
        ClientSession* c = s_clients + ci;
        uint op = (uint)SockOperation.Attach;

        if (handle < 0) { SendReply(ci, op, req->Tag, ErrInvalid); return; }
        if (c->Buffer != null)
        {
            Syscall.Close(handle);
            SendReply(ci, op, req->Tag, ErrBusy);
            return;
        }

        HandleInfoRecord info = default;
        if (Syscall.HandleInfo(handle, &info) < 0 || info.Kind != HandleKind.Memory || info.Data0 == 0 || info.Data0 > 256)
        {
            Syscall.Close(handle);
            SendReply(ci, op, req->Tag, ErrWrongType);
            return;
        }

        ulong va = ClientBufferBaseVa + (ulong)ci * (1UL << 24);
        int rc = Syscall.MapMemory(handle, va, writable: true);
        if (rc < 0)
        {
            Syscall.Close(handle);
            SendReply(ci, op, req->Tag, rc);
            return;
        }

        c->BufferHandle = handle;
        c->Buffer = (byte*)va;
        c->Pages = info.Data0;
        SendReply(ci, op, req->Tag, 0, (ulong)info.Data0 * 4096);
    }

    private static void HandleNewConnection(int ci, SockRequest* req)
    {
        uint op = (uint)SockOperation.NewConnection;

        int fresh = -1;
        for (int i = 0; i < MaxClients; i++)
        {
            if (s_clients[i].State == 0) { fresh = i; break; }
        }

        if (fresh < 0) { SendReply(ci, op, req->Tag, ErrFull); return; }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { SendReply(ci, op, req->Tag, pair); return; }

        ClientSession* n = s_clients + fresh;
        MemoryOperations.Zero(n, (ulong)sizeof(ClientSession));
        n->Slot = pair & 0xFFFF;
        n->State = 1;
        n->BufferHandle = -1;

        int clientSlot = pair >> 16;
        if (SendReply(ci, op, req->Tag, 0, 0, 0, 0, clientSlot) < 0)
        {
            Syscall.Close(clientSlot);
            Syscall.Close(n->Slot);
            n->State = 0;
        }
    }

    private static void HandleInfo(int ci, SockRequest* req)
    {
        SendReply(
            ci,
            (uint)SockOperation.Info,
            req->Tag,
            0,
            s_localIp,
            ((ulong)s_netmask << 32) | s_gateway,
            ((ulong)(s_localIp != 0 ? 1u : 0u) << 32) | s_dns);
    }

    private static void HandleSocket(int ci, SockRequest* req)
    {
        uint kind = (uint)req->Arg0;
        if (kind != KindUdp && kind != KindTcp) { SendReply(ci, (uint)SockOperation.Socket, req->Tag, ErrInvalid); return; }

        Socket* s = AllocSocket(kind, (uint)ci);
        if (s == null) { SendReply(ci, (uint)SockOperation.Socket, req->Tag, ErrFull); return; }

        SendReply(ci, (uint)SockOperation.Socket, req->Tag, (int)(s - s_sockets));
    }

    private static void HandleBind(int ci, SockRequest* req)
    {
        uint op = (uint)SockOperation.Bind;
        Socket* s = GetSocket(ci, req->Sock, 0);
        if (s == null) { SendReply(ci, op, req->Tag, ErrBadSocket); return; }
        if (s->LocalPort != 0) { SendReply(ci, op, req->Tag, ErrBusy); return; }

        uint port = (uint)req->Arg0;
        if (port > 65535) { SendReply(ci, op, req->Tag, ErrRange); return; }

        if (port == 0)
        {
            port = AllocPort(s->Kind);
            if (port == 0) { SendReply(ci, op, req->Tag, ErrFull); return; }
        }
        else if (PortInUse(s->Kind, port))
        {
            SendReply(ci, op, req->Tag, ErrInUse);
            return;
        }

        s->LocalPort = port;
        SendReply(ci, op, req->Tag, 0, port);
    }

    private static void HandleConnect(int ci, ClientSession* c, SockRequest* req, ulong now)
    {
        uint op = (uint)SockOperation.Connect;
        Socket* s = GetSocket(ci, req->Sock, 0);
        if (s == null) { SendReply(ci, op, req->Tag, ErrBadSocket); return; }

        uint ip = (uint)req->Arg0;
        uint port = (uint)req->Arg1;
        if (port == 0 || port > 65535 || ip == 0) { SendReply(ci, op, req->Tag, ErrInvalid); return; }

        if (s->Kind == KindUdp)
        {
            if (s->LocalPort == 0) s->LocalPort = AllocPort(KindUdp);
            s->RemoteIp = ip;
            s->RemotePort = port;
            SendReply(ci, op, req->Tag, 0);
            return;
        }

        if (s_localIp == 0) { SendReply(ci, op, req->Tag, ErrNoNetwork); return; }
        if (s->State != TcpClosed || s->Error != 0) { SendReply(ci, op, req->Tag, ErrBusy); return; }

        if (s->LocalPort == 0)
        {
            s->LocalPort = AllocPort(KindTcp);
            if (s->LocalPort == 0) { SendReply(ci, op, req->Tag, ErrFull); return; }
        }

        TcpConnect(s, ip, port, now);

        c->PendOp = op;
        c->PendTag = req->Tag;
        c->PendSock = req->Sock;
        c->PendDeadline = DeadlineFrom(now, req->Arg2);
        TryComplete(ci, c, now);
    }

    private static void HandleListen(int ci, SockRequest* req)
    {
        uint op = (uint)SockOperation.Listen;
        Socket* s = GetSocket(ci, req->Sock, KindTcp);
        if (s == null) { SendReply(ci, op, req->Tag, ErrBadSocket); return; }
        if (s->State != TcpClosed || s->LocalPort == 0) { SendReply(ci, op, req->Tag, ErrInvalid); return; }

        uint backlog = (uint)req->Arg0;
        if (backlog == 0) backlog = 1;
        if (backlog > 4) backlog = 4;

        s->State = TcpListen;
        s->Backlog = backlog;
        SendReply(ci, op, req->Tag, 0);
    }

    private static void HandleAccept(int ci, ClientSession* c, SockRequest* req, ulong now)
    {
        uint op = (uint)SockOperation.Accept;
        Socket* s = GetSocket(ci, req->Sock, KindTcp);
        if (s == null || s->State != TcpListen) { SendReply(ci, op, req->Tag, ErrBadSocket); return; }

        c->PendOp = op;
        c->PendTag = req->Tag;
        c->PendSock = req->Sock;
        c->PendDeadline = DeadlineFrom(now, req->Arg2);
        TryComplete(ci, c, now);
    }

    private static void HandleSend(int ci, ClientSession* c, SockRequest* req, ulong now)
    {
        uint op = (uint)SockOperation.Send;
        Socket* s = GetSocket(ci, req->Sock, 0);
        if (s == null) { SendReply(ci, op, req->Tag, ErrBadSocket); return; }
        if (!IsInBuffer(c, req->BufferOffset, req->Length)) { SendReply(ci, op, req->Tag, ErrRange); return; }

        if (s->Kind == KindUdp)
        {
            uint ip = req->Arg0 != 0 ? (uint)req->Arg0 : s->RemoteIp;
            uint port = req->Arg0 != 0 ? (uint)req->Arg1 : s->RemotePort;
            if (ip == 0 || port == 0 || port > 65535) { SendReply(ci, op, req->Tag, ErrInvalid); return; }
            if (s_localIp == 0) { SendReply(ci, op, req->Tag, ErrNoNetwork); return; }
            if (req->Length > 1472) { SendReply(ci, op, req->Tag, ErrTooBig); return; }

            if (s->LocalPort == 0) s->LocalPort = AllocPort(KindUdp);
            MemoryOperations.Copy(s_tx + 42, c->Buffer + req->BufferOffset, req->Length);
            int rc = SendUdpData(ip, s->LocalPort, port, req->Length);
            SendReply(ci, op, req->Tag, rc < 0 ? rc : (int)req->Length);
            return;
        }

        c->PendOp = op;
        c->PendTag = req->Tag;
        c->PendSock = req->Sock;
        c->PendOffset = req->BufferOffset;
        c->PendLength = req->Length;
        c->PendDeadline = 0;
        TryComplete(ci, c, now);
    }

    private static void HandleRecv(int ci, ClientSession* c, SockRequest* req, ulong now)
    {
        uint op = (uint)SockOperation.Recv;
        Socket* s = GetSocket(ci, req->Sock, 0);
        if (s == null) { SendReply(ci, op, req->Tag, ErrBadSocket); return; }
        if (!IsInBuffer(c, req->BufferOffset, req->Length) || req->Length == 0) { SendReply(ci, op, req->Tag, ErrRange); return; }
        if (s->Kind == KindTcp && s->State == TcpListen) { SendReply(ci, op, req->Tag, ErrInvalid); return; }
        if (s->Kind == KindUdp && s->LocalPort == 0) { SendReply(ci, op, req->Tag, ErrInvalid); return; }

        c->PendOp = op;
        c->PendTag = req->Tag;
        c->PendSock = req->Sock;
        c->PendOffset = req->BufferOffset;
        c->PendLength = req->Length;
        c->PendDeadline = DeadlineFrom(now, req->Arg2);
        TryComplete(ci, c, now);
    }

    private static void HandleClose(int ci, SockRequest* req, ulong now)
    {
        Socket* s = GetSocket(ci, req->Sock, 0);
        if (s == null) { SendReply(ci, (uint)SockOperation.Close, req->Tag, ErrBadSocket); return; }

        CloseSocket(s, now);
        SendReply(ci, (uint)SockOperation.Close, req->Tag, 0);
    }

    private static void HandleResolve(int ci, ClientSession* c, SockRequest* req, ulong now)
    {
        uint op = (uint)SockOperation.Resolve;
        if (!IsInBuffer(c, req->BufferOffset, req->Length) || req->Length == 0 || req->Length > 253)
        {
            SendReply(ci, op, req->Tag, ErrRange);
            return;
        }

        byte* name = c->Buffer + req->BufferOffset;
        if (TryParseIp(name, req->Length, out uint literal))
        {
            SendReply(ci, op, req->Tag, 0, literal);
            return;
        }

        if (DnsCacheLookup(name, req->Length, now, out uint cached))
        {
            SendReply(ci, op, req->Tag, 0, cached);
            return;
        }

        if (s_localIp == 0 || s_dns == 0) { SendReply(ci, op, req->Tag, ErrNoNetwork); return; }

        c->PendOp = op;
        c->PendTag = req->Tag;
        c->PendOffset = req->BufferOffset;
        c->PendLength = req->Length;
        c->PendAux = NextDnsId();
        c->PendAttempt = 0;
        c->PendNextTry = 0;
        c->PendStart = now;
        c->PendDeadline = DeadlineFrom(now, req->Arg2 != 0 ? req->Arg2 : 8000);
        TryComplete(ci, c, now);
    }

    private static void HandlePing(int ci, ClientSession* c, SockRequest* req, ulong now)
    {
        uint op = (uint)SockOperation.Ping;
        uint ip = (uint)req->Arg0;
        uint payload = req->Length == 0 ? 32 : req->Length;
        if (ip == 0 || payload > 1400) { SendReply(ci, op, req->Tag, ErrInvalid); return; }
        if (s_localIp == 0) { SendReply(ci, op, req->Tag, ErrNoNetwork); return; }

        uint id = 0x4000u + (uint)ci;
        uint seq = (uint)req->Arg1 & 0xFFFF;
        int rc = SendEchoRequest(ip, id, seq, payload);
        if (rc < 0) { SendReply(ci, op, req->Tag, rc); return; }

        c->PendOp = op;
        c->PendTag = req->Tag;
        c->PendAux = (id << 16) | seq;
        c->PendIp = ip;
        c->PendStart = now;
        c->PendDeadline = now + (req->Arg2 != 0 ? req->Arg2 : 4000);
    }

    private static void Dispatch(int ci, in ChannelMessageRecord record)
    {
        uint op = record.Type;
        int handle = record.HandleSlot;
        ulong now = NowMs();

        fixed (byte* dataPtr = record.Data)
        {
            var req = (SockRequest*)dataPtr;

            if (record.Length < (uint)sizeof(SockRequest))
            {
                SendReply(ci, op, record.Length >= 4 ? req->Tag : 0, ErrInvalid);
                if (handle >= 0) Syscall.Close(handle);
                return;
            }

            if (op == (uint)SockOperation.Attach)
            {
                HandleAttach(ci, req, handle);
                return;
            }

            if (handle >= 0) Syscall.Close(handle);

            ClientSession* c = s_clients + ci;
            if (c->PendOp != 0)
            {
                SendReply(ci, op, req->Tag, ErrBusy); // one request in flight per connection
                return;
            }

            if (op == (uint)SockOperation.Info) HandleInfo(ci, req);
            else if (op == (uint)SockOperation.NewConnection) HandleNewConnection(ci, req);
            else if (op == (uint)SockOperation.Socket) HandleSocket(ci, req);
            else if (op == (uint)SockOperation.Bind) HandleBind(ci, req);
            else if (op == (uint)SockOperation.Connect) HandleConnect(ci, c, req, now);
            else if (op == (uint)SockOperation.Listen) HandleListen(ci, req);
            else if (op == (uint)SockOperation.Accept) HandleAccept(ci, c, req, now);
            else if (op == (uint)SockOperation.Send) HandleSend(ci, c, req, now);
            else if (op == (uint)SockOperation.Recv) HandleRecv(ci, c, req, now);
            else if (op == (uint)SockOperation.Close) HandleClose(ci, req, now);
            else if (op == (uint)SockOperation.Resolve) HandleResolve(ci, c, req, now);
            else if (op == (uint)SockOperation.Ping) HandlePing(ci, c, req, now);
            else SendReply(ci, op, req->Tag, ErrInvalid);
        }
    }

    // ------------------------------------------------------------ Pending (blocking) requests

    /// <summary>Tries to finish the parked request of client <paramref name="ci"/>. Returns true when it was answered.</summary>
    private static bool TryComplete(int ci, ClientSession* c, ulong now)
    {
        uint op = c->PendOp;
        if (op == 0) return true;

        if (op == (uint)SockOperation.Connect)
        {
            Socket* s = s_sockets + c->PendSock;
            if (s->State >= TcpEstablished) { CompletePending(ci, c, 0); return true; }
            if (s->State == TcpClosed)
            {
                CompletePending(ci, c, s->Error != 0 ? s->Error : ErrClosed);
                return true;
            }

            if (c->PendDeadline != 0 && now >= c->PendDeadline)
            {
                TcpAbort(s, ErrTimeout, now);
                CompletePending(ci, c, ErrTimeout);
                return true;
            }

            return false;
        }

        if (op == (uint)SockOperation.Accept)
        {
            Socket* l = s_sockets + c->PendSock;
            Socket* child = AcceptReady(l);
            if (child != null)
            {
                CompletePending(ci, c, (int)(child - s_sockets), child->RemoteIp, child->RemotePort);
                return true;
            }
        }
        else if (op == (uint)SockOperation.Send)
        {
            Socket* s = s_sockets + c->PendSock;
            if (s->State != TcpEstablished && s->State != TcpCloseWait)
            {
                CompletePending(ci, c, s->Error != 0 ? s->Error : ErrClosed);
                return true;
            }

            if (SndBufSize - s->SndCount != 0 && c->PendLength != 0)
            {
                uint n = TcpWrite(s, c->Buffer + c->PendOffset, c->PendLength, now);
                CompletePending(ci, c, (int)n);
                return true;
            }

            if (c->PendLength == 0) { CompletePending(ci, c, 0); return true; }
        }
        else if (op == (uint)SockOperation.Recv)
        {
            Socket* s = s_sockets + c->PendSock;
            if (s->Kind == KindUdp)
            {
                if (s->UdpCount != 0)
                {
                    byte* b = s->RcvBuf + (s->UdpHead & 3) * 2048;
                    uint ip = *(uint*)b;
                    uint port = *(ushort*)(b + 4);
                    uint dlen = *(ushort*)(b + 6);
                    uint n = dlen < c->PendLength ? dlen : c->PendLength;
                    MemoryOperations.Copy(c->Buffer + c->PendOffset, b + 8, n);
                    s->UdpHead = (s->UdpHead + 1) & 3;
                    s->UdpCount--;
                    CompletePending(ci, c, (int)n, ip, port);
                    return true;
                }
            }
            else
            {
                if (s->RcvCount != 0)
                {
                    uint n = TcpRead(s, c->Buffer + c->PendOffset, c->PendLength);
                    CompletePending(ci, c, (int)n);
                    return true;
                }

                if (s->FinRecv != 0 || s->State == TcpClosed)
                {
                    CompletePending(ci, c, s->Error != 0 ? s->Error : 0);
                    return true;
                }
            }
        }
        else if (op == (uint)SockOperation.Resolve)
        {
            if (c->PendNextTry == 0 || now >= c->PendNextTry)
            {
                if (c->PendAttempt >= 3)
                {
                    CompletePending(ci, c, ErrTimeout);
                    return true;
                }

                c->PendAttempt++;
                if (!SendDnsQuery(c))
                {
                    CompletePending(ci, c, ErrInvalid);
                    return true;
                }

                c->PendNextTry = now + 1500;
            }
        }

        if (c->PendDeadline != 0 && now >= c->PendDeadline)
        {
            CompletePending(ci, c, ErrTimeout);
            return true;
        }

        return false;
    }

    private static void PollPending(ulong now)
    {
        for (int ci = 0; ci < MaxClients; ci++)
        {
            ClientSession* c = s_clients + ci;
            if (c->State == 1 && c->PendOp != 0) TryComplete(ci, c, now);
        }
    }

    private static void CompleteClientRequest(uint op, uint key, uint peer, int status, ulong a0, ulong a1)
    {
        for (int ci = 0; ci < MaxClients; ci++)
        {
            ClientSession* c = s_clients + ci;
            if (c->State != 1 || c->PendOp != op || c->PendAux != key) continue;
            if (op == (uint)SockOperation.Ping && c->PendIp != peer) continue;

            CompletePending(ci, c, status, a0, a1);
            return;
        }
    }

    private static void CleanupClient(int ci, ulong now)
    {
        ClientSession* c = s_clients + ci;

        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse != 0 && s->Owner == (uint)ci) CloseSocket(s, now);
        }

        if (c->BufferHandle >= 0) Syscall.Close(c->BufferHandle);
        Syscall.Close(c->Slot);
        MemoryOperations.Zero(c, (ulong)sizeof(ClientSession));
    }

    // ------------------------------------------------------------ Initialization & main loop

    private static void InitState(byte* b)
    {
        if ((ulong)sizeof(Socket) * MaxSockets > 0x1000 ||
            (ulong)sizeof(ClientSession) * MaxClients > 0x400 ||
            (ulong)sizeof(PendingPacket) * ArpQueueLength > 0x1000 * 2)
        {
            Fail("state layout", -1);
        }

        s_sockets = (Socket*)b;                              // 0x0000
        s_clients = (ClientSession*)(b + 0x1000);            // 0x1000
        s_arp = (ArpEntry*)(b + 0x1400);                     // 0x1400
        s_dnsCache = (DnsCacheEntry*)(b + 0x1600);           // 0x1600
        s_arpQueue = (PendingPacket*)(b + 0x2000);           // 0x2000
        s_tx = b + 0x4000;                                   // 0x4000 (2 KiB)
        s_sockBuffers = b + 0x8000;                          // 0x8000: 16 sockets * 16 KiB
    }

    private static void PumpNic()
    {
        for (int budget = 0; budget < 64; budget++)
        {
            int r = s_nic.TryReceive(out uint slot, out uint length);
            if (r < 0)
            {
                Syscall.Print("netstack: lost netd, exit\n");
                Syscall.Exit(1);
            }

            if (r == 0) break;

            HandleFrame(s_nic.RxBuffer(slot), length);
            s_nic.Release(slot);
        }
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.HandleCount < 2)
        {
            Fail("requires netd channel in slot 0 and master channel in slot 1", -1);
        }

        int memHandle = Syscall.CreateMemory(StatePages, contiguous: false);
        if (memHandle < 0) Fail("MemoryCreate server state", memHandle);

        int rc = Syscall.MapMemory(memHandle, StateVa, writable: true);
        if (rc < 0) Fail("MemoryMap server state", rc);

        InitState((byte*)StateVa);

        rc = NetClient.Open(NicChannelSlot, out s_nic);
        if (rc < 0) Fail("NetClient.Open", rc);

        // A restarted netstack can race the old owner's teardown inside netd: retry while netd says Busy.
        rc = (int)KernelResult.Busy;
        for (int attempt = 0; attempt < 40 && rc == (int)KernelResult.Busy; attempt++)
        {
            rc = s_nic.Attach(NicBufferPages);
            if (rc == (int)KernelResult.Busy) Syscall.Sleep(50);
        }

        if (rc < 0) Fail("NetClient.Attach", rc);

        s_timer = Syscall.CreateTimer();
        if (s_timer < 0) Fail("CreateTimer", s_timer);

        for (int i = 0; i < 6; i++) s_mac |= (ulong)s_nic.Mac[i] << (8 * (5 - i));

        s_clients[0].Slot = MasterSlot;
        s_clients[0].State = 1;
        s_clients[0].BufferHandle = -1;

        Syscall.Print("netstack: up, ");
        Syscall.Print(s_nic.LinkUp ? "link up\n" : "link down\n");

        s_previousLinkUp = s_nic.LinkUp;
        StartDhcp(NowMs());

        ChannelMessageRecord record = default;
        while (true)
        {
            PumpNic();

            if (s_nic.LinkUp && !s_previousLinkUp) StartDhcp(NowMs());
            s_previousLinkUp = s_nic.LinkUp;

            for (int ci = 0; ci < MaxClients; ci++)
            {
                ClientSession* c = s_clients + ci;
                while (c->State == 1)
                {
                    int r = Syscall.ReceiveChannel(c->Slot, &record);
                    if (r == 1)
                    {
                        Dispatch(ci, in record);
                        continue;
                    }

                    if (r == (int)KernelResult.Closed) c->State = 2;
                    break;
                }
            }

            ulong now = NowMs();
            RunTimers(now);
            PollPending(now);

            int live = 0;
            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State == 2) CleanupClient(ci, now);
                if (s_clients[ci].State != 0) live++;
            }

            if (live == 0) break;

            s_nic.FlushReleases();

            now = NowMs();
            ulong next = NextDeadline();
            ulong wait = next == 0 ? 0 : (next > now ? next - now : 1);
            Syscall.SetTimer(s_timer, wait);

            ulong mask = (1UL << s_timer) | (1UL << s_nic.EventChannel);
            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State == 1) mask |= 1UL << s_clients[ci].Slot;
            }

            Syscall.WaitAny(mask);
        }

        Syscall.Print("netstack: no clients remaining, exit\n");
        Syscall.Exit(0);
    }

    private static void RunTimers(ulong now)
    {
        DhcpTick(now);
        ArpTick(now);

        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse != 0 && s->Kind == KindTcp) TcpTimer(s, now);
        }
    }

    private static ulong NextDeadline()
    {
        ulong best = 0;
        Soonest(ref best, DhcpDeadline());

        for (int ci = 0; ci < MaxClients; ci++)
        {
            ClientSession* c = s_clients + ci;
            if (c->State != 1 || c->PendOp == 0) continue;
            Soonest(ref best, c->PendDeadline);
            Soonest(ref best, c->PendNextTry);
        }

        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse == 0 || s->Kind != KindTcp) continue;
            Soonest(ref best, s->RtxDeadline);
            Soonest(ref best, s->TimeoutAt);
        }

        return best;
    }
}
