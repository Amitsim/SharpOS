// Initial user-space process: root shell, daemon supervisor, and PCI/Block/FS launchpad.

using SharpKernel.Abi;

namespace SharpOS.Init;

internal static unsafe class Program
{
    private const int RootDirectorySlot = 0;

    private static int s_blockMaster = -1;
    private static int s_fsMaster = -1;
    private static int s_blkdPid = -1;
    private static int s_fatdPid = -1;
    private static int s_netMaster = -1;
    private static int s_sockMaster = -1;
    private static int s_netdPid = -1;
    private static int s_netstackPid = -1;

    private static uint s_inputSlot;
    private static bool s_hasInput;

    private static int s_stackDevIndex = -1;
    private static ulong s_stackLba;
    private static ulong s_stackCount;
    private static bool s_stackWritable;
    private static bool s_isSupervising;
    private static int s_supervisionFailures;

    private const int MaxXhci = 4;
    private const ulong ShellQuotaPages = 6144;     // sh reserves 512 per running tool, plus its own images and heap

    private static ServiceRegistry s_registry;
    private static int s_controlChannel = -1;
    private static int s_shellHandle = -1;
    private static ulong s_shellStartTicks;
    private static int s_shellFailures;
    private static bool s_isSessionBroken;
    private static int s_inputSink = -1;
    private static int* s_xhciHandles;
    private static int s_xhciFailures;
    private static int s_netDevIndex;
    private static int s_netFailures;

    private static uint ReadKey()
    {
        ChannelMessageRecord record = default;
        while (true)
        {
            if (!s_hasInput)
            {
                int slot = Syscall.OpenInput();
                if (slot < 0)
                {
                    Syscall.Sleep(100);
                    continue;
                }
                s_inputSlot = (uint)slot;
                s_hasInput = true;
            }

            ulong supervised = SupervisionMask();
            if (supervised != 0)
            {
                int readySlot = Syscall.WaitAny((1UL << (int)s_inputSlot) | supervised);
                if (readySlot >= 0 && readySlot != (int)s_inputSlot)
                {
                    SuperviseAll();
                    continue;
                }
            }
            else
            {
                Syscall.WaitForChannel((int)s_inputSlot);
            }

            int status = Syscall.ReceiveChannel((int)s_inputSlot, &record);
            if (status == 1 && record.Type == 1) // EventKeyDown
            {
                return *(uint*)record.Data;
            }

            if (status == (int)KernelResult.Closed)
            {
                Syscall.Close((int)s_inputSlot);
                s_hasInput = false;
            }
        }
    }

    private static void ReadCommandLine(byte* lineBuffer, int maxCapacity)
    {
        int length = 0;
        byte charByte;

        while (true)
        {
            uint key = ReadKey();
            if (key == '\n')
            {
                charByte = (byte)'\n';
                Syscall.Write(&charByte, 1);
                lineBuffer[length] = 0;
                return;
            }

            if (key == '\b')
            {
                if (length > 0)
                {
                    length--;
                    Syscall.Print("\b \b");
                }
                continue;
            }

            if (key >= ' ' && key < 0x7F && length < maxCapacity - 1)
            {
                lineBuffer[length++] = (byte)key;
                charByte = (byte)key;
                Syscall.Write(&charByte, 1);
            }
        }
    }

    private static int TokenizeArguments(byte* buffer)
    {
        byte* start = buffer;
        byte* dest = buffer;
        bool inToken = false;

        for (; *buffer != 0; buffer++)
        {
            if (*buffer == (byte)' ')
            {
                if (inToken)
                {
                    *dest++ = 0;
                    inToken = false;
                }
            }
            else
            {
                inToken = true;
                *dest++ = *buffer;
            }
        }

        if (inToken) *dest++ = 0;
        return (int)(dest - start);
    }

    private static int SpawnProcess(byte* commandLine, SpawnHandleEntry* handles, int handleCount, ulong quotaPages = 0)
    {
        byte* argBlock = stackalloc byte[256];
        int len = 0;
        while (commandLine[len] != 0 && len < 250) len++;
        if (commandLine[len] != 0) return (int)KernelResult.TooBig;

        for (int i = 0; i <= len; i++) argBlock[i] = commandLine[i];
        int blockBytes = TokenizeArguments(argBlock);
        if (blockBytes == 0) return (int)KernelResult.Invalid;

        int nameLen = 0;
        while (argBlock[nameLen] != 0) nameLen++;

        int file = Syscall.OpenAt(RootDirectorySlot, argBlock, nameLen);
        if (file < 0) return file;

        int pid = Syscall.SpawnProcess(file, argBlock, blockBytes, handles, handleCount, quotaPages);
        Syscall.Close(file);
        return pid;
    }

    private static int SpawnWithHandles(byte* commandLine, int h0, int h1)
    {
        byte* rawHandles = stackalloc byte[16];
        var handles = (SpawnHandleEntry*)rawHandles;
        int count = 0;
        if (h0 >= 0) { handles[count].Slot = (uint)h0; handles[count].RightsMask = 0; count++; }
        if (h1 >= 0) { handles[count].Slot = (uint)h1; handles[count].RightsMask = 0; count++; }

        return SpawnProcess(commandLine, handles, count);
    }

    private static int SpawnWithHandles(string command, int h0, int h1)
    {
        byte* line = stackalloc byte[128];
        Ascii.Copy(command, line, 128);
        return SpawnWithHandles(line, h0, h1);
    }

    private static void WaitAndReportExit(int processHandle)
    {
        Syscall.WaitForProcess(processHandle);
        HandleInfoRecord info = default;
        Syscall.HandleInfo(processHandle, &info);

        Syscall.Print(info.Data0 == 1 ? "exited, code " : "killed, code ");
        Syscall.PrintInt64((long)info.Data1);   
        Syscall.Print("\n");
        Syscall.Close(processHandle);
    }

    private static byte* SkipToNextNumber(byte* s)
    {
        while (*s == (byte)' ') s++;
        while (*s >= (byte)'0' && *s <= (byte)'9') s++;
        return s;
    }

    private static bool IsProcessDead(int processHandle)
    {
        if (processHandle < 0) return false;
        HandleInfoRecord info = default;
        Syscall.HandleInfo(processHandle, &info);
        return info.Data0 != 0; // 1 = exited, 2 = killed
    }

    private static void CheckSupervisor()
    {
        bool blkdDead = IsProcessDead(s_blkdPid);
        bool fatdDead = IsProcessDead(s_fatdPid);
        if (!blkdDead && !fatdDead) return;

        if (s_supervisionFailures >= 3)
        {
            Syscall.Print("supervisor: giving up after 3 restart failures\n");
            TeardownStack();
            return;
        }

        s_supervisionFailures++;
        Syscall.Print(blkdDead ? "supervisor: blkd died, restarting stack\n" : "supervisor: fatd died, restarting fatd\n");

        if (s_fatdPid >= 0)
        {
            if (!fatdDead) { Syscall.KillProcess(s_fatdPid); Syscall.WaitForProcess(s_fatdPid); }
            Syscall.Close(s_fatdPid);
            s_fatdPid = -1;
        }

        if (s_fsMaster >= 0)
        {
            Syscall.Close(s_fsMaster);
            s_fsMaster = -1;
        }

        if (blkdDead)
        {
            Syscall.Close(s_blkdPid);
            s_blkdPid = -1;
            if (s_blockMaster >= 0) { Syscall.Close(s_blockMaster); s_blockMaster = -1; }
            Syscall.Sleep(100);

            int rc = LaunchBlkd((uint)s_stackDevIndex, s_stackWritable);
            if (rc < 0) { Syscall.Print("supervisor: blkd restart failed\n"); s_isSupervising = false; return; }
        }

        int fatdRc = LaunchFatd(s_stackLba, s_stackCount, s_stackWritable);
        if (fatdRc < 0) { Syscall.Print("supervisor: fatd restart failed\n"); s_isSupervising = false; return; }
        Syscall.Print("supervisor: stack is operational (reconnect open handles)\n");
    }

    private static int LaunchBlkd(uint deviceIndex, bool writable)
    {
        int dev = Syscall.OpenDevice(0xFFFFFFFFu, deviceIndex);
        if (dev < 0) return dev;

        int pair = Syscall.CreateChannel();
        if (pair < 0) { Syscall.Close(dev); return pair; }

        int m0 = pair & 0xFFFF;
        int m1 = pair >> 16;
        string cmd = writable ? "blkd.elf -w" : "blkd.elf";

        int pid = SpawnWithHandles(cmd, dev, m1);
        if (pid < 0)
        {
            Syscall.Close(dev);
            Syscall.Close(m0);
            Syscall.Close(m1);
            return pid;
        }

        s_blockMaster = m0;
        s_blkdPid = pid;
        return 0;
    }

    private static int LaunchFatd(ulong lba, ulong count, bool writable)
    {
        int sliceChannel = -1;
        int rc = BlockClient.Open(s_blockMaster, out BlockClient blockClient);
        if (rc < 0) return rc;

        rc = blockClient.CreateSlice(lba, count, writable, out sliceChannel);
        if (rc < 0) return rc;

        int pair = Syscall.CreateChannel();
        if (pair < 0) { Syscall.Close(sliceChannel); return pair; }

        int f0 = pair & 0xFFFF;
        int f1 = pair >> 16;

        int pid = SpawnWithHandles("fatd.elf", sliceChannel, f1);
        if (pid < 0)
        {
            Syscall.Close(sliceChannel);
            Syscall.Close(f0);
            Syscall.Close(f1);
            return pid;
        }

        s_fsMaster = f0;
        s_fatdPid = pid;
        return 0;
    }

    private static void TeardownStack()
    {
        s_isSupervising = false;
        if (s_fsMaster >= 0) { Syscall.Close(s_fsMaster); s_fsMaster = -1; }
        if (s_fatdPid >= 0) { Syscall.WaitForProcess(s_fatdPid); Syscall.Close(s_fatdPid); s_fatdPid = -1; }
        if (s_blockMaster >= 0) { Syscall.Close(s_blockMaster); s_blockMaster = -1; }
        if (s_blkdPid >= 0) { Syscall.WaitForProcess(s_blkdPid); Syscall.Close(s_blkdPid); s_blkdPid = -1; }
        Syscall.Print("stack down\n");
    }

    // ------------------------------------------------------------ Shell Commands

    private static void CommandLs(byte* path)
    {
        int len = 0;
        while (path[len] != 0) len++;

        int dir = Syscall.OpenAt(RootDirectorySlot, path, len);
        if (dir < 0)
        {
            Syscall.Print("cannot open directory\n");
            return;
        }

        DirectoryEntryRecord record = default;
        while (Syscall.ReadDirectory(dir, &record) == 1)
        {
            Syscall.Print((record.Attributes & 0x10) != 0 ? "  <DIR>  " : "         ");
            Syscall.Print(record.Name);
            Syscall.Print("\n");
        }

        Syscall.Close(dir);
    }

    private static void CommandCat(byte* path)
    {
        int len = 0;
        while (path[len] != 0) len++;

        int file = Syscall.OpenAt(RootDirectorySlot, path, len);
        if (file < 0)
        {
            Syscall.Print("cannot open file\n");
            return;
        }

        byte* buffer = stackalloc byte[512];
        int read;
        while ((read = Syscall.Read(file, buffer, 512)) > 0)
        {
            Syscall.Write(buffer, read);
        }

        Syscall.Print("\n");
        Syscall.Close(file);
    }

    private static void CommandRun(byte* commandLine)
    {
        byte* rawHandles = stackalloc byte[16];
        var handles = (SpawnHandleEntry*)rawHandles;
        handles[0].Slot = RootDirectorySlot;
        handles[0].RightsMask = HandleRights.Read | HandleRights.Lookup;

        int inputSlot = Syscall.OpenInput();
        int handleCount = 1;
        if (inputSlot >= 0)
        {
            handles[1].Slot = (uint)inputSlot;
            handles[1].RightsMask = 0;
            handleCount = 2;
        }

        int pid = SpawnProcess(commandLine, handles, handleCount);
        if (pid < 0)
        {
            Syscall.Print("spawn failed: ");
            Syscall.PrintInt64(pid);
            Syscall.Print("\n");
            if (inputSlot >= 0) Syscall.Close(inputSlot);
            return;
        }

        if (inputSlot >= 0)
        {
            if (s_hasInput) Syscall.Close((int)s_inputSlot);
            s_hasInput = false;
        }

        WaitAndReportExit(pid);
    }

    private static void CommandDevices()
    {
        DeviceListRecord record = default;
        for (uint i = 0; Syscall.GetDeviceList(i, &record) == 1; i++)
        {
            Syscall.PrintInt64(i);
            Syscall.Print(": loc "); Syscall.PrintHex(record.Location);
            Syscall.Print(" class "); Syscall.PrintHex(record.ClassCode);
            Syscall.Print(" id "); Syscall.PrintHex(record.PciId);
            Syscall.Print(record.State switch
            {
                DeviceState.Free => " free\n",
                DeviceState.Claimed => " claimed\n",
                DeviceState.KernelOwned => " kernel\n",
                _ => " poisoned\n",
            });
        }
    }


    private static void CommandStack(byte* args)
    {
        if (s_blkdPid >= 0 || s_fatdPid >= 0)
        {
            Syscall.Print("stack already active: run stackdown first\n");
            return;
        }

        uint devIndex = Ascii.ParseUInt32(args);
        byte* p = SkipToNextNumber(args);
        uint partition = Ascii.ParseUInt32(p);
        p = SkipToNextNumber(p);
        while (*p == (byte)' ') p++;
        bool writable = *p == (byte)'w';

        int rc = LaunchBlkd(devIndex, writable);
        if (rc < 0) { Syscall.Print("blkd failed\n"); return; }

        ulong startLba = 0;
        ulong blockCount = 0;

        if (partition != 0)
        {
            int wholeDiskChannel = -1;
            rc = BlockClient.Open(s_blockMaster, out BlockClient bc);
            if (rc >= 0) rc = bc.CreateSlice(0, 0, writable: false, out wholeDiskChannel);
            if (rc < 0) { Syscall.Print("create slice failed\n"); return; }

            rc = UserGpt.LookupEntry(wholeDiskChannel, partition - 1, out ulong first, out ulong last);
            Syscall.Close(wholeDiskChannel);
            if (rc < 0) { Syscall.Print("partition not found\n"); return; }

            startLba = first;
            blockCount = last - first + 1;
        }

        rc = LaunchFatd(startLba, blockCount, writable);
        if (rc < 0) { Syscall.Print("fatd launch failed\n"); return; }

        s_stackDevIndex = (int)devIndex;
        s_stackLba = startLba;
        s_stackCount = blockCount;
        s_stackWritable = writable;
        s_supervisionFailures = 0;
        s_isSupervising = true;
        Syscall.Print("stack operational (supervised)\n");
    }

    private static void CommandPartitionList(byte* args)
    {
        uint devIndex = Ascii.ParseUInt32(args);
        int dev = Syscall.OpenDevice(0xFFFFFFFFu, devIndex);
        if (dev < 0) { Syscall.Print("DeviceOpen failed\n"); return; }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { Syscall.Close(dev); return; }

        int m0 = pair & 0xFFFF;
        int m1 = pair >> 16;
        int pid = SpawnWithHandles("blkd.elf", dev, m1);
        if (pid < 0) { Syscall.Close(dev); Syscall.Close(m0); Syscall.Close(m1); return; }

        int wholeDisk = -1;
        int rc = BlockClient.Open(m0, out BlockClient bc);
        if (rc >= 0) rc = bc.CreateSlice(0, 0, writable: false, out wholeDisk);

        if (rc == 0)
        {
            Syscall.Print("  #   first lba   blocks      size (MiB)\n");
            for (uint i = 0; i < 16; i++)
            {
                if (UserGpt.LookupEntry(wholeDisk, i, out ulong first, out ulong last) == 0)
                {
                    ulong blocks = last - first + 1;
                    ulong mib = (blocks * 512) >> 20;

                    Syscall.Print("  "); Syscall.PrintInt64(i + 1);
                    Syscall.Print("   "); Syscall.PrintInt64((long)first);
                    Syscall.Print("       "); Syscall.PrintInt64((long)blocks);
                    Syscall.Print("       "); Syscall.PrintInt64((long)mib);
                    Syscall.Print(" MiB\n");
                }
            }
            Syscall.Close(wholeDisk);
        }

        Syscall.Close(m0);
        Syscall.WaitForProcess(pid);
        Syscall.Close(pid);
    }


    private static void CommandFs(byte* args)
    {
        if (s_fsMaster < 0) { Syscall.Print("start fatd first\n"); return; }

        int clientChannel = -1;
        int rc = FileSystemClient.Connect(s_fsMaster, out clientChannel);
        if (rc < 0) { Syscall.Print("connect failed\n"); return; }

        byte* line = stackalloc byte[160];
        int len = Ascii.Copy("fstool.elf ", line, 160);
        for (int i = 0; args[i] != 0 && len < 158; i++) line[len++] = args[i];
        line[len] = 0;

        int pid = SpawnWithHandles(line, clientChannel, -1);
        if (pid < 0) { Syscall.Close(clientChannel); return; }
        WaitAndReportExit(pid);
    }

    private const uint XhciClassCode = 0x0C0330;

    private static void InitializeState()
    {
        ServiceEntry* storage = (ServiceEntry*)Heap.AllocateZeroed(ServiceRegistry.Capacity, (ulong)sizeof(ServiceEntry));
        s_registry.Initialize(storage);

        s_xhciHandles = (int*)Heap.Allocate(MaxXhci * sizeof(int));
        for (int i = 0; i < MaxXhci; i++) s_xhciHandles[i] = -1;
    }

    private static void SyncRegistry()
    {
        SyncService("fs", s_fsMaster, ServiceKind.FileSystem);
        SyncService("net", s_netMaster, ServiceKind.Network);
        SyncService("sock", s_sockMaster, ServiceKind.Socket);
    }

    private static void SyncService(string name, int masterHandle, ServiceKind kind)
    {
        if (masterHandle >= 0) s_registry.Register(name, masterHandle, kind);
        else s_registry.Unregister(name);
    }

    private static KernelResult ConnectService(byte* name, out int channel)
    {
        channel = -1;
        if (!s_registry.Find(name, out int masterHandle, out ServiceKind kind)) return KernelResult.NotFound;

        return kind switch
        {
            ServiceKind.FileSystem => (KernelResult)FileSystemClient.Connect(masterHandle, out channel),
            ServiceKind.Network => NetworkClient.Connect(masterHandle, out channel),
            _ => SocketClient.Connect(masterHandle, out channel),
        };
    }

    private static KernelResult ExecuteAdminCommand(byte* line)
    {
        if (Ascii.Equals(line, "devs")) CommandDevices();
        else if (Ascii.Equals(line, "stackdown")) TeardownStack();
        else if (Ascii.StartsWith(line, "stack ")) CommandStack(line + 6);
        else if (Ascii.Equals(line, "netup")) { s_netFailures = 0; CommandNetUp(line + 5); }
        else if (Ascii.StartsWith(line, "netup ")) { s_netFailures = 0; CommandNetUp(line + 6); }
        else if (Ascii.Equals(line, "netdown")) CommandNetDown();
        else if (Ascii.Equals(line, "netrestart")) CommandNetRestart();
        else if (Ascii.StartsWith(line, "parts ")) CommandPartitionList(line + 6);
        else return KernelResult.NotFound;
        return KernelResult.Ok;
    }

    private static void SendControlReply(ControlOperation operation, uint tag, int status, ulong arg0, ulong arg1, int handle)
    {
        ControlReply reply = new() { Tag = tag, Status = status, Arg0 = arg0, Arg1 = arg1 };
        int rc = Syscall.SendChannel(s_controlChannel, &reply, sizeof(ControlReply), (uint)operation | ChannelRpc.ReplyFlag, handle);
        if (rc < 0 && handle >= 0) Syscall.Close(handle);
    }

    private static void HandleControlRequest(ControlOperation operation, ControlRequest* request)
    {
        request->Text[31] = 0;

        switch (operation)
        {
            case ControlOperation.Connect:
            {
                KernelResult status = ConnectService(request->Text, out int channel);
                SendControlReply(operation, request->Tag, (int)status, 0, 0, status == KernelResult.Ok ? channel : -1);
                break;
            }
            case ControlOperation.AcquireInput:
            {
                int inputHandle = Syscall.OpenInput(request->Arg0);
                SendControlReply(operation, request->Tag, inputHandle < 0 ? inputHandle : 0, 0, 0, inputHandle);
                break;
            }
            case ControlOperation.ExecuteAdmin:
                SendControlReply(operation, request->Tag, (int)ExecuteAdminCommand(request->Text), 0, 0, -1);
                break;

            case ControlOperation.ListService:
            {
                byte* name = stackalloc byte[16];
                if (s_registry.TryGetNth(request->Arg0, name, out ServiceKind kind, out _))
                    SendControlReply(operation, request->Tag, (int)kind, *(ulong*)name, *(ulong*)(name + 8), -1);
                else
                    SendControlReply(operation, request->Tag, (int)KernelResult.NotFound, 0, 0, -1);
                break;
            }
            default:
                SendControlReply(operation, request->Tag, (int)KernelResult.Invalid, 0, 0, -1);
                break;
        }
    }

    private static void ServeControl()
    {
        SyncRegistry();

        ChannelMessageRecord record = default;
        for (int budget = 0; budget < 8; budget++)
        {
            int status = Syscall.ReceiveChannel(s_controlChannel, &record);
            if (status == 0) return;
            if (status < 0) { Syscall.Sleep(1); return; }

            if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);
            if (record.Length < (uint)sizeof(ControlRequest)) continue;

            ControlRequest request = *(ControlRequest*)record.Data;
            HandleControlRequest((ControlOperation)record.Type, &request);
        }
    }

    private static void GrantToChild(int bootstrapChannel, string roleName, int handle, HandleRights rightsMask, bool isOwned)
    {
        if (ProcessBootstrap.GrantCapability(bootstrapChannel, roleName, handle, rightsMask) != KernelResult.Ok && isOwned)
        {
            Syscall.Close(handle);
        }
    }

    private static int LaunchShell()
    {
        if (Syscall.CreateChannelPair(out int bootstrapParent, out int bootstrapChild) != KernelResult.Ok)
        {
            return (int)KernelResult.Busy;
        }
        if (Syscall.CreateChannelPair(out int controlServer, out int controlClient) != KernelResult.Ok)
        {
            Syscall.Close(bootstrapParent);
            Syscall.Close(bootstrapChild);
            return (int)KernelResult.Busy;
        }

        byte* commandLine = stackalloc byte[16];
        Ascii.Copy("shell.elf", commandLine, 16);

        SpawnHandleEntry entry = new() { Slot = (uint)bootstrapChild, RightsMask = 0 };
        int processHandle = SpawnProcess(commandLine, &entry, 1, ShellQuotaPages);
        if (processHandle < 0)
        {
            Syscall.Close(bootstrapParent);
            Syscall.Close(bootstrapChild);
            Syscall.Close(controlServer);
            Syscall.Close(controlClient);
            return processHandle;
        }

        GrantToChild(bootstrapParent, CapabilityRole.Control, controlClient, HandleRights.None, isOwned: true);
        GrantToChild(bootstrapParent, CapabilityRole.RootDirectory, RootDirectorySlot, HandleRights.Read | HandleRights.Lookup | HandleRights.Transfer, isOwned: false);
        ProcessBootstrap.Complete(bootstrapParent);
        Syscall.Close(bootstrapParent);

        s_controlChannel = controlServer;
        s_shellHandle = processHandle;
        s_shellStartTicks = Deadline.CurrentTicks;
        return 0;
    }

    private static void AddSlot(ref ulong mask, int slot)
    {
        if (slot >= 0 && slot < 64) mask |= 1UL << slot;
    }

    private static ulong SupervisionMask()
    {
        ulong mask = 0;
        if (s_isSupervising) { AddSlot(ref mask, s_blkdPid); AddSlot(ref mask, s_fatdPid); }
        AddSlot(ref mask, s_netdPid);
        AddSlot(ref mask, s_netstackPid);
        AddSlot(ref mask, s_shellHandle);
        if (s_xhciHandles != null) for (int n = 0; n < MaxXhci; n++) AddSlot(ref mask, s_xhciHandles[n]);
        return mask;
    }

    private static void SuperviseAll()
    {
        if (s_isSupervising) CheckSupervisor();
        CheckNetwork();
        CheckUsb();
        CheckShell();
    }

    private static void CheckNetwork()
    {
        bool netdDead = IsProcessDead(s_netdPid);
        bool stackDead = IsProcessDead(s_netstackPid);
        if (!netdDead && !stackDead) return;

        if (s_netFailures >= 3)
        {
            Syscall.Print("supervisor: giving up on the network after 3 restart failures\n");
            CommandNetDown();
            return;
        }

        s_netFailures++;
        if (netdDead)
        {
            Syscall.Print("supervisor: netd died, restarting the network\n");
            int device = s_netDevIndex;
            CommandNetDown();

            byte* arg = stackalloc byte[12];
            TextBuffer text = new TextBuffer(arg, 12);
            text.AppendUInt((uint)device);
            CommandNetUp(arg);
        }
        else
        {
            Syscall.Print("supervisor: netstack died, restarting it\n");
            CommandNetRestart();
        }
    }

    private static int LaunchXhci(uint index)
    {
        int dev = Syscall.OpenDevice(XhciClassCode, index);
        if (dev < 0) return dev;

        int processHandle = SpawnWithHandles("xhcid.elf", dev, s_inputSink);
        if (processHandle < 0) { Syscall.Close(dev); return processHandle; }

        s_xhciHandles[index] = processHandle;
        return 0;
    }

    private static void LaunchUsbDrivers()
    {
        s_inputSink = Syscall.OpenInputSink();
        if (s_inputSink < 0)
        {
            Syscall.Print("init: input sink unavailable, no USB keyboard\n");
            return;
        }

        for (uint n = 0; n < MaxXhci; n++)
        {
            if (LaunchXhci(n) == (int)KernelResult.NotFound) break;
        }
    }

    private static void CheckUsb()
    {
        if (s_xhciHandles == null) return;
        for (uint n = 0; n < MaxXhci; n++)
        {
            int processHandle = s_xhciHandles[n];
            if (processHandle < 0 || !IsProcessDead(processHandle)) continue;

            Syscall.Close(processHandle);
            s_xhciHandles[n] = -1;
            if (s_xhciFailures++ >= 3) { Syscall.Print("supervisor: xhcid keeps dying, leaving it down\n"); continue; }

            Syscall.Print("supervisor: xhcid died, restarting it\n");
            Syscall.Sleep(100);
            LaunchXhci(n);
        }
    }

    private static void CheckShell()
    {
        if (s_shellHandle < 0 || !IsProcessDead(s_shellHandle)) return;

        HandleInfoRecord info = default;
        Syscall.HandleInfo(s_shellHandle, &info);
        bool cleanExit = info.Data0 == (uint)ProcessExitKind.Exited && info.Data1 == 0;

        Syscall.Close(s_shellHandle);
        s_shellHandle = -1;
        if (s_controlChannel >= 0) { Syscall.Close(s_controlChannel); s_controlChannel = -1; }

        if (cleanExit) { Syscall.Print("init: shell exited\n"); Syscall.Exit(0); }

        if (Deadline.CurrentTicks - s_shellStartTicks > 300) s_shellFailures = 0;
        if (++s_shellFailures > 5) { s_isSessionBroken = true; return; }

        Syscall.Print("init: shell died, restarting\n");
        Syscall.Sleep(200);
        if (LaunchShell() < 0) s_isSessionBroken = true;
    }

    private static void CommandNet(byte* args)
    {
        uint devIndex = Ascii.ParseUInt32(args);
        byte* rest = SkipToNextNumber(args);
        while (*rest == (byte)' ') rest++;

        int dev = Syscall.OpenDevice(0x020000, devIndex); // network controller class
        if (dev < 0) { Syscall.Print("no such network device\n"); return; }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { Syscall.Close(dev); return; }

        int m0 = pair & 0xFFFF;
        int m1 = pair >> 16;

        int netd = SpawnWithHandles("netd.elf", dev, m1);
        if (netd < 0)
        {
            Syscall.Print("netd failed\n");
            Syscall.Close(dev); Syscall.Close(m0); Syscall.Close(m1);
            return;
        }

        byte* line = stackalloc byte[160];
        int len = Ascii.Copy("nettool.elf ", line, 160);
        for (int i = 0; rest[i] != 0 && len < 158; i++) line[len++] = rest[i];
        line[len] = 0;

        int tool = SpawnWithHandles(line, m0, -1); // m0 is moved: when the tool exits, netd sees Closed and exits
        if (tool < 0) { Syscall.Print("nettool failed\n"); Syscall.Close(m0); }
        else WaitAndReportExit(tool);

        Syscall.WaitForProcess(netd);
        Syscall.Close(netd);
    }

    private static int LaunchNetStack()
    {
        KernelResult rc = NetworkClient.Connect(s_netMaster, out int nicChan);
        if (rc != KernelResult.Ok)
        {
            Syscall.Print("netd connect failed\n");
            return (int)rc;
        }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { Syscall.Close(nicChan); return pair; }
        int s0 = pair & 0xFFFF;
        int s1 = pair >> 16;

        int pid = SpawnWithHandles("netstack.elf", nicChan, s1);
        if (pid < 0)
        {
            Syscall.Print("netstack failed\n");
            Syscall.Close(nicChan); Syscall.Close(s0); Syscall.Close(s1);
            return pid;
        }

        s_sockMaster = s0;
        s_netstackPid = pid;
        return 0;
    }

    private static void CommandNetUp(byte* args)
    {
        if (s_netdPid >= 0 || s_netstackPid >= 0)
        {
            Syscall.Print("net stack already active: run netdown first\n");
            return;
        }

        uint devIndex = *args == 0 ? 0u : Ascii.ParseUInt32(args);
        int dev = Syscall.OpenDevice(0x020000, devIndex);
        if (dev < 0) { Syscall.Print("no such network device\n"); return; }

        int pair = Syscall.CreateChannel();
        if (pair < 0) { Syscall.Close(dev); return; }
        int m0 = pair & 0xFFFF;
        int m1 = pair >> 16;

        int netd = SpawnWithHandles("netd.elf", dev, m1);
        if (netd < 0)
        {
            Syscall.Print("netd failed\n");
            Syscall.Close(dev); Syscall.Close(m0); Syscall.Close(m1);
            return;
        }

        s_netMaster = m0;
        s_netdPid = netd;
        s_netDevIndex = (int)devIndex;

        if (LaunchNetStack() < 0)
        {
            CommandNetDown();
            return;
        }

        Syscall.Print("netstack started\n");
    }

    private static void CommandNetDown()
    {
        if (s_sockMaster >= 0) { Syscall.Close(s_sockMaster); s_sockMaster = -1; }
        if (s_netstackPid >= 0) { Syscall.WaitForProcess(s_netstackPid); Syscall.Close(s_netstackPid); s_netstackPid = -1; }
        if (s_netMaster >= 0) { Syscall.Close(s_netMaster); s_netMaster = -1; }
        if (s_netdPid >= 0) { Syscall.WaitForProcess(s_netdPid); Syscall.Close(s_netdPid); s_netdPid = -1; }
        Syscall.Print("net stack down\n");
    }

    private static void CommandNetRestart()
    {
        if (s_netMaster < 0) { Syscall.Print("run netup first\n"); return; }
        if (s_sockMaster >= 0) { Syscall.Close(s_sockMaster); s_sockMaster = -1; }
        if (s_netstackPid >= 0)
        {
            Syscall.KillProcess(s_netstackPid);
            Syscall.WaitForProcess(s_netstackPid);
            Syscall.Close(s_netstackPid);
            s_netstackPid = -1;
        }

        if (LaunchNetStack() == 0)
        {
            Syscall.Print("netstack restarted\n");
        }
    }

    private static void CommandSock(byte* args)
    {
        if (s_sockMaster < 0) { Syscall.Print("start netstack first (netup)\n"); return; }

        KernelResult rc = SocketClient.Connect(s_sockMaster, out int clientChannel);
        if (rc != KernelResult.Ok) { Syscall.Print("connect failed\n"); return; }

        byte* line = stackalloc byte[160];
        int len = Ascii.Copy("socktool.elf ", line, 160);
        for (int i = 0; args[i] != 0 && len < 158; i++) line[len++] = args[i];
        line[len] = 0;

        int pid = SpawnWithHandles(line, clientChannel, -1);
        if (pid < 0) { Syscall.Close(clientChannel); return; }
        WaitAndReportExit(pid);
    }

    private static void RunBuiltinShell()
    {
        byte* lineBuffer = stackalloc byte[128];

        while (true)
        {
            Syscall.Print("$ ");
            ReadCommandLine(lineBuffer, 128);
            if (lineBuffer[0] == 0) continue;

            if (Ascii.Equals(lineBuffer, "help"))
            {
                Syscall.Print("  ls [path]  cat <path>  run <path>  clear  devs\n  stack <n> <part> [w]  stackdown  fs <cmd>  parts <dev>\n  netup [n]  netdown  netrestart  sock <cmd>  net <n> <cmd>  exit\n");
            }
            else if (Ascii.Equals(lineBuffer, "ls")) CommandLs(lineBuffer + 2);
            else if (Ascii.StartsWith(lineBuffer, "ls ")) CommandLs(lineBuffer + 3);
            else if (Ascii.StartsWith(lineBuffer, "net ")) CommandNet(lineBuffer + 4);
            else if (Ascii.Equals(lineBuffer, "netup")) CommandNetUp(lineBuffer + 5);
            else if (Ascii.StartsWith(lineBuffer, "netup ")) CommandNetUp(lineBuffer + 6);
            else if (Ascii.Equals(lineBuffer, "netdown")) CommandNetDown();
            else if (Ascii.Equals(lineBuffer, "netrestart")) CommandNetRestart();
            else if (Ascii.StartsWith(lineBuffer, "sock ")) CommandSock(lineBuffer + 5);
            else if (Ascii.StartsWith(lineBuffer, "cat ")) CommandCat(lineBuffer + 4);
            else if (Ascii.StartsWith(lineBuffer, "run ")) CommandRun(lineBuffer + 4);
            else if (Ascii.Equals(lineBuffer, "clear")) Syscall.ClearConsole();
            else if (Ascii.Equals(lineBuffer, "devs") || Ascii.Equals(lineBuffer, "lsdev")) CommandDevices();
            else if (Ascii.StartsWith(lineBuffer, "stack ")) CommandStack(lineBuffer + 6);
            else if (Ascii.Equals(lineBuffer, "stackdown")) TeardownStack();
            else if (Ascii.StartsWith(lineBuffer, "fs ")) CommandFs(lineBuffer + 3);
            else if (Ascii.StartsWith(lineBuffer, "parts ")) CommandPartitionList(lineBuffer + 6);
            else if (Ascii.Equals(lineBuffer, "exit")) Syscall.Exit(0);
            else
            {
                Syscall.Print("unknown command: ");
                Syscall.Print(lineBuffer);
                Syscall.Print("\n");
            }
        }
    }
    private static void RunSession()
    {
        while (true)
        {
            if (s_isSessionBroken)
            {
                Syscall.Print("init: shell unavailable, built-in console\n");
                RunBuiltinShell();
                return;
            }

            ulong mask = SupervisionMask();
            AddSlot(ref mask, s_controlChannel);

            int ready = Syscall.WaitAny(mask);
            if (ready < 0) { Syscall.Sleep(20); continue; }

            if (ready == s_controlChannel) ServeControl();
            SuperviseAll();       // always: a dead shell also leaves its ctl channel "ready" forever
        }
    }

    private static void Main()
    {
        Syscall.Print("init: online\n");
        InitializeState();
        LaunchUsbDrivers();

        if (LaunchShell() >= 0) { RunSession(); return; }

        Syscall.Print("init: no sh.elf, built-in console (type help)\n");
        RunBuiltinShell();
    }
}