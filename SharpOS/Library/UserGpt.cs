// GUID Partition Table (GPT) parser running over a BlockClient disk slice.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace SharpOS;

[StructLayout(LayoutKind.Sequential, Pack = 4)]
public unsafe struct GptHeader
{
    public const ulong ExpectedSignature = 0x5452415020494645UL; // "EFI PART"

    public ulong Signature;
    public uint Revision;
    public uint HeaderSize;
    public uint HeaderCrc32;
    public uint Reserved;
    public ulong CurrentLba;
    public ulong BackupLba;
    public ulong FirstUsableLba;
    public ulong LastUsableLba;
    public fixed byte DiskGuid[16];
    public ulong PartitionEntryLba;
    public uint PartitionEntryCount;
    public uint PartitionEntrySize;
    public uint PartitionArrayCrc32;

    public readonly bool IsValid => Signature == ExpectedSignature;
}

[StructLayout(LayoutKind.Sequential, Size = 128)]
public unsafe struct GptPartitionEntry
{
    public fixed byte TypeGuid[16];
    public fixed byte PartitionGuid[16];
    public ulong StartingLba;
    public ulong EndingLba;
    public ulong Attributes;
    public fixed ushort Name[36];

    public readonly bool IsEmpty
    {
        get
        {
            fixed (byte* p = TypeGuid)
            {
                for (int i = 0; i < 16; i++)
                {
                    if (p[i] != 0) return false;
                }
            }
            return true;
        }
    }
}

public static unsafe class UserGpt
{
    public static int LookupEntry(int diskChannel, uint slotIndex, out ulong firstLba, out ulong lastLba)
    {
        firstLba = 0;
        lastLba = 0;

        int rc = BlockClient.Open(diskChannel, out BlockClient client);
        if (rc < 0) return rc;

        rc = client.RegisterBuffer(8);
        if (rc < 0) return rc;

        int result = ParseHeader(&client, slotIndex, out firstLba, out lastLba);
        client.UnregisterBuffer();
        return result;
    }

    private static int ParseHeader(BlockClient* client, uint slotIndex, out ulong firstLba, out ulong lastLba)
    {
        firstLba = 0;
        lastLba = 0;

        uint lbs = client->BlockSize;
        int rc = client->Read(lba: 1, count: 1, byteOffset: 0);
        if (rc != 0) return rc;

        GptHeader* header = (GptHeader*)client->BufferVa;
        if (!header->IsValid)
        {
            return (int)KernelResult.Invalid;
        }

        ulong entryLba = header->PartitionEntryLba;
        uint entryCount = header->PartitionEntryCount;
        uint entrySize = header->PartitionEntrySize;

        if (entryCount == 0 || entryCount > 1024 || entrySize < 128 || entrySize > 512 || (entrySize & 7) != 0)
        {
            return (int)KernelResult.Invalid;
        }

        if (slotIndex >= entryCount)
        {
            return (int)KernelResult.NotFound;
        }

        ulong byteOffset = entryLba * lbs + (ulong)slotIndex * entrySize;
        ulong block = byteOffset / lbs;
        uint intraBlockOffset = (uint)(byteOffset % lbs);
        uint blocksToRead = (intraBlockOffset + entrySize + lbs - 1) / lbs;

        if (block >= client->BlockCount)
        {
            return (int)KernelResult.Invalid;
        }

        rc = client->Read(block, blocksToRead, byteOffset: 0);
        if (rc != 0) return rc;

        GptPartitionEntry* entry = (GptPartitionEntry*)(client->BufferVa + intraBlockOffset);
        if (entry->IsEmpty)
        {
            return (int)KernelResult.NotFound;
        }

        firstLba = entry->StartingLba;
        lastLba = entry->EndingLba;

        if (lastLba < firstLba || lastLba >= client->BlockCount)
        {
            return (int)KernelResult.Invalid;
        }

        return 0;
    }
}
