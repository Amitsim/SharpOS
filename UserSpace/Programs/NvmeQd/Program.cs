// Phase 3b acceptance test: submits 16 asynchronous NVMe read commands concurrently and verifies results.

namespace UserSpace.NvmeQd;

internal static unsafe class Program
{
    private const uint BatchCount = 16;

    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("nvmeqd: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static void Main()
    {
        int rc = NvmeController.Initialize(out NvmeController controller, deviceHandle: 0);
        if (rc < 0) Fail("NvmeController.Initialize", rc);

        Syscall.Print("nvmeqd: ");
        Syscall.Print(controller.Model);
        Syscall.Print(", completion ");
        Syscall.Print(controller.IrqHandle >= 0 ? "MSI-X" : "polled");
        Syscall.Print(", queue depth ");
        Syscall.PrintInt64(controller.Depth);
        Syscall.Print("\n");

        uint blocksPerPage = 4096 / controller.BlockSize;
        if (controller.BlockCount < (ulong)BatchCount * blocksPerPage)
        {
            Fail("namespace capacity too small", -1);
        }

        rc = DmaBuffer.Allocate(0, BatchCount, out DmaBuffer bufferAsync);
        if (rc < 0) Fail("DmaBuffer.Allocate async", rc);

        rc = DmaBuffer.Allocate(0, BatchCount, out DmaBuffer bufferSync);
        if (rc < 0) Fail("DmaBuffer.Allocate sync", rc);

        MemoryOperations.Fill(bufferAsync.VirtualAddress, 0xA5, BatchCount * 4096UL);
        MemoryOperations.Fill(bufferSync.VirtualAddress, 0x5A, BatchCount * 4096UL);

        // Submit BatchCount asynchronous read requests in flight simultaneously
        int* tags = stackalloc int[(int)BatchCount];
        for (uint i = 0; i < BatchCount; i++)
        {
            tags[i] = NvmeController.Start(
                ref controller,
                op: 0x02,
                lba: (ulong)i * blocksPerPage,
                count: blocksPerPage,
                in bufferAsync,
                byteOffset: i * 4096);

            if (tags[i] < 0) Fail("NvmeController.Start", tags[i]);
        }

        Syscall.Print("  inflight after submission: ");
        Syscall.PrintInt64(controller.InflightCount);
        Syscall.Print("\n");

        for (uint i = 0; i < BatchCount; i++)
        {
            rc = NvmeController.Wait(ref controller, tags[i]);
            if (rc < 0) Fail("NvmeController.Wait", rc);
        }

        // Read the identical blocks synchronously to compare payload data
        for (uint i = 0; i < BatchCount; i++)
        {
            rc = NvmeController.Read(
                ref controller,
                lba: (ulong)i * blocksPerPage,
                count: blocksPerPage,
                in bufferSync,
                byteOffset: i * 4096);

            if (rc < 0) Fail("NvmeController.Read", rc);
        }

        bool match = true;
        for (ulong i = 0; i < BatchCount * 4096UL; i++)
        {
            if (bufferAsync.VirtualAddress[i] != bufferSync.VirtualAddress[i])
            {
                match = false;
                break;
            }
        }

        Syscall.Print("  peak inflight: ");
        Syscall.PrintInt64(controller.PeakInflight);
        Syscall.Print(", interrupt wakeups: ");
        Syscall.PrintInt64((long)controller.InterruptWakeups);
        Syscall.Print("\n");

        NvmeController.Stop(ref controller);
        DmaBuffer.Free(0, ref bufferAsync);
        DmaBuffer.Free(0, ref bufferSync);

        if (!match) Fail("async data does not match sync data", -1);
        if (controller.PeakInflight < 2) Fail("queue depth never exceeded 1", -1);

        Syscall.Print("nvmeqd PASS\n");
        Syscall.Exit(0);
    }
}
