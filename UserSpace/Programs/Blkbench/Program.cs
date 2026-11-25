// Sequential block throughput benchmark comparing queue depths 1 and 8 against 4 KiB and 32 KiB payloads.

using SharpKernel.Abi;

namespace UserSpace.Blkbench;

internal static unsafe class Program
{
    private const ulong TotalBenchmarkedBytes = 128UL << 20; // 128 MiB per configuration

    private static int RunBenchmark(ref BlockClient client, uint pagesPerRequest, uint queueDepth, out ulong elapsedTicks)
    {
        elapsedTicks = 0;
        uint blocks = pagesPerRequest * 4096 / client.BlockSize;
        ulong totalRequests = TotalBenchmarkedBytes / (pagesPerRequest * 4096UL);
        if (client.BlockCount < blocks) return (int)KernelStatus.OutOfRange;

        ChannelMessageRecord record = default;
        ulong currentLba = 0;
        ulong requestsSent = 0;
        ulong requestsCompleted = 0;
        uint inflight = 0;
        uint tag = 0;

        ulong startTicks = Deadline.CurrentTicks;

        while (requestsCompleted < totalRequests)
        {
            while (inflight < queueDepth && requestsSent < totalRequests)
            {
                var req = new BlockRequest
                {
                    Tag = ++tag,
                    BufferId = (uint)client.BufferId,
                    Lba = currentLba,
                    Count = blocks,
                    Offset = (uint)(requestsSent % queueDepth) * pagesPerRequest * 4096,
                };

                int rc = Syscall.SendChannel(client.Channel, &req, sizeof(BlockRequest), (uint)BlockOperation.Read);
                if (rc < 0) return rc;

                currentLba += blocks;
                if (currentLba + blocks > client.BlockCount) currentLba = 0;
                requestsSent++;
                inflight++;
            }

            int recvStatus = Syscall.ReceiveChannel(client.Channel, &record);
            if (recvStatus == 1)
            {
                BlockReply* reply = (BlockReply*)record.Data;
                if (record.Type != ((uint)BlockOperation.Read | RpcChannel.ReplyFlag) || reply->Status != 0)
                {
                    return reply->Status < 0 ? reply->Status : (int)KernelStatus.IOError;
                }

                inflight--;
                requestsCompleted++;
            }
            else if (recvStatus == 0)
            {
                Syscall.WaitForChannel(client.Channel);
            }
            else
            {
                return recvStatus;
            }
        }

        elapsedTicks = Deadline.CurrentTicks - startTicks;
        return 0;
    }

    private static void ReportThroughput(string label, ulong ticks)
    {
        Syscall.Print("  ");
        Syscall.Print(label);
        Syscall.Print(": ");

        if (ticks == 0)
        {
            Syscall.Print("too fast to measure\n");
            return;
        }

        ulong totalMib = TotalBenchmarkedBytes >> 20;
        ulong elapsedMs = ticks * 10;
        ulong rateMibSec = totalMib * 1000 / elapsedMs;

        Syscall.PrintInt64((long)rateMibSec);
        Syscall.Print(" MiB/s (");
        Syscall.PrintInt64((long)elapsedMs);
        Syscall.Print(" ms)\n");
    }

    private static void Main()
    {
        int rc = BlockClient.Open(channel: 0, out BlockClient client);
        if (rc < 0)
        {
            Syscall.Print("blkbench: open failed ");
            Syscall.PrintInt64(rc);
            Syscall.Print("\n");
            Syscall.Exit(1);
        }

        rc = client.RegisterBuffer(pages: 64, BlockClient.DefaultBufferVa);
        if (rc < 0)
        {
            Syscall.Print("blkbench: register buffer failed ");
            Syscall.PrintInt64(rc);
            Syscall.Print("\n");
            Syscall.Exit(1);
        }

        Syscall.Print("blkbench: ");
        Syscall.PrintInt64((long)(client.BlockCount * client.BlockSize >> 20));
        Syscall.Print(" MiB slice, 128 MiB per test run\n");

        uint* pageConfigs = stackalloc uint[4] { 1, 1, 8, 8 };
        uint* qdConfigs   = stackalloc uint[4] { 1, 8, 1, 8 };

        for (int i = 0; i < 4; i++)
        {
            rc = RunBenchmark(ref client, pageConfigs[i], qdConfigs[i], out ulong elapsedTicks);
            if (rc < 0)
            {
                Syscall.Print("blkbench: run failed ");
                Syscall.PrintInt64(rc);
                Syscall.Print("\n");
                Syscall.Exit(1);
            }

            string label = pageConfigs[i] == 1 ? "4 KiB" : "32 KiB";
            Syscall.Print(label);
            Syscall.Print(" QD");
            Syscall.PrintInt64(qdConfigs[i]);
            ReportThroughput("", elapsedTicks);
        }

        client.UnregisterBuffer();
        Syscall.Print("blkbench done\n");
        Syscall.Exit(0);
    }
}
