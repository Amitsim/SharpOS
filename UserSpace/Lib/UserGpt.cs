// GUID Partition Table (GPT) parser running over a BlockClient disk slice.

using SharpKernel.Abi;

namespace UserSpace;

public static unsafe class UserGpt
{
    public static int LookupEntry(int diskChannel, uint slotIndex, out ulong firstLba, out ulong lastLba)
    {
        firstLba = 0;
        lastLba = 0;

        int rc = BlockClient.Open(diskChannel, out BlockClient client);
        if (rc < 0) return rc;

        rc = client.RegisterBuffer(8, BlockClient.DefaultBufferVa);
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

        byte* header = client->BufferVa;
        if (*(ulong*)header != 0x5452415020494645UL) // "EFI PART"
        {
            return (int)KernelStatus.Invalid;
        }

        ulong entryLba = *(ulong*)(header + 72);
        uint entryCount = *(uint*)(header + 80);
        uint entrySize = *(uint*)(header + 84);

        if (entryCount == 0 || entryCount > 1024 || entrySize < 128 || entrySize > 512 || (entrySize & 7) != 0)
        {
            return (int)KernelStatus.Invalid;
        }

        if (slotIndex >= entryCount)
        {
            return (int)KernelStatus.NotFound;
        }

        ulong byteOffset = entryLba * lbs + (ulong)slotIndex * entrySize;
        ulong block = byteOffset / lbs;
        uint intraBlockOffset = (uint)(byteOffset % lbs);
        uint blocksToRead = (intraBlockOffset + entrySize + lbs - 1) / lbs;

        if (block >= client->BlockCount)
        {
            return (int)KernelStatus.Invalid;
        }

        rc = client->Read(block, blocksToRead, byteOffset: 0);
        if (rc != 0) return rc;

        byte* entry = client->BufferVa + intraBlockOffset;
        bool isUsed = false;
        for (int i = 0; i < 16; i++)
        {
            if (entry[i] != 0) { isUsed = true; break; }
        }

        if (!isUsed)
        {
            return (int)KernelStatus.NotFound;
        }

        firstLba = *(ulong*)(entry + 32);
        lastLba = *(ulong*)(entry + 40);

        if (lastLba < firstLba || lastLba >= client->BlockCount)
        {
            return (int)KernelStatus.Invalid;
        }

        return 0;
    }
}
