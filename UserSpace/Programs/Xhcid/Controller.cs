// xHCI host controller core: register access, rings, commands, and root-port enumeration.
// Slab layout is one DMA allocation; every ring/context lives in its own 4 KiB page.

using SharpKernel.Abi;

namespace UserSpace.Xhcid;

internal static unsafe partial class Program
{
    private const uint RingTrbs = 256; // last slot is the Link TRB

    private const uint PageDcbaa = 0;
    private const uint PageCommandRing = 1;
    private const uint PageEventRing = 2;
    private const uint PageSegmentTable = 3;
    private const uint PageInputContext = 4;
    private const uint PageOutputContext = 5;
    private const uint PageEp0Ring = 6;
    private const uint PageKeyboardRing = 7;
    private const uint PageControlBuffer = 8;
    private const uint PageHidReport = 9;
    private const uint PageScratchpadArray = 10;
    private const uint SlabPages = 11;
    private const uint MaxScratchpads = 512; // one array page

    private const int DeviceHandle = 0;
    private const int InputSinkHandle = 1;

    private struct TransferRing
    {
        public byte* Va;
        public ulong Bus;
        public uint Index;
        public uint Cycle;
    }

    private static ulong s_barSize;
    private static byte* s_cap, s_op, s_rt, s_db;
    private static uint s_slotCount, s_portCount, s_scratchpadCount, s_contextSize;
    private static bool s_supports64, s_uses64ByteContext, s_isRunning;
    private static DmaBuffer s_slab, s_scratchpads;
    private static uint s_cmdIndex, s_cmdCycle, s_eventIndex, s_eventCycle;
    private static TransferRing s_ep0Ring, s_keyboardRing;

    private static int s_irq;
    private static uint s_slotId, s_keyboardDci;
    private static uint s_lastCompletionCode, s_lastCompletionSlot;
    private static ushort s_vendorId, s_productId;
    private static byte s_deviceClass;

    // ------------------------------------------------------------ Register helpers

    private static uint ReadReg(byte* regs, uint offset)
    {
        var reg = new MmioRegister32(regs, offset);
        return reg.Read();
    }

    private static void WriteReg(byte* regs, uint offset, uint value)
    {
        var reg = new MmioRegister32(regs, offset);
        reg.Write(value);
    }

    private static void WriteReg64(byte* regs, uint offset, ulong value)
    {
        WriteReg(regs, offset, (uint)value);
        WriteReg(regs, offset + 4, (uint)(value >> 32));
    }

    private static uint s_waitFirst, s_waitLast, s_waitIters;

    private static bool WaitReg(byte* regs, uint offset, uint mask, uint expected, uint timeoutMs)
    {
        s_waitIters = 0;
        Deadline deadline = Deadline.AfterMilliseconds(timeoutMs);
        while (true)
        {
            uint v = ReadReg(regs, offset);
            if (s_waitIters == 0) s_waitFirst = v;
            s_waitLast = v;
            s_waitIters++;
            if ((v & mask) == expected) return true;
            if (deadline.IsExpired) return false;
        }
    }

    private static byte* SlabVa(uint page) => s_slab.VirtualAddress + (ulong)page * 4096;
    private static ulong SlabBus(uint page) => s_slab.PhysicalAddress + (ulong)page * 4096;
    private static uint* EventAt(uint index) => (uint*)(SlabVa(PageEventRing) + (ulong)index * 16);
    private static uint* ContextEntry(uint index) => (uint*)(SlabVa(PageInputContext) + (ulong)index * s_contextSize);

    // ------------------------------------------------------------ Init / Reset / Start

    private static int InitializeController()
    {
        DeviceInfoRecord info = default;
        int rc = Syscall.GetDeviceInfo(DeviceHandle, &info);
        if (rc < 0) return rc;
        if (info.ClassCode != 0x0C0330 || info.BarPhysical[0] == 0 || info.BarSize[0] < 0x1000)
        {
            return (int)KernelResult.Unsupported;
        }

        s_barSize = info.BarSize[0];

        rc = Syscall.SetDeviceControl(DeviceHandle, DeviceControlFlags.MemoryDecode | DeviceControlFlags.BusMaster);
        if (rc < 0) return rc;

        int barHandle = Syscall.OpenDeviceBar(DeviceHandle, 0);
        if (barHandle < 0) return barHandle;

        rc = Syscall.MapMemory(barHandle, MemoryLayout.MapRangeStart, writable: true);
        if (rc < 0) return rc;

        s_cap = (byte*)MemoryLayout.MapRangeStart;
        uint cap0 = ReadReg(s_cap, 0);
        if (cap0 == 0xFFFFFFFFu || cap0 == 0) return (int)KernelResult.DeviceError;

        uint capLength = cap0 & 0xFF;
        if (capLength < 0x20) return (int)KernelResult.DeviceError;

        uint hcs1 = ReadReg(s_cap, 0x04);
        uint hcs2 = ReadReg(s_cap, 0x08);
        uint hcc1 = ReadReg(s_cap, 0x10);
        uint doorbellOffset = ReadReg(s_cap, 0x14) & ~3u;
        uint runtimeOffset = ReadReg(s_cap, 0x18) & ~0x1Fu;

        s_slotCount = hcs1 & 0xFF;
        s_portCount = hcs1 >> 24;
        s_scratchpadCount = (((hcs2 >> 21) & 0x1F) << 5) | ((hcs2 >> 27) & 0x1F);
        s_supports64 = (hcc1 & 1) != 0;
        s_uses64ByteContext = (hcc1 & 4) != 0;
        s_contextSize = s_uses64ByteContext ? 64u : 32u;

        ulong required = (ulong)capLength + 0x400 + 0x10UL * s_portCount;
        ulong runtimeEnd = (ulong)runtimeOffset + 0x40;
        ulong doorbellEnd = (ulong)doorbellOffset + 4UL * (s_slotCount + 1);
        if (runtimeEnd > required) required = runtimeEnd;
        if (doorbellEnd > required) required = doorbellEnd;
        if (required > s_barSize || s_slotCount == 0) return (int)KernelResult.Unsupported;

        s_op = s_cap + capLength;
        s_rt = s_cap + runtimeOffset;
        s_db = s_cap + doorbellOffset;
        return 0;
    }

    private static void TakeBiosOwnership()
    {
        uint xecp = (ReadReg(s_cap, 0x10) >> 16) & 0xFFFF;
        for (int guard = 0; xecp != 0 && guard < 64; guard++)
        {
            uint offset = xecp * 4;
            if (offset + 8 > s_barSize) break;

            uint header = ReadReg(s_cap, offset);
            if ((header & 0xFF) == 1)
            {
                if ((header & (1u << 16)) != 0)
                {
                    WriteReg(s_cap, offset, header | (1u << 24));
                    Deadline timeout = Deadline.AfterMilliseconds(1000);
                    while ((ReadReg(s_cap, offset) & (1u << 16)) != 0 && !timeout.IsExpired)
                    {
                    }
                }
                WriteReg(s_cap, offset + 4, 0);
                break;
            }

            uint next = (header >> 8) & 0xFF;
            if (next == 0) break;
            xecp += next;
        }
    }

    private static int ResetTimeout(string step, ulong t0)
    {
        uint cmdNow = ReadReg(s_op, 0);
        uint stsNow = ReadReg(s_op, 4);
        ulong dt = Deadline.CurrentTicks - t0;
        Syscall.Print("xhcid: reset timeout at ");
        Syscall.Print(step);
        Syscall.Print(" first=");
        Syscall.PrintHex(s_waitFirst, 8);
        Syscall.Print(" last=");
        Syscall.PrintHex(s_waitLast, 8);
        Syscall.Print(" iters=");
        Syscall.PrintInt64(s_waitIters);
        Syscall.Print(" cmd=");
        Syscall.PrintHex(cmdNow, 8);
        Syscall.Print(" sts=");
        Syscall.PrintHex(stsNow, 8);
        Syscall.Print(" dticks=");
        Syscall.PrintInt64((long)dt);
        Syscall.Print("\n");
        return (int)KernelResult.Timeout;
    }

    private static int ResetController()
    {
        TakeBiosOwnership();

        ulong t0 = Deadline.CurrentTicks;
        uint cmd = ReadReg(s_op, 0);
        uint sts = ReadReg(s_op, 4);
        Syscall.Print("xhcid: pre-reset cap0=");
        Syscall.PrintHex(ReadReg(s_cap, 0), 8);
        Syscall.Print(" cmd=");
        Syscall.PrintHex(cmd, 8);
        Syscall.Print(" sts=");
        Syscall.PrintHex(sts, 8);
        Syscall.Print("\n");

        if ((cmd & 1) != 0) WriteReg(s_op, 0, cmd & ~1u);
        if (!WaitReg(s_op, 4, 1, 1, 200)) return ResetTimeout("halt", t0);

        t0 = Deadline.CurrentTicks;
        WriteReg(s_op, 0, 2); // HCRST
        if (!WaitReg(s_op, 0, 2, 0, 2000)) return ResetTimeout("hcrst", t0);

        t0 = Deadline.CurrentTicks;
        if (!WaitReg(s_op, 4, 1u << 11, 0, 2000)) return ResetTimeout("cnr", t0);
        return 0;
    }

    private static int StartController(bool useInterrupts)
    {
        if ((ReadReg(s_op, 8) & 1) == 0) return (int)KernelResult.Unsupported; // needs 4 KiB pages

        int rc = DmaBuffer.Allocate(DeviceHandle, SlabPages, out s_slab);
        if (rc < 0) return rc;
        if (!s_supports64 && s_slab.PhysicalAddress + SlabPages * 4096UL > 0x100000000UL)
        {
            return (int)KernelResult.Unsupported;
        }

        if (s_scratchpadCount != 0)
        {
            if (s_scratchpadCount > MaxScratchpads) return (int)KernelResult.Unsupported;

            rc = DmaBuffer.Allocate(DeviceHandle, s_scratchpadCount, out s_scratchpads);
            if (rc < 0) return rc;
            if (!s_supports64 && s_scratchpads.PhysicalAddress + s_scratchpadCount * 4096UL > 0x100000000UL)
            {
                return (int)KernelResult.Unsupported;
            }

            ulong* array = (ulong*)SlabVa(PageScratchpadArray);
            for (uint i = 0; i < s_scratchpadCount; i++)
            {
                array[i] = s_scratchpads.PhysicalAddress + (ulong)i * 4096;
            }
            ((ulong*)SlabVa(PageDcbaa))[0] = SlabBus(PageScratchpadArray);
        }

        ulong commandBus = SlabBus(PageCommandRing);
        uint* commandLink = (uint*)(SlabVa(PageCommandRing) + (ulong)(RingTrbs - 1) * 16);
        commandLink[0] = (uint)commandBus;
        commandLink[1] = (uint)(commandBus >> 32);
        commandLink[2] = 0;
        commandLink[3] = (6u << 10) | 2u; // Link | Toggle Cycle

        *(ulong*)SlabVa(PageSegmentTable) = SlabBus(PageEventRing);
        *(uint*)(SlabVa(PageSegmentTable) + 8) = RingTrbs;

        s_cmdIndex = 0;
        s_cmdCycle = 1;
        s_eventIndex = 0;
        s_eventCycle = 1;

        WriteReg(s_op, 0x38, s_slotCount);
        WriteReg64(s_op, 0x30, SlabBus(PageDcbaa));
        WriteReg64(s_op, 0x18, commandBus | 1);

        byte* interrupter = s_rt + 0x20;
        WriteReg(interrupter, 0x08, 1);
        WriteReg64(interrupter, 0x18, SlabBus(PageEventRing));
        WriteReg64(interrupter, 0x10, SlabBus(PageSegmentTable));
        if (useInterrupts) WriteReg(interrupter, 0x00, 3); // IMAN: clear IP, IE = 1

        WriteReg(s_op, 0, ReadReg(s_op, 0) | 1u | (useInterrupts ? 4u : 0u)); // R/S (+ INTE)
        if (!WaitReg(s_op, 4, 1, 0, 200)) return (int)KernelResult.Timeout;
        if ((ReadReg(s_op, 4) & (1u << 12)) != 0) return (int)KernelResult.DeviceError; // HCE

        s_isRunning = true;
        return 0;
    }

    // ------------------------------------------------------------ Interrupt handling

    private static bool InterruptsWork()
    {
        if (RunCommand(0, 0, 23u << 10) < 0) return false; // No-Op
        Syscall.Sleep(5);

        HandleInfoRecord info = default;
        return Syscall.HandleInfo(s_irq, &info) >= 0 && info.Data1 != 0;
    }

    private static void FallBackToPolling()
    {
        WriteReg(s_rt + 0x20, 0, 1);                       // clear IP, IE = 0
        WriteReg(s_op, 0, ReadReg(s_op, 0) & ~4u);         // USBCMD.INTE = 0
        Syscall.Close(s_irq);
        s_irq = -1;
    }

    private static void ClearInterrupterPending()
    {
        WriteReg(s_rt + 0x20, 0, 3);   // IMAN.IP (RW1C) + keep IE
        WriteReg(s_op, 4, 1u << 3);    // USBSTS.EINT (RW1C)
    }

    // ------------------------------------------------------------ Commands & events

    private static void AdvanceEvent()
    {
        s_eventIndex++;
        if (s_eventIndex == RingTrbs)
        {
            s_eventIndex = 0;
            s_eventCycle ^= 1;
        }
        WriteReg64(s_rt + 0x20, 0x18, (SlabBus(PageEventRing) + (ulong)s_eventIndex * 16) | 8); // EHB
    }

    private static int WaitForEvent(uint wantType, ulong wantTrbBus)
    {
        Deadline deadline = Deadline.AfterMilliseconds(1000);
        while (true)
        {
            Syscall.MemoryBarrier();
            uint* evt = EventAt(s_eventIndex);
            if ((evt[3] & 1) == s_eventCycle)
            {
                uint type = (evt[3] >> 10) & 0x3F;
                ulong pointer = ((ulong)evt[1] << 32) | evt[0];
                s_lastCompletionCode = evt[2] >> 24;
                s_lastCompletionSlot = evt[3] >> 24;
                AdvanceEvent();

                if (type == wantType && pointer == wantTrbBus) return 0;
                continue;
            }

            if (deadline.IsExpired) return (int)KernelResult.Timeout;
        }
    }

    private static int RunCommand(ulong parameter, uint status, uint control)
    {
        if (!s_isRunning) return (int)KernelResult.Invalid;

        ulong ringBus = SlabBus(PageCommandRing);
        byte* ringVa = SlabVa(PageCommandRing);
        ulong trbBus = ringBus + (ulong)s_cmdIndex * 16;
        uint* trb = (uint*)(ringVa + (ulong)s_cmdIndex * 16);

        trb[0] = (uint)parameter;
        trb[1] = (uint)(parameter >> 32);
        trb[2] = status;
        Syscall.MemoryBarrier();
        trb[3] = control | s_cmdCycle;

        s_cmdIndex++;
        if (s_cmdIndex == RingTrbs - 1)
        {
            uint* link = (uint*)(ringVa + (ulong)(RingTrbs - 1) * 16);
            Syscall.MemoryBarrier();
            link[3] = (6u << 10) | 2u | s_cmdCycle;
            s_cmdIndex = 0;
            s_cmdCycle ^= 1;
        }

        Syscall.MemoryBarrier();
        WriteReg(s_db, 0, 0);
        return WaitForEvent(33, trbBus);
    }

    private static ulong PushTrb(ref TransferRing ring, ulong parameter, uint status, uint control)
    {
        ulong bus = ring.Bus + (ulong)ring.Index * 16;
        uint* trb = (uint*)(ring.Va + (ulong)ring.Index * 16);
        trb[0] = (uint)parameter;
        trb[1] = (uint)(parameter >> 32);
        trb[2] = status;
        Syscall.MemoryBarrier();
        trb[3] = control | ring.Cycle;

        ring.Index++;
        if (ring.Index == RingTrbs - 1)
        {
            uint* link = (uint*)(ring.Va + (ulong)(RingTrbs - 1) * 16);
            link[0] = (uint)ring.Bus;
            link[1] = (uint)(ring.Bus >> 32);
            link[2] = 0;
            Syscall.MemoryBarrier();
            link[3] = (6u << 10) | 2u | ring.Cycle;
            ring.Index = 0;
            ring.Cycle ^= 1;
        }

        Syscall.MemoryBarrier();
        return bus;
    }

    private static ulong BuildSetupPacket(uint requestType, uint request, uint value, uint index, uint length) =>
        requestType | ((ulong)request << 8) | ((ulong)value << 16) | ((ulong)index << 32) | ((ulong)length << 48);

    private static int Reject(string what)
    {
        Syscall.Print("    ");
        Syscall.Print(what);
        Syscall.Print(" failed (code ");
        Syscall.PrintInt64(s_lastCompletionCode);
        Syscall.Print(")\n");
        return (int)KernelResult.DeviceError;
    }

    private static int ControlTransfer(ulong setup, ulong bufferBus, uint length)
    {
        bool dataIn = (setup & 0x80) != 0;
        uint transferType = length == 0 ? 0u : (dataIn ? 3u : 2u);

        PushTrb(ref s_ep0Ring, setup, 8, (2u << 10) | (1u << 6) | (transferType << 16));
        if (length != 0)
        {
            PushTrb(ref s_ep0Ring, bufferBus, length, (3u << 10) | (dataIn ? 1u << 16 : 0u));
        }

        ulong statusTrb = PushTrb(
            ref s_ep0Ring, 0, 0,
            (4u << 10) | (1u << 5) | ((length == 0 || !dataIn) ? 1u << 16 : 0u));

        WriteReg(s_db, s_slotId * 4, 1);
        int rc = WaitForEvent(32, statusTrb);
        if (rc < 0) return rc;
        return s_lastCompletionCode == 1 ? 0 : Reject("control transfer");
    }

    private static int GetDescriptor(uint type, uint length)
    {
        MemoryOperations.Zero(SlabVa(PageControlBuffer), 4096);
        return ControlTransfer(BuildSetupPacket(0x80, 6, type << 8, 0, length), SlabBus(PageControlBuffer), length);
    }

    // ------------------------------------------------------------ Ports & enumeration

    private static bool ResetPort(uint portOffset)
    {
        WriteReg(s_op, portOffset, 0x200 | 0x10); // PP | PR
        if (!WaitReg(s_op, portOffset, 1u << 21, 1u << 21, 500)) return false; // PRC
        WriteReg(s_op, portOffset, 0x200 | 0x00FE0000); // PP | clear change bits
        return true;
    }

    private static string GetSpeedName(uint speed) => speed switch
    {
        1 => "full",
        2 => "low",
        3 => "high",
        4 => "super",
        5 => "super+",
        _ => "?",
    };

    private static bool FindKeyboard()
    {
        Syscall.Sleep(100);

        for (uint port = 0; port < s_portCount; port++)
        {
            uint offset = 0x400 + 0x10 * port;
            uint portSc = ReadReg(s_op, offset);
            if ((portSc & 1) == 0) continue;

            if ((portSc & 2) == 0)
            {
                if (!ResetPort(offset))
                {
                    Syscall.Print("xhcid: port ");
                    Syscall.PrintInt64(port + 1);
                    Syscall.Print(": reset timeout\n");
                    continue;
                }
                Syscall.Sleep(20);
                portSc = ReadReg(s_op, offset);
            }

            uint speed = (portSc >> 10) & 0xF;
            Syscall.Print("xhcid: port ");
            Syscall.PrintInt64(port + 1);
            Syscall.Print(": ");
            Syscall.Print(GetSpeedName(speed));
            Syscall.Print("\n");

            if (OpenKeyboardDevice(port, speed) == 0)
            {
                Syscall.Print("xhcid: keyboard ");
                Syscall.PrintHex(s_vendorId, 4);
                Syscall.Print(":");
                Syscall.PrintHex(s_productId, 4);
                Syscall.Print(" on port ");
                Syscall.PrintInt64(port + 1);
                Syscall.Print("\n");
                return true;
            }

            if (s_slotId != 0)
            {
                RunCommand(0, 0, (10u << 10) | (s_slotId << 24)); // Disable Slot
                ((ulong*)SlabVa(PageDcbaa))[s_slotId] = 0;
                s_slotId = 0;
            }
        }

        return false;
    }

    private static int OpenKeyboardDevice(uint port, uint speed)
    {
        s_slotId = 0;
        s_vendorId = 0;
        s_productId = 0;
        s_deviceClass = 0;

        int rc = RunCommand(0, 0, 9u << 10); // Enable Slot
        if (rc < 0) return rc;
        if (s_lastCompletionCode != 1 || s_lastCompletionSlot == 0) return Reject("enable slot");
        s_slotId = s_lastCompletionSlot;

        MemoryOperations.Zero(SlabVa(PageOutputContext), 4096);
        ((ulong*)SlabVa(PageDcbaa))[s_slotId] = SlabBus(PageOutputContext);

        MemoryOperations.Zero(SlabVa(PageEp0Ring), 4096);
        s_ep0Ring.Va = SlabVa(PageEp0Ring);
        s_ep0Ring.Bus = SlabBus(PageEp0Ring);
        s_ep0Ring.Index = 0;
        s_ep0Ring.Cycle = 1;

        MemoryOperations.Zero(SlabVa(PageInputContext), 4096);
        uint* icc = ContextEntry(0);
        uint* slotCtx = ContextEntry(1);
        uint* ep0Ctx = ContextEntry(2);

        icc[1] = 3; // A0 | A1
        slotCtx[0] = (speed << 20) | (1u << 27);
        slotCtx[1] = (port + 1) << 16;

        uint maxPacket = speed >= 4 ? 512u : (speed == 2 ? 8u : 64u);
        ep0Ctx[1] = (3u << 1) | (4u << 3) | (maxPacket << 16);
        ep0Ctx[2] = (uint)(s_ep0Ring.Bus | 1);
        ep0Ctx[3] = (uint)(s_ep0Ring.Bus >> 32);
        ep0Ctx[4] = 8;

        rc = RunCommand(SlabBus(PageInputContext), 0, (11u << 10) | (s_slotId << 24)); // Address Device
        if (rc < 0) return rc;
        if (s_lastCompletionCode != 1) return Reject("address device");
        Syscall.Sleep(10);

        byte* buffer = SlabVa(PageControlBuffer);

        rc = GetDescriptor(0x01, 8);
        if (rc < 0) return rc;
        uint actualMaxPacket = buffer[7];
        if (speed >= 4)
        {
            actualMaxPacket = actualMaxPacket < 16 ? (1u << (int)actualMaxPacket) : 0u;
        }

        if (actualMaxPacket != 0 && actualMaxPacket != maxPacket)
        {
            ep0Ctx[1] = (3u << 1) | (4u << 3) | (actualMaxPacket << 16);
            icc[1] = 2;
            rc = RunCommand(SlabBus(PageInputContext), 0, (13u << 10) | (s_slotId << 24)); // Evaluate Context
            if (rc < 0) return rc;
            if (s_lastCompletionCode != 1) return Reject("evaluate context");
        }

        rc = GetDescriptor(0x01, 18);
        if (rc < 0) return rc;
        s_deviceClass = buffer[4];
        s_vendorId = (ushort)(buffer[8] | (buffer[9] << 8));
        s_productId = (ushort)(buffer[10] | (buffer[11] << 8));
        if (s_deviceClass == 9)
        {
            Syscall.Print("    hub (not supported)\n");
            return (int)KernelResult.Unsupported;
        }

        rc = GetDescriptor(0x02, 9);
        if (rc < 0) return rc;
        uint totalLength = (uint)(buffer[2] | (buffer[3] << 8));
        if (totalLength < 9 || totalLength > 2048) return (int)KernelResult.Invalid;

        rc = GetDescriptor(0x02, totalLength);
        if (rc < 0) return rc;

        uint configValue = buffer[5];
        bool inKeyboardInterface = false;
        bool foundEndpoint = false;
        uint interfaceNumber = 0, endpointAddress = 0, endpointMaxPacket = 0, endpointInterval = 0;

        uint pos = 0;
        while (pos + 2 <= totalLength)
        {
            uint length = buffer[pos];
            uint descriptorType = buffer[pos + 1];
            if (length < 2) break;

            if (descriptorType == 4 && pos + 9 <= totalLength)
            {
                inKeyboardInterface = !foundEndpoint &&
                    buffer[pos + 5] == 3 && buffer[pos + 6] == 1 && buffer[pos + 7] == 1;
                if (inKeyboardInterface) interfaceNumber = buffer[pos + 2];
            }
            else if (descriptorType == 5 && inKeyboardInterface && pos + 7 <= totalLength)
            {
                if ((buffer[pos + 2] & 0x80) != 0 && (buffer[pos + 3] & 3) == 3)
                {
                    endpointAddress = buffer[pos + 2];
                    endpointMaxPacket = (uint)(buffer[pos + 4] | (buffer[pos + 5] << 8)) & 0x7FF;
                    endpointInterval = buffer[pos + 6];
                    foundEndpoint = true;
                    inKeyboardInterface = false;
                }
            }

            pos += length;
        }

        if (!foundEndpoint)
        {
            Syscall.Print("    not a HID boot keyboard\n");
            return (int)KernelResult.Unsupported;
        }

        uint dci = (endpointAddress & 15) * 2 + 1;
        uint interval;
        if (speed >= 3)
        {
            interval = endpointInterval == 0 ? 0u : endpointInterval - 1;
            if (interval > 15) interval = 15;
        }
        else
        {
            uint frames = (endpointInterval == 0 ? 1u : endpointInterval) * 8;
            interval = 0;
            while ((frames >> 1) != 0) { frames >>= 1; interval++; }
            if (interval < 3) interval = 3;
            if (interval > 10) interval = 10;
        }

        MemoryOperations.Zero(SlabVa(PageKeyboardRing), 4096);
        s_keyboardRing.Va = SlabVa(PageKeyboardRing);
        s_keyboardRing.Bus = SlabBus(PageKeyboardRing);
        s_keyboardRing.Index = 0;
        s_keyboardRing.Cycle = 1;

        icc[0] = 0;
        icc[1] = 1u | (1u << (int)dci);
        slotCtx[0] = (speed << 20) | (dci << 27);

        uint* endpointCtx = ContextEntry(dci + 1);
        endpointCtx[0] = interval << 16;
        endpointCtx[1] = (3u << 1) | (7u << 3) | (endpointMaxPacket << 16);
        endpointCtx[2] = (uint)(s_keyboardRing.Bus | 1);
        endpointCtx[3] = (uint)(s_keyboardRing.Bus >> 32);
        endpointCtx[4] = 8 | (8u << 16);

        rc = RunCommand(SlabBus(PageInputContext), 0, (12u << 10) | (s_slotId << 24)); // Configure Endpoint
        if (rc < 0) return rc;
        if (s_lastCompletionCode != 1) return Reject("configure endpoint");

        rc = ControlTransfer(BuildSetupPacket(0x00, 9, configValue, 0, 0), 0, 0); // SET_CONFIGURATION
        if (rc < 0) return rc;

        ControlTransfer(BuildSetupPacket(0x21, 0x0B, 0, interfaceNumber, 0), 0, 0); // SET_PROTOCOL(boot)

        s_keyboardDci = dci;
        MemoryOperations.Zero(SlabVa(PageHidReport), 32);
        RequeueKeyboardReport();
        s_keyboardActive = true;
        return 0;
    }
}