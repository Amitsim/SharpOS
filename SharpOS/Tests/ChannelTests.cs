using SharpKernel.Abi;
using SharpOS.TestKit;

namespace SharpOS.Tests;

internal static unsafe partial class ChannelTests
{
    [Fact]
    public static void CrossChannelCycleIsRejected()
    {
        int a = Syscall.CreateChannel(), b = Syscall.CreateChannel();
        int a0 = a & 0xFFFF, a1 = a >> 16, b0 = b & 0xFFFF, b1 = b >> 16;

        Assert.Status(KernelResult.Ok, Syscall.SendChannel(a0, null, 0, 1, b1));
        Assert.Status(KernelResult.Invalid, Syscall.SendChannel(b0, null, 0, 1, a1));
    }

    [Fact]
    public static void HandleTableLimitStopsChannelCreation()
    {
        int created = 0, rc = 0;
        for (int i = 0; i < 200; i++)
        {
            rc = Syscall.CreateChannel();
            if (rc < 0) break;
            created++;
        }
        Assert.Status(KernelResult.Busy, rc);
        Assert.InRange((ulong)created, 1, 32);   // 2 slots per channel, 64-slot table
    }

    [Fact]
    public static void ChannelQuotaIsEnforcedWhenHandlesAreOffloaded()
    {
        int pair = Syscall.CreateChannel();
        int p0 = pair & 0xFFFF, p1 = pair >> 16;
        int rc = 0, depth = 0;

        for (; depth < 200; depth++)
        {
            int next = Syscall.CreateChannel();
            if (next < 0) { rc = next; break; }
            int n0 = next & 0xFFFF, n1 = next >> 16;

            // Park the old endpoint inside the new channel so it stays alive without a handle here
            rc = Syscall.SendChannel(n0, null, 0, 1, p1);
            if (rc < 0) { Syscall.Close(n0); Syscall.Close(n1); break; }

            Syscall.Close(p0);
            p0 = n0; p1 = n1;
        }

        Assert.Status(KernelResult.QuotaExceeded, rc);
        Assert.InRange((ulong)depth, 9, 64);
    }
}