// Spawns the initial user-space init process (init.elf) from the initrd RAM archive.

using SharpKernel.Console;
using SharpKernel.Cpu;
using SharpKernel.FileSystem;
using SharpKernel.Handles;
using SharpKernel.Input;
using SharpKernel.Ipc;
using SharpKernel.Processes;
using SharpKernel.Text;

namespace SharpKernel.Execution;

public static unsafe class InitLauncher
{
    public static void Run()
    {
        if (!InitrdFileSystem.IsReady)
        {
            KernelConsole.Write("init: no \\initrd.bin on the boot volume, kernel shell only\n");
            return;
        }

        Handle fileHandle = default;
        if (!InitrdFileSystem.TryOpenByName("init.elf", &fileHandle))
        {
            KernelConsole.Write("init: no init.elf in the initrd\n");
            return;
        }

        byte* argumentStrings = stackalloc byte[16];
        string name = "init.elf";
        int argBytes = Ascii.CopyToBytes(name, argumentStrings, 16) + 1;

        uint* argumentOffsets = stackalloc uint[1];
        argumentOffsets[0] = 0;

        byte* rawHandles = stackalloc byte[56];
        var initialHandles = (Handle*)rawHandles;
        InitrdFileSystem.InitializeRootHandle(&initialHandles[0]);

        byte* handleKinds = stackalloc byte[1];
        handleKinds[0] = 0;

        ElfLaunch launch = new()
        {
            ExecutableHandle = &fileHandle,
            ArgumentStrings = argumentStrings,
            ArgumentOffsets = argumentOffsets,
            Argc = 1,
            ArgBytes = (uint)argBytes,
            Handles = initialHandles,
            HandleKinds = handleKinds,
            HandleCount = 1,
            InputSlot = -1,
            AllowAmbientOpen = false,
        };

        ElfLoader.PendingInit = true;
        ulong processId = ElfLoader.Build(in launch, out _, out _, out ElfError error);
        ElfLoader.PendingInit = false;

        if (processId == 0)
        {
            KernelConsole.Write("init: start failed: ");
            KernelConsole.WriteLine(error.GetDescription());
            return;
        }

        KernelConsole.Write("init: process ");
        KernelConsole.WriteDecimal((uint)processId);
        KernelConsole.Write("\n");

        ulong exitCode = 0;
        while (Process.TakeExitRecord(processId, out exitCode) == Abi.ProcessExitKind.Running)
        {
            Scheduler.Sleep(50);
        }

        InputManager.ClearFocus();
        KernelConsole.Write("init exited, kernel shell\n");
    }
}
