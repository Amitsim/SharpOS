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
    public static void ChannelQuotaIsEnforced()
    {
        int created = 0, rc = 0;
        for (int i = 0; i < 200; i++)
        {
            rc = Syscall.CreateChannel();
            if (rc < 0) break;
            created++;
        }
        Assert.Status(KernelResult.QuotaExceeded, rc);
        Assert.InRange((ulong)created, 1, 64);
    }
}