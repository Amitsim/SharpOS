// Interactive SharpOS shell (sh.elf): runs native commands, launches binaries, and manages services.

using SharpKernel.Abi;

namespace SharpOS.Shell;

internal static unsafe class Program
{
    private const int LineCapacity = 128;
    private const ulong ChildProcessQuotaPages = 1024;

    private static int s_rootDirectoryHandle = -1;
    private static int s_inputHandle = -1;
    private static bool s_hasFileSystem;
    private static FileSystemClient s_fileSystem;
    private static LineEditor s_editor;

    private static bool AcquireInput(bool mouse = false)
    {
        if (ControlClient.AcquireInput(out int handle, mouse) != KernelResult.Ok) return false;
        if (s_inputHandle >= 0) Syscall.Close(s_inputHandle);
        s_inputHandle = handle;
        return true;
    }

    private static void CommandMouseEvents(byte* args)
    {
        uint seconds = *args != 0 ? Ascii.ParseUInt32(args) : 10;
        if (seconds == 0) seconds = 10;

        if (!AcquireInput(mouse: true)) { Syscall.Print("sh: cannot acquire input\n"); return; }
        Syscall.Print("mouseev: move, click, scroll\n");

        Deadline end = Deadline.AfterMilliseconds(seconds * 1000UL);
        byte* storage = stackalloc byte[96];

        while (!end.IsExpired)
        {
            ChannelMessageRecord record = default;
            int status = Syscall.ReceiveChannel(s_inputHandle, &record);
            if (status == 0) { Syscall.Sleep(5); continue; }
            if (status < 0) break;

            if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);
            if (record.Type < InputEventType.MouseMove || record.Type > InputEventType.MouseWheel) continue;

            MouseEventRecord* e = (MouseEventRecord*)record.Data;
            TextBuffer text = new TextBuffer(storage, 96);
            text.Append(record.Type == InputEventType.MouseMove ? "move" :
                        record.Type == InputEventType.MouseButton ? "button" : "wheel");
            text.Append(" x="); text.AppendUInt((uint)e->X);
            text.Append(" y="); text.AppendUInt((uint)e->Y);
            text.Append(" dx="); text.AppendInt(e->DeltaX);
            text.Append(" dy="); text.AppendInt(e->DeltaY);
            text.Append(" btn="); text.AppendUInt(e->Buttons);
            text.Append(" detail="); text.AppendInt(e->Detail);
            text.Append(" mod="); text.AppendUInt(e->Modifiers);
            text.Append("\n");
            Syscall.Print(ref text);
        }

        AcquireInput(mouse: false);   // retire the mouse channel, back to keyboard-only
    }

    private static void Redraw()
    {
        byte* storage = stackalloc byte[512];
        TextBuffer buffer = new TextBuffer(storage, 512);
        s_editor.AppendRedraw(ref buffer);
        Syscall.Print(ref buffer);
    }
    /// <summary>Reads a line of input from the user.</summary>
    private static bool ReadLine()
    {
        s_editor.Begin();

        while (true)
        {
            if (s_inputHandle < 0 && !AcquireInput())
            {
                Syscall.Sleep(100);
                continue;
            }

            ChannelMessageRecord record = default;
            int status = Syscall.ReceiveChannel(s_inputHandle, &record);
            if (status == 0) { Syscall.WaitForChannel(s_inputHandle); continue; }
            if (status < 0) { Syscall.Close(s_inputHandle); s_inputHandle = -1; continue; }

            if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);
            if (record.Type != InputEventType.KeyDown) continue;

            InputEventRecord* keyEvent = (InputEventRecord*)record.Data;
            int result = s_editor.Handle(keyEvent->Key, keyEvent->Modifiers);
            if (result == 0) continue;

            Redraw();
            if (result == LineEditor.Done) { Syscall.Print("\n"); return true; }
            if (result == LineEditor.EndOfInput) return false;
        }
    }

    private static bool EnsureFileSystem()
    {
        if (s_hasFileSystem) return true;
        if (ControlClient.Connect("fs", out int channel) != KernelResult.Ok) return false;

        if (FileSystemClient.Open(channel, bufferPages: 16, out s_fileSystem) < 0)
        {
            Syscall.Close(channel);
            return false;
        }

        s_hasFileSystem = true;
        return true;
    }

    private static void ResetFileSystem()
    {
        if (!s_hasFileSystem) return;
        s_fileSystem.Dispose();
        Syscall.Close(s_fileSystem.Channel);
        s_hasFileSystem = false;
    }

    private static int OpenExecutable(byte* name)
    {
        byte* pathBuffer = stackalloc byte[128];

        for (int attempt = 0; attempt < 2 && EnsureFileSystem(); attempt++)
        {
            TextBuffer path = new TextBuffer(pathBuffer, 128);
            bool hasSlash = false;
            for (byte* p = name; *p != 0; p++) if (*p == (byte)'/') { hasSlash = true; break; }
            if (!hasSlash) path.Append("/bin/");
            path.Append(name);

            int nameLen = 0;
            while (name[nameLen] != 0) nameLen++;
            bool endsWithElf = nameLen >= 4 && name[nameLen - 4] == (byte)'.' && name[nameLen - 3] == (byte)'e' &&
                               name[nameLen - 2] == (byte)'l' && name[nameLen - 1] == (byte)'f';
            if (!endsWithElf) path.Append(".elf");

            KernelResult loadStatus = ExecutableLoader.LoadFromFileSystem(ref s_fileSystem, path.Data, out int memoryHandle);
            if (loadStatus == KernelResult.Ok) return memoryHandle;
            if (loadStatus != KernelResult.Closed) break;
            ResetFileSystem();
        }

        if (s_rootDirectoryHandle < 0) return (int)KernelResult.NotFound;

        TextBuffer initrdName = new TextBuffer(pathBuffer, 128);
        initrdName.Append(name);
        int len = 0;
        while (name[len] != 0) len++;
        if (!(len >= 4 && name[len - 4] == (byte)'.' && name[len - 3] == (byte)'e' && name[len - 2] == (byte)'l' && name[len - 1] == (byte)'f'))
        {
            initrdName.Append(".elf");
        }
        return Syscall.OpenAt(s_rootDirectoryHandle, initrdName.Data, initrdName.Length);
    }

    private static void CommandLs(byte* path)
    {
        if (!EnsureFileSystem())
        {
            Syscall.Print("sh: filesystem not running (use stack <dev> <part> [w])\n");
            return;
        }

        byte* defaultRoot = stackalloc byte[2];
        defaultRoot[0] = (byte)'/';
        defaultRoot[1] = 0;
        byte* targetPath = (*path != 0) ? path : defaultRoot;

        int node = s_fileSystem.OpenPath(targetPath, out _, out uint attributes);
        if (node < 0 || (attributes & (uint)FileAttributes.Directory) == 0)
        {
            Syscall.Print("sh: not a directory: ");
            Syscall.Print(targetPath);
            Syscall.Print("\n");
            return;
        }

        DirectoryEntryRecord record = default;
        ulong cookie = 0;
        int count = 0;
        byte* lineBuffer = stackalloc byte[128];

        while (s_fileSystem.ReadDirectory((uint)node, ref cookie, &record) == 1)
        {
            TextBuffer line = new TextBuffer(lineBuffer, 128);
            if ((record.Attributes & (uint)FileAttributes.Directory) != 0) line.Append("  <DIR>  ");
            else { line.AppendPadded(record.Size, 8); line.Append("  "); }
            line.Append(record.Name);
            line.AppendChar((byte)'\n');
            Syscall.Print(ref line);
            count++;
        }

        s_fileSystem.CloseNode((uint)node);
        Syscall.PrintInt64(count);
        Syscall.Print(" entries\n");
    }

    private static void CommandCat(byte* path)
    {
        if (!EnsureFileSystem())
        {
            Syscall.Print("sh: filesystem not running\n");
            return;
        }

        int node = s_fileSystem.OpenPath(path, out ulong size, out uint attributes);
        if (node < 0 || (attributes & (uint)FileAttributes.Directory) != 0)
        {
            Syscall.Print("sh: cannot read file: ");
            Syscall.Print(path);
            Syscall.Print("\n");
            return;
        }

        byte* chunk = stackalloc byte[512];
        ulong offset = 0;
        while (offset < size)
        {
            int read = s_fileSystem.Read((uint)node, offset, chunk, 512);
            if (read <= 0) break;
            Syscall.Write(chunk, read);
            offset += (ulong)read;
        }

        s_fileSystem.CloseNode((uint)node);
        Syscall.Print("\n");
    }

    private static void CommandRun(byte* commandLine)
    {
        byte* argBlock = stackalloc byte[256];
        int writePos = 0;
        bool inToken = false;
        byte* name = null;

        for (byte* p = commandLine; ; p++)
        {
            byte ch = *p;
            if (ch == 0 || ch == (byte)' ')
            {
                if (inToken)
                {
                    argBlock[writePos++] = 0;
                    inToken = false;
                }
                if (ch == 0) break;
            }
            else
            {
                if (!inToken)
                {
                    if (name == null) name = argBlock + writePos;
                    inToken = true;
                }
                argBlock[writePos++] = ch;
            }
        }

        if (name == null) return;

        int imageHandle = OpenExecutable(name);
        if (imageHandle < 0)
        {
            Syscall.Print("sh: cannot find executable: ");
            Syscall.Print(name);
            Syscall.Print("\n");
            return;
        }

        int inputHandle = Syscall.OpenInput();
        byte* rawHandles = stackalloc byte[16];
        var handles = (SpawnHandleEntry*)rawHandles;
        int handleCount = 0;

        if (inputHandle >= 0)
        {
            handles[handleCount].Slot = (uint)inputHandle;
            handles[handleCount].RightsMask = 0;
            handleCount++;
        }

        bool isUserTests = Ascii.Equals(name, "usertests") || Ascii.Equals(name, "usertests.elf");
        if (isUserTests)
        {
            handles[handleCount].Slot = (uint)imageHandle;
            handles[handleCount].RightsMask = HandleRights.Read;
            handleCount++;
        }

        ulong quota = isUserTests ? 2048UL : ChildProcessQuotaPages;
        int processHandle = Syscall.SpawnProcess(imageHandle, argBlock, writePos, handles, handleCount, quota);
        Syscall.Close(imageHandle);

        if (processHandle < 0)
        {
            Syscall.Print("sh: spawn failed: ");
            Syscall.PrintInt64(processHandle);
            Syscall.Print("\n");
            if (inputHandle >= 0) Syscall.Close(inputHandle);
            return;
        }

        if (inputHandle >= 0 && s_inputHandle >= 0)
        {
            Syscall.Close(s_inputHandle);
            s_inputHandle = -1;
        }

        Syscall.WaitForProcess(processHandle);
        HandleInfoRecord info = default;
        Syscall.HandleInfo(processHandle, &info);
        if (info.Data0 == (uint)ProcessExitKind.Killed)
        {
            Syscall.Print(name); Syscall.Print(": killed\n");
        }
        else if (info.Data1 != 0)
        {
            Syscall.Print(name); Syscall.Print(": exit code "); Syscall.PrintInt64((long)info.Data1); Syscall.Print("\n");
        }
        Syscall.Close(processHandle);
    }

    private static void CommandServices()
    {
        byte* name = stackalloc byte[16];
        for (uint i = 0; ControlClient.ListService(i, name, out ServiceKind kind) == KernelResult.Ok; i++)
        {
            Syscall.Print("  ");
            Syscall.Print(name);
            Syscall.Print(kind switch
            {
                ServiceKind.FileSystem => " (filesystem)\n",
                ServiceKind.Network => " (network)\n",
                _ => " (sockets)\n",
            });
        }
    }

    private static void CommandForwardService(string serviceName, string toolBinary, byte* args)
    {
        if (ControlClient.Connect(serviceName, out int channel) != KernelResult.Ok)
        {
            Syscall.Print("sh: service '"); Syscall.Print(serviceName); Syscall.Print("' not running\n");
            return;
        }

        byte* block = stackalloc byte[256];
        int writePos = Ascii.Copy(toolBinary, block, 256) + 1;
        int argLen = 0;
        while (args[argLen] != 0) argLen++;
        for (int i = 0; i <= argLen; i++) block[writePos + i] = args[i];

        byte* line = stackalloc byte[128];
        Ascii.Copy(toolBinary, line, 128);
        int imageHandle = OpenExecutable(line);
        if (imageHandle < 0)
        {
            Syscall.Close(channel);
            Syscall.Print("sh: cannot find "); Syscall.Print(toolBinary); Syscall.Print("\n");
            return;
        }

        SpawnHandleEntry entry = new() { Slot = (uint)channel, RightsMask = 0 };
        int processHandle = Syscall.SpawnProcess(imageHandle, block, writePos + argLen + 1, &entry, 1, ChildProcessQuotaPages);
        Syscall.Close(imageHandle);

        if (processHandle < 0)
        {
            Syscall.Close(channel);
            return;
        }

        Syscall.WaitForProcess(processHandle);
        Syscall.Close(processHandle);
    }

    private static void ExecuteLine(byte* line)
    {
        while (*line == (byte)' ') line++;
        if (*line == 0) return;

        if (Ascii.Equals(line, "help"))
        {
            Syscall.Print("  built-in: help  clear  svc  ls [path]  cat <path>  run <prog>  mouseev [s]  exit\n  admin:    devs  parts <n>  stack <n> <part> [w]  stackdown  netup [n]  netdown\n  tools:    fs <cmd>  sock <cmd>\n");
        }
        else if (Ascii.Equals(line, "clear")) Syscall.ClearConsole();
        else if (Ascii.Equals(line, "svc")) CommandServices();
        else if (Ascii.Equals(line, "exit")) Syscall.Exit(0);
        else if (Ascii.Equals(line, "ls")) CommandLs(line + 2);
        else if (Ascii.StartsWith(line, "ls ")) CommandLs(line + 3);
        else if (Ascii.StartsWith(line, "cat ")) CommandCat(line + 4);
        else if (Ascii.StartsWith(line, "run ")) CommandRun(line + 4);
        else if (Ascii.StartsWith(line, "fs ")) CommandForwardService("fs", "fstool.elf", line + 3);
        else if (Ascii.StartsWith(line, "sock ")) CommandForwardService("sock", "socktool.elf", line + 5);
        else if (Ascii.Equals(line, "mouseev")) CommandMouseEvents(line + 7);
        else if (Ascii.StartsWith(line, "mouseev ")) CommandMouseEvents(line + 8);
        else if (Ascii.Equals(line, "devs") || Ascii.Equals(line, "stackdown") ||
                 Ascii.StartsWith(line, "stack ") || Ascii.Equals(line, "netup") ||
                 Ascii.StartsWith(line, "netup ") || Ascii.Equals(line, "netdown") ||
                 Ascii.StartsWith(line, "parts "))
        {
            KernelResult status = ControlClient.ExecuteAdmin(line);
            if (status != KernelResult.Ok)
            {
                Syscall.Print("sh: admin failed ("); Syscall.PrintInt64((int)status); Syscall.Print(")\n");
            }
        }
        else
        {
            CommandRun(line);
        }
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (!ProcessBootstrap.Initialize()) { Syscall.Print("sh: no bootstrap channel\n"); Syscall.Exit(2); }

        int controlChannel = ProcessBootstrap.FindCapability(CapabilityRole.Control);
        s_rootDirectoryHandle = ProcessBootstrap.FindCapability(CapabilityRole.RootDirectory);
        if (controlChannel < 0) { Syscall.Print("sh: no control channel\n"); Syscall.Exit(2); }
        ControlClient.Bind(controlChannel);

        byte* editorStorage = stackalloc byte[LineEditor.StorageBytes(LineCapacity)];
        s_editor.Initialize(editorStorage, LineCapacity);

        Syscall.Print("sh: online (type help)\n");
        while (true)
        {
            Syscall.Print("# ");
            if (!ReadLine()) Syscall.Exit(0);
            ExecuteLine(s_editor.Text);
        }
    }
}
