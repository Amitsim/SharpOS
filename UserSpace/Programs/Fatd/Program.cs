// FAT32 filesystem daemon over a BlockClient disk slice.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace UserSpace.Fatd;

[StructLayout(LayoutKind.Sequential)]
internal struct FsNode
{
    public uint IsUsed;
    public uint Cluster;
    public uint Size;
    public uint Attributes;
    public uint CurrentCluster;
    public uint CurrentClusterIndex;
    public uint DirectoryCluster;
    public uint DirectoryIndex;
    public uint CachedEpoch;
}

[StructLayout(LayoutKind.Sequential)]
internal unsafe struct FsClientSession
{
    public int Slot;
    public int BufferHandle;
    public uint State;
    public uint Pages;
    public byte* Buffer;
    public FsNode* Nodes; // Array of MaxNodesPerClient in server memory
}

internal static unsafe partial class Program
{
    public const int MaxClients = 8;
    public const int MaxNodesPerClient = 32;

    private const ulong BlockBufferVa = KernelMemoryLayout.MapRangeStart + (1UL << 36);
    private const ulong ClientBufferBaseVa = KernelMemoryLayout.MapRangeStart + (1UL << 38);

    private static BlockClient s_block;
    private static FsClientSession* s_clients;
    private static byte* s_nameBuffer;
    private static byte* s_lfnBuffer;

    private static uint s_blockSize;
    private static uint s_bytesPerSector;
    private static uint s_sectorsPerCluster;
    private static uint s_clusterBytes;
    private static uint s_totalClusters;
    private static uint s_rootCluster;

    private static ulong s_fatOffsetBytes;
    private static ulong s_dataOffsetBytes;
    private static ulong s_currentFatSector;
    private static uint s_cachedCluster;
    private static uint s_walkDirCluster;
    private static uint s_walkIndex;
    private static uint s_walkCurrentCluster;

    private static byte* s_clusterBuffer;
    private static byte* s_fatSectorBuffer;

    private static bool s_isLfnValid;
    private static uint s_lfnOrdinalCount;
    private static byte s_lfnChecksum;

    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("fatd: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static bool ReadCluster(uint cluster)
    {
        if (cluster < 2 || cluster >= s_totalClusters + 2) return false;
        if (s_cachedCluster == cluster) return true;

        s_cachedCluster = 0;
        ulong byteOffset = s_dataOffsetBytes + (ulong)(cluster - 2) * s_clusterBytes;
        if (s_block.Read(byteOffset / s_blockSize, s_clusterBytes / s_blockSize, 0) != 0)
        {
            return false;
        }

        s_cachedCluster = cluster;
        return true;
    }

    private static uint NextCluster(uint cluster)
    {
        if (LoadFatSector((ulong)cluster * 4 / s_bytesPerSector) != 0) return 0;
        uint entry = *(uint*)(s_fatSectorBuffer + (cluster * 4) % s_bytesPerSector) & 0x0FFFFFFFu;
        if (entry < 2 || entry >= s_totalClusters + 2) return 0;
        return entry;
    }

    private static byte ToLower(byte c) => (c >= (byte)'A' && c <= (byte)'Z') ? (byte)(c + 32) : c;

    private static bool NameMatches(byte* actual, byte* expected, int expectedLength)
    {
        for (int i = 0; i < expectedLength; i++)
        {
            if (actual[i] == 0 || ToLower(actual[i]) != ToLower(expected[i])) return false;
        }
        return actual[expectedLength] == 0;
    }

    private static byte ComputeShortChecksum(byte* entry)
    {
        byte sum = 0;
        for (int i = 0; i < 11; i++)
        {
            sum = (byte)((((sum & 1) != 0) ? 0x80 : 0) + (sum >> 1) + entry[i]);
        }
        return sum;
    }

    private static void ParseLfnPiece(byte* entry)
    {
        uint ordinal = entry[0];
        if ((ordinal & 0x40) != 0)
        {
            s_lfnOrdinalCount = ordinal & 0x3F;
            s_lfnChecksum = entry[13];
            s_isLfnValid = s_lfnOrdinalCount >= 1 && s_lfnOrdinalCount <= 20;
            MemoryOperations.Zero(s_lfnBuffer, 272);
        }

        if (!s_isLfnValid || entry[13] != s_lfnChecksum) { s_isLfnValid = false; return; }
        uint index = ordinal & 0x3F;
        if (index < 1 || index > s_lfnOrdinalCount) { s_isLfnValid = false; return; }

        byte* dest = s_lfnBuffer + (index - 1) * 13;
        for (int k = 0; k < 13; k++)
        {
            int off = k < 5 ? 1 + k * 2 : (k < 11 ? 14 + (k - 5) * 2 : 28 + (k - 11) * 2);
            uint lo = entry[off];
            uint hi = entry[off + 1];
            if (lo == 0xFF && hi == 0xFF) dest[k] = 0;
            else dest[k] = hi != 0 ? (byte)'?' : (byte)lo;
        }
    }

    private static void ConstructEntryName(byte* entry)
    {
        if (s_isLfnValid && ComputeShortChecksum(entry) == s_lfnChecksum)
        {
            int n = 0;
            while (n < 260 && s_lfnBuffer[n] != 0)
            {
                s_nameBuffer[n] = s_lfnBuffer[n];
                n++;
            }
            s_nameBuffer[n] = 0;
            s_isLfnValid = false;
            return;
        }

        s_isLfnValid = false;
        byte flags = entry[12];
        int pos = 0;
        int baseLen = 8;
        while (baseLen > 0 && entry[baseLen - 1] == ' ')
            baseLen--;

        for (int i = 0; i < baseLen; i++)
        {
            byte c = entry[i];
            if (i == 0 && c == 0x05) c = 0xE5;
            s_nameBuffer[pos++] = (flags & 8) != 0 ? ToLower(c) : c;
        }

        int extLen = 3;
        while (extLen > 0 && entry[8 + extLen - 1] == ' ') extLen--;
        if (extLen > 0)
        {
            s_nameBuffer[pos++] = (byte)'.';
            for (int i = 0; i < extLen; i++)
            {
                byte c = entry[8 + i];
                s_nameBuffer[pos++] = (flags & 16) != 0 ? ToLower(c) : c;
            }
        }
        s_nameBuffer[pos] = 0;
    }

    private static int NextDirectoryEntry(uint dirCluster, uint* slotIndex, uint* attributes, uint* startCluster, uint* fileSize)
    {
        uint entriesPerCluster = s_clusterBytes / 32;
        s_isLfnValid = false;
        s_locationEntryCount = 0;

        while (true)
        {
            uint clusterIdx = *slotIndex / entriesPerCluster;
            if (!(s_walkDirCluster == dirCluster && s_walkIndex <= clusterIdx && s_walkCurrentCluster >= 2))
            {
                s_walkDirCluster = dirCluster;
                s_walkIndex = 0;
                s_walkCurrentCluster = dirCluster;
            }

            while (s_walkIndex < clusterIdx)
            {
                uint next = NextCluster(s_walkCurrentCluster);
                if (next == 0) return 0;
                s_walkCurrentCluster = next;
                s_walkIndex++;
            }

            if (!ReadCluster(s_walkCurrentCluster)) return -1;

            byte* entry = s_clusterBuffer + (*slotIndex % entriesPerCluster) * 32;
            byte first = entry[0];
            if (first == 0) return 0;

            uint slotInCluster = *slotIndex % entriesPerCluster;
            (*slotIndex)++;

            if (first == 0xE5)
            {
                s_isLfnValid = false;
                s_locationEntryCount = 0;
                continue;
            }

            byte attr = entry[11];
            if (attr == 0x0F)
            {
                if ((first & 0x40) != 0) s_locationEntryCount = 0;
                ParseLfnPiece(entry);
                if (s_locationEntryCount < 21)
                {
                    s_locationClusters[s_locationEntryCount] = s_walkCurrentCluster;
                    s_locationIndices[s_locationEntryCount] = slotInCluster;
                    s_locationEntryCount++;
                }
                continue;
            }

            if ((attr & 8) != 0)
            {
                s_isLfnValid = false;
                s_locationEntryCount = 0;
                continue;
            }

            ConstructEntryName(entry);
            if (s_nameBuffer[0] == (byte)'.' && (s_nameBuffer[1] == 0 || (s_nameBuffer[1] == (byte)'.' && s_nameBuffer[2] == 0)))
            {
                s_locationEntryCount = 0;
                continue;
            }

            if (s_locationEntryCount < 22)
            {
                s_locationClusters[s_locationEntryCount] = s_walkCurrentCluster;
                s_locationIndices[s_locationEntryCount] = slotInCluster;
                s_locationEntryCount++;
            }

            s_lastDirCluster = s_walkCurrentCluster;
            s_lastDirIndex = slotInCluster;
            *attributes = attr;
            *startCluster = ((uint)(*(ushort*)(entry + 20)) << 16) | *(ushort*)(entry + 26);
            *fileSize = *(uint*)(entry + 28);
            return 1;
        }
    }

    private static int Lookup(uint dirCluster, byte* name, int nameLength, uint* attributes, uint* startCluster, uint* fileSize)
    {
        uint slotIndex = 0;
        while (true)
        {
            int r = NextDirectoryEntry(dirCluster, &slotIndex, attributes, startCluster, fileSize);
            if (r <= 0) return r == 0 ? (int)KernelStatus.NotFound : (int)KernelStatus.IOError;
            if (NameMatches(s_nameBuffer, name, nameLength)) return 0;
        }
    }

    private static void SendReply(FsClientSession* c, uint op, uint tag, int status, ulong a0 = 0, ulong a1 = 0, int attachedHandle = -1)
    {
        if (c->State != 1) return;
        var reply = new FileSystemReply { Tag = tag, Status = status, Arg0 = a0, Arg1 = a1 };
        int rc = Syscall.SendChannel(c->Slot, &reply, sizeof(FileSystemReply), op | RpcChannel.ReplyFlag, attachedHandle, 0);
        if (rc < 0) c->State = 2;
    }

    private static bool IsNodeValid(FsClientSession* c, uint node) =>
        node < MaxNodesPerClient && c->Nodes[node].IsUsed != 0;

    private static uint GetDirectoryCluster(FsClientSession* c, uint node)
    {
        uint clu = c->Nodes[node].Cluster;
        return clu < 2 ? s_rootCluster : clu;
    }

    private static bool IsInBufferRange(FsClientSession* c, uint offset, uint length) =>
        c->Buffer != null && (ulong)offset + length <= (ulong)c->Pages * 4096;

    private static void HandleAttach(FsClientSession* c, int clientIndex, FileSystemRequest* request, int attachedHandle)
    {
        if (attachedHandle < 0)
        {
            SendReply(c, (uint)FileSystemOperation.Attach, request->Tag, (int)KernelStatus.Invalid);
            return;
        }

        if (c->Buffer != null)
        {
            Syscall.Close(attachedHandle);
            SendReply(c, (uint)FileSystemOperation.Attach, request->Tag, (int)KernelStatus.Busy);
            return;
        }

        HandleInfoRecord info = default;
        if (Syscall.HandleInfo(attachedHandle, &info) < 0 || info.Kind != HandleKind.Memory || info.Data0 == 0 || info.Data0 > 256)
        {
            Syscall.Close(attachedHandle);
            SendReply(c, (uint)FileSystemOperation.Attach, request->Tag, (int)KernelStatus.WrongType);
            return;
        }

        ulong va = ClientBufferBaseVa + (ulong)clientIndex * (1UL << 24);
        int rc = Syscall.MapMemory(attachedHandle, va, writable: true);
        if (rc < 0)
        {
            Syscall.Close(attachedHandle);
            SendReply(c, (uint)FileSystemOperation.Attach, request->Tag, rc);
            return;
        }

        c->BufferHandle = attachedHandle;
        c->Buffer = (byte*)va;
        c->Pages = info.Data0;
        SendReply(c, (uint)FileSystemOperation.Attach, request->Tag, 0, s_isVolumeWritable ? 1UL : 0UL);
    }

    private static void HandleLookup(FsClientSession* c, FileSystemRequest* request)
    {
        if (!IsNodeFresh(c, request->Node))
        {
            SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, (int)KernelStatus.BadObject);
            return;
        }

        if ((c->Nodes[request->Node].Attributes & 0x10) == 0)
        {
            SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, (int)KernelStatus.WrongType);
            return;
        }

        if (request->Length == 0 || request->Length > 255 || !IsInBufferRange(c, request->BufferOffset, request->Length))
        {
            SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, (int)KernelStatus.OutOfRange);
            return;
        }

        byte* name = stackalloc byte[264];
        int len = (int)request->Length;
        for (int i = 0; i < len; i++)
        {
            byte ch = c->Buffer[request->BufferOffset + (uint)i];
            if (ch == (byte)'/' || ch == (byte)'\\' || ch == 0)
            {
                SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, (int)KernelStatus.Invalid);
                return;
            }
            name[i] = ch;
        }
        name[len] = 0;

        if ((len == 1 && name[0] == (byte)'.') || (len == 2 && name[0] == (byte)'.' && name[1] == (byte)'.'))
        {
            SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, (int)KernelStatus.Invalid);
            return;
        }

        uint attr = 0, startClu = 0, size = 0;
        int rc = Lookup(GetDirectoryCluster(c, request->Node), name, len, &attr, &startClu, &size);
        if (rc < 0)
        {
            SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, rc);
            return;
        }

        int nodeSlot = AllocateNode(c, startClu, size, attr, s_lastDirCluster, s_lastDirIndex);
        if (nodeSlot < 0)
        {
            SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, (int)KernelStatus.Full);
            return;
        }

        SendReply(c, (uint)FileSystemOperation.Lookup, request->Tag, nodeSlot, size, attr);
    }

    private static void HandleRead(FsClientSession* c, FileSystemRequest* request)
    {
        uint node = request->Node;
        if (!IsNodeFresh(c, node))
        {
            SendReply(c, (uint)FileSystemOperation.Read, request->Tag, (int)KernelStatus.BadObject);
            return;
        }

        if ((c->Nodes[node].Attributes & 0x10) != 0)
        {
            SendReply(c, (uint)FileSystemOperation.Read, request->Tag, (int)KernelStatus.WrongType);
            return;
        }

        if (!IsInBufferRange(c, request->BufferOffset, request->Length))
        {
            SendReply(c, (uint)FileSystemOperation.Read, request->Tag, (int)KernelStatus.OutOfRange);
            return;
        }

        uint size = c->Nodes[node].Size;
        ulong offset = request->Offset;
        if (offset >= size || request->Length == 0)
        {
            SendReply(c, (uint)FileSystemOperation.Read, request->Tag, 0);
            return;
        }

        uint want = request->Length;
        if (want > size - (uint)offset) want = size - (uint)offset;

        uint targetClusterIdx = (uint)(offset / s_clusterBytes);
        uint clu = c->Nodes[node].Cluster;
        uint curIdx = 0;

        if (c->Nodes[node].CurrentCluster >= 2 && c->Nodes[node].CurrentClusterIndex <= targetClusterIdx)
        {
            clu = c->Nodes[node].CurrentCluster;
            curIdx = c->Nodes[node].CurrentClusterIndex;
        }

        if (clu < 2)
        {
            SendReply(c, (uint)FileSystemOperation.Read, request->Tag, (int)KernelStatus.IOError);
            return;
        }

        while (curIdx < targetClusterIdx)
        {
            clu = NextCluster(clu);
            if (clu == 0)
            {
                SendReply(c, (uint)FileSystemOperation.Read, request->Tag, (int)KernelStatus.IOError);
                return;
            }
            curIdx++;
        }

        uint intraOffset = (uint)(offset % s_clusterBytes);
        uint completed = 0;
        byte* destination = c->Buffer + request->BufferOffset;

        while (true)
        {
            if (!ReadCluster(clu))
            {
                SendReply(c, (uint)FileSystemOperation.Read, request->Tag, completed > 0 ? (int)completed : (int)KernelStatus.IOError);
                return;
            }

            c->Nodes[node].CurrentCluster = clu;
            c->Nodes[node].CurrentClusterIndex = curIdx;

            uint chunk = s_clusterBytes - intraOffset;
            if (chunk > want - completed) chunk = want - completed;

            MemoryOperations.Copy(destination + completed, s_clusterBuffer + intraOffset, chunk);
            completed += chunk;
            intraOffset = 0;

            if (completed == want) break;
            clu = NextCluster(clu);
            if (clu == 0) break;
            curIdx++;
        }

        SendReply(c, (uint)FileSystemOperation.Read, request->Tag, (int)completed);
    }

    private static void HandleReadDirectory(FsClientSession* c, FileSystemRequest* request)
    {
        if (!IsNodeFresh(c, request->Node))
        {
            SendReply(c, (uint)FileSystemOperation.ReadDirectory, request->Tag, (int)KernelStatus.BadObject);
            return;
        }

        if ((c->Nodes[request->Node].Attributes & 0x10) == 0)
        {
            SendReply(c, (uint)FileSystemOperation.ReadDirectory, request->Tag, (int)KernelStatus.WrongType);
            return;
        }

        if (!IsInBufferRange(c, request->BufferOffset, (uint)sizeof(DirectoryEntryRecord)) || request->Offset > 0xFFFFFF)
        {
            SendReply(c, (uint)FileSystemOperation.ReadDirectory, request->Tag, (int)KernelStatus.OutOfRange);
            return;
        }

        uint slotIdx = (uint)request->Offset;
        uint attr = 0, clu = 0, size = 0;
        int rc = NextDirectoryEntry(GetDirectoryCluster(c, request->Node), &slotIdx, &attr, &clu, &size);

        if (rc < 0)
        {
            SendReply(c, (uint)FileSystemOperation.ReadDirectory, request->Tag, (int)KernelStatus.IOError);
            return;
        }

        if (rc == 0)
        {
            SendReply(c, (uint)FileSystemOperation.ReadDirectory, request->Tag, 0, slotIdx);
            return;
        }

        var record = (DirectoryEntryRecord*)(c->Buffer + request->BufferOffset);
        MemoryOperations.Zero(record, (ulong)sizeof(DirectoryEntryRecord));

        uint nameLen = 0;
        while (nameLen < 255 && s_nameBuffer[nameLen] != 0)
        {
            record->Name[nameLen] = s_nameBuffer[nameLen];
            nameLen++;
        }
        record->Name[nameLen] = 0;
        record->Size = size;
        record->Attributes = attr;
        record->NameLength = nameLen;

        SendReply(c, (uint)FileSystemOperation.ReadDirectory, request->Tag, 1, slotIdx);
    }

    private static void HandleClose(FsClientSession* c, FileSystemRequest* request)
    {
        if (request->Node == 0 || !IsNodeValid(c, request->Node))
        {
            SendReply(c, (uint)FileSystemOperation.Close, request->Tag, (int)KernelStatus.BadObject);
            return;
        }

        c->Nodes[request->Node].IsUsed = 0;
        SendReply(c, (uint)FileSystemOperation.Close, request->Tag, 0);
    }

    private static void HandleConnect(FsClientSession* c, FileSystemRequest* request)
    {
        int newIdx = -1;
        for (int i = 0; i < MaxClients; i++)
        {
            if (s_clients[i].State == 0)
            {
                newIdx = i;
                break;
            }
        }

        if (newIdx < 0)
        {
            SendReply(c, (uint)FileSystemOperation.Connect, request->Tag, (int)KernelStatus.Full);
            return;
        }

        int pair = Syscall.CreateChannel();
        if (pair < 0)
        {
            SendReply(c, (uint)FileSystemOperation.Connect, request->Tag, pair);
            return;
        }

        int serverSlot = pair & 0xFFFF;
        int clientSlot = pair >> 16;
        InitializeClientSession(s_clients + newIdx, serverSlot, newIdx);

        var reply = new FileSystemReply { Tag = request->Tag, Status = 0 };
        int rc = c->State == 1
            ? Syscall.SendChannel(c->Slot, &reply, sizeof(FileSystemReply), (uint)FileSystemOperation.Connect | RpcChannel.ReplyFlag, clientSlot)
            : (int)KernelStatus.Closed;

        if (rc < 0)
        {
            Syscall.Close(clientSlot);
            Syscall.Close(serverSlot);
            s_clients[newIdx].State = 0;
            if (c->State == 1) c->State = 2;
        }
    }

    private static void Dispatch(int clientIndex, in ChannelMessageRecord record)
    {
        FsClientSession* c = s_clients + clientIndex;
        uint op = record.Type;
        int handle = record.HandleSlot;

        fixed (byte* dataPtr = record.Data)
        {
            var request = (FileSystemRequest*)dataPtr;

        if (record.Length < (uint)sizeof(FileSystemRequest))
        {
            SendReply(c, op, record.Length >= 4 ? request->Tag : 0, (int)KernelStatus.Invalid);
            if (handle >= 0) Syscall.Close(handle);
            return;
        }

        if (op == (uint)FileSystemOperation.Attach)
        {
            HandleAttach(c, clientIndex, request, handle);
            return;
        }

        if (handle >= 0) Syscall.Close(handle);

        if (op == (uint)FileSystemOperation.Lookup) HandleLookup(c, request);
        else if (op == (uint)FileSystemOperation.Read) HandleRead(c, request);
        else if (op == (uint)FileSystemOperation.ReadDirectory) HandleReadDirectory(c, request);
        else if (op == (uint)FileSystemOperation.Close) HandleClose(c, request);
        else if (op == (uint)FileSystemOperation.Connect) HandleConnect(c, request);
        else if (op == (uint)FileSystemOperation.Create) HandleCreate(c, request);
        else if (op == (uint)FileSystemOperation.Write) HandleWrite(c, request);
        else if (op == (uint)FileSystemOperation.Truncate) HandleTruncate(c, request);
        else if (op == (uint)FileSystemOperation.Unlink) HandleUnlink(c, request);
        else if (op == (uint)FileSystemOperation.Sync) HandleSync(c, request);
        else SendReply(c, op, request->Tag, (int)KernelStatus.Invalid);
    }
        }

    private static void TeardownClient(int clientIndex)
    {
        FsClientSession* c = s_clients + clientIndex;
        if (c->BufferHandle >= 0) Syscall.Close(c->BufferHandle);
        Syscall.Close(c->Slot);
        c->State = 0;
        c->Buffer = null;
        c->BufferHandle = -1;
    }

    private static void InitializeClientSession(FsClientSession* session, int slot, int clientIndex)
    {
        session->Slot = slot;
        session->State = 1;
        session->BufferHandle = -1;
        session->Buffer = null;
        session->Pages = 0;

        for (int i = 0; i < MaxNodesPerClient; i++)
        {
            session->Nodes[i].IsUsed = 0;
        }

        session->Nodes[0].IsUsed = 1;
        session->Nodes[0].Cluster = s_rootCluster;
        session->Nodes[0].Size = 0;
        session->Nodes[0].Attributes = 0x10; // Directory
        session->Nodes[0].CachedEpoch = s_currentEpoch;
    }

    private static int MountVolume()
    {
        if (s_block.Read(lba: 0, count: 1, byteOffset: 0) != 0) return (int)KernelStatus.IOError;
        byte* bpb = s_block.BufferVa;
        if (bpb[510] != 0x55 || bpb[511] != 0xAA) return (int)KernelStatus.Invalid;

        s_bytesPerSector = *(ushort*)(bpb + 11);
        s_sectorsPerCluster = bpb[13];
        uint reservedSectors = *(ushort*)(bpb + 14);
        uint fatCount = bpb[16];
        uint rootEntryCount = *(ushort*)(bpb + 17);
        uint totalSectors16 = *(ushort*)(bpb + 19);
        uint fatSize16 = *(ushort*)(bpb + 22);
        uint totalSectors32 = *(uint*)(bpb + 32);
        uint fatSize32 = *(uint*)(bpb + 36);
        s_rootCluster = *(uint*)(bpb + 44);

        if (s_bytesPerSector != 512 && s_bytesPerSector != 1024 && s_bytesPerSector != 2048 && s_bytesPerSector != 4096)
        {
            return (int)KernelStatus.Invalid;
        }

        if (s_sectorsPerCluster == 0 || (s_sectorsPerCluster & (s_sectorsPerCluster - 1)) != 0 || s_sectorsPerCluster > 128)
        {
            return (int)KernelStatus.Invalid;
        }

        if (reservedSectors == 0 || fatCount == 0 || fatCount > 4 || rootEntryCount != 0 || fatSize16 != 0 || fatSize32 == 0)
        {
            return (int)KernelStatus.Invalid; // Not FAT32
        }

        if (s_bytesPerSector % s_blockSize != 0) return (int)KernelStatus.Invalid;

        uint totalSectors = totalSectors16 != 0 ? totalSectors16 : totalSectors32;
        ulong metadataSectors = (ulong)reservedSectors + (ulong)fatCount * fatSize32;
        if (totalSectors <= metadataSectors) return (int)KernelStatus.Invalid;

        s_totalClusters = (uint)((totalSectors - metadataSectors) / s_sectorsPerCluster);
        if (s_totalClusters < 65525 || s_rootCluster < 2) return (int)KernelStatus.Invalid;

        s_clusterBytes = s_bytesPerSector * s_sectorsPerCluster;
        if (s_clusterBytes > 16 * 4096) return (int)KernelStatus.Invalid;

        s_fatOffsetBytes = (ulong)reservedSectors * s_bytesPerSector;
        s_dataOffsetBytes = metadataSectors * s_bytesPerSector;
        s_currentFatSector = 0xFFFFFFFFFFFFFFFFUL;
        s_cachedCluster = 0;

        s_fatCopies = fatCount;
        s_sectorsPerFat = fatSize32;
        s_fsInfoSector = *(ushort*)(bpb + 48);
        s_allocationHintCluster = 2;
        s_walkDirCluster = 0;
        s_currentEpoch = 1;

        s_isVolumeWritable = s_block.IsWritable;
        if (s_isVolumeWritable)
        {
            int r = BeginVolumeWrites();
            if (r != 0) return r;
        }

        return 0;
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.HandleCount < 2)
        {
            Fail("requires block channel in slot 0 and file channel in slot 1", -1);
        }

        int rc = BlockClient.Open(channel: 0, out s_block);
        if (rc < 0) Fail("BlockClient.Open", rc);
        s_blockSize = s_block.BlockSize;

        rc = s_block.RegisterBuffer(pages: 18, BlockBufferVa);
        if (rc < 0) Fail("BlockClient.RegisterBuffer", rc);

        s_clusterBuffer = s_block.BufferVa;
        s_fatSectorBuffer = s_block.BufferVa + 16 * 4096;
        s_stagingBuffer = s_block.BufferVa + 17 * 4096;

        int memHandle = Syscall.CreateMemory(4, contiguous: false);
        if (memHandle < 0) Fail("MemoryCreate server state", memHandle);

        rc = Syscall.MapMemory(memHandle, KernelMemoryLayout.MapRangeStart + (1UL << 35), writable: true);
        if (rc < 0) Fail("MemoryMap server state", rc);

        byte* p = (byte*)(KernelMemoryLayout.MapRangeStart + (1UL << 35));
        s_clients = (FsClientSession*)p;

        var nodeMemory = (FsNode*)(p + sizeof(FsClientSession) * MaxClients);
        for (int i = 0; i < MaxClients; i++)
        {
            s_clients[i].Nodes = nodeMemory + i * MaxNodesPerClient;
        }

        s_nameBuffer = (byte*)(nodeMemory + MaxClients * MaxNodesPerClient);
        s_lfnBuffer = s_nameBuffer + 272;
        s_locationClusters = (uint*)(s_lfnBuffer + 272);
        s_locationIndices = s_locationClusters + 22;

        rc = MountVolume();
        if (rc < 0) Fail("MountVolume (is slice FAT32?)", rc);

        Syscall.Print("fatd: FAT32, ");
        Syscall.PrintInt64(s_bytesPerSector);
        Syscall.Print(" B/sector, ");
        Syscall.PrintInt64(s_sectorsPerCluster);
        Syscall.Print(" sectors/cluster, ");
        Syscall.PrintInt64(s_totalClusters);
        Syscall.Print(s_isVolumeWritable ? " clusters, READ-WRITE\n" : " clusters, read-only\n");

        InitializeClientSession(s_clients, slot: 1, clientIndex: 0);

        ChannelMessageRecord record = default;
        while (true)
        {
            ulong waitMask = 0;
            int liveCount = 0;

            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State == 1)
                {
                    waitMask |= 1UL << s_clients[ci].Slot;
                    liveCount++;
                }
            }

            if (liveCount == 0) break;
            Syscall.WaitAny(waitMask);

            for (int ci = 0; ci < MaxClients; ci++)
            {
                if (s_clients[ci].State != 1) continue;

                while (s_clients[ci].State == 1)
                {
                    int r = Syscall.ReceiveChannel(s_clients[ci].Slot, &record);
                    if (r == 1)
                    {
                        Dispatch(ci, in record);
                        continue;
                    }
                    if (r == (int)KernelStatus.Closed)
                    {
                        s_clients[ci].State = 2;
                    }
                    break;
                }

                if (s_clients[ci].State == 2)
                {
                    TeardownClient(ci);
                }
            }
        }

        if (s_isVolumeWritable)
        {
            EndVolumeWrites();
        }

        s_block.UnregisterBuffer();
        Syscall.Print("fatd: no clients remaining, exit\n");
        Syscall.Exit(0);
    }
}
