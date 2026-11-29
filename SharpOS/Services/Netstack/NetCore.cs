// netstack core: big-endian encoding, checksums, and ARP (cache + pending queue).

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS.Netstack;

internal enum ArpEntryState : uint
{
    Free = 0,
    Resolved = 1,
}

[StructLayout(LayoutKind.Sequential)]
internal struct ArpEntry
{
    public IPv4Address Ip;
    public ArpEntryState State;
    public ulong Mac;       // 48-bit, first byte in bits 47..40
    public ulong ExpiresMs;
}

/// <summary>A fully built Ethernet frame waiting for ARP resolution of its next hop.</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PendingPacket
{
    public IPv4Address NextHop;
    public uint Length;     // 0 = free
    public ulong ExpiresMs;
    public fixed byte Data[1536];
}

internal static unsafe class NetworkEncoding
{
    public static uint ReadUInt16(byte* buffer) => ((uint)buffer[0] << 8) | buffer[1];
    public static uint ReadUInt32(byte* buffer) => ((uint)buffer[0] << 24) | ((uint)buffer[1] << 16) | ((uint)buffer[2] << 8) | buffer[3];

    public static void WriteUInt16(byte* buffer, uint value)
    {
        buffer[0] = (byte)(value >> 8);
        buffer[1] = (byte)value;
    }

    public static void WriteUInt32(byte* buffer, uint value)
    {
        buffer[0] = (byte)(value >> 24);
        buffer[1] = (byte)(value >> 16);
        buffer[2] = (byte)(value >> 8);
        buffer[3] = (byte)value;
    }

    public static ulong ReadMac(byte* buffer) =>
        ((ulong)buffer[0] << 40) | ((ulong)buffer[1] << 32) | ((ulong)buffer[2] << 24) |
        ((ulong)buffer[3] << 16) | ((ulong)buffer[4] << 8) | buffer[5];

    public static void WriteMac(byte* buffer, ulong mac)
    {
        buffer[0] = (byte)(mac >> 40);
        buffer[1] = (byte)(mac >> 32);
        buffer[2] = (byte)(mac >> 24);
        buffer[3] = (byte)(mac >> 16);
        buffer[4] = (byte)(mac >> 8);
        buffer[5] = (byte)mac;
    }

    public static uint ChecksumPartial(byte* data, uint length, uint sum)
    {
        uint index = 0;
        for (; index + 1 < length; index += 2) sum += ((uint)data[index] << 8) | data[index + 1];
        if (index < length) sum += (uint)data[index] << 8;
        return sum;
    }

    public static uint ChecksumFinish(uint sum)
    {
        while ((sum >> 16) != 0) sum = (sum & 0xFFFF) + (sum >> 16);
        return ~sum & 0xFFFF;
    }

    public static uint PseudoHeaderSum(IPv4Address source, IPv4Address destination, uint protocol, uint length) =>
        (source.RawValue >> 16) + (source.RawValue & 0xFFFF) +
        (destination.RawValue >> 16) + (destination.RawValue & 0xFFFF) +
        protocol + length;
}

internal unsafe struct ArpTable
{
    public const int EntryCount = 8;
    public const int QueueCapacity = 4;

    public ArpEntry* Entries;
    public PendingPacket* PendingQueue;
    private int _queueNext;

    public void Initialize(ArpEntry* entries, PendingPacket* pendingQueue)
    {
        Entries = entries;
        PendingQueue = pendingQueue;
        _queueNext = 0;
    }

    public readonly bool Lookup(IPv4Address ip, ulong nowMs, out ulong mac)
    {
        for (int index = 0; index < EntryCount; index++)
        {
            ArpEntry* entry = Entries + index;
            if (entry->State == ArpEntryState.Resolved && entry->Ip.RawValue == ip.RawValue && nowMs < entry->ExpiresMs)
            {
                mac = entry->Mac;
                return true;
            }
        }

        mac = 0;
        return false;
    }

    public void Learn(IPv4Address ip, ulong mac, ulong nowMs)
    {
        ArpEntry* slot = null;
        for (int index = 0; index < EntryCount && slot == null; index++)
        {
            if (Entries[index].State == ArpEntryState.Resolved && Entries[index].Ip.RawValue == ip.RawValue) slot = Entries + index;
        }

        for (int index = 0; index < EntryCount && slot == null; index++)
        {
            if (Entries[index].State == ArpEntryState.Free) slot = Entries + index;
        }

        if (slot == null)
        {
            slot = Entries;
            for (int index = 1; index < EntryCount; index++)
            {
                if (Entries[index].ExpiresMs < slot->ExpiresMs) slot = Entries + index;
            }
        }

        slot->Ip = ip;
        slot->Mac = mac;
        slot->State = ArpEntryState.Resolved;
        slot->ExpiresMs = nowMs + 300_000;
    }

    public void SendArp(NetworkStackServer* server, uint operation, ulong targetMac, IPv4Address targetIp)
    {
        byte* frame = server->TransmitFrame;
        for (int index = 0; index < 60; index++) frame[index] = 0;

        NetworkEncoding.WriteMac(frame, operation == 1 ? 0xFFFFFFFFFFFFUL : targetMac);
        NetworkEncoding.WriteMac(frame + 6, server->MacAddress);
        NetworkEncoding.WriteUInt16(frame + 12, 0x0806);

        byte* arpHeader = frame + 14;
        NetworkEncoding.WriteUInt16(arpHeader, 1);
        NetworkEncoding.WriteUInt16(arpHeader + 2, 0x0800);
        arpHeader[4] = 6;
        arpHeader[5] = 4;
        NetworkEncoding.WriteUInt16(arpHeader + 6, operation);
        NetworkEncoding.WriteMac(arpHeader + 8, server->MacAddress);
        NetworkEncoding.WriteUInt32(arpHeader + 14, server->LocalIp.RawValue);
        NetworkEncoding.WriteMac(arpHeader + 18, operation == 1 ? 0UL : targetMac);
        NetworkEncoding.WriteUInt32(arpHeader + 24, targetIp.RawValue);

        server->SendRawFrame(frame, 60);
    }

    public void HandlePacket(NetworkStackServer* server, byte* frame, uint length, ulong nowMs)
    {
        if (length < 42) return;

        byte* arpHeader = frame + 14;
        if (NetworkEncoding.ReadUInt16(arpHeader) != 1 || NetworkEncoding.ReadUInt16(arpHeader + 2) != 0x0800 || arpHeader[4] != 6 || arpHeader[5] != 4) return;

        uint operation = NetworkEncoding.ReadUInt16(arpHeader + 6);
        ulong senderMac = NetworkEncoding.ReadMac(arpHeader + 8);
        var senderIp = new IPv4Address(NetworkEncoding.ReadUInt32(arpHeader + 14));
        var targetIp = new IPv4Address(NetworkEncoding.ReadUInt32(arpHeader + 24));

        if (!senderIp.IsNone)
        {
            Learn(senderIp, senderMac, nowMs);
            FlushQueue(server, senderIp, senderMac);
        }

        if (operation == 1 && !server->LocalIp.IsNone && targetIp.RawValue == server->LocalIp.RawValue)
        {
            SendArp(server, 2, senderMac, senderIp);
        }
    }

    public void QueuePacket(IPv4Address nextHop, byte* frame, uint length, ulong nowMs)
    {
        PendingPacket* slot = null;
        for (int index = 0; index < QueueCapacity; index++)
        {
            if (PendingQueue[index].Length == 0) { slot = PendingQueue + index; break; }
        }

        if (slot == null)
        {
            slot = PendingQueue + _queueNext;
            _queueNext = (_queueNext + 1) % QueueCapacity;
        }

        slot->NextHop = nextHop;
        slot->Length = length;
        slot->ExpiresMs = nowMs + 3000;
        MemoryOperations.Copy(slot->Data, frame, length);
    }

    private void FlushQueue(NetworkStackServer* server, IPv4Address ip, ulong mac)
    {
        for (int index = 0; index < QueueCapacity; index++)
        {
            PendingPacket* queuedPacket = PendingQueue + index;
            if (queuedPacket->Length == 0 || queuedPacket->NextHop.RawValue != ip.RawValue) continue;

            NetworkEncoding.WriteMac(queuedPacket->Data, mac);
            NetworkEncoding.WriteMac(queuedPacket->Data + 6, server->MacAddress);
            uint length = queuedPacket->Length;
            queuedPacket->Length = 0;
            server->SendRawFrame(queuedPacket->Data, length);
        }
    }

    public void Tick(ulong nowMs)
    {
        for (int index = 0; index < QueueCapacity; index++)
        {
            if (PendingQueue[index].Length != 0 && nowMs >= PendingQueue[index].ExpiresMs) PendingQueue[index].Length = 0;
        }
    }
}
