// netstack DHCP client and DNS resolver.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

internal enum DhcpState : uint
{
    Idle = 0,
    Selecting = 1,
    Requesting = 2,
    Bound = 3,
    Renewing = 4,
}

[StructLayout(LayoutKind.Sequential)]
internal struct DnsCacheEntry
{
    public uint Hash;
    public IPv4Address Ip;
    public ulong ExpiresMs;
}

internal unsafe struct DhcpClient
{
    public DhcpState State;
    private uint _transactionId;
    private uint _retries;
    private IPv4Address _offeredIp;
    private IPv4Address _serverIp;
    private ulong _deadlineMs;     // retransmit deadline (Selecting/Requesting/Renewing)
    private ulong _renewAtMs;      // T1
    private ulong _expireAtMs;     // lease end

    public void Start(NetworkStackServer* server, ulong nowMs)
    {
        server->LocalIp = IPv4Address.None;
        server->Netmask = IPv4Address.None;
        server->Gateway = IPv4Address.None;
        server->DnsServer = IPv4Address.None;
        _transactionId = (uint)nowMs ^ (uint)server->MacAddress ^ 0x5A5A0000u;
        _retries = 0;
        State = DhcpState.Selecting;
        SendMessage(server, 1, IPv4Address.None, IPv4Address.None, IPv4Address.None);
        _deadlineMs = nowMs + 2000;
    }

    private void SendMessage(
        NetworkStackServer* server,
        uint messageType,
        IPv4Address requestedIp,
        IPv4Address serverId,
        IPv4Address clientIp)
    {
        byte* dhcpPayload = server->TransmitFrame + 42;
        MemoryOperations.Zero(dhcpPayload, 300);

        dhcpPayload[0] = 1;   // BOOTREQUEST
        dhcpPayload[1] = 1;   // Ethernet
        dhcpPayload[2] = 6;
        NetworkEncoding.WriteUInt32(dhcpPayload + 4, _transactionId);
        NetworkEncoding.WriteUInt16(dhcpPayload + 10, 0x8000); // ask for a broadcast reply
        NetworkEncoding.WriteUInt32(dhcpPayload + 12, clientIp.RawValue);
        NetworkEncoding.WriteMac(dhcpPayload + 28, server->MacAddress);
        dhcpPayload[236] = 99; dhcpPayload[237] = 130; dhcpPayload[238] = 83; dhcpPayload[239] = 99;

        byte* options = dhcpPayload + 240;
        *options++ = 53; *options++ = 1; *options++ = (byte)messageType;
        if (!requestedIp.IsNone) { *options++ = 50; *options++ = 4; NetworkEncoding.WriteUInt32(options, requestedIp.RawValue); options += 4; }
        if (!serverId.IsNone) { *options++ = 54; *options++ = 4; NetworkEncoding.WriteUInt32(options, serverId.RawValue); options += 4; }
        *options++ = 55; *options++ = 5; *options++ = 1; *options++ = 3; *options++ = 6; *options++ = 51; *options++ = 58;
        *options++ = 255;

        uint length = (uint)(options - dhcpPayload);
        if (length < 300) length = 300;
        server->SendUdpData(IPv4Address.Broadcast, 68, 67, length);
    }

    public void HandlePacket(NetworkStackServer* server, byte* dhcpPayload, uint length, ulong nowMs)
    {
        if (length < 241 || dhcpPayload[0] != 2) return;
        if (NetworkEncoding.ReadUInt32(dhcpPayload + 4) != _transactionId) return;
        if (NetworkEncoding.ReadMac(dhcpPayload + 28) != server->MacAddress) return;
        if (dhcpPayload[236] != 99 || dhcpPayload[237] != 130 || dhcpPayload[238] != 83 || dhcpPayload[239] != 99) return;

        uint messageType = 0, mask = 0, router = 0, dns = 0, dhcpServer = 0, leaseSeconds = 0, renewSeconds = 0;

        uint offset = 240;
        while (offset < length)
        {
            uint code = dhcpPayload[offset];
            if (code == 255) break;
            if (code == 0) { offset++; continue; }
            if (offset + 1 >= length) break;

            uint optionLength = dhcpPayload[offset + 1];
            if (offset + 2 + optionLength > length) break;
            byte* optionValue = dhcpPayload + offset + 2;

            if (code == 53 && optionLength >= 1) messageType = optionValue[0];
            else if (code == 1 && optionLength >= 4) mask = NetworkEncoding.ReadUInt32(optionValue);
            else if (code == 3 && optionLength >= 4) router = NetworkEncoding.ReadUInt32(optionValue);
            else if (code == 6 && optionLength >= 4) dns = NetworkEncoding.ReadUInt32(optionValue);
            else if (code == 54 && optionLength >= 4) dhcpServer = NetworkEncoding.ReadUInt32(optionValue);
            else if (code == 51 && optionLength >= 4) leaseSeconds = NetworkEncoding.ReadUInt32(optionValue);
            else if (code == 58 && optionLength >= 4) renewSeconds = NetworkEncoding.ReadUInt32(optionValue);

            offset += 2 + optionLength;
        }

        var assignedIp = new IPv4Address(NetworkEncoding.ReadUInt32(dhcpPayload + 16));

        if (messageType == 2 && State == DhcpState.Selecting)
        {
            _offeredIp = assignedIp;
            _serverIp = new IPv4Address(dhcpServer);
            State = DhcpState.Requesting;
            _retries = 0;
            SendMessage(server, 3, assignedIp, _serverIp, IPv4Address.None);
            _deadlineMs = nowMs + 2000;
        }
        else if (messageType == 5 && (State == DhcpState.Requesting || State == DhcpState.Renewing))
        {
            bool changed = server->LocalIp.RawValue != assignedIp.RawValue;
            server->LocalIp = assignedIp;
            server->Netmask = new IPv4Address(mask != 0 ? mask : 0xFFFFFF00u);
            server->Gateway = new IPv4Address(router);
            server->DnsServer = new IPv4Address(dns);

            ulong leaseMs = leaseSeconds == 0 ? 3_600_000UL : (leaseSeconds == 0xFFFFFFFFu ? 0xFFFFFFFFUL * 1000 : (ulong)leaseSeconds * 1000);
            ulong renewMs = renewSeconds != 0 ? (ulong)renewSeconds * 1000 : leaseMs / 2;
            _renewAtMs = nowMs + renewMs;
            _expireAtMs = nowMs + leaseMs;
            State = DhcpState.Bound;

            if (changed)
            {
                Syscall.Print("netstack: dhcp ");
                server->LocalIp.Print();
                Syscall.Print("/");
                server->Netmask.Print();
                Syscall.Print(" gw ");
                server->Gateway.Print();
                Syscall.Print(" dns ");
                server->DnsServer.Print();
                Syscall.Print("\n");
            }
        }
        else if (messageType == 6)
        {
            server->LocalIp = IPv4Address.None;
            State = DhcpState.Idle;
            _deadlineMs = nowMs + 1000; // restart discovery shortly
        }
    }

    public void Tick(NetworkStackServer* server, ulong nowMs)
    {
        if (State == DhcpState.Idle)
        {
            if (_deadlineMs != 0 && nowMs >= _deadlineMs) Start(server, nowMs);
            return;
        }

        if (State == DhcpState.Bound)
        {
            if (nowMs >= _renewAtMs)
            {
                State = DhcpState.Renewing;
                _retries = 0;
                SendMessage(server, 3, server->LocalIp, _serverIp, server->LocalIp);
                _deadlineMs = nowMs + 5000;
            }
            return;
        }

        if (State == DhcpState.Renewing && nowMs >= _expireAtMs)
        {
            Start(server, nowMs);
            return;
        }

        if (nowMs < _deadlineMs) return;

        _retries++;
        ulong backoff = 2000UL << (int)(_retries < 3 ? _retries : 3);

        if (State == DhcpState.Selecting)
        {
            SendMessage(server, 1, IPv4Address.None, IPv4Address.None, IPv4Address.None);
        }
        else if (State == DhcpState.Requesting)
        {
            if (_retries > 3) { Start(server, nowMs); return; }
            SendMessage(server, 3, _offeredIp, _serverIp, IPv4Address.None);
        }
        else
        {
            SendMessage(server, 3, server->LocalIp, _serverIp, server->LocalIp);
            backoff = 5000;
        }

        _deadlineMs = nowMs + backoff;
    }

    public readonly ulong NextDeadline() => State == DhcpState.Bound ? _renewAtMs : _deadlineMs;
}

internal unsafe struct DnsResolver
{
    public const uint LocalPort = 5300;
    public const int CacheCapacity = 4;

    public DnsCacheEntry* Cache;
    private uint _nextQueryId;
    private int _cacheNext;

    public void Initialize(DnsCacheEntry* cache)
    {
        Cache = cache;
        _nextQueryId = 0;
        _cacheNext = 0;
    }

    public uint GenerateId(ulong nowMs)
    {
        _nextQueryId = _nextQueryId * 1103515245u + 12345u + (uint)nowMs;
        return (_nextQueryId >> 8) & 0xFFFF;
    }

    private static uint HashName(byte* name, uint length)
    {
        uint hash = 2166136261u;
        for (uint index = 0; index < length; index++)
        {
            uint ch = name[index];
            if (ch >= 'A' && ch <= 'Z') ch += 32;
            hash = (hash ^ ch) * 16777619u;
        }
        return hash | 1;
    }

    public readonly bool TryLookupCache(byte* name, uint length, ulong nowMs, out IPv4Address address)
    {
        uint hash = HashName(name, length);
        for (int index = 0; index < CacheCapacity; index++)
        {
            if (Cache[index].Hash == hash && nowMs < Cache[index].ExpiresMs)
            {
                address = Cache[index].Ip;
                return true;
            }
        }

        address = IPv4Address.None;
        return false;
    }

    public void StoreCache(byte* name, uint length, IPv4Address ip, uint ttlSeconds, ulong nowMs)
    {
        if (ttlSeconds > 300) ttlSeconds = 300;
        if (ttlSeconds < 5) ttlSeconds = 5;

        DnsCacheEntry* entry = Cache + _cacheNext;
        _cacheNext = (_cacheNext + 1) % CacheCapacity;
        entry->Hash = HashName(name, length);
        entry->Ip = ip;
        entry->ExpiresMs = nowMs + (ulong)ttlSeconds * 1000;
    }

    public bool SendQuery(NetworkStackServer* server, ClientSession* session)
    {
        if (server->DnsServer.IsNone || server->LocalIp.IsNone) return false;

        byte* dnsPacket = server->TransmitFrame + 42;
        NetworkEncoding.WriteUInt16(dnsPacket, session->PendingKey);
        NetworkEncoding.WriteUInt16(dnsPacket + 2, 0x0100); // recursion desired
        NetworkEncoding.WriteUInt16(dnsPacket + 4, 1);
        NetworkEncoding.WriteUInt16(dnsPacket + 6, 0);
        NetworkEncoding.WriteUInt16(dnsPacket + 8, 0);
        NetworkEncoding.WriteUInt16(dnsPacket + 10, 0);

        byte* name = session->Buffer + session->PendingOffset;
        uint length = session->PendingLength;
        if (length > 0 && name[length - 1] == (byte)'.') length--;
        if (length == 0) return false;

        uint position = 12;
        uint labelStart = position++;
        uint labelLength = 0;
        for (uint index = 0; index < length; index++)
        {
            byte ch = name[index];
            if (ch == (byte)'.')
            {
                if (labelLength == 0) return false;
                dnsPacket[labelStart] = (byte)labelLength;
                labelStart = position++;
                labelLength = 0;
            }
            else
            {
                if (labelLength >= 63) return false;
                dnsPacket[position++] = ch;
                labelLength++;
            }
        }

        if (labelLength == 0) return false;
        dnsPacket[labelStart] = (byte)labelLength;
        dnsPacket[position++] = 0;
        NetworkEncoding.WriteUInt16(dnsPacket + position, 1);      // QTYPE A
        NetworkEncoding.WriteUInt16(dnsPacket + position + 2, 1);  // QCLASS IN
        position += 4;

        return server->SendUdpData(server->DnsServer, LocalPort, 53, position) == KernelResult.Ok;
    }

    private static uint SkipDnsName(byte* dnsPacket, uint length, uint position)
    {
        while (position < length)
        {
            uint labelByte = dnsPacket[position];
            if (labelByte == 0) return position + 1;
            if ((labelByte & 0xC0) == 0xC0) return position + 2;
            position += labelByte + 1;
        }
        return 0xFFFFFFFFu;
    }

    public void HandleResponse(NetworkStackServer* server, byte* dnsPacket, uint length, ulong nowMs)
    {
        if (length < 12) return;

        uint queryId = NetworkEncoding.ReadUInt16(dnsPacket);
        uint flags = NetworkEncoding.ReadUInt16(dnsPacket + 2);
        if ((flags & 0x8000) == 0) return;

        ClientSession* waitingSession = null;
        int waitingClientIndex = -1;
        for (int clientIndex = 0; clientIndex < NetworkStackServer.MaxClients; clientIndex++)
        {
            ClientSession* session = server->Clients + clientIndex;
            if (session->State == ClientSessionState.Active &&
                session->PendingOperation == SocketOperation.Resolve &&
                session->PendingKey == queryId)
            {
                waitingSession = session;
                waitingClientIndex = clientIndex;
                break;
            }
        }

        if (waitingSession == null) return;

        if ((flags & 15) != 0)
        {
            server->CompletePending(waitingClientIndex, waitingSession, KernelResult.NotFound);
            return;
        }

        uint questionCount = NetworkEncoding.ReadUInt16(dnsPacket + 4);
        uint answerCount = NetworkEncoding.ReadUInt16(dnsPacket + 6);
        uint position = 12;

        for (uint questionIndex = 0; questionIndex < questionCount; questionIndex++)
        {
            position = SkipDnsName(dnsPacket, length, position);
            if (position > length) return;
            position += 4;
        }

        for (uint answerIndex = 0; answerIndex < answerCount; answerIndex++)
        {
            position = SkipDnsName(dnsPacket, length, position);
            if (position == 0xFFFFFFFFu || position + 10 > length) break;

            uint recordType = NetworkEncoding.ReadUInt16(dnsPacket + position);
            uint recordClass = NetworkEncoding.ReadUInt16(dnsPacket + position + 2);
            uint ttlSeconds = NetworkEncoding.ReadUInt32(dnsPacket + position + 4);
            uint dataLength = NetworkEncoding.ReadUInt16(dnsPacket + position + 8);
            position += 10;
            if (position + dataLength > length) break;

            if (recordType == 1 && recordClass == 1 && dataLength == 4)
            {
                var ip = new IPv4Address(NetworkEncoding.ReadUInt32(dnsPacket + position));
                StoreCache(waitingSession->Buffer + waitingSession->PendingOffset, waitingSession->PendingLength, ip, ttlSeconds, nowMs);
                server->CompletePending(waitingClientIndex, waitingSession, KernelResult.Ok, ip.RawValue);
                return;
            }

            position += dataLength;
        }

        server->CompletePending(waitingClientIndex, waitingSession, KernelResult.NotFound);
    }
}
