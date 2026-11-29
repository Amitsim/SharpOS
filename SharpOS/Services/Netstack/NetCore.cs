// netstack core: byte order helpers, checksums, Ethernet framing, ARP (cache + pending queue), IPv4 and ICMP.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

[StructLayout(LayoutKind.Sequential)]
internal struct ArpEntry
{
    public uint Ip;
    public uint State;      // 0 free, 1 resolved
    public ulong Mac;       // 48-bit, first byte in bits 47..40
    public ulong Expires;
}

/// <summary>A fully built frame waiting for ARP resolution of its next hop.</summary>
internal unsafe struct PendingPacket
{
    public uint NextHop;
    public uint Length;     // 0 = free
    public ulong Expires;
    public fixed byte Data[1536];
}

internal static unsafe partial class Program
{
    private static uint s_localIp;
    private static uint s_netmask;
    private static uint s_gateway;
    private static uint s_dns;
    private static ulong s_mac;
    private static uint s_ipId;
    private static int s_arpQueueNext;

    // ------------------------------------------------------------ Helpers

    private static uint Get16(byte* p) => ((uint)p[0] << 8) | p[1];
    private static uint Get32(byte* p) => ((uint)p[0] << 24) | ((uint)p[1] << 16) | ((uint)p[2] << 8) | p[3];

    private static void Put16(byte* p, uint v)
    {
        p[0] = (byte)(v >> 8);
        p[1] = (byte)v;
    }

    private static void Put32(byte* p, uint v)
    {
        p[0] = (byte)(v >> 24);
        p[1] = (byte)(v >> 16);
        p[2] = (byte)(v >> 8);
        p[3] = (byte)v;
    }

    private static ulong ReadMac(byte* p) =>
        ((ulong)p[0] << 40) | ((ulong)p[1] << 32) | ((ulong)p[2] << 24) | ((ulong)p[3] << 16) | ((ulong)p[4] << 8) | p[5];

    private static void WriteMac(byte* p, ulong mac)
    {
        p[0] = (byte)(mac >> 40);
        p[1] = (byte)(mac >> 32);
        p[2] = (byte)(mac >> 24);
        p[3] = (byte)(mac >> 16);
        p[4] = (byte)(mac >> 8);
        p[5] = (byte)mac;
    }

    private static uint PartialSum(byte* data, uint length, uint sum)
    {
        uint i = 0;
        for (; i + 1 < length; i += 2) sum += ((uint)data[i] << 8) | data[i + 1];
        if (i < length) sum += (uint)data[i] << 8;
        return sum;
    }

    private static uint Finish(uint sum)
    {
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return ~sum & 0xFFFF;
    }

    private static uint PseudoSum(uint src, uint dst, uint protocol, uint length) =>
        (src >> 16) + (src & 0xFFFF) + (dst >> 16) + (dst & 0xFFFF) + protocol + length;

    private static void PrintIp(uint ip)
    {
        Syscall.PrintInt64((ip >> 24) & 255); Syscall.Print(".");
        Syscall.PrintInt64((ip >> 16) & 255); Syscall.Print(".");
        Syscall.PrintInt64((ip >> 8) & 255); Syscall.Print(".");
        Syscall.PrintInt64(ip & 255);
    }

    private static bool TryParseIp(byte* text, uint length, out uint ip)
    {
        ip = 0;
        uint octets = 0, value = 0, digits = 0;
        for (uint i = 0; i <= length; i++)
        {
            byte ch = i < length ? text[i] : (byte)'.';
            if (ch >= (byte)'0' && ch <= (byte)'9')
            {
                value = value * 10 + (uint)(ch - (byte)'0');
                digits++;
                if (value > 255 || digits > 3) return false;
            }
            else if (ch == (byte)'.')
            {
                if (digits == 0) return false;
                ip = (ip << 8) | value;
                octets++;
                value = 0;
                digits = 0;
            }
            else
            {
                return false;
            }
        }

        return octets == 4;
    }

    // ------------------------------------------------------------ Frame I/O

    private static int SendRaw(byte* frame, uint length)
    {
        if (length < 60)
        {
            for (uint i = length; i < 60; i++) frame[i] = 0;
            length = 60;
        }

        return s_nic.SendFrame(frame, length);
    }

    private static void HandleFrame(byte* frame, uint length)
    {
        if (length < 14) return;

        uint type = Get16(frame + 12);
        if (type == 0x0806) HandleArp(frame, length);
        else if (type == 0x0800) HandleIpv4(frame + 14, length - 14);
    }

    // ------------------------------------------------------------ ARP

    private static bool ArpLookup(uint ip, ulong now, out ulong mac)
    {
        for (int i = 0; i < ArpEntries; i++)
        {
            ArpEntry* e = s_arp + i;
            if (e->State == 1 && e->Ip == ip && now < e->Expires)
            {
                mac = e->Mac;
                return true;
            }
        }

        mac = 0;
        return false;
    }

    private static void ArpLearn(uint ip, ulong mac, ulong now)
    {
        ArpEntry* slot = null;
        for (int i = 0; i < ArpEntries && slot == null; i++)
        {
            if (s_arp[i].State == 1 && s_arp[i].Ip == ip) slot = s_arp + i;
        }

        for (int i = 0; i < ArpEntries && slot == null; i++)
        {
            if (s_arp[i].State == 0) slot = s_arp + i;
        }

        if (slot == null)
        {
            slot = s_arp;
            for (int i = 1; i < ArpEntries; i++)
            {
                if (s_arp[i].Expires < slot->Expires) slot = s_arp + i;
            }
        }

        slot->Ip = ip;
        slot->Mac = mac;
        slot->State = 1;
        slot->Expires = now + 300_000;
    }

    private static void SendArp(uint op, ulong targetMac, uint targetIp)
    {
        byte* f = s_tx;
        for (int i = 0; i < 60; i++) f[i] = 0;

        WriteMac(f, op == 1 ? 0xFFFFFFFFFFFFUL : targetMac);
        WriteMac(f + 6, s_mac);
        Put16(f + 12, 0x0806);

        byte* a = f + 14;
        Put16(a, 1);
        Put16(a + 2, 0x0800);
        a[4] = 6;
        a[5] = 4;
        Put16(a + 6, op);
        WriteMac(a + 8, s_mac);
        Put32(a + 14, s_localIp);
        WriteMac(a + 18, op == 1 ? 0UL : targetMac);
        Put32(a + 24, targetIp);

        SendRaw(f, 60);
    }

    private static void HandleArp(byte* frame, uint length)
    {
        if (length < 42) return;

        byte* a = frame + 14;
        if (Get16(a) != 1 || Get16(a + 2) != 0x0800 || a[4] != 6 || a[5] != 4) return;

        uint op = Get16(a + 6);
        ulong senderMac = ReadMac(a + 8);
        uint senderIp = Get32(a + 14);
        uint targetIp = Get32(a + 24);

        if (senderIp != 0)
        {
            ArpLearn(senderIp, senderMac, NowMs());
            FlushArpQueue(senderIp, senderMac);
        }

        if (op == 1 && s_localIp != 0 && targetIp == s_localIp)
        {
            SendArp(2, senderMac, senderIp);
        }
    }

    private static void QueueForArp(uint nextHop, byte* frame, uint length, ulong now)
    {
        PendingPacket* slot = null;
        for (int i = 0; i < ArpQueueLength; i++)
        {
            if (s_arpQueue[i].Length == 0) { slot = s_arpQueue + i; break; }
        }

        if (slot == null)
        {
            slot = s_arpQueue + s_arpQueueNext;
            s_arpQueueNext = (s_arpQueueNext + 1) % ArpQueueLength;
        }

        slot->NextHop = nextHop;
        slot->Length = length;
        slot->Expires = now + 3000;
        MemoryOperations.Copy(slot->Data, frame, length);
    }

    private static void FlushArpQueue(uint ip, ulong mac)
    {
        for (int i = 0; i < ArpQueueLength; i++)
        {
            PendingPacket* q = s_arpQueue + i;
            if (q->Length == 0 || q->NextHop != ip) continue;

            WriteMac(q->Data, mac);
            WriteMac(q->Data + 6, s_mac);
            uint length = q->Length;
            q->Length = 0;
            SendRaw(q->Data, length);
        }
    }

    private static void ArpTick(ulong now)
    {
        for (int i = 0; i < ArpQueueLength; i++)
        {
            if (s_arpQueue[i].Length != 0 && now >= s_arpQueue[i].Expires) s_arpQueue[i].Length = 0;
        }
    }

    // ------------------------------------------------------------ IPv4 output

    private static uint NextHop(uint dst)
    {
        if (s_netmask != 0 && ((dst ^ s_localIp) & s_netmask) == 0) return dst;
        return s_gateway != 0 ? s_gateway : dst;
    }

    /// <summary>Sends an IPv4 datagram whose payload already sits at <c>s_tx + 34</c>.</summary>
    private static int SendIpv4(uint dst, uint protocol, uint payloadLength)
    {
        uint total = 20 + payloadLength;
        if (total > 1500) return ErrTooBig;

        byte* f = s_tx;
        byte* ip = f + 14;
        ip[0] = 0x45;
        ip[1] = 0;
        Put16(ip + 2, total);
        Put16(ip + 4, s_ipId++);
        Put16(ip + 6, 0x4000);
        ip[8] = 64;
        ip[9] = (byte)protocol;
        Put16(ip + 10, 0);
        Put32(ip + 12, s_localIp);
        Put32(ip + 16, dst);
        Put16(ip + 10, Finish(PartialSum(ip, 20, 0)));

        Put16(f + 12, 0x0800);
        WriteMac(f + 6, s_mac);

        bool broadcast = dst == 0xFFFFFFFFu || (s_localIp != 0 && s_netmask != 0 && dst == (s_localIp | ~s_netmask));
        if (broadcast)
        {
            WriteMac(f, 0xFFFFFFFFFFFFUL);
            return SendRaw(f, 14 + total);
        }

        ulong now = NowMs();
        uint hop = NextHop(dst);
        if (ArpLookup(hop, now, out ulong mac))
        {
            WriteMac(f, mac);
            return SendRaw(f, 14 + total);
        }

        QueueForArp(hop, f, 14 + total, now);
        SendArp(1, 0, hop);
        return 0;
    }

    // ------------------------------------------------------------ IPv4 input

    private static void HandleIpv4(byte* ip, uint length)
    {
        if (length < 20 || (ip[0] >> 4) != 4) return;

        uint ihl = (uint)(ip[0] & 15) * 4;
        if (ihl < 20 || ihl > length) return;

        uint total = Get16(ip + 2);
        if (total < ihl || total > length) return;
        if (Finish(PartialSum(ip, ihl, 0)) != 0) return;
        if ((Get16(ip + 6) & 0x3FFF) != 0) return; // fragments are not reassembled

        uint src = Get32(ip + 12);
        uint dst = Get32(ip + 16);

        bool forUs = s_localIp == 0 ||
                     dst == s_localIp ||
                     dst == 0xFFFFFFFFu ||
                     (s_netmask != 0 && dst == (s_localIp | ~s_netmask));
        if (!forUs) return;

        uint protocol = ip[9];
        byte* payload = ip + ihl;
        uint payloadLength = total - ihl;

        if (protocol == 17) HandleUdp(src, dst, payload, payloadLength);
        else if (s_localIp == 0) return;
        else if (protocol == 1) HandleIcmp(src, dst, ip[8], payload, payloadLength);
        else if (protocol == 6) HandleTcp(src, dst, payload, payloadLength);
    }

    // ------------------------------------------------------------ ICMP

    private static int SendEchoRequest(uint dst, uint id, uint sequence, uint payloadBytes)
    {
        byte* p = s_tx + 34;
        p[0] = 8;
        p[1] = 0;
        Put16(p + 2, 0);
        Put16(p + 4, id);
        Put16(p + 6, sequence);
        for (uint i = 0; i < payloadBytes; i++) p[8 + i] = (byte)(0x61 + (i % 23));
        Put16(p + 2, Finish(PartialSum(p, 8 + payloadBytes, 0)));
        return SendIpv4(dst, 1, 8 + payloadBytes);
    }

    private static void HandleIcmp(uint src, uint dst, uint ttl, byte* p, uint length)
    {
        if (length < 8 || Finish(PartialSum(p, length, 0)) != 0) return;

        if (p[0] == 8 && p[1] == 0)
        {
            if (dst != s_localIp || length > 1400) return;

            byte* r = s_tx + 34;
            MemoryOperations.Copy(r, p, length);
            r[0] = 0;
            Put16(r + 2, 0);
            Put16(r + 2, Finish(PartialSum(r, length, 0)));
            SendIpv4(src, 1, length);
        }
        else if (p[0] == 0 && p[1] == 0)
        {
            uint key = (Get16(p + 4) << 16) | Get16(p + 6);
            ulong now = NowMs();

            for (int ci = 0; ci < MaxClients; ci++)
            {
                ClientSession* c = s_clients + ci;
                if (c->State != 1 || c->PendOp != (uint)SockOperation.Ping || c->PendAux != key || c->PendIp != src) continue;

                CompletePending(ci, c, 0, now - c->PendStart, ttl);
                return;
            }
        }
    }
}
