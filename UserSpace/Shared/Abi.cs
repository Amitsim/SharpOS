using System;

namespace UserSpace;

public enum Right : uint
{
    None = 0, Read = 1, Lookup = 2, Write = 4, Send = 8,
    Recv = 16, Transfer = 32, Wait = 64, Kill = 128,
    Map = 256, Dma = 512, Irq = 1024, Ctl = 2048,          // device handles
    All = 0xFFFFFFFFu
}

public static class Abi
{
    public const ulong SysVa = 0x0000010000000000UL;
    public const ulong StubVa = SysVa;                      // +0x10 doorbell(nr), +0x20 Barrier (pause; ret)
    public const ulong RingVa = SysVa + 0x1000;
    public const ulong InfoVa = SysVa + 0x3000;             // +0x08 Ticks (100 Hz)
    public const ulong StackTop = SysVa - 0x1000;
    public const ulong StartBlockVa = StackTop - 8;

    // where OpMemMap may put things
    public const ulong MapLow = 1UL << 41, MapHigh = 1UL << 47;

    public const uint OpNop = 0, OpWrite = 1, OpExit = 2, OpYield = 3, OpSleep = 4,
                      OpChanWait = 5, OpSurfCreate = 7, OpSurfDestroy = 8, OpPresent = 9,
                      OpOpen = 10, OpRead = 11, OpSeek = 12, OpClose = 13, OpReadDir = 14,
                      OpOpenAt = 15, OpChanSend = 16, OpChanRecv = 17, OpChanCreate = 18,
                      OpMemCreate = 19, OpMemMap = 20, OpMemUnmap = 21, OpHandleInfo = 22,
                      OpSetTls = 23, OpSpawn = 24, OpWait = 25, OpKill = 26, OpInputOpen = 27,
                      OpClear = 28, OpFCreate = 29, OpFWrite = 30, OpFTrunc = 31, OpUnlink = 32,
                      OpDevOpen = 33, OpDevInfo = 34, OpDevBar = 35, OpDevCtl = 36,
                      OpIrqBind = 37, OpIrqAck = 38, OpDmaMap = 39, OpWaitAny = 40,
                      OpDevList = 41, OpDmaUnmap = 42;

    public const int WaitAnyParked = 64;

    public const int EInval = -1, EFault = -2, E2Big = -3, EBadObj = -4, ENoMem = -5,
                     ERange = -6, EBusy = -7, ENoVol = -8, EIo = -9, ENoEnt = -10,
                     EType = -11, ENoCap = -12, EClosed = -13, EQuota = -14, EFull = -15,
                     EExist = -16, ENoSpc = -17, ERoFs = -18, ENotEmpty = -19;
}

public unsafe struct Sqe { public uint Op, Flags; public ulong UserData, A0, A1, A2, A3, A4, A5; }
public unsafe struct Cqe { public ulong UserData; public int Result; public uint Flags; }
public unsafe struct SpawnH { public uint Slot; public uint Mask; }

public enum Err
{
    Ok = 0,
    Timeout = -100,
    Device = -101,
    Unsupported = -102,
    // negative Abi.E* codes are cast straight in: (Err)Abi.ENoMem
}