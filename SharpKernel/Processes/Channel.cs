// Kernel-mediated IPC channels. Small typed messages (<= 48 bytes), optionally carrying ONE handle.
//
// Side 0's outbound queue carries messages sent by side 0 (read by side 1), and side 1's the reverse.
//   - Payload and handle arrive atomically or not at all.
//   - Sending a handle copies File/Directory/Memory/Process handles and moves Channel/Device handles.
//   - A channel is freed only once both sides have zero open handles.

using System.Runtime.InteropServices;
using SharpKernel.Abi;
using SharpKernel.Memory;
using SharpKernel.Synchronization;

namespace SharpKernel.Processes;

/// <summary>
/// Fixed-capacity circular buffer whose capacity must be a power of two.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct CircularBuffer<T> where T : unmanaged
{
    private T* _items;
    private uint _head;
    private uint _tail;
    private uint _indexMask;

    public readonly bool IsEmpty => _head == _tail;
    public readonly bool IsFull => (_tail - _head) > _indexMask;
    public readonly uint Count => _tail - _head;

    public void Initialize(T* buffer, uint capacity)
    {
        _items = buffer;
        _head = 0;
        _tail = 0;
        _indexMask = capacity - 1;
    }

    public readonly T* PeekHead() => _items + (_head & _indexMask);
    public readonly T* PeekTail() => _items + (_tail & _indexMask);

    public void AdvanceHead() => _head++;
    public void AdvanceTail() => _tail++;
}

/// <summary>
/// In-kernel queued channel message (112 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential, Size = 112)]
internal unsafe struct ChannelMessage
{
    public uint MessageType;
    public uint PayloadLength;
    public Handle AttachedHandle;
    public fixed byte Payload[48];
}

[StructLayout(LayoutKind.Sequential)]
internal struct ChannelEndpoint
{
    public uint OpenHandleCount;
    public WaiterSlot Waiter;
    public CircularBuffer<ChannelMessage> OutboundQueue;

    public readonly bool IsOpen => OpenHandleCount != 0;

    /// <summary>
    /// Wakes the process parked waiting to receive on this endpoint, if any.
    /// Caller must hold the owning channel's mutex.
    /// </summary>
    public void WakeWaiter() => Waiter.WakeAndClear();
}

/// <summary>
/// Bidirectional kernel-mediated IPC channel with 16-slot queues in each direction.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct Channel
{
    public const uint QueueCapacity = 16;
    public const uint MaxPayloadBytes = 48;
    public const HandleRights DefaultEndpointRights =
        HandleRights.Send | HandleRights.Receive | HandleRights.Transfer;

    private Mutex _mutex;
    private ChannelEndpoint _side0;
    private ChannelEndpoint _side1;

    private readonly ChannelEndpoint* GetEndpoint(uint side)
    {
        fixed (ChannelEndpoint* side0 = &_side0, side1 = &_side1)
        {
            return side == 0 ? side0 : side1;
        }
    }

    public readonly bool IsEndpointOpen(uint side) => GetEndpoint(side)->IsOpen;

    private MutexScope EnterLock()
    {
        fixed (Mutex* mutex = &_mutex)
        {
            return Mutex.Enter(mutex);
        }
    }

    // ------------------------------------------------------------ Creation

    private static Channel* Allocate()
    {
        ulong totalBytes = (ulong)sizeof(Channel) + 2UL * QueueCapacity * (ulong)sizeof(ChannelMessage);
        var channel = (Channel*)KernelHeap.AllocateZeroed(totalBytes);
        if (channel == null)
        {
            return null;
        }

        var queueBase = (ChannelMessage*)(channel + 1);
        channel->_side0.OutboundQueue.Initialize(queueBase, QueueCapacity);
        channel->_side1.OutboundQueue.Initialize(queueBase + QueueCapacity, QueueCapacity);
        channel->_side0.OpenHandleCount = 1;
        channel->_side1.OpenHandleCount = 1;
        return channel;
    }

    /// <summary>
    /// Creates a connected pair of channel handles not yet installed in any process handle table.
    /// </summary>
    public static bool CreatePair(Handle* endpoint0, Handle* endpoint1)
    {
        Channel* channel = Allocate();
        if (channel == null)
        {
            return false;
        }

        *endpoint0 = Handle.CreateChannel(channel, side: 0, DefaultEndpointRights);
        *endpoint1 = Handle.CreateChannel(channel, side: 1, DefaultEndpointRights);
        return true;
    }

    /// <summary>
    /// Creates a kernel-to-user input channel. The kernel retains side 0 (send-only) and must release
    /// it with <see cref="CloseKernelEndpoint"/>; <paramref name="userReceiveHandle"/> gets side 1 (receive-only).
    /// </summary>
    internal static Channel* CreateKernelChannel(Handle* userReceiveHandle)
    {
        Channel* channel = Allocate();
        if (channel == null)
        {
            return null;
        }

        *userReceiveHandle = Handle.CreateChannel(channel, side: 1, HandleRights.Receive);
        return channel;
    }

    internal static void CloseKernelEndpoint(Channel* channel) =>
        CloseEndpoint(process: null, channel, side: 0);

    // ------------------------------------------------------------ Teardown & Waiting

    internal static void CloseEndpoint(Process* process, Channel* channel, uint side)
    {
        bool shouldFree;
        using (channel->EnterLock())
        {
            ChannelEndpoint* self = channel->GetEndpoint(side);
            ChannelEndpoint* peer = channel->GetEndpoint(1 - side);

            if (self->OpenHandleCount != 0)
            {
                self->OpenHandleCount--;
            }

            if (process != null)
            {
                self->Waiter.Cancel(process);
            }

            peer->WakeWaiter();
            shouldFree = !self->IsOpen && !peer->IsOpen;
        }

        // No handles remain; any in-flight handles inside messages release other channels lock-free of this one.
        if (shouldFree)
        {
            Free(channel);
        }
    }

    private static void Free(Channel* channel)
    {
        for (uint side = 0; side < 2; side++)
        {
            CircularBuffer<ChannelMessage>* queue = &channel->GetEndpoint(side)->OutboundQueue;
            while (!queue->IsEmpty)
            {
                ChannelMessage* message = queue->PeekHead();
                if (!message->AttachedHandle.IsNone)
                {
                    HandleTable.Release(owner: null, &message->AttachedHandle, unmapMemory: false);
                }

                queue->AdvanceHead();
            }
        }

        KernelHeap.Free(channel);
    }

    internal int ArmOrCheckReady(Process* waiter, uint side)
    {
        using (EnterLock())
        {
            ChannelEndpoint* self = GetEndpoint(side);
            ChannelEndpoint* peer = GetEndpoint(1 - side);

            if (!peer->OutboundQueue.IsEmpty || !peer->IsOpen)
            {
                return 1;
            }

            return self->Waiter.Arm(waiter) ? 0 : (int)KernelResult.Busy;
        }
    }

    internal void CancelWait(Process* waiter, uint side)
    {
        using (EnterLock())
        {
            GetEndpoint(side)->Waiter.Cancel(waiter);
        }
    }

    // ------------------------------------------------------------ Kernel Producer

    /// <summary>
    /// Enqueues a raw word payload from kernel code onto <paramref name="side"/> without user-pointer checks.
    /// </summary>
    public bool SendFromKernel(uint side, uint messageType, uint* words, uint wordCount)
    {
        if (side > 1 || wordCount > MaxPayloadBytes / sizeof(uint))
        {
            return false;
        }

        using (EnterLock())
        {
            ChannelEndpoint* self = GetEndpoint(side);
            ChannelEndpoint* peer = GetEndpoint(1 - side);

            if (!peer->IsOpen || self->OutboundQueue.IsFull)
            {
                return false;
            }

            ChannelMessage* message = self->OutboundQueue.PeekTail();
            MemoryOperations.Zero(message, (ulong)sizeof(ChannelMessage));
            message->MessageType = messageType;
            message->PayloadLength = wordCount * sizeof(uint);

            uint* payloadWords = (uint*)message->Payload;
            for (uint i = 0; i < wordCount; i++)
            {
                payloadWords[i] = words[i];
            }

            self->OutboundQueue.AdvanceTail();
            peer->WakeWaiter();
            return true;
        }
    }

    // ------------------------------------------------------------ Ring Operations

    /// <summary>
    /// Creates a new channel and allocates a pair of handles in the calling process's handle table.
    /// </summary>
    /// <param name="process">The calling process.</param>
    /// <returns>Packed handle slots <c>slot0 | (slot1 &lt;&lt; 16)</c>, or a negative <see cref="KernelResult"/>.</returns>
    internal static int Create(Process* process)
    {
        if (!process->Handles.TryAllocatePair(out int slot0, out int slot1))
        {
            return (int)KernelResult.Busy;
        }

        if (!CreatePair(process->Handles.GetPointer(slot0), process->Handles.GetPointer(slot1)))
        {
            return (int)KernelResult.OutOfMemory;
        }

        return slot0 | (slot1 << 16);
    }

    /// <summary>
    /// Validates and enqueues a user-space IPC message onto a channel endpoint.
    /// </summary>
    internal static KernelResult Send(Process* process, in SubmissionQueueEntry entry)
    {
        if (!process->Handles.TryGet(
                entry.Arg0,
                HandleKind.Channel,
                HandleRights.Send,
                out Handle* channelHandle,
                out KernelResult error))
        {
            return error;
        }

        Channel* channel = channelHandle->AsChannel();
        ulong payloadLength = entry.Arg2;
        if (payloadLength > MaxPayloadBytes)
        {
            return KernelResult.TooBig;
        }

        var payloadSource = new VirtualAddress(entry.Arg1);
        if (payloadLength != 0 && !UserMemory.IsReadable(process->PageMapAddress, payloadSource, payloadLength))
        {
            return KernelResult.Fault;
        }

        Handle* transferredHandle = null;
        if (entry.Arg4 < HandleTable.MaxHandles)
        {
            if (!process->Handles.TryGet(entry.Arg4, HandleRights.Transfer, out transferredHandle, out error))
            {
                return error;
            }

            if (transferredHandle->IsKind(HandleKind.Channel))
            {
                if (transferredHandle->AsChannel() == channel)
                {
                    return KernelResult.Invalid;
                }

                if (process->IsWaitingOnSlot(entry.Arg4))
                {
                    return KernelResult.Busy;
                }
            }
        }

        using (channel->EnterLock())
        {
            ChannelEndpoint* self = channel->GetEndpoint(channelHandle->Side);
            ChannelEndpoint* peer = channel->GetEndpoint(1 - channelHandle->Side);

            if (!peer->IsOpen)
            {
                return KernelResult.Closed;
            }

            if (self->OutboundQueue.IsFull)
            {
                return KernelResult.Full;
            }

            ChannelMessage* message = self->OutboundQueue.PeekTail();
            MemoryOperations.Zero(message, (ulong)sizeof(ChannelMessage));

            if (payloadLength != 0 &&
                !UserMemory.CopyFromUser(process->PageMapAddress, payloadSource, message->Payload, payloadLength))
            {
                return KernelResult.Fault;
            }

            message->MessageType = (uint)entry.Arg3;
            message->PayloadLength = (uint)payloadLength;

            if (transferredHandle != null)
            {
                HandleRights rightsMask = entry.Arg5 == 0 ? HandleRights.All : (HandleRights)entry.Arg5;
                HandleTable.Transfer(transferredHandle, &message->AttachedHandle, rightsMask);
            }

            self->OutboundQueue.AdvanceTail();
            peer->WakeWaiter();
            return KernelResult.Ok;
        }
    }

    /// <summary>
    /// Dequeues the next pending message from the peer endpoint and copies it into <paramref name="userRecordAddress"/>.
    /// </summary>
    /// <returns><c>1</c> if a message was received, <c>0</c> if empty and peer is open, or a negative <see cref="KernelResult"/>.</returns>
    internal static int Receive(Process* process, ulong slot, VirtualAddress userRecordAddress)
    {
        if (!process->Handles.TryGet(
                slot,
                HandleKind.Channel,
                HandleRights.Receive,
                out Handle* channelHandle,
                out KernelResult error))
        {
            return (int)error;
        }

        Channel* channel = channelHandle->AsChannel();
        using (channel->EnterLock())
        {
            ChannelEndpoint* peer = channel->GetEndpoint(1 - channelHandle->Side);
            if (peer->OutboundQueue.IsEmpty)
            {
                return peer->IsOpen ? 0 : (int)KernelResult.Closed;
            }

            ChannelMessage* message = peer->OutboundQueue.PeekHead();
            int destinationSlot = -1;

            if (!message->AttachedHandle.IsNone && !process->Handles.TryAllocateSlot(out destinationSlot))
            {
                return (int)KernelResult.Busy;
            }

            ChannelMessageRecord record = default;
            record.Type = message->MessageType;
            record.Length = message->PayloadLength;
            record.HandleSlot = destinationSlot;
            MemoryOperations.Copy(record.Data, message->Payload, MaxPayloadBytes);

            if (!UserMemory.CopyToUser(process->PageMapAddress, userRecordAddress, &record, (ulong)sizeof(ChannelMessageRecord)))
            {
                return (int)KernelResult.Fault;
            }

            if (destinationSlot >= 0)
            {
                process->Handles[destinationSlot] = message->AttachedHandle;
            }

            message->AttachedHandle = default;
            peer->OutboundQueue.AdvanceHead();
            return 1;
        }
    }

    /// <summary>
    /// Arms the calling process to wait for an incoming message or peer closure on <paramref name="slot"/>.
    /// </summary>
    /// <returns><c>1</c> if parked, <c>0</c> if already readable/closed, or a negative <see cref="KernelResult"/>.</returns>
    internal static int Wait(Process* process, ulong slot)
    {
        if (process->WaitSet != 0)
        {
            return (int)KernelResult.Busy;
        }

        if (!process->Handles.TryGet(
                slot,
                HandleKind.Channel,
                HandleRights.Receive,
                out Handle* channelHandle,
                out KernelResult error))
        {
            return (int)error;
        }

        Channel* channel = channelHandle->AsChannel();
        using (channel->EnterLock())
        {
            ChannelEndpoint* self = channel->GetEndpoint(channelHandle->Side);
            ChannelEndpoint* peer = channel->GetEndpoint(1 - channelHandle->Side);

            if (!peer->OutboundQueue.IsEmpty || !peer->IsOpen)
            {
                return 0;
            }

            if (!self->Waiter.Arm(process))
            {
                return (int)KernelResult.Busy;
            }

            ulong slotBit = 1UL << (int)slot;
            process->WaitMask = slotBit; // Visible before a concurrent waker can observe Waiter
            process->WaitSet = slotBit;
            return 1;
        }
    }
}
