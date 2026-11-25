// Phase 1 acceptance test: claims a PCI endpoint in slot 0, maps its primary BAR, and reads registers.

using SharpKernel.Abi;

namespace UserSpace.DevProbe;

internal static unsafe class Program
{
    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("devprobe: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static void Main()
    {
        DeviceInfoRecord info = default;
        int rc = Syscall.GetDeviceInfo(0, &info);
        if (rc < 0) Fail("DeviceInfo", rc);

        Syscall.Print("devprobe: loc ");
        Syscall.PrintHex(info.Location);
        Syscall.Print(" class ");
        Syscall.PrintHex(info.ClassCode);
        Syscall.Print(" id ");
        Syscall.PrintHex(info.PciId);
        Syscall.Print("\n");

        int targetBar = -1;
        for (int i = 0; i < 6; i++)
        {
            if (info.BarSize[i] == 0) continue;
            Syscall.Print("  bar ");
            Syscall.PrintInt64(i);
            Syscall.Print(" phys ");
            Syscall.PrintHex(info.BarPhysical[i]);
            Syscall.Print(" size ");
            Syscall.PrintHex(info.BarSize[i]);
            Syscall.Print("\n");

            if (targetBar < 0 && info.BarPhysical[i] != 0 && info.BarSize[i] >= 4096)
            {
                targetBar = i;
            }
        }

        if (targetBar < 0) Fail("no mappable BAR", -1);

        rc = Syscall.SetDeviceControl(0, DeviceControlFlags.MemoryDecode);
        if (rc < 0) Fail("DeviceControl", rc);

        int barHandle = Syscall.OpenDeviceBar(0, targetBar);
        if (barHandle < 0) Fail("DeviceOpenBar", barHandle);

        rc = Syscall.MapMemory(barHandle, KernelMemoryLayout.MapRangeStart, writable: true);
        if (rc < 0) Fail("MemoryMap", rc);

        byte* registers = (byte*)KernelMemoryLayout.MapRangeStart;
        var r0 = new MmioRegister32(registers, 0);
        var r8 = new MmioRegister32(registers, 8);
        uint cap0 = r0.Read();
        uint version = r8.Read();

        Syscall.Print("  reg[0x00] ");
        Syscall.PrintHex(cap0);
        Syscall.Print("\n");

        if (info.ClassCode == 0x010802) // NVMe
        {
            Syscall.Print("  NVMe VS ");
            Syscall.PrintInt64(version >> 16);
            Syscall.Print(".");
            Syscall.PrintInt64((version >> 8) & 0xFF);
            Syscall.Print("  CAP.MQES ");
            Syscall.PrintInt64((cap0 & 0xFFFF) + 1);
            Syscall.Print("\n");
        }

        if (cap0 == 0xFFFFFFFFu || cap0 == 0)
        {
            Fail("registers read as all ones / zero", -1);
        }

        Syscall.Print("devprobe PASS\n");
        Syscall.Exit(0);
    }
}
