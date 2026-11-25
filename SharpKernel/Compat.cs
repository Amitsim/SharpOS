// Global compatibility type aliases for untouched shell and test files.

global using Proc = SharpKernel.Processes.Process;
global using ProcRef = SharpKernel.Processes.ProcessReference;
global using Sqe = SharpKernel.Abi.SubmissionQueueEntry;
global using Cqe = SharpKernel.Abi.CompletionQueueEntry;
global using Mutex = SharpKernel.Synchronization.Mutex;
global using SpinLock = SharpKernel.Synchronization.SpinLock;
global using WaitQueue = SharpKernel.Synchronization.WaitQueue;
global using Thread = SharpKernel.Cpu.Thread;
global using Handle = SharpKernel.Handles.Handle;
global using Right = SharpKernel.Abi.HandleRights;
global using HandleKind = SharpKernel.Abi.HandleKind;
global using Efi = SharpKernel.Console.EfiCompat;
global using Gfx = SharpKernel.Graphics.FramebufferConsole;
global using Rings = SharpKernel.Ipc.RingDispatcher;
global using Pmm = SharpKernel.Memory.PhysicalMemoryAllocator;
global using Heap = SharpKernel.Memory.KernelHeap;
global using KStack = SharpKernel.Cpu.KernelStack;
global using Paging = SharpKernel.Memory.PageTableManager;
global using Devices = SharpKernel.Devices.DeviceManager;
global using Channels = SharpKernel.Ipc.Channel;
global using Sched = SharpKernel.Cpu.Scheduler;
global using Cpu = SharpKernel.Cpu.Processor;
global using Apic = SharpKernel.Cpu.LocalApic;
global using Clock = SharpKernel.Cpu.SystemClock;
global using Irqs = SharpKernel.Interrupts.InterruptObject;
global using UserMemory = SharpKernel.Memory.UserMemory;
