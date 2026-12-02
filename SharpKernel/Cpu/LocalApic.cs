// Local APIC + IOAPIC controller, tickless one-shot / TSC-deadline timer, and IPI delivery.

using SharpKernel.Devices;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Cpu;

/// <summary>Local APIC, I/O APIC routing, tickless LAPIC/TSC-deadline timer, and IPI controller.</summary>
internal static unsafe class LocalApic
{
    private const byte KeyboardVector = 33;
    private const byte TimerVector = 34;
    private const byte MouseVector = 35;
    private const byte SpuriousVector = 47;

    private static byte* s_lapicBase;

    public static bool IsActive { get; private set; }
    public static ulong BaseAddress { get; private set; }
    public static uint BootstrapApicId { get; private set; }
    public static ulong TimerCountsPerMillisecond { get; private set; }
    public static ulong TscFrequencyKilohertz { get; private set; }
    public static bool IsKeyboardIrqActive { get; private set; }
    internal static bool IsTickless { get; private set; }
    internal static bool UsesTscDeadline { get; private set; }

    private static uint ReadLapic(uint register) => Mmio.ReadUInt32(s_lapicBase, register);
    private static void WriteLapic(uint register, uint value) => Mmio.WriteUInt32(s_lapicBase, register, value);
    internal static void SignalEndOfInterrupt() => WriteLapic(LapicRegister.EndOfInterrupt, 0);

    private static uint ReadIOApic(byte* ioapic, uint reg)
    {
        *(uint*)ioapic = reg;
        Mmio.CompilerBarrier();
        return *(uint*)(ioapic + 0x10);
    }

    private static void WriteIOApic(byte* ioapic, uint reg, uint value)
    {
        *(uint*)ioapic = reg;
        Mmio.CompilerBarrier();
        *(uint*)(ioapic + 0x10) = value;
    }

    /// <summary>Enables the BSP Local APIC, calibrates the timer, masks legacy 8259 PIC, and routes keyboard IRQ1.</summary>
    public static bool Initialize()
    {
        if (!Acpi.IsReady || Acpi.Madt == null || Acpi.IoApicCount == 0)
        {
            return false;
        }

        ulong apicBaseMsr = Processor.ReadMsr(Msr.ApicBase);
        if ((apicBaseMsr & 0x400) != 0)
        {
            Processor.WriteMsr(Msr.ApicBase, apicBaseMsr & ~0xC00UL);
            apicBaseMsr &= ~0x400UL;
        }
        Processor.WriteMsr(Msr.ApicBase, apicBaseMsr | 0x800UL);

        BaseAddress = apicBaseMsr & 0x000FFFFFFFFFF000UL;
        s_lapicBase = (byte*)BaseAddress;

        WriteLapic(LapicRegister.TaskPriority, 0);
        WriteLapic(LapicRegister.SpuriousInterrupt, 0x100u | SpuriousVector);
        BootstrapApicId = ReadLapic(LapicRegister.Id) >> 24;
        Processor.BootstrapProcessor->ApicId = BootstrapApicId;

        if (!CalibrateTimer())
        {
            return false;
        }

        Processor.Cli();

        for (uint i = 0; i < Acpi.IoApicCount; i++)
        {
            byte* io = (byte*)Acpi.GetIOApicAddress(i);
            uint maxPin = (ReadIOApic(io, 1) >> 16) & 0xFF;
            for (uint pin = 0; pin <= maxPin; pin++)
            {
                WriteIOApic(io, 0x11 + pin * 2, 0);
                WriteIOApic(io, 0x10 + pin * 2, 0x10000u | SpuriousVector);
            }
        }

        bool kbdRouted = RouteIsaIrq(1, KeyboardVector);
        bool mouseRouted = Mouse.IsPresent && RouteIsaIrq(12, MouseVector);

        Processor.WritePortByte(0xA1, 0xFF);
        Processor.WritePortByte(0x21, 0xFF); // Disable legacy 8259 PIC
        WriteLapic(LapicRegister.LvtLint0, LapicTimerMode.Masked);
        WriteLapic(LapicRegister.LvtLint1, LapicTimerMode.Masked);

        WriteLapic(LapicRegister.DivideConfiguration, 3);
        WriteLapic(LapicRegister.LvtTimer, LapicTimerMode.Periodic | TimerVector);
        WriteLapic(LapicRegister.InitialCount, (uint)(TimerCountsPerMillisecond * 10));

        IsActive = true;
        if (kbdRouted)
        {
            Keyboard.Poll();
            Keyboard.SetIrqEnabled(true);
            IsKeyboardIrqActive = true;
        }

        if (Mouse.IsPresent) Mouse.Start(mouseRouted);

        Processor.Sti();
        return true;
    }

    internal static void InitializeApplicationProcessor()
    {
        ulong msr = Processor.ReadMsr(Msr.ApicBase);
        if ((msr & 0x400) != 0)
        {
            Processor.WriteMsr(Msr.ApicBase, msr & ~0xC00UL);
        }
        Processor.WriteMsr(Msr.ApicBase, (BaseAddress & 0x000FFFFFFFFFF000UL) | 0x800UL);

        WriteLapic(LapicRegister.TaskPriority, 0);
        WriteLapic(LapicRegister.SpuriousInterrupt, 0x100u | SpuriousVector);
        WriteLapic(LapicRegister.LvtLint0, LapicTimerMode.Masked);
        WriteLapic(LapicRegister.LvtLint1, LapicTimerMode.Masked);

        if (IsTickless)
        {
            SetTimerMode();
            return;
        }

        WriteLapic(LapicRegister.DivideConfiguration, 3);
        WriteLapic(LapicRegister.LvtTimer, LapicTimerMode.Periodic | TimerVector);
        WriteLapic(LapicRegister.InitialCount, (uint)(TimerCountsPerMillisecond * 10));
    }

    /// <summary>Switches the LAPIC timer from periodic 100 Hz mode into tickless one-shot or TSC-deadline mode.</summary>
    public static bool StartTickless()
    {
        if (!IsActive || TscFrequencyKilohertz == 0)
        {
            return false;
        }

        uint* cpuid = stackalloc uint[4];
        Processor.Cpuid(1, cpuid);
        UsesTscDeadline = (cpuid[2] & (1u << 24)) != 0;

        ulong flags = Processor.SaveFlags();
        Processor.Cli();
        SetTimerMode();
        IsTickless = true;
        ArmAt(Processor.ReadTsc());
        Processor.RestoreFlags(flags);
        return true;
    }

    internal static void ArmAt(ulong tsc)
    {
        if (!IsTickless) return;

        if (UsesTscDeadline)
        {
            Processor.WriteMsr(Msr.TscDeadline, tsc);
            return;
        }

        ulong now = Processor.ReadTsc();
        ulong khz = Clock.TscFrequencyKilohertz;
        ulong delta = tsc > now ? tsc - now : 0;
        if (delta > 100 * khz) delta = 100 * khz;

        ulong counts = delta * TimerCountsPerMillisecond / khz;
        if (counts < 1) counts = 1;
        if (counts > 0xFFFFFFFFu) counts = 0xFFFFFFFFu;
        WriteLapic(LapicRegister.InitialCount, (uint)counts);
    }

    internal static void Disarm()
    {
        if (!IsTickless) return;
        if (UsesTscDeadline) Processor.WriteMsr(Msr.TscDeadline, 0);
        else WriteLapic(LapicRegister.InitialCount, 0);
    }

    /// <summary>Sends a fixed inter-processor interrupt with <paramref name="vector"/> to <paramref name="apicId"/>.</summary>
    public static void SendIpi(uint apicId, byte vector)
    {
        if (!IsActive) return;
        using (Locks.Ipi.Enter())
        {
            WaitIcrIdle();
            WriteLapic(LapicRegister.IcrHigh, apicId << 24);
            WriteLapic(LapicRegister.IcrLow, 0x4000u | vector);
        }
    }

    /// <summary>Sends a self-targeted IPI with <paramref name="vector"/>.</summary>
    public static void SendIpiToSelf(byte vector)
    {
        if (!IsActive) return;
        using (Locks.Ipi.Enter())
        {
            WaitIcrIdle();
            WriteLapic(LapicRegister.IcrLow, 0x40000u | 0x4000u | vector);
        }
    }

    /// <summary>Broadcasts a fixed IPI with <paramref name="vector"/> to all other online processors.</summary>
    public static void SendIpiToAllExceptSelf(byte vector)
    {
        if (!IsActive) return;
        using (Locks.Ipi.Enter())
        {
            WaitIcrIdle();
            WriteLapic(LapicRegister.IcrLow, 0xC0000u | 0x4000u | vector);
        }
    }

    internal static void SendRawIpi(uint apicId, uint icrLow)
    {
        using (Locks.Ipi.Enter())
        {
            WaitIcrIdle();
            WriteLapic(LapicRegister.IcrHigh, apicId << 24);
            WriteLapic(LapicRegister.IcrLow, icrLow);
        }
    }

    internal static void SendNmiToOtherProcessors()
    {
        WaitIcrIdle();
        WriteLapic(LapicRegister.IcrLow, 0xC0000u | 0x4000u | 0x400u);
    }

    /// <summary>Busy-waits for <paramref name="microseconds"/> using the calibrated TSC.</summary>
    public static void DelayMicroseconds(uint microseconds)
    {
        TscDeadline deadline = TscDeadline.AfterMicroseconds(microseconds);
        while (!deadline.IsExpired)
        {
        }
    }

    private static void SetTimerMode()
    {
        WriteLapic(LapicRegister.LvtTimer, LapicTimerMode.Masked | TimerVector);
        WriteLapic(LapicRegister.InitialCount, 0);
        WriteLapic(LapicRegister.DivideConfiguration, 3);
        WriteLapic(LapicRegister.LvtTimer, (UsesTscDeadline ? LapicTimerMode.TscDeadline : LapicTimerMode.OneShot) | TimerVector);
        ReadLapic(LapicRegister.LvtTimer);
        uint barrier = 0;
        Processor.Xchg(&barrier, 0); // Serializes LVT write before first arm
    }

    private static void WaitIcrIdle()
    {
        TscDeadline timeout = TscDeadline.AfterMilliseconds(200);
        while ((ReadLapic(LapicRegister.IcrLow) & 0x1000) != 0)
        {
            if (timeout.IsExpired) break;
        }
    }

    private static byte* FindIOApicForGsi(uint gsi, out uint pin)
    {
        for (uint i = 0; i < Acpi.IoApicCount; i++)
        {
            byte* io = (byte*)Acpi.GetIOApicAddress(i);
            uint gsiBase = Acpi.GetIOApicGsiBase(i);
            uint maxPin = (ReadIOApic(io, 1) >> 16) & 0xFF;
            if (gsi >= gsiBase && gsi <= gsiBase + maxPin)
            {
                pin = gsi - gsiBase;
                return io;
            }
        }
        pin = 0;
        return null;
    }

    private static bool RouteIsaIrq(byte irq, byte vector)
    {
        IrqRoute route = Acpi.GetIrqRoute(irq);
        byte* io = FindIOApicForGsi(route.Gsi, out uint pin);
        if (io == null) return false;
        uint low = vector;
        if (route.IsActiveLow) low |= 1u << 13;
        if (route.IsLevelTriggered) low |= 1u << 15;
        WriteIOApic(io, 0x11 + pin * 2, BootstrapApicId << 24);
        WriteIOApic(io, 0x10 + pin * 2, low);
        return true;
    }

    private static bool CalibrateTimer()
    {
        WriteLapic(LapicRegister.DivideConfiguration, 3);
        WriteLapic(LapicRegister.LvtTimer, LapicTimerMode.Masked | TimerVector);
        ulong countsPerMs = 0;

        uint pmPort = Acpi.PowerManagementTimerPort;
        if (pmPort != 0 && pmPort < 0x10000)
        {
            ushort port = (ushort)pmPort;
            uint t0 = Processor.ReadPortUInt32(port) & 0xFFFFFF;
            ulong startTsc = Processor.ReadTsc();
            WriteLapic(LapicRegister.InitialCount, 0xFFFFFFFFu);

            TscDeadline timeout = TscDeadline.AfterMilliseconds(2000);
            bool completed = true;
            while ((((Processor.ReadPortUInt32(port) & 0xFFFFFF) - t0) & 0xFFFFFF) < 71590) // 20 ms at 3.579545 MHz
            {
                if (timeout.IsExpired) { completed = false; break; }
            }

            ulong endTsc = Processor.ReadTsc();
            uint current = ReadLapic(LapicRegister.CurrentCount);
            WriteLapic(LapicRegister.InitialCount, 0);

            if (completed)
            {
                countsPerMs = (0xFFFFFFFFu - current) / 20;
                TscFrequencyKilohertz = (endTsc - startTsc) / 20;
            }
        }

        if (countsPerMs == 0 && !Processor.IsTimerDead)
        {
            TscDeadline waitTick = TscDeadline.AfterMilliseconds(2000);
            ulong t0 = Processor.Ticks;
            while (Processor.Ticks == t0)
            {
                if (waitTick.IsExpired) return false;
            }

            ulong startTick = Processor.Ticks;
            ulong startTsc = Processor.ReadTsc();
            WriteLapic(LapicRegister.InitialCount, 0xFFFFFFFFu);

            TscDeadline measureLimit = TscDeadline.AfterMilliseconds(2000);
            while (Processor.Ticks - startTick < 2)
            {
                if (measureLimit.IsExpired) { WriteLapic(LapicRegister.InitialCount, 0); return false; }
            }

            ulong endTsc = Processor.ReadTsc();
            uint current = ReadLapic(LapicRegister.CurrentCount);
            WriteLapic(LapicRegister.InitialCount, 0);
            countsPerMs = (0xFFFFFFFFu - current) / 20;
            TscFrequencyKilohertz = (endTsc - startTsc) / 20;
        }

        TimerCountsPerMillisecond = countsPerMs;
        return countsPerMs > 100;
    }
}
