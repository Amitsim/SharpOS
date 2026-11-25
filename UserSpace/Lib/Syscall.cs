// User-space system call interface and standard runtime callbacks.

using System;
using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace UserSpace;

public static unsafe class Syscall
{
    private static uint s_sqTail;
    private static uint s_cqHead;

    public static int Argc { get; private set; }
    public static byte** Argv { get; private set; }
    public static uint HandleCount { get; private set; }

    // Opaque indirect call to kernel stub (ret at StubVa+0x20).
    public static void MemoryBarrier()
    {
        ((delegate* unmanaged<void>)(KernelMemoryLayout.StubVa + 0x20))();
    }

    public static int Call(
        RingOperation op,
        ulong a0 = 0,
        ulong a1 = 0,
        ulong a2 = 0,
        ulong a3 = 0,
        ulong a4 = 0,
        ulong a5 = 0)
    {
        unchecked
        {
            uint* ringHeader = (uint*)KernelMemoryLayout.RingVa;
            SubmissionQueueEntry* sqe = (SubmissionQueueEntry*)(KernelMemoryLayout.RingVa + 0x1000) + (s_sqTail & 63);

            sqe->Op = op;
            sqe->Flags = 0;
            sqe->UserData = s_sqTail;
            sqe->Arg0 = a0;
            sqe->Arg1 = a1;
            sqe->Arg2 = a2;
            sqe->Arg3 = a3;
            sqe->Arg4 = a4;
            sqe->Arg5 = a5;

            s_sqTail++;
            ringHeader[1] = s_sqTail;

            // Doorbell 0x101: submit and block until the batch completes or parks
            ((delegate* unmanaged<ulong, ulong>)(KernelMemoryLayout.StubVa + 0x10))(0x101);

            CompletionQueueEntry* cqe = (CompletionQueueEntry*)(KernelMemoryLayout.RingVa + 0x100) + (s_cqHead & 127);
            int result = cqe->Result;

            s_cqHead++;
            ringHeader[2] = s_cqHead;
            return result;
        }
    }

    public static void InitializeArguments()
    {
        ulong stackPointer = *(ulong*)KernelMemoryLayout.StartBlockVa;
        if (stackPointer == 0) return;

        ulong* words = (ulong*)stackPointer;
        Argc = (int)words[0];
        Argv = (byte**)(words + 1);

        ulong* auxVector = words + 1 + Argc + 2;
        while (auxVector[0] != 0)
        {
            if (auxVector[0] == 0x100)
            {
                HandleCount = (uint)auxVector[1];
            }
            auxVector += 2;
        }
    }

    // ------------------------------------------------------------ Memory & DMA

    public static int MemoryCreate(ulong pageCount, bool contiguous = false) =>
        Call(RingOperation.MemoryCreate, pageCount, contiguous ? 1UL : 0UL);

    public static int MemoryMap(int handle, ulong virtualAddress, bool writable) =>
        Call(RingOperation.MemoryMap, (ulong)handle, virtualAddress, writable ? 1UL : 0UL);

    public static int MemoryUnmap(int handle) =>
        Call(RingOperation.MemoryUnmap, (ulong)handle);

    public static int DmaMap(int deviceHandle, int memoryHandle, ulong* busAddresses, ulong capacity) =>
        Call(RingOperation.DmaMap, (ulong)deviceHandle, (ulong)memoryHandle, (ulong)busAddresses, capacity);

    public static int DmaUnmap(int deviceHandle, int memoryHandle) =>
        Call(RingOperation.DmaUnmap, (ulong)deviceHandle, (ulong)memoryHandle);

    // ------------------------------------------------------------ Devices & Interrupts

    public static int DeviceOpen(uint classCode, uint index) =>
        Call(RingOperation.DeviceOpen, classCode, index);

    public static int DeviceList(uint index, DeviceListRecord* record) =>
        Call(RingOperation.DeviceList, index, (ulong)record);

    public static int DeviceInfo(int deviceHandle, DeviceInfoRecord* record) =>
        Call(RingOperation.DeviceInfo, (ulong)deviceHandle, (ulong)record);

    public static int DeviceOpenBar(int deviceHandle, int barIndex) =>
        Call(RingOperation.DeviceOpenBar, (ulong)deviceHandle, (ulong)barIndex);

    public static int DeviceControl(int deviceHandle, DeviceControlFlags flags) =>
        Call(RingOperation.DeviceControl, (ulong)deviceHandle, (ulong)flags);

    public static int InterruptBind(int deviceHandle, uint msixEntry) =>
        Call(RingOperation.InterruptBind, (ulong)deviceHandle, msixEntry);

    public static int InterruptAcknowledge(int irqHandle) =>
        Call(RingOperation.InterruptAcknowledge, (ulong)irqHandle);

    // ------------------------------------------------------------ Channels & IPC

    public static int ChannelCreate() =>
        Call(RingOperation.ChannelCreate);

    public static int ChannelSend(int channelHandle, void* payload, int length, uint messageType, int transferredHandle = -1, uint rightsMask = 0) =>
        Call(RingOperation.ChannelSend, (ulong)channelHandle, (ulong)payload, (ulong)length, messageType, transferredHandle < 0 ? 0xFFFFUL : (ulong)transferredHandle, rightsMask);

    public static int ChannelReceive(int channelHandle, ChannelMessageRecord* record) =>
        Call(RingOperation.ChannelReceive, (ulong)channelHandle, (ulong)record);

    public static int ChannelWait(int channelHandle) =>
        Call(RingOperation.ChannelWait, (ulong)channelHandle);

    public static int WaitAny(ulong handleMask)
    {
        while (true)
        {
            int result = Call(RingOperation.WaitAny, handleMask);
            if (result != KernelMemoryLayout.WaitAnyParked)
            {
                return result;
            }
        }
    }

    // ------------------------------------------------------------ Files & Handles

    public static int OpenAt(int directoryHandle, byte* path, int length, bool dropWrite = false) =>
        Call(RingOperation.OpenAt, (ulong)directoryHandle, (ulong)path, (ulong)length, dropWrite ? 1UL : 0UL);

    public static int Read(int fileHandle, void* buffer, int count) =>
        Call(RingOperation.Read, (ulong)fileHandle, (ulong)buffer, (ulong)count);

    public static int Seek(int fileHandle, long offset, ulong whence) =>
        Call(RingOperation.Seek, (ulong)fileHandle, (ulong)offset, whence);

    public static int Close(int handle) =>
        Call(RingOperation.Close, (ulong)handle);

    public static int ReadDirectory(int directoryHandle, DirectoryEntryRecord* record) =>
        Call(RingOperation.ReadDirectory, (ulong)directoryHandle, (ulong)record);

    public static int HandleInfo(int handle, HandleInfoRecord* record) =>
        Call(RingOperation.HandleInfo, (ulong)handle, (ulong)record);

    // ------------------------------------------------------------ Processes & System

    public static int ProcessSpawn(int executableHandle, byte* argumentBlock, int blockLength, SpawnHandleEntry* handles, int handleCount, ulong quotaPages = 0) =>
        Call(RingOperation.ProcessSpawn, (ulong)executableHandle, (ulong)argumentBlock, (ulong)blockLength, (ulong)handles, (ulong)handleCount, quotaPages);

    public static int ProcessWait(int processHandle) =>
        Call(RingOperation.ProcessWait, (ulong)processHandle);

    public static int ProcessKill(int processHandle) =>
        Call(RingOperation.ProcessKill, (ulong)processHandle);

    public static int InputOpen() =>
        Call(RingOperation.InputOpen);

    public static int ConsoleClear() =>
        Call(RingOperation.ConsoleClear);

    public static int Sleep(ulong milliseconds) =>
        Call(RingOperation.Sleep, milliseconds);

    public static int Yield() =>
        Call(RingOperation.Yield);

    public static void Exit(ulong exitCode)
    {
        Call(RingOperation.Exit, exitCode);
        while (true) { }
    }

    // ------------------------------------------------------------ Console Output

    public static int Write(void* buffer, int count) =>
        Call(RingOperation.Write, (ulong)buffer, (ulong)count);

    public static void Print(byte* nullTerminatedString)
    {
        int length = 0;
        while (nullTerminatedString[length] != 0) length++;
        if (length > 0)
        {
            Write(nullTerminatedString, length);
        }
    }

    public static void Print(string text)
    {
        byte* buffer = stackalloc byte[text.Length + 1];
        int count = Ascii.Copy(text, buffer, text.Length + 1);
        if (count > 0)
        {
            Write(buffer, count);
        }
    }

    public static void PrintInt64(long value)
    {
        byte* buffer = stackalloc byte[24];
        byte* formatted = Ascii.FormatInt64(value, buffer, 24);
        Print(formatted);
    }

    public static void PrintHex(ulong value, int digits = 16)
    {
        byte* buffer = stackalloc byte[19];
        Ascii.FormatHex(value, buffer, digits);
        Print(buffer);
    }

    // ------------------------------------------------------------ Runtime Native Exports

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Abort")]
    public static void SystemNative_Abort()
    {
        *(byte*)0 = 0;
        while (true) { }
    }

    [UnmanagedCallersOnly(EntryPoint = "SystemNative_Malloc")]
    public static void* SystemNative_Malloc(nuint size)
    {
        *(byte*)0 = 0;
        return null;
    }

    [UnmanagedCallersOnly(EntryPoint = "memset")]
    public static void* Memset(void* dst, int c, nuint n)
    {
        byte* d = (byte*)dst;
        byte val = (byte)c;
        while (n > 0) { *d++ = val; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memcpy")]
    public static void* Memcpy(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        while (n > 0) { *d++ = *s++; n--; }
        return dst;
    }

    [UnmanagedCallersOnly(EntryPoint = "memmove")]
    public static void* Memmove(void* dst, void* src, nuint n)
    {
        byte* d = (byte*)dst;
        byte* s = (byte*)src;
        if (d < s)
        {
            while (n > 0) { *d++ = *s++; n--; }
        }
        else
        {
            while (n > 0) { n--; d[n] = s[n]; }
        }
        return dst;
    }
}
