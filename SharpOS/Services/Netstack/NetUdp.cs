// netstack UDP, DHCP client and DNS resolver.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

[StructLayout(LayoutKind.Sequential)]
internal struct DnsCacheEntry
{
    public uint Hash;
    public uint Ip;
    public ulong Expires;
}

internal static unsafe partial class Program
{
    private const uint DnsLocalPort = 5300;

    private const uint DhcpIdle = 0, DhcpSelecting = 1, DhcpRequesting = 2, DhcpBound = 3, DhcpRenewing = 4;

    private static uint s_dhcpState;
    private static uint s_dhcpXid;
    private static uint s_dhcpRetries;
    private static uint s_offeredIp;
    private static uint s_dhcpServer;
    private static ulong s_dhcpDeadline;     // retransmit deadline (Selecting/Requesting/Renewing)
    private static ulong s_dhcpRenewAt;      // T1
    private static ulong s_dhcpExpireAt;     // lease end
    private static uint s_dnsId;
    private static int s_dnsCacheNext;

    // ------------------------------------------------------------ UDP

    private static int SendUdpData(uint dst, uint sourcePort, uint destinationPort, uint dataLength)
    {
        byte* u = s_tx + 34;
        uint total = 8 + dataLength;
        Put16(u, sourcePort);
        Put16(u + 2, destinationPort);
        Put16(u + 4, total);
        Put16(u + 6, 0);

        uint checksum = Finish(PartialSum(u, total, PseudoSum(s_localIp, dst, 17, total)));
        if (checksum == 0) checksum = 0xFFFF;
        Put16(u + 6, checksum);
        return SendIpv4(dst, 17, total);
    }

    private static void HandleUdp(uint src, uint dst, byte* p, uint length)
    {
        if (length < 8) return;

        uint sourcePort = Get16(p);
        uint destinationPort = Get16(p + 2);
        uint udpLength = Get16(p + 4);
        if (udpLength < 8 || udpLength > length) return;

        if (Get16(p + 6) != 0 && Finish(PartialSum(p, udpLength, PseudoSum(src, dst, 17, udpLength))) != 0) return;

        byte* data = p + 8;
        uint dataLength = udpLength - 8;

        if (destinationPort == 68)
        {
            HandleDhcp(data, dataLength);
            return;
        }

        if (s_localIp == 0) return;

        if (destinationPort == DnsLocalPort && sourcePort == 53)
        {
            HandleDns(data, dataLength);
            return;
        }

        for (int i = 0; i < MaxSockets; i++)
        {
            Socket* s = s_sockets + i;
            if (s->InUse == 0 || s->Kind != KindUdp || s->LocalPort != destinationPort) continue;
            if (s->RemoteIp != 0 && (s->RemoteIp != src || s->RemotePort != sourcePort)) continue;

            if (s->UdpCount >= 4 || dataLength > 2040) return; // queue full: drop
            byte* slot = s->RcvBuf + ((s->UdpHead + s->UdpCount) & 3) * 2048;
            *(uint*)slot = src;
            *(ushort*)(slot + 4) = (ushort)sourcePort;
            *(ushort*)(slot + 6) = (ushort)dataLength;
            MemoryOperations.Copy(slot + 8, data, dataLength);
            s->UdpCount++;
            return;
        }
    }

    // ------------------------------------------------------------ DHCP

    private static void StartDhcp(ulong now)
    {
        s_localIp = 0;
        s_netmask = 0;
        s_gateway = 0;
        s_dns = 0;
        s_dhcpXid = (uint)now ^ (uint)s_mac ^ 0x5A5A0000u;
        s_dhcpRetries = 0;
        s_dhcpState = DhcpSelecting;
        SendDhcp(1, 0, 0, 0);
        s_dhcpDeadline = now + 2000;
    }

    private static void SendDhcp(uint messageType, uint requestedIp, uint serverId, uint clientIp)
    {
        byte* d = s_tx + 42;
        MemoryOperations.Zero(d, 300);

        d[0] = 1;   // BOOTREQUEST
        d[1] = 1;   // Ethernet
        d[2] = 6;
        Put32(d + 4, s_dhcpXid);
        Put16(d + 10, 0x8000); // ask for a broadcast reply (we have no address yet)
        Put32(d + 12, clientIp);
        WriteMac(d + 28, s_mac);
        d[236] = 99; d[237] = 130; d[238] = 83; d[239] = 99;

        byte* o = d + 240;
        *o++ = 53; *o++ = 1; *o++ = (byte)messageType;
        if (requestedIp != 0) { *o++ = 50; *o++ = 4; Put32(o, requestedIp); o += 4; }
        if (serverId != 0) { *o++ = 54; *o++ = 4; Put32(o, serverId); o += 4; }
        *o++ = 55; *o++ = 5; *o++ = 1; *o++ = 3; *o++ = 6; *o++ = 51; *o++ = 58;
        *o++ = 255;

        uint length = (uint)(o - d);
        if (length < 300) length = 300;
        SendUdpData(0xFFFFFFFFu, 68, 67, length);
    }

    private static void HandleDhcp(byte* d, uint length)
    {
        if (length < 241 || d[0] != 2) return;
        if (Get32(d + 4) != s_dhcpXid) return;
        if (ReadMac(d + 28) != s_mac) return;
        if (d[236] != 99 || d[237] != 130 || d[238] != 83 || d[239] != 99) return;

        uint messageType = 0, mask = 0, router = 0, dns = 0, server = 0, lease = 0, renew = 0;

        uint i = 240;
        while (i < length)
        {
            uint code = d[i];
            if (code == 255) break;
            if (code == 0) { i++; continue; }
            if (i + 1 >= length) break;

            uint len = d[i + 1];
            if (i + 2 + len > length) break;
            byte* v = d + i + 2;

            if (code == 53 && len >= 1) messageType = v[0];
            else if (code == 1 && len >= 4) mask = Get32(v);
            else if (code == 3 && len >= 4) router = Get32(v);
            else if (code == 6 && len >= 4) dns = Get32(v);
            else if (code == 54 && len >= 4) server = Get32(v);
            else if (code == 51 && len >= 4) lease = Get32(v);
            else if (code == 58 && len >= 4) renew = Get32(v);

            i += 2 + len;
        }

        ulong now = NowMs();
        uint yiaddr = Get32(d + 16);

        if (messageType == 2 && s_dhcpState == DhcpSelecting)
        {
            s_offeredIp = yiaddr;
            s_dhcpServer = server;
            s_dhcpState = DhcpRequesting;
            s_dhcpRetries = 0;
            SendDhcp(3, yiaddr, server, 0);
            s_dhcpDeadline = now + 2000;
        }
        else if (messageType == 5 && (s_dhcpState == DhcpRequesting || s_dhcpState == DhcpRenewing))
        {
            bool changed = s_localIp != yiaddr;
            s_localIp = yiaddr;
            s_netmask = mask != 0 ? mask : 0xFFFFFF00u;
            s_gateway = router;
            s_dns = dns;

            ulong leaseMs = lease == 0 ? 3_600_000UL : (lease == 0xFFFFFFFFu ? 0xFFFFFFFFUL * 1000 : (ulong)lease * 1000);
            ulong renewMs = renew != 0 ? (ulong)renew * 1000 : leaseMs / 2;
            s_dhcpRenewAt = now + renewMs;
            s_dhcpExpireAt = now + leaseMs;
            s_dhcpState = DhcpBound;

            if (changed)
            {
                Syscall.Print("netstack: dhcp ");
                PrintIp(s_localIp);
                Syscall.Print("/");
                PrintIp(s_netmask);
                Syscall.Print(" gw ");
                PrintIp(s_gateway);
                Syscall.Print(" dns ");
                PrintIp(s_dns);
                Syscall.Print("\n");
            }
        }
        else if (messageType == 6)
        {
            s_localIp = 0;
            s_dhcpState = DhcpIdle;
            s_dhcpDeadline = now + 1000; // restart discovery shortly
        }
    }

    private static void DhcpTick(ulong now)
    {
        if (s_dhcpState == DhcpIdle)
        {
            if (s_dhcpDeadline != 0 && now >= s_dhcpDeadline) StartDhcp(now);
            return;
        }

        if (s_dhcpState == DhcpBound)
        {
            if (now >= s_dhcpRenewAt)
            {
                s_dhcpState = DhcpRenewing;
                s_dhcpRetries = 0;
                SendDhcp(3, s_localIp, s_dhcpServer, s_localIp);
                s_dhcpDeadline = now + 5000;
            }
            return;
        }

        if (s_dhcpState == DhcpRenewing && now >= s_dhcpExpireAt)
        {
            StartDhcp(now);
            return;
        }

        if (now < s_dhcpDeadline) return;

        s_dhcpRetries++;
        ulong backoff = 2000UL << (int)(s_dhcpRetries < 3 ? s_dhcpRetries : 3);

        if (s_dhcpState == DhcpSelecting)
        {
            SendDhcp(1, 0, 0, 0);
        }
        else if (s_dhcpState == DhcpRequesting)
        {
            if (s_dhcpRetries > 3) { StartDhcp(now); return; }
            SendDhcp(3, s_offeredIp, s_dhcpServer, 0);
        }
        else
        {
            SendDhcp(3, s_localIp, s_dhcpServer, s_localIp);
            backoff = 5000;
        }

        s_dhcpDeadline = now + backoff;
    }

    private static ulong DhcpDeadline()
    {
        if (s_dhcpState == DhcpBound) return s_dhcpRenewAt;
        return s_dhcpDeadline;
    }

    // ------------------------------------------------------------ DNS

    private static uint NextDnsId()
    {
        s_dnsId = s_dnsId * 1103515245u + 12345u + (uint)NowMs();
        return (s_dnsId >> 8) & 0xFFFF;
    }

    private static uint HashName(byte* name, uint length)
    {
        uint h = 2166136261u;
        for (uint i = 0; i < length; i++)
        {
            uint c = name[i];
            if (c >= 'A' && c <= 'Z') c += 32;
            h = (h ^ c) * 16777619u;
        }
        return h | 1;
    }

    private static bool DnsCacheLookup(byte* name, uint length, ulong now, out uint ip)
    {
        uint h = HashName(name, length);
        for (int i = 0; i < DnsCacheEntries; i++)
        {
            if (s_dnsCache[i].Hash == h && now < s_dnsCache[i].Expires)
            {
                ip = s_dnsCache[i].Ip;
                return true;
            }
        }

        ip = 0;
        return false;
    }

    private static void DnsCacheStore(byte* name, uint length, uint ip, uint ttlSeconds, ulong now)
    {
        if (ttlSeconds > 300) ttlSeconds = 300;
        if (ttlSeconds < 5) ttlSeconds = 5;

        DnsCacheEntry* e = s_dnsCache + s_dnsCacheNext;
        s_dnsCacheNext = (s_dnsCacheNext + 1) % DnsCacheEntries;
        e->Hash = HashName(name, length);
        e->Ip = ip;
        e->Expires = now + (ulong)ttlSeconds * 1000;
    }

    private static bool SendDnsQuery(ClientSession* c)
    {
        if (s_dns == 0 || s_localIp == 0) return false;

        byte* q = s_tx + 42;
        Put16(q, c->PendAux);
        Put16(q + 2, 0x0100); // recursion desired
        Put16(q + 4, 1);
        Put16(q + 6, 0);
        Put16(q + 8, 0);
        Put16(q + 10, 0);

        byte* name = c->Buffer + c->PendOffset;
        uint length = c->PendLength;
        if (length > 0 && name[length - 1] == (byte)'.') length--;
        if (length == 0) return false;

        uint pos = 12;
        uint labelStart = pos++;
        uint labelLength = 0;
        for (uint i = 0; i < length; i++)
        {
            byte ch = name[i];
            if (ch == (byte)'.')
            {
                if (labelLength == 0) return false;
                q[labelStart] = (byte)labelLength;
                labelStart = pos++;
                labelLength = 0;
            }
            else
            {
                if (labelLength >= 63) return false;
                q[pos++] = ch;
                labelLength++;
            }
        }

        if (labelLength == 0) return false;
        q[labelStart] = (byte)labelLength;
        q[pos++] = 0;
        Put16(q + pos, 1);      // QTYPE A
        Put16(q + pos + 2, 1);  // QCLASS IN
        pos += 4;

        return SendUdpData(s_dns, DnsLocalPort, 53, pos) >= 0;
    }

    private static uint SkipDnsName(byte* d, uint length, uint pos)
    {
        while (pos < length)
        {
            uint b = d[pos];
            if (b == 0) return pos + 1;
            if ((b & 0xC0) == 0xC0) return pos + 2;
            pos += b + 1;
        }
        return 0xFFFFFFFFu;
    }

    private static void HandleDns(byte* d, uint length)
    {
        if (length < 12) return;

        uint id = Get16(d);
        uint flags = Get16(d + 2);
        if ((flags & 0x8000) == 0) return;

        ClientSession* waiting = null;
        int waitingIndex = -1;
        for (int ci = 0; ci < MaxClients; ci++)
        {
            ClientSession* c = s_clients + ci;
            if (c->State == 1 && c->PendOp == (uint)SockOperation.Resolve && c->PendAux == id)
            {
                waiting = c;
                waitingIndex = ci;
                break;
            }
        }

        if (waiting == null) return;

        if ((flags & 15) != 0)
        {
            CompletePending(waitingIndex, waiting, ErrNotFound);
            return;
        }

        uint questions = Get16(d + 4);
        uint answers = Get16(d + 6);
        uint pos = 12;

        for (uint q = 0; q < questions; q++)
        {
            pos = SkipDnsName(d, length, pos);
            if (pos > length) return;
            pos += 4;
        }

        for (uint a = 0; a < answers; a++)
        {
            pos = SkipDnsName(d, length, pos);
            if (pos == 0xFFFFFFFFu || pos + 10 > length) break;

            uint type = Get16(d + pos);
            uint cls = Get16(d + pos + 2);
            uint ttl = Get32(d + pos + 4);
            uint rdLength = Get16(d + pos + 8);
            pos += 10;
            if (pos + rdLength > length) break;

            if (type == 1 && cls == 1 && rdLength == 4)
            {
                uint ip = Get32(d + pos);
                ulong now = NowMs();
                DnsCacheStore(waiting->Buffer + waiting->PendOffset, waiting->PendLength, ip, ttl, now);
                CompletePending(waitingIndex, waiting, 0, ip);
                return;
            }

            pos += rdLength;
        }

        CompletePending(waitingIndex, waiting, ErrNotFound);
    }
}
