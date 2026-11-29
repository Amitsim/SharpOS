using SharpKernel.Abi;
using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.Devices;
using SharpKernel.FileSystem;
using SharpKernel.Memory;
using SharpKernel.Processes;
using SharpKernel.Synchronization;
using SharpOS.TestKit;

namespace SharpKernel.Tests;

public unsafe partial struct QuotaAndSpawnTests
{
    private Process* _proc;
    private Process* _proc2;

    public QuotaAndSpawnTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
        _proc2 = null;
    }

    public void Dispose()
    {
        TestProcess.Destroy(_proc2);
        TestProcess.Destroy(_proc);
    }

    [Fact]
    public void Memory_quota_enforced_and_refunded_on_close()
    {
        _proc->PageQuota = 10;

        int s6 = MemoryObject.Create(_proc, 6, 0);
        Assert.True(s6 >= 0);

        Assert.Status(KernelResult.QuotaExceeded, MemoryObject.Create(_proc, 5, 0));

        int s4 = MemoryObject.Create(_proc, 4, 0);
        Assert.True(s4 >= 0);

        Assert.Status(KernelResult.QuotaExceeded, MemoryObject.Create(_proc, 1, 0));

        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, (ulong)s6));

        int s6Again = MemoryObject.Create(_proc, 6, 0);
        Assert.True(s6Again >= 0);
    }

    [Fact]
    public void Spawn_rejects_overflowing_quota()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow); // ChargedPages == 1

        byte* arg = stackalloc byte[2];
        arg[0] = (byte)'x';
        arg[1] = 0;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), arg, 2));

        Handle* fileSlot = _proc->Handles.GetPointer(0);
        *fileSlot = default;
        fileSlot->Kind = HandleKind.File;
        fileSlot->Rights = HandleRights.Read;

        // 1 + 0xFFFFFFFFFFFFFFFFUL wraps around to 0 in unchecked uint64 arithmetic
        SubmissionQueueEntry sqe = new()
        {
            Arg0 = 0,
            Arg1 = MemoryLayout.UserLow,
            Arg2 = 2,
            Arg5 = 0xFFFFFFFFFFFFFFFFUL,
        };

        Assert.Status(KernelResult.QuotaExceeded, ProcessReference.Spawn(_proc, in sqe));
    }

    [Fact]
    public void Spawn_rejects_malformed_args_and_duplicate_or_untransferable_handles()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        Handle* fileSlot = _proc->Handles.GetPointer(0);
        *fileSlot = default;
        fileSlot->Kind = HandleKind.File;
        fileSlot->Rights = HandleRights.Read;

        byte* buf = stackalloc byte[64];
        buf[0] = (byte)'a';
        buf[1] = 0;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), buf, 2));

        // Empty / oversized / non-null-terminated / unmapped args
        Assert.Status(KernelResult.Invalid, ProcessReference.Spawn(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg1 = MemoryLayout.UserLow, Arg2 = 0 }));
        Assert.Status(KernelResult.TooBig, ProcessReference.Spawn(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg1 = MemoryLayout.UserLow, Arg2 = 1025 }));
        Assert.Status(KernelResult.Fault, ProcessReference.Spawn(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg1 = MemoryLayout.UserLow + 0x4000, Arg2 = 2 }));
        Assert.Status(KernelResult.Invalid, ProcessReference.Spawn(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg1 = MemoryLayout.UserLow, Arg2 = 2, Arg5 = 63 }));

        buf[1] = (byte)'b'; // Missing trailing NUL
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), buf, 2));
        Assert.Status(KernelResult.Invalid, ProcessReference.Spawn(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg1 = MemoryLayout.UserLow, Arg2 = 2 }));

        // 17 separate arguments (> 16 max)
        for (int i = 0; i < 17; i++)
        {
            buf[i * 2] = (byte)'a';
            buf[i * 2 + 1] = 0;
        }
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), buf, 34));
        Assert.Status(KernelResult.TooBig, ProcessReference.Spawn(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg1 = MemoryLayout.UserLow, Arg2 = 34 }));

        // Valid arg string at UserLow, invalid handle transfers at UserLow + 256
        buf[0] = (byte)'x';
        buf[1] = 0;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), buf, 2));

        int memSlot = MemoryObject.Create(_proc, 1, 0);
        Assert.True(memSlot >= 0);

        byte* rawDup = stackalloc byte[16];
        SpawnHandleEntry* dupEntries = (SpawnHandleEntry*)rawDup;
        dupEntries[0] = new SpawnHandleEntry { Slot = (uint)memSlot, RightsMask = 0 };
        dupEntries[1] = new SpawnHandleEntry { Slot = (uint)memSlot, RightsMask = 0 };
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), dupEntries, (ulong)(2 * sizeof(SpawnHandleEntry))));

        Assert.Status(KernelResult.Invalid, ProcessReference.Spawn(_proc, new SubmissionQueueEntry
        {
            Arg0 = 0,
            Arg1 = MemoryLayout.UserLow,
            Arg2 = 2,
            Arg3 = MemoryLayout.UserLow + 256,
            Arg4 = 2,
        }));

        // Strip HandleRights.Transfer via channel transfer, then try forwarding to child
        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        int c0 = pair & 0xFFFF;
        int c1 = pair >> 16;

        SubmissionQueueEntry sendNoTransfer = new()
        {
            Arg0 = (ulong)c0,
            Arg4 = (ulong)memSlot,
            Arg5 = (ulong)HandleRights.Read,
        };
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in sendNoTransfer));
        Assert.Equal(1, Channel.Receive(_proc, (ulong)c1, new VirtualAddress(MemoryLayout.UserLow + 512)));

        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 512), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.True(rec.HandleSlot >= 0);

        dupEntries[0] = new SpawnHandleEntry { Slot = (uint)rec.HandleSlot, RightsMask = 0 };
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), dupEntries, (ulong)sizeof(SpawnHandleEntry)));

        Assert.Status(KernelResult.NoCapability, ProcessReference.Spawn(_proc, new SubmissionQueueEntry
        {
            Arg0 = 0,
            Arg1 = MemoryLayout.UserLow,
            Arg2 = 2,
            Arg3 = MemoryLayout.UserLow + 256,
            Arg4 = 1,
        }));
    }

    [Fact]
    public void Process_reference_survives_process_destruction_and_rejects_self_kill()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        _proc2 = TestProcess.Create();
        Assert.NotNull(_proc2);

        // Install a Process handle to _proc itself (slot 0) and to _proc2 (slot 1)
        Processor.Xadd(&_proc->Reference->RefCount, 1u);
        _proc->Handles[0] = Handle.CreateProcess(_proc->Reference, HandleRights.Wait | HandleRights.Kill);

        Processor.Xadd(&_proc2->Reference->RefCount, 1u);
        _proc->Handles[1] = Handle.CreateProcess(_proc2->Reference, HandleRights.Wait | HandleRights.Kill);

        Assert.Status(KernelResult.Invalid, (int)ProcessReference.Kill(_proc, 0));

        // Destroy _proc2 while _proc still holds an open Process handle to it
        TestProcess.Destroy(_proc2);
        _proc2 = null;

        HandleInfoRecord info = default;
        Assert.Status(KernelResult.Ok, (int)HandleTable.GetInfo(_proc, 1, new VirtualAddress(MemoryLayout.UserLow)));
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &info, (ulong)sizeof(HandleInfoRecord)));
        Assert.Equal((uint)ProcessExitKind.Killed, info.Data0);
    }

    [OomSweep]
    public static void Process_create_rolls_back_on_oom()
    {
        Process* p = Process.Create();
        if (p == null)
        {
            Assert.True(Oom.Injected);
            return;
        }

        Assert.True(!Oom.Injected);
        TestProcess.Destroy(p);
    }
}

public unsafe partial struct UserMemoryAndMappingTests
{
    private Process* _proc;
    private Process* _proc2;

    public UserMemoryAndMappingTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
        _proc2 = null;
    }

    public void Dispose()
    {
        TestProcess.Destroy(_proc2);
        TestProcess.Destroy(_proc);
    }

    [Fact]
    public void UserMemory_rejects_kernel_overflow_and_cross_page_faults()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        Assert.True(!UserMemory.IsReadable(_proc->PageMapAddress, VirtualAddress.Zero, 1));
        Assert.True(!UserMemory.IsReadable(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow - 4096), 4096));
        Assert.True(!UserMemory.IsReadable(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserTop - 1), 2));
        Assert.True(!UserMemory.IsReadable(_proc->PageMapAddress, new VirtualAddress(0xFFFFFFFFFFFFFFFFUL - 4), 16));

        // Page 0 is mapped RW, page 1 is unmapped: cross-boundary must fail
        Assert.True(!UserMemory.IsReadable(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 4090), 16));
        Assert.True(!UserMemory.IsWritable(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 4090), 16));

        byte* src = stackalloc byte[16];
        Assert.True(!UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 4090), src, 16));

        // Map page 1 read-only via MemoryObject
        int roMem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(roMem >= 0);
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)roMem, new VirtualAddress(MemoryLayout.MapRangeStart), 0));

        Assert.True(UserMemory.IsReadable(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart), 4096));
        Assert.True(!UserMemory.IsWritable(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart), 4096));
        Assert.True(!UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart), src, 4));
    }

    [Fact]
    public void MemoryObject_map_unmap_overlap_and_rights_enforcement()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        int m1 = MemoryObject.Create(_proc, 2, 0);
        int m2 = MemoryObject.Create(_proc, 2, 0);
        Assert.True(m1 >= 0 && m2 >= 0);

        Assert.Status(KernelResult.OutOfRange, (int)MemoryObject.Map(_proc, (ulong)m1, new VirtualAddress(MemoryLayout.MapRangeStart + 1), 1));
        Assert.Status(KernelResult.OutOfRange, (int)MemoryObject.Map(_proc, (ulong)m1, new VirtualAddress(MemoryLayout.MapRangeStart - 4096), 1));
        Assert.Status(KernelResult.OutOfRange, (int)MemoryObject.Map(_proc, (ulong)m1, new VirtualAddress(MemoryLayout.MapRangeEnd - 4096), 1));
        Assert.Status(KernelResult.Invalid, (int)MemoryObject.Map(_proc, (ulong)m1, new VirtualAddress(MemoryLayout.MapRangeStart), 2));
        Assert.Status(KernelResult.Invalid, (int)MemoryObject.Unmap(_proc, (ulong)m1));

        // Map m1 at [MapRangeStart + 4096 .. MapRangeStart + 12288)
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)m1, new VirtualAddress(MemoryLayout.MapRangeStart + 4096), 1));
        Assert.Status(KernelResult.Busy, (int)MemoryObject.Map(_proc, (ulong)m1, new VirtualAddress(MemoryLayout.MapRangeStart + 16384), 1));

        // Partial overlaps against page 0 and page 1 of m1 must fail with Busy
        Assert.Status(KernelResult.Busy, (int)MemoryObject.Map(_proc, (ulong)m2, new VirtualAddress(MemoryLayout.MapRangeStart), 1));
        Assert.Status(KernelResult.Busy, (int)MemoryObject.Map(_proc, (ulong)m2, new VirtualAddress(MemoryLayout.MapRangeStart + 8192), 1));

        // Adjacent non-overlapping map at MapRangeEnd - 8192 succeeds
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)m2, new VirtualAddress(MemoryLayout.MapRangeEnd - 8192), 1));

        Assert.Status(KernelResult.Ok, (int)MemoryObject.Unmap(_proc, (ulong)m1));
        Assert.Status(KernelResult.Invalid, (int)MemoryObject.Unmap(_proc, (ulong)m1));

        // Narrow rights to Read-only over channel
        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        SubmissionQueueEntry sendRo = new()
        {
            Arg0 = (ulong)(pair & 0xFFFF),
            Arg4 = (ulong)m1,
            Arg5 = (ulong)HandleRights.Read,
        };
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in sendRo));
        Assert.Equal(1, Channel.Receive(_proc, (ulong)(pair >> 16), new VirtualAddress(MemoryLayout.UserLow)));

        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.True(rec.HandleSlot >= 0);

        Assert.Status(KernelResult.NoCapability, (int)MemoryObject.Map(_proc, (ulong)rec.HandleSlot, new VirtualAddress(MemoryLayout.MapRangeStart), 1));
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)rec.HandleSlot, new VirtualAddress(MemoryLayout.MapRangeStart), 0));
    }

    [Fact]
    public void Mapped_memory_and_surface_left_open_at_process_exit_do_not_leak()
    {
        _proc2 = TestProcess.Create();
        Assert.NotNull(_proc2);

        int mem = MemoryObject.Create(_proc2, 2, 0);
        Assert.True(mem >= 0);
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc2, (ulong)mem, new VirtualAddress(MemoryLayout.MapRangeStart), 1));

        int surf = Surfaces.Create(_proc2, 32, 32);
        Assert.True(surf >= 0);

        // Destroy _proc2 without calling Unmap or Close
        TestProcess.Destroy(_proc2);
        _proc2 = null;
    }

    [OomSweep]
    public void MemoryObject_create_and_map_roll_back_on_oom()
    {
        int slot = MemoryObject.Create(_proc, 4, 0);
        if (slot < 0)
        {
            Assert.True(Oom.Injected);
            Assert.Status(KernelResult.OutOfMemory, slot);
            return;
        }

        KernelResult mapRc = MemoryObject.Map(_proc, (ulong)slot, new VirtualAddress(MemoryLayout.MapRangeStart), 1);
        if (mapRc != KernelResult.Ok)
        {
            Assert.True(Oom.Injected);
            Assert.Status(KernelResult.OutOfMemory, (int)mapRc);
            return;
        }

        Assert.True(!Oom.Injected);
        uint pattern = 0xA55A1234u;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart + 4096), &pattern, 4));

        uint readBack = 0;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart + 4096), &readBack, 4));
        Assert.Equal(pattern, readBack);

        Assert.Status(KernelResult.Ok, (int)MemoryObject.Unmap(_proc, (ulong)slot));
        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, (ulong)slot));
    }
}

public unsafe partial struct SurfaceTests
{
    private Process* _proc;

    public SurfaceTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
    }

    public void Dispose() => TestProcess.Destroy(_proc);

    [Fact]
    public void Surface_create_and_present_validate_dimensions_and_bounds()
    {
        Assert.Status(KernelResult.Invalid, Surfaces.Create(_proc, 0, 10));
        Assert.Status(KernelResult.Invalid, Surfaces.Create(_proc, 10, 0));
        Assert.Status(KernelResult.Invalid, Surfaces.Create(_proc, 4097, 1));
        Assert.Status(KernelResult.Invalid, Surfaces.Create(_proc, 1, 4097));
        Assert.Status(KernelResult.TooBig, Surfaces.Create(_proc, 4096, 4096));

        int nonSurface = MemoryObject.Create(_proc, 1, 0);
        Assert.True(nonSurface >= 0);
        Assert.Status(KernelResult.WrongType, (int)Surfaces.Destroy(_proc, (ulong)nonSurface));
        Assert.Status(KernelResult.WrongType, (int)Surfaces.Present(_proc, new SubmissionQueueEntry { Arg0 = (ulong)nonSurface }));

        int surf = Surfaces.Create(_proc, 16, 16);
        Assert.True(surf >= 0);

        Assert.Status(KernelResult.OutOfRange, (int)Surfaces.Present(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)surf,
            Arg1 = 17,
            Arg2 = 1UL | (1UL << 32),
        }));
        Assert.Status(KernelResult.OutOfRange, (int)Surfaces.Present(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)surf,
            Arg1 = 10,
            Arg2 = 7UL | (1UL << 32),
        }));
        Assert.Status(KernelResult.OutOfRange, (int)Surfaces.Present(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)surf,
            Arg1 = 1UL | (1UL << 32),
            Arg2 = 0xFFFFFFFFUL | (1UL << 32),
        }));

        // Offscreen clip returns Ok without touching visible console
        Assert.Status(KernelResult.Ok, (int)Surfaces.Present(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)surf,
            Arg1 = 0,
            Arg2 = 4UL | (4UL << 32),
            Arg3 = FramebufferConsole.Width,
        }));

        Assert.Status(KernelResult.Ok, (int)Surfaces.Destroy(_proc, (ulong)surf));
        Assert.Status(KernelResult.BadObject, (int)Surfaces.Destroy(_proc, (ulong)surf));
    }

    [OomSweep]
    public void Surface_create_rolls_back_on_oom()
    {
        int surf = Surfaces.Create(_proc, 64, 64);
        if (surf < 0)
        {
            Assert.True(Oom.Injected);
            Assert.Status(KernelResult.OutOfMemory, surf);
            return;
        }

        Assert.True(!Oom.Injected);
        Assert.Status(KernelResult.Ok, (int)Surfaces.Destroy(_proc, (ulong)surf));
    }
}

public unsafe partial struct ChannelAbuseTests
{
    private Process* _proc;
    private Process* _proc2;

    public ChannelAbuseTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
        _proc2 = null;
    }

    public void Dispose()
    {
        TestProcess.Destroy(_proc2);
        TestProcess.Destroy(_proc);
    }

    [Fact]
    public void Channel_ring_wraparound_preserves_order_and_48_byte_payloads()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        int a = pair & 0xFFFF;
        int b = pair >> 16;

        byte* payload = stackalloc byte[48];
        ChannelMessageRecord rec = default;
        uint nextSent = 0;
        uint nextRecv = 0;

        for (int round = 0; round < 10; round++)
        {
            while (nextSent - nextRecv < Channel.QueueCapacity)
            {
                for (int k = 0; k < 48; k++) payload[k] = (byte)((nextSent * 7 + (uint)k) & 0xFF);
                Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), payload, 48));

                SubmissionQueueEntry sqe = new()
                {
                    Arg0 = (ulong)a,
                    Arg1 = MemoryLayout.UserLow,
                    Arg2 = 48,
                    Arg3 = nextSent,
                    Arg4 = 0xFFFF,
                };
                Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in sqe));
                nextSent++;
            }

            var overflow = TestProcess.SendEntry(a, MemoryLayout.UserLow, 0);
            Assert.Status(KernelResult.Full, (int)Channel.Send(_proc, in overflow));

            for (int drain = 0; drain < 11; drain++)
            {
                Assert.Equal(1, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow + 256)));
                Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), &rec, (ulong)sizeof(ChannelMessageRecord)));
                Assert.Equal(nextRecv, rec.Type);
                Assert.Equal(48u, rec.Length);
                Assert.Equal(-1, rec.HandleSlot);
                for (int k = 0; k < 48; k++)
                {
                    Assert.Equal((byte)((nextRecv * 7 + (uint)k) & 0xFF), rec.Data[k]);
                }
                nextRecv++;
            }
        }

        while (nextRecv < nextSent)
        {
            Assert.Equal(1, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow + 256)));
            Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), &rec, (ulong)sizeof(ChannelMessageRecord)));
            Assert.Equal(nextRecv, rec.Type);
            nextRecv++;
        }

        Assert.Equal(0, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow + 256)));
    }

    [Fact]
    public void Channel_receive_preserves_message_and_handle_when_handle_table_full()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        int a = pair & 0xFFFF;
        int b = pair >> 16;

        int mem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem >= 0);
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)mem, new VirtualAddress(MemoryLayout.MapRangeStart), 1));
        uint magic = 0x55AA33CCu;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart), &magic, 4));
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Unmap(_proc, (ulong)mem));

        SubmissionQueueEntry send = new()
        {
            Arg0 = (ulong)a,
            Arg3 = 99,
            Arg4 = (ulong)mem,
        };
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in send));

        // Fill remaining 61 handle slots (slots 3..63)
        for (int i = 0; i < 30; i++)
        {
            Assert.True(Channel.Create(_proc) >= 0);
        }
        int lastSlot = MemoryObject.Create(_proc, 1, 0);
        Assert.Equal(63, lastSlot);

        Assert.Status(KernelResult.Busy, Channel.Create(_proc));
        Assert.Status(KernelResult.Busy, MemoryObject.Create(_proc, 1, 0));

        // Receive must fail cleanly with Busy without losing the queued message or attached handle
        Assert.Status(KernelResult.Busy, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow)));

        // Free 1 slot and retry
        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, 63));
        Assert.Equal(1, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow)));

        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.Equal(99u, rec.Type);
        Assert.Equal(63, rec.HandleSlot);

        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)rec.HandleSlot, new VirtualAddress(MemoryLayout.MapRangeStart + 0x10000), 0));
        uint readBack = 0;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart + 0x10000), &readBack, 4));
        Assert.Equal(magic, readBack);
    }

    [Fact]
    public void Channel_rejects_self_transfer_and_faults_cleanly_without_dropping_data()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        int a = pair & 0xFFFF;
        int b = pair >> 16;

        // Sending either endpoint of a channel over itself is rejected
        Assert.Status(KernelResult.Invalid, (int)Channel.Send(_proc, new SubmissionQueueEntry { Arg0 = (ulong)a, Arg4 = (ulong)a }));
        Assert.Status(KernelResult.Invalid, (int)Channel.Send(_proc, new SubmissionQueueEntry { Arg0 = (ulong)a, Arg4 = (ulong)b }));

        int mem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem >= 0);

        // Faulting Send leaves channel queue and attached handle intact
        Assert.Status(KernelResult.Fault, (int)Channel.Send(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)a,
            Arg1 = MemoryLayout.UserLow + 0x5000,
            Arg2 = 8,
            Arg3 = 123,
            Arg4 = (ulong)mem,
        }));
        Assert.True(!_proc->Handles.GetPointer(mem)->IsNone);

        // Valid Send, then close sender before receiver drains
        ulong tag = 0x1122334455667788UL;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &tag, 8));
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)a,
            Arg1 = MemoryLayout.UserLow,
            Arg2 = 8,
            Arg3 = 123,
            Arg4 = (ulong)mem,
        }));
        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, (ulong)a));

        // Faulting Receive must not drop the queued message
        Assert.Status(KernelResult.Fault, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow + 0x5000)));

        // Valid Receive drains message + handle, then subsequent Receive reports Closed
        Assert.Equal(1, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow + 256)));
        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.Equal(123u, rec.Type);
        Assert.Equal(8u, rec.Length);
        Assert.True(rec.HandleSlot >= 0);
        Assert.Equal(tag, *(ulong*)rec.Data);

        Assert.Status(KernelResult.Closed, Channel.Receive(_proc, (ulong)b, new VirtualAddress(MemoryLayout.UserLow + 256)));
    }

    [Fact]
    public void Shared_memory_transferred_across_processes_outlives_sender()
    {
        _proc2 = TestProcess.Create();
        Assert.NotNull(_proc2);
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        TestProcess.MapUserPage(_proc2, MemoryLayout.UserLow);

        Assert.True(Channel.CreatePair(_proc->Handles.GetPointer(0), _proc2->Handles.GetPointer(0)));
        int mem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem >= 0);
        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)mem, new VirtualAddress(MemoryLayout.MapRangeStart), 1));

        uint val = 0xDEADC0DEu;
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart), &val, 4));
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, new SubmissionQueueEntry { Arg0 = 0, Arg4 = (ulong)mem }));

        // Sender unmaps and closes completely
        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, (ulong)mem));
        Assert.Status(KernelResult.Ok, (int)HandleTable.Close(_proc, 0));

        // Receiver still receives the shared MemoryObject and observes the written bytes
        Assert.Equal(1, Channel.Receive(_proc2, 0, new VirtualAddress(MemoryLayout.UserLow)));
        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc2->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.True(rec.HandleSlot >= 0);

        Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc2, (ulong)rec.HandleSlot, new VirtualAddress(MemoryLayout.MapRangeStart + 0x2000), 0));
        uint readBack = 0;
        Assert.True(UserMemory.CopyFromUser(_proc2->PageMapAddress, new VirtualAddress(MemoryLayout.MapRangeStart + 0x2000), &readBack, 4));
        Assert.Equal(val, readBack);
    }
}

public unsafe partial struct WaitAnyAndHandleTests
{
    private Process* _proc;
    private Process* _proc2;

    public WaitAnyAndHandleTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
        _proc2 = null;
    }

    public void Dispose()
    {
        TestProcess.Destroy(_proc2);
        TestProcess.Destroy(_proc);
    }

    [Fact]
    public void WaitAny_validates_all_bits_before_arming_any_waiter()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        int pair = Channel.Create(_proc);
        Assert.True(pair >= 0);
        int c0 = pair & 0xFFFF;
        int c1 = pair >> 16;

        int mem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem >= 0);

        Assert.Status(KernelResult.Invalid, WaitAny.Wait(_proc, 0));
        Assert.Status(KernelResult.BadObject, WaitAny.Wait(_proc, 1UL << 63));
        Assert.Status(KernelResult.WrongType, WaitAny.Wait(_proc, 1UL << mem));

        // Valid channel (c0) + invalid handle (mem) must fail with zero side effects on c0
        Assert.Status(KernelResult.WrongType, WaitAny.Wait(_proc, (1UL << c0) | (1UL << mem)));
        Assert.Equal(0UL, _proc->WaitSet);
        _proc2 = TestProcess.Create();
        Assert.NotNull(_proc2);
        Handle* c0Handle = _proc->Handles.GetPointer(c0);
        Assert.Equal(0, c0Handle->AsChannel()->ArmOrCheckReady(_proc2, c0Handle->Side));
        c0Handle->AsChannel()->CancelWait(_proc2, c0Handle->Side);
        Assert.Equal(MemoryLayout.WaitAnyParked, WaitAny.Wait(_proc, 1UL << c0));
        Assert.Status(KernelResult.Busy, WaitAny.Wait(_proc, 1UL << c1));
        _proc->UnparkAllWaiters();
        Assert.Equal(0UL, _proc->WaitSet);

        // Send-only channel without Receive right must be rejected
        int pair2 = Channel.Create(_proc);
        Assert.True(pair2 >= 0);
        int x0 = pair2 & 0xFFFF;
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, new SubmissionQueueEntry
        {
            Arg0 = (ulong)c0,
            Arg4 = (ulong)x0,
            Arg5 = (ulong)HandleRights.Send,
        }));
        Assert.Equal(1, Channel.Receive(_proc, (ulong)c1, new VirtualAddress(MemoryLayout.UserLow)));

        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.True(rec.HandleSlot >= 0);

        Assert.Status(KernelResult.NoCapability, WaitAny.Wait(_proc, 1UL << rec.HandleSlot));
    }

    [Fact]
    public void WaitAny_when_later_slot_ready_disarms_earlier_slots()
    {
        int p1 = Channel.Create(_proc);
        int p2 = Channel.Create(_proc);
        Assert.True(p1 >= 0 && p2 >= 0);

        int a1 = p1 >> 16;
        int b0 = p2 & 0xFFFF;
        int b1 = p2 >> 16;

        var sqe = TestProcess.SendEntry(b0, 0, 0);
        Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in sqe));

        int readySlot = WaitAny.Wait(_proc, (1UL << a1) | (1UL << b1));
        Assert.Equal(b1, readySlot);
        Assert.Equal(0UL, _proc->WaitSet);

        _proc2 = TestProcess.Create();
        Assert.NotNull(_proc2);
        Handle* a1Handle = _proc->Handles.GetPointer(a1);
        Assert.Equal(0, a1Handle->AsChannel()->ArmOrCheckReady(_proc2, a1Handle->Side));
        a1Handle->AsChannel()->CancelWait(_proc2, a1Handle->Side);
    }

    [Fact]
    public void WaitAny_handles_duplicate_process_handles_and_already_exited_child()
    {
        _proc2 = TestProcess.Create();
        Assert.NotNull(_proc2);

        Processor.Xadd(&_proc2->Reference->RefCount, 1u);
        _proc->Handles[0] = Handle.CreateProcess(_proc2->Reference, HandleRights.Wait | HandleRights.Transfer);
        Processor.Xadd(&_proc2->Reference->RefCount, 1u);
        _proc->Handles[1] = Handle.CreateProcess(_proc2->Reference, HandleRights.Wait);

        // Live child parks cleanly even with two handles to the same ProcessReference
        Assert.Equal(MemoryLayout.WaitAnyParked, WaitAny.Wait(_proc, (1UL << 0) | (1UL << 1)));
        _proc->UnparkAllWaiters();

        // Destroy _proc2, then WaitAny returns slot 0 immediately
        TestProcess.Destroy(_proc2);
        _proc2 = null;

        Assert.Equal(0, WaitAny.Wait(_proc, (1UL << 0) | (1UL << 1)));
        Assert.Equal(0UL, _proc->WaitSet);
    }

    [Fact]
    public void HandleTable_boundary_slots_and_invalid_ops()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        Assert.Status(KernelResult.BadObject, (int)HandleTable.Close(_proc, 0));
        Assert.Status(KernelResult.BadObject, (int)HandleTable.Close(_proc, 63));
        Assert.Status(KernelResult.BadObject, (int)HandleTable.Close(_proc, 64));
        Assert.Status(KernelResult.BadObject, (int)HandleTable.Close(_proc, 0xFFFFFFFFFFFFFFFFUL));
        Assert.Status(KernelResult.BadObject, (int)HandleTable.GetInfo(_proc, 64, new VirtualAddress(MemoryLayout.UserLow)));

        int mem = MemoryObject.Create(_proc, 1, 0);
        Assert.True(mem >= 0);
        Assert.Status(KernelResult.Fault, (int)HandleTable.GetInfo(_proc, (ulong)mem, VirtualAddress.Zero));
        Assert.Status(KernelResult.WrongType, InterruptObject.Acknowledge(_proc, (ulong)mem));
        Assert.Status(KernelResult.WrongType, PciDevices.BindIrq(_proc, (ulong)mem, 0));
    }
}

public unsafe partial struct InitrdAndCapabilityTests
{
    private Process* _proc;

    public InitrdAndCapabilityTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
    }

    public void Dispose() => TestProcess.Destroy(_proc);

    [Fact]
    public void Untrusted_process_is_denied_privileged_ops()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        Assert.True(!_proc->IsTrusted);

        Assert.Status(KernelResult.NoCapability, InputRouter.Open(_proc));
        Assert.Status(KernelResult.NoCapability, InputRouter.OpenSink(_proc));
        Assert.Status(KernelResult.NoCapability, PciDevices.List(_proc, 0, new VirtualAddress(MemoryLayout.UserLow)));
        Assert.Status(KernelResult.NoCapability, PciDevices.Open(_proc, 0xFFFFFFFFu, 0, 0));
    }

    [Fact]
    public void Trusted_process_validates_device_list_and_input_sink_bounds()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        _proc->IsTrusted = true;

        int sink = InputRouter.OpenSink(_proc);
        Assert.True(sink >= 0);

        // Invalid input events must be rejected without touching the keyboard queue
        Assert.Status(KernelResult.Invalid, (int)InputRouter.Post(_proc, new SubmissionQueueEntry { Arg0 = (ulong)sink, Arg1 = 99, Arg2 = 'a', Arg3 = 0 }));
        Assert.Status(KernelResult.Invalid, (int)InputRouter.Post(_proc, new SubmissionQueueEntry { Arg0 = (ulong)sink, Arg1 = InputEventType.KeyDown, Arg2 = 0, Arg3 = 0 }));
        Assert.Status(KernelResult.Invalid, (int)InputRouter.Post(_proc, new SubmissionQueueEntry { Arg0 = (ulong)sink, Arg1 = InputEventType.KeyDown, Arg2 = 0x200, Arg3 = 0 }));
        Assert.Status(KernelResult.Invalid, (int)InputRouter.Post(_proc, new SubmissionQueueEntry { Arg0 = (ulong)sink, Arg1 = InputEventType.KeyDown, Arg2 = 'a', Arg3 = 8 }));

        // Device list buffer validation
        Assert.Status(KernelResult.Fault, PciDevices.List(_proc, 0, VirtualAddress.Zero));
        Assert.Equal(0, PciDevices.List(_proc, PciDevices.Count, new VirtualAddress(MemoryLayout.UserLow)));
        if (PciDevices.Count > 0)
        {
            int roMem = MemoryObject.Create(_proc, 1, 0);
            Assert.True(roMem >= 0);
            Assert.Status(KernelResult.Ok, (int)MemoryObject.Map(_proc, (ulong)roMem, new VirtualAddress(MemoryLayout.MapRangeStart), 0));
            Assert.Status(KernelResult.Fault, PciDevices.List(_proc, 0, new VirtualAddress(MemoryLayout.MapRangeStart)));
            Assert.Equal(1, PciDevices.List(_proc, 0, new VirtualAddress(MemoryLayout.UserLow)));
        }

        Assert.Status(KernelResult.Invalid, PciDevices.Open(_proc, 0xFFFFFFFFu, 0, flags: 1));
        Assert.Status(KernelResult.NotFound, PciDevices.Open(_proc, 0xDEADBEu, 0, 0));
    }

    [Fact]
    public void Initrd_rejects_traversal_oversized_paths_and_bad_seeks()
    {
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);
        Initrd.InitializeRootHandle(_proc->Handles.GetPointer(0));

        byte* path = stackalloc byte[32];
        path[0] = (byte)'.';
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), path, 1));
        Assert.Status(KernelResult.Invalid, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow), 1, 0));

        path[1] = (byte)'.';
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), path, 2));
        Assert.Status(KernelResult.Invalid, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow), 2, 0));

        path[0] = (byte)'a'; path[1] = (byte)'/'; path[2] = (byte)'b';
        Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), path, 3));
        Assert.Status(KernelResult.NotFound, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow), 3, 0));

        Assert.Status(KernelResult.TooBig, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow), 256, 0));
        Assert.Status(KernelResult.Invalid, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow), 1, 2));
        Assert.Status(KernelResult.Fault, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow + 0x3000), 4, 0));

        // Directory without Lookup right
        _proc->Handles[0].Rights = HandleRights.Read;
        Assert.Status(KernelResult.NoCapability, InitrdFiles.OpenAt(_proc, 0, new VirtualAddress(MemoryLayout.UserLow), 0, 0));

        // Synthetic file handle for Seek boundary checks
        Handle* f = _proc->Handles.GetPointer(1);
        *f = default;
        f->Kind = HandleKind.File;
        f->Rights = HandleRights.Read;
        f->Generation = Initrd.RamGeneration;
        f->Size = 100;

        Assert.Equal(50, InitrdFiles.Seek(_proc, 1, 50, 0));
        Assert.Equal(75, InitrdFiles.Seek(_proc, 1, 25, 1));
        Assert.Equal(90, InitrdFiles.Seek(_proc, 1, -10, 2));
        Assert.Status(KernelResult.OutOfRange, InitrdFiles.Seek(_proc, 1, -1, 0));
        Assert.Status(KernelResult.OutOfRange, InitrdFiles.Seek(_proc, 1, 101, 0));
        Assert.Status(KernelResult.OutOfRange, InitrdFiles.Seek(_proc, 1, 0, 3));
        Assert.Status(KernelResult.OutOfRange, InitrdFiles.Seek(_proc, 1, 0x7FFFFFFFFFFFFFFFL, 1));
    }
}

public static unsafe partial class PagingAndAllocatorStressTests
{
    [Fact]
    public static void AddressSpace_pcid_recycle_and_unmap_has_no_leaks()
    {
        ulong tablesBefore = PageTables.TablePageCount;
        ulong framesBefore = PhysicalMemoryAllocator.FreeFrames;

        // 1. Sequential recycle past MaxPcid (64)
        for (int iter = 0; iter < 80; iter++)
        {
            PhysicalAddress pml4 = PageTables.CreateAddressSpace();
            Assert.True(!pml4.IsZero);

            PhysicalAddress frame = PhysicalMemoryAllocator.AllocatePage();
            Assert.True(!frame.IsZero);

            var lowVa = new VirtualAddress(1UL << 39);
            var topVa = new VirtualAddress((1UL << 47) - PhysicalMemoryAllocator.PageSize);

            Assert.Equal(PageResult.OutOfRange, PageTables.MapUser(pml4, new VirtualAddress((1UL << 39) - 4096), frame, UserMappingFlags.Write));
            Assert.Equal(PageResult.OutOfRange, PageTables.MapUser(pml4, new VirtualAddress(1UL << 47), frame, UserMappingFlags.Write));
            Assert.Equal(PageResult.Misaligned, PageTables.MapUser(pml4, new VirtualAddress((1UL << 39) + 1), frame, UserMappingFlags.Write));

            Assert.Equal(PageResult.Ok, PageTables.MapUser(pml4, lowVa, frame, UserMappingFlags.Write));
            Assert.Equal(PageResult.Ok, PageTables.MapUser(pml4, topVa, frame, UserMappingFlags.None));
            Assert.True(PageTables.IsMapped(pml4, lowVa));
            Assert.True(PageTables.IsMapped(pml4, topVa));

            Assert.Equal(PageResult.Ok, PageTables.Unmap(pml4, lowVa));
            Assert.Equal(PageResult.NotMapped, PageTables.Unmap(pml4, lowVa));
            Assert.True(!PageTables.IsMapped(pml4, lowVa));

            PageTables.FreeAddressSpace(pml4);
            PhysicalMemoryAllocator.Free(frame, 1);
        }

        // 2. More than MaxPcid (64) simultaneous address spaces
        const int Simultaneous = 68;
        ulong* rawSpaces = stackalloc ulong[Simultaneous];
        for (int i = 0; i < Simultaneous; i++)
        {
            var pml4 = PageTables.CreateAddressSpace();
            Assert.True(!pml4.IsZero);
            rawSpaces[i] = pml4.Value;
        }
        for (int i = 0; i < Simultaneous; i++)
        {
            PageTables.FreeAddressSpace(new PhysicalAddress(rawSpaces[i]));
        }

        Assert.Equal(tablesBefore, PageTables.TablePageCount);
        Assert.Equal(framesBefore, PhysicalMemoryAllocator.FreeFrames);
    }

    [Fact]
    public static void PhysicalAllocator_edge_cases_and_fragmentation()
    {
        ulong freeBefore = PhysicalMemoryAllocator.FreeFrames;

        Assert.True(PhysicalMemoryAllocator.AllocateContiguousPages(0).IsZero);
        Assert.True(PhysicalMemoryAllocator.AllocateContiguousPages(freeBefore + 1).IsZero);

        PhysicalMemoryAllocator.Free(PhysicalAddress.Zero, 16);
        PhysicalMemoryAllocator.Free(new PhysicalAddress(0x000F_FFFF_FFFF_0000UL), 8);
        Assert.Equal(freeBefore, PhysicalMemoryAllocator.FreeFrames);

        ulong* rawPages = stackalloc ulong[64];
        for (int i = 0; i < 64; i++)
        {
            var p = PhysicalMemoryAllocator.AllocatePage();
            Assert.True(!p.IsZero);
            rawPages[i] = p.Value;
        }

        for (int i = 0; i < 64; i += 2) PhysicalMemoryAllocator.Free(new PhysicalAddress(rawPages[i]), 1);
        var contig = PhysicalMemoryAllocator.AllocateContiguousPages(16);
        Assert.True(!contig.IsZero);

        PhysicalMemoryAllocator.Free(contig, 16);
        for (int i = 1; i < 64; i += 2) PhysicalMemoryAllocator.Free(new PhysicalAddress(rawPages[i]), 1);

        Assert.Equal(freeBefore, PhysicalMemoryAllocator.FreeFrames);
    }

    [Fact]
    public static void KernelHeap_reallocate_oversized_preserves_original_and_integrity()
    {
        void* z = KernelHeap.Allocate(0);
        Assert.NotNull(z);
        KernelHeap.Free(z);
        KernelHeap.Free(null);

        Assert.True(KernelHeap.Allocate(KernelHeap.TotalBytes) == null);

        byte* p = (byte*)KernelHeap.Reallocate(null, 32);
        Assert.NotNull(p);
        for (int i = 0; i < 32; i++) p[i] = (byte)(0xA0 + i);

        p = (byte*)KernelHeap.Reallocate(p, 16);
        Assert.NotNull(p);
        for (int i = 0; i < 16; i++) Assert.Equal((byte)(0xA0 + i), p[i]);

        p = (byte*)KernelHeap.Reallocate(p, 512);
        Assert.NotNull(p);
        for (int i = 0; i < 16; i++) Assert.Equal((byte)(0xA0 + i), p[i]);

        Assert.True(KernelHeap.Reallocate(p, KernelHeap.TotalBytes) == null);
        for (int i = 0; i < 16; i++) Assert.Equal((byte)(0xA0 + i), p[i]);

        KernelHeap.Free(p);
        Assert.True(KernelHeap.VerifyIntegrity());
    }
}

public unsafe partial struct SmpTortureTests
{
    private struct PingPongState
    {
        public Process* Proc2;
        public uint Rounds;
        public uint Stop;
        public uint Done;
        public int WorkerError;
    }

    private struct MutexContentionState
    {
        public Mutex Lock;
        public ulong CounterA;
        public ulong CounterB;
        public uint InvariantFailures;
        public uint AllocFailures;
        public uint DoneCount;
    }

    private struct MultiWaitState
    {
        public Channel* ChannelB;
        public uint Done;
    }

    private Process* _proc;
    private PingPongState* _pingPong;
    private MutexContentionState* _mutexState;

    public SmpTortureTests()
    {
        _proc = TestProcess.Create();
        Assert.NotNull(_proc);
        _pingPong = null;
        _mutexState = null;
    }

    public void Dispose()
    {
        if (_pingPong != null)
        {
            Processor.Xchg(&_pingPong->Stop, 1u);
            if (_proc != null && _proc->Handles.TryGet(0, out _))
            {
                HandleTable.Close(_proc, 0);
            }
            while (Processor.Xadd(&_pingPong->Done, 0u) == 0) Scheduler.Sleep(1);
            while (Scheduler.Reap()) Scheduler.Sleep(1);
            TestProcess.Destroy(_pingPong->Proc2);
            KernelHeap.Free(_pingPong);
            _pingPong = null;
        }

        if (_mutexState != null)
        {
            while (Processor.Xadd(&_mutexState->DoneCount, 0u) < 6) Scheduler.Sleep(1);
            while (Scheduler.Reap()) Scheduler.Sleep(1);
            KernelHeap.Free(_mutexState);
            _mutexState = null;
        }

        TestProcess.Destroy(_proc);
    }

    [Fact, Cpus(Min = 2), NoLeakCheck]
    public void Channel_ping_pong_200_rounds_cross_cpu()
    {
        Assert.True(Processor.Count >= 2);
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        Process* proc2 = TestProcess.Create();
        Assert.NotNull(proc2);
        TestProcess.MapUserPage(proc2, MemoryLayout.UserLow);

        Assert.True(Channel.CreatePair(_proc->Handles.GetPointer(0), proc2->Handles.GetPointer(0)));

        _pingPong = KernelHeap.AllocateZeroed<PingPongState>();
        Assert.NotNull(_pingPong);
        _pingPong->Proc2 = proc2;
        _pingPong->Rounds = 200;

        _proc->MainThread = Scheduler.Current;
        Thread* worker = Scheduler.Create((void*)(delegate*<ulong, void>)&PingPongWorker, (ulong)_pingPong);
        Assert.NotNull(worker);

        ChannelMessageRecord rec = default;
        for (uint i = 0; i < _pingPong->Rounds; i++)
        {
            ulong payload = 0xDEAD000000000000UL | i;
            Assert.True(UserMemory.CopyToUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &payload, 8));

            SubmissionQueueEntry send = new()
            {
                Arg0 = 0,
                Arg1 = MemoryLayout.UserLow,
                Arg2 = 8,
                Arg3 = i * 2,
                Arg4 = 0xFFFF,
            };
            Assert.Status(KernelResult.Ok, (int)Channel.Send(_proc, in send));

            int parked = Channel.Wait(_proc, 0);
            if (parked == 1)
            {
                if (Scheduler.ParkIf(&_proc->DoneQueue, &_proc->WaitMask))
                    Scheduler.Yield();
                _proc->UnparkAllWaiters();
            }
            else
            {
                Assert.Equal(0, parked);
            }

            Assert.Equal(1, Channel.Receive(_proc, 0, new VirtualAddress(MemoryLayout.UserLow + 256)));
            Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), &rec, (ulong)sizeof(ChannelMessageRecord)));
            Assert.Equal(i * 2 + 1, rec.Type);
            Assert.Equal(8u, rec.Length);
            Assert.Equal(~payload, *(ulong*)rec.Data);
        }

        while (Processor.Xadd(&_pingPong->Done, 0u) == 0) Scheduler.Sleep(1);
        Assert.Equal(0, _pingPong->WorkerError);

        _proc->MainThread = null;
        while (Scheduler.Reap()) Scheduler.Sleep(1);
        TestProcess.Destroy(_pingPong->Proc2);
        KernelHeap.Free(_pingPong);
        _pingPong = null;
    }

    private static void PingPongWorker(ulong rawState)
    {
        PingPongState* s = (PingPongState*)rawState;
        Process* p2 = s->Proc2;
        p2->MainThread = Scheduler.Current;

        ChannelMessageRecord rec = default;
        for (uint i = 0; i < s->Rounds && Processor.Xadd(&s->Stop, 0u) == 0; i++)
        {
            int parked = Channel.Wait(p2, 0);
            if (parked == 1)
            {
                if (Scheduler.ParkIf(&p2->DoneQueue, &p2->WaitMask))
                    Scheduler.Yield();
                p2->UnparkAllWaiters();
            }
            else if (parked < 0)
            {
                s->WorkerError = parked;
                break;
            }

            int r = Channel.Receive(p2, 0, new VirtualAddress(MemoryLayout.UserLow));
            if (r != 1)
            {
                s->WorkerError = r == 0 ? -900 : r;
                break;
            }

            if (!UserMemory.CopyFromUser(p2->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)))
            {
                s->WorkerError = -901;
                break;
            }

            if (rec.Type != i * 2 || rec.Length != 8)
            {
                s->WorkerError = -902;
                break;
            }

            ulong reply = ~(*(ulong*)rec.Data);
            if (!UserMemory.CopyToUser(p2->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow + 256), &reply, 8))
            {
                s->WorkerError = -903;
                break;
            }

            SubmissionQueueEntry send = new()
            {
                Arg0 = 0,
                Arg1 = MemoryLayout.UserLow + 256,
                Arg2 = 8,
                Arg3 = i * 2 + 1,
                Arg4 = 0xFFFF,
            };
            KernelResult sr = Channel.Send(p2, in send);
            if (sr != KernelResult.Ok)
            {
                s->WorkerError = (int)sr;
                break;
            }
        }

        p2->MainThread = null;
        Processor.Xchg(&s->Done, 1u);
    }

    [Fact, Cpus(Min = 2), NoLeakCheck]
    public void Mutex_and_heap_contention_across_cpus()
    {
        Assert.True(Processor.Count >= 2);
        _mutexState = KernelHeap.AllocateZeroed<MutexContentionState>();
        Assert.NotNull(_mutexState);

        for (int t = 0; t < 6; t++)
        {
            Thread* w = Scheduler.Create((void*)(delegate*<ulong, void>)&MutexHeapWorker, (ulong)_mutexState);
            Assert.NotNull(w);
        }

        while (Processor.Xadd(&_mutexState->DoneCount, 0u) < 6) Scheduler.Sleep(1);
        while (Scheduler.Reap()) Scheduler.Sleep(1);

        Assert.Equal(0u, _mutexState->InvariantFailures);
        Assert.Equal(0u, _mutexState->AllocFailures);
        Assert.Equal(6UL * 150UL, _mutexState->CounterA);
        Assert.Equal(6UL * 150UL, _mutexState->CounterB);
        Assert.True(KernelHeap.VerifyIntegrity());

        KernelHeap.Free(_mutexState);
        _mutexState = null;
    }

    private static void MutexHeapWorker(ulong rawState)
    {
        MutexContentionState* s = (MutexContentionState*)rawState;

        for (int i = 0; i < 150; i++)
        {
            byte* block = (byte*)KernelHeap.Allocate((ulong)(32 + (i & 7) * 64));
            if (block == null)
            {
                Processor.Xadd(&s->AllocFailures, 1u);
            }
            else
            {
                block[0] = (byte)i;
                byte* grown = (byte*)KernelHeap.Reallocate(block, 600);
                if (grown == null || grown[0] != (byte)i)
                {
                    Processor.Xadd(&s->AllocFailures, 1u);
                    if (grown != null) KernelHeap.Free(grown);
                    else KernelHeap.Free(block);
                }
                else
                {
                    KernelHeap.Free(grown);
                }
            }

            using (Mutex.Enter(&s->Lock))
            {
                if (s->CounterA != s->CounterB)
                {
                    Processor.Xadd(&s->InvariantFailures, 1u);
                }
                s->CounterA++;
                if ((i & 15) == 0) Scheduler.Yield();
                s->CounterB++;
            }
        }

        Processor.Xadd(&s->DoneCount, 1u);
    }

    [Fact, Cpus(Min = 2), NoLeakCheck]
    public void WaitAny_multi_channel_cross_cpu_wakeup_disarms_silent_channel()
    {
        Assert.True(Processor.Count >= 2);
        TestProcess.MapUserPage(_proc, MemoryLayout.UserLow);

        int p1 = Channel.Create(_proc);
        int p2 = Channel.Create(_proc);
        Assert.True(p1 >= 0 && p2 >= 0);

        int silentSlot = p1 >> 16;
        int wokenSlot = p2 >> 16;

        MultiWaitState* state = Scope.Allocate<MultiWaitState>();
        Assert.NotNull(state);
        state->ChannelB = _proc->Handles[wokenSlot].AsChannel();
        state->Done = 0;

        _proc->MainThread = Scheduler.Current;
        Thread* waker = Scheduler.Create((void*)(delegate*<ulong, void>)&MultiWaitWaker, (ulong)state);
        Assert.NotNull(waker);

        int status = WaitAny.Wait(_proc, (1UL << silentSlot) | (1UL << wokenSlot));
        if (status == MemoryLayout.WaitAnyParked)
        {
            if (Scheduler.ParkIf(&_proc->DoneQueue, &_proc->WaitMask))
                Scheduler.Yield();
            _proc->UnparkAllWaiters();
        }
        else
        {
            Assert.Equal(wokenSlot, status);
        }

        Assert.Equal(0UL, _proc->WaitSet);
        Assert.Equal(1, Channel.Receive(_proc, (ulong)wokenSlot, new VirtualAddress(MemoryLayout.UserLow)));

        ChannelMessageRecord rec = default;
        Assert.True(UserMemory.CopyFromUser(_proc->PageMapAddress, new VirtualAddress(MemoryLayout.UserLow), &rec, (ulong)sizeof(ChannelMessageRecord)));
        Assert.Equal(4242u, rec.Type);

        Process* probe = TestProcess.Create();
        Assert.NotNull(probe);
        Handle* silentHandle = _proc->Handles.GetPointer(silentSlot);
        int probeRc = silentHandle->AsChannel()->ArmOrCheckReady(probe, silentHandle->Side);
        silentHandle->AsChannel()->CancelWait(probe, silentHandle->Side);
        TestProcess.Destroy(probe);
        Assert.Equal(0, probeRc);

        while (Processor.Xadd(&state->Done, 0u) == 0) Scheduler.Sleep(1);
        _proc->MainThread = null;
        while (Scheduler.Reap()) Scheduler.Sleep(1);
    }

    private static void MultiWaitWaker(ulong rawState)
    {
        MultiWaitState* s = (MultiWaitState*)rawState;
        Scheduler.Sleep(10);
        uint word = 0xFEEDFACEu;
        s->ChannelB->SendFromKernel(side: 0, messageType: 4242, &word, 1);
        Processor.Xchg(&s->Done, 1u);
    }
}

public static unsafe partial class ChannelSecurityTests
{
    [Fact]
    public static void Channel_reference_cycle_does_not_leak_kernel_heap()
    {
        ulong heapBefore = KernelHeap.UsedBytes;

        Process* p = TestProcess.Create();
        Assert.NotNull(p);

        int p1 = Channel.Create(p);
        int p2 = Channel.Create(p);
        Assert.True(p1 >= 0 && p2 >= 0);

        int a0 = p1 & 0xFFFF, a1 = p1 >> 16;
        int b0 = p2 & 0xFFFF, b1 = p2 >> 16;

        // Cross-channel cycle: b1 queued in a0, a1 queued in b0
        KernelResult s1 = Channel.Send(p, new SubmissionQueueEntry { Arg0 = (ulong)a0, Arg4 = (ulong)b1 });
        if (s1 == KernelResult.Ok)
        {
            KernelResult s2 = Channel.Send(p, new SubmissionQueueEntry { Arg0 = (ulong)b0, Arg4 = (ulong)a1 });
            if (s2 != KernelResult.Ok)
            {
                HandleTable.Close(p, (ulong)a1);
            }
        }
        else
        {
            HandleTable.Close(p, (ulong)b1);
            HandleTable.Close(p, (ulong)a1);
        }

        HandleTable.Close(p, (ulong)a0);
        HandleTable.Close(p, (ulong)b0);

        TestProcess.Destroy(p);
        Assert.Equal(heapBefore, KernelHeap.UsedBytes);
    }

    [Fact]
    public static void Channel_two_process_cycle_does_not_leak_kernel_heap()
    {
        ulong heapBefore = KernelHeap.UsedBytes;

        Process* pA = TestProcess.Create();
        Assert.NotNull(pA);
        Process* pB = TestProcess.Create();
        if (pB == null)
        {
            TestProcess.Destroy(pA);
            Assert.NotNull(pB);
        }

        // Channel 0: pA[0] <-> pB[0], Channel 1: pA[1] <-> pB[1]
        Assert.True(Channel.CreatePair(pA->Handles.GetPointer(0), pB->Handles.GetPointer(0)));
        Assert.True(Channel.CreatePair(pA->Handles.GetPointer(1), pB->Handles.GetPointer(1)));

        // Cross-process cycle: pA queues pA[1] into pA[0]; pB queues pB[0] into pB[1]
        KernelResult s1 = Channel.Send(pA, new SubmissionQueueEntry { Arg0 = 0, Arg4 = 1 });
        KernelResult s2 = Channel.Send(pB, new SubmissionQueueEntry { Arg0 = 1, Arg4 = 0 });

        if (s1 != KernelResult.Ok) HandleTable.Close(pA, 1);
        if (s2 != KernelResult.Ok) HandleTable.Close(pB, 0);
        HandleTable.Close(pA, 0);
        HandleTable.Close(pB, 1);

        TestProcess.Destroy(pA);
        TestProcess.Destroy(pB);

        Assert.Equal(heapBefore, KernelHeap.UsedBytes);
    }

    [Fact]
    public static void Channel_nested_in_flight_chain_is_bounded_and_freed_without_overflow()
    {
        ulong heapBefore = KernelHeap.UsedBytes;

        Process* p = TestProcess.Create();
        Assert.NotNull(p);

        int pair = Channel.Create(p);
        Assert.True(pair >= 0);
        int p0 = pair & 0xFFFF;
        int p1 = pair >> 16;

        int depth = 0;
        KernelResult stop = KernelResult.Ok;
        for (; depth < 250; depth++)
        {
            int next = Channel.Create(p);
            if (next < 0) { stop = (KernelResult)next; break; }
            int n0 = next & 0xFFFF;
            int n1 = next >> 16;

            KernelResult sr = Channel.Send(p, new SubmissionQueueEntry { Arg0 = (ulong)n0, Arg4 = (ulong)p1 });
            if (sr != KernelResult.Ok)
            {
                stop = sr;
                HandleTable.Close(p, (ulong)n0);
                HandleTable.Close(p, (ulong)n1);
                break;
            }

            HandleTable.Close(p, (ulong)p0);
            p0 = n0;
            p1 = n1;
        }

        // Must be refused before 250 levels, by the quota or by the graph cap.
        Assert.Status(KernelResult.QuotaExceeded, stop);
        Assert.True(depth > 8);

        HandleTable.Close(p, (ulong)p0);
        HandleTable.Close(p, (ulong)p1);
        TestProcess.Destroy(p);
        Assert.Equal(heapBefore, KernelHeap.UsedBytes);
    }
}