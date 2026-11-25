// Block slice inspection tool: validates block operations, bounds checking, and sub-slice creation.

using SharpKernel.Abi;

namespace UserSpace.Blkcat;

internal static unsafe class Program
{
    private static int s_failures;

    private static void Check(string testName, bool condition)
    {
        if (!condition) s_failures++;
        Syscall.Print(condition ? "  ok   " : "  FAIL ");
        Syscall.Print(testName);
        Syscall.Print("\n");
    }

    private static void Main()
    {
        int rc = BlockClient.Open(channel: 0, out BlockClient client);
        if (rc < 0)
        {
            Syscall.Print("blkcat: open failed ");
            Syscall.PrintInt64(rc);
            Syscall.Print("\n");
            Syscall.Exit(1);
        }

        Syscall.Print("blkcat: slice of ");
        Syscall.PrintInt64((long)client.BlockCount);
        Syscall.Print(" blocks (");
        Syscall.PrintInt64(client.BlockSize);
        Syscall.Print(" bytes/block), ");
        Syscall.Print(client.IsWritable ? "read-write\n" : "read-only\n");

        rc = client.RegisterBuffer(pages: 8, BlockClient.DefaultBufferVa);
        Check("register 8-page buffer", rc == 0);
        if (rc < 0) Syscall.Exit(1);

        uint maxBufferBlocks = 8 * 4096 / client.BlockSize;
        uint count = client.BlockCount < maxBufferBlocks ? (uint)client.BlockCount : maxBufferBlocks;

        MemoryOperations.Fill(client.BufferVa, 0xEE, 8 * 4096);
        rc = client.Read(lba: 0, count, byteOffset: 0);
        Check("read initial blocks", rc == 0);

        uint blocksToDisplay = count < 4 ? count : 4;
        byte* hexBuffer = stackalloc byte[3];
        for (uint b = 0; b < blocksToDisplay; b++)
        {
            Syscall.Print("  block ");
            Syscall.PrintInt64(b);
            Syscall.Print(":");
            for (uint k = 0; k < 24; k++)
            {
                Syscall.Print(" ");
                Ascii.FormatByteHex(client.BufferVa[b * client.BlockSize + k], hexBuffer);
                Syscall.Print(hexBuffer);
            }
            Syscall.Print("\n");
        }

        Check("data arrived from device", client.BufferVa[0] != 0xEE || client.BufferVa[1] != 0xEE || client.BufferVa[510] != 0xEE);
        Check("read past slice end rejected", client.Read(client.BlockCount, 1, 0) == (int)KernelStatus.OutOfRange);
        Check("misaligned buffer offset rejected", client.Read(0, 1, byteOffset: 512) == (int)KernelStatus.Invalid);
        Check("oversized transfer rejected", client.Read(0, maxBufferBlocks + 1, 0) == (int)KernelStatus.OutOfRange);

        if (!client.IsWritable)
        {
            Check("write on read-only slice rejected", client.Write(0, 1, 0) == (int)KernelStatus.NoCapability);
        }

        if (client.BlockCount >= 2)
        {
            rc = client.CreateSlice(startLba: 1, count: 1, writable: true, out int subChannel);
            Check("create sub-slice", rc == 0);
            if (rc == 0)
            {
                Check("sub-slice info valid", BlockClient.Open(subChannel, out BlockClient sub) == 0 && sub.BlockCount == 1);
                Check("rights only shrink (remains read-only)", client.IsWritable || !sub.IsWritable);
                Syscall.Close(subChannel);
            }
        }

        client.UnregisterBuffer();
        Syscall.Print(s_failures == 0 ? "blkcat PASS\n" : "blkcat FAIL\n");
        Syscall.Exit(s_failures == 0 ? 0UL : 1UL);
    }
}
