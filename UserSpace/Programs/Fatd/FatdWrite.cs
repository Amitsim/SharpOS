// Write path for fatd: atomic directory updates, cluster allocation/freeing, and dirty bit tracking.

using SharpKernel.Abi;

namespace UserSpace.Fatd;

internal static unsafe partial class Program
{
    private static bool s_isVolumeWritable;
    private static bool s_isDirtyMarked;
    private static bool s_wasCleanAtStart;
    private static bool s_hasIoError;

    private static uint s_fatCopies;
    private static uint s_sectorsPerFat;
    private static uint s_fsInfoSector;
    private static uint s_allocationHintCluster;
    private static uint s_currentEpoch;
    private static uint s_locationEntryCount;

    private static uint* s_locationClusters;
    private static uint* s_locationIndices;
    private static uint s_lastDirCluster;
    private static uint s_lastDirIndex;
    private static int s_writeErrorCode;
    private static byte* s_stagingBuffer;

    private static int WriteRange(ulong byteOffset, byte* source, uint length)
    {
        while (length > 0)
        {
            ulong blk0 = byteOffset / s_blockSize;
            uint intraOffset = (uint)(byteOffset % s_blockSize);
            uint chunk = 4096 - intraOffset;
            if (chunk > length) chunk = length;
            uint blocksToRead = (intraOffset + chunk + s_blockSize - 1) / s_blockSize;

            if (intraOffset != 0 || chunk % s_blockSize != 0)
            {
                int rc = s_block.Read(blk0, blocksToRead, 17 * 4096);
                if (rc != 0) return rc;
            }

            for (uint i = 0; i < chunk; i++)
            {
                s_stagingBuffer[intraOffset + i] = source[i];
            }

            int writeRc = s_block.Write(blk0, blocksToRead, 17 * 4096);
            if (writeRc != 0) return writeRc;

            byteOffset += chunk;
            source += chunk;
            length -= chunk;
        }

        return 0;
    }

    private static int StoreRange(uint cluster, uint offset, uint length)
    {
        if (s_cachedCluster != cluster) return (int)KernelStatus.IOError;
        return WriteRange(s_dataOffsetBytes + (ulong)(cluster - 2) * s_clusterBytes + offset, s_clusterBuffer + offset, length);
    }

    private static int ZeroCluster(uint cluster)
    {
        MemoryOperations.Zero(s_clusterBuffer, s_clusterBytes);
        s_cachedCluster = 0;

        ulong lba = (s_dataOffsetBytes + (ulong)(cluster - 2) * s_clusterBytes) / s_blockSize;
        if (s_block.Write(lba, s_clusterBytes / s_blockSize, 0) != 0)
        {
            return (int)KernelStatus.IOError;
        }

        s_cachedCluster = cluster;
        return 0;
    }

    private static int LoadFatSector(ulong sector)
    {
        if (sector == s_currentFatSector) return 0;

        ulong lba = (s_fatOffsetBytes + sector * s_bytesPerSector) / s_blockSize;
        int rc = s_block.Read(lba, s_bytesPerSector / s_blockSize, 16 * 4096);
        if (rc != 0)
        {
            s_hasIoError = true;
            s_currentFatSector = 0xFFFFFFFFFFFFFFFFUL;
            return rc;
        }

        s_currentFatSector = sector;
        return 0;
    }

    private static uint GetFatEntry(uint cluster)
    {
        if (LoadFatSector((ulong)cluster * 4 / s_bytesPerSector) != 0) return 0xFFFFFFFFu;
        return *(uint*)(s_fatSectorBuffer + (cluster * 4) % s_bytesPerSector) & 0x0FFFFFFFu;
    }

    private static int SetFatEntry(uint cluster, uint value)
    {
        ulong sector = (ulong)cluster * 4 / s_bytesPerSector;
        int rc = LoadFatSector(sector);
        if (rc != 0) return rc;

        uint* p = (uint*)(s_fatSectorBuffer + (cluster * 4) % s_bytesPerSector);
        *p = (*p & 0xF0000000u) | (value & 0x0FFFFFFFu);

        for (uint i = 0; i < s_fatCopies; i++)
        {
            ulong lba = (s_fatOffsetBytes + (sector + (ulong)i * s_sectorsPerFat) * s_bytesPerSector) / s_blockSize;
            rc = s_block.Write(lba, s_bytesPerSector / s_blockSize, 16 * 4096);
            if (rc != 0)
            {
                s_currentFatSector = 0xFFFFFFFFFFFFFFFFUL;
                return rc;
            }
        }

        return 0;
    }

    private static uint AllocateCluster()
    {
        uint total = s_totalClusters + 2;
        uint candidate = (s_allocationHintCluster < 2 || s_allocationHintCluster >= total) ? 2u : s_allocationHintCluster;

        for (uint k = 0; k < s_totalClusters; k++)
        {
            uint entry = GetFatEntry(candidate);
            if (entry == 0xFFFFFFFFu) { s_writeErrorCode = (int)KernelStatus.IOError; return 0; }

            if (entry == 0)
            {
                if (SetFatEntry(candidate, 0x0FFFFFFFu) != 0)
                {
                    s_writeErrorCode = (int)KernelStatus.IOError;
                    return 0;
                }
                s_allocationHintCluster = candidate + 1;
                return candidate;
            }

            candidate++;
            if (candidate >= total) candidate = 2;
        }

        s_writeErrorCode = (int)KernelStatus.NoSpace;
        return 0;
    }

    private static int FreeClusterChain(uint startCluster)
    {
        uint current = startCluster;
        uint hops = 0;

        while (current >= 2 && current < s_totalClusters + 2 && hops++ < 0x1000000)
        {
            uint next = GetFatEntry(current);
            if (next == 0xFFFFFFFFu) return (int)KernelStatus.IOError;

            if (SetFatEntry(current, 0) != 0) return (int)KernelStatus.IOError;
            if (current < s_allocationHintCluster) s_allocationHintCluster = current;

            if (next < 2 || next >= s_totalClusters + 2) break;
            current = next;
        }

        return 0;
    }

    private static int BeginVolumeWrites()
    {
        if (s_fsInfoSector != 0 && s_fsInfoSector != 0xFFFF)
        {
            ulong lba = (ulong)s_fsInfoSector * s_bytesPerSector / s_blockSize;
            if (s_block.Read(lba, s_bytesPerSector / s_blockSize, 17 * 4096) == 0)
            {
                byte* s = s_stagingBuffer;
                if (*(uint*)s == 0x41615252u && *(uint*)(s + 484) == 0x61417272u)
                {
                    *(uint*)(s + 488) = 0xFFFFFFFFu;
                    *(uint*)(s + 492) = 0xFFFFFFFFu;
                    if (s_block.Write(lba, s_bytesPerSector / s_blockSize, 17 * 4096) != 0)
                    {
                        return (int)KernelStatus.IOError;
                    }
                }
            }
        }

        uint f1 = GetFatEntry(1);
        if (f1 == 0xFFFFFFFFu) return (int)KernelStatus.IOError;
        s_wasCleanAtStart = (f1 & 0x08000000u) != 0;

        if (s_wasCleanAtStart && SetFatEntry(1, f1 & ~0x08000000u) != 0)
        {
            return (int)KernelStatus.IOError;
        }

        s_isDirtyMarked = true;
        return 0;
    }

    private static void EndVolumeWrites()
    {
        if (s_isDirtyMarked && s_wasCleanAtStart)
        {
            uint f1 = GetFatEntry(1);
            if (f1 != 0xFFFFFFFFu)
            {
                SetFatEntry(1, f1 | 0x08000000u);
            }
        }

        s_block.Flush();
        s_isDirtyMarked = false;
    }

    private static bool IsValidFileName(byte* name, int length)
    {
        if (length < 1 || length > 255) return false;
        if (name[length - 1] == (byte)'.' || name[length - 1] == (byte)' ') return false;

        for (int i = 0; i < length; i++)
        {
            byte c = name[i];
            if (c < 32 || c >= 127) return false;
            if (c == (byte)'"' || c == (byte)'*' || c == (byte)'/' || c == (byte)':' || c == (byte)'<' ||
                c == (byte)'>' || c == (byte)'?' || c == (byte)'\\' || c == (byte)'|')
            {
                return false;
            }
        }
        return true;
    }

    private static byte SanitizeShortChar(byte c)
    {
        if (c >= (byte)'a' && c <= (byte)'z') return (byte)(c - 32);
        if ((c >= (byte)'A' && c <= (byte)'Z') || (c >= (byte)'0' && c <= (byte)'9')) return c;
        if (c == (byte)'$' || c == (byte)'%' || c == (byte)'\'' || c == (byte)'-' || c == (byte)'_' || c == (byte)'@' ||
            c == (byte)'~' || c == (byte)'!' || c == (byte)'(' || c == (byte)')' || c == (byte)'{' || c == (byte)'}' ||
            c == (byte)'^' || c == (byte)'#' || c == (byte)'&')
        {
            return c;
        }
        return (byte)'_';
    }

    private static bool TryFormat8Dot3(byte* name, int length, byte* out11, byte* outNtFlags)
    {
        int dotIndex = -1;
        for (int i = length - 1; i >= 0; i--)
        {
            if (name[i] == (byte)'.') { dotIndex = i; break; }
        }

        int baseLen = dotIndex < 0 ? length : dotIndex;
        int extLen = dotIndex < 0 ? 0 : length - dotIndex - 1;
        if (baseLen < 1 || baseLen > 8 || extLen > 3) return false;

        for (int i = 0; i < 11; i++) out11[i] = (byte)' ';
        bool lowerBase = false, upperBase = false, lowerExt = false, upperExt = false;

        for (int i = 0; i < length; i++)
        {
            if (i == dotIndex) continue;
            byte c = name[i];
            bool inExt = dotIndex >= 0 && i > dotIndex;
            if (c == (byte)'.' || c == (byte)' ') return false;

            if (c >= (byte)'a' && c <= (byte)'z')
            {
                if (inExt) lowerExt = true; else lowerBase = true;
                c = (byte)(c - 32);
            }
            else if (c >= (byte)'A' && c <= (byte)'Z')
            {
                if (inExt) upperExt = true; else upperBase = true;
            }

            if (SanitizeShortChar(c) != c) return false;
            int targetPos = inExt ? 8 + (i - dotIndex - 1) : i;
            out11[targetPos] = c;
        }

        if ((lowerBase && upperBase) || (lowerExt && upperExt)) return false;
        *outNtFlags = (byte)((lowerBase ? 0x08 : 0) | (lowerExt ? 0x10 : 0));
        return true;
    }

    private static int IsShortNameOccupied(uint dirCluster, byte* name11)
    {
        uint entriesPerCluster = s_clusterBytes / 32;
        uint current = dirCluster;
        uint hops = 0;

        while (current >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(current)) return -1;
            for (uint i = 0; i < entriesPerCluster; i++)
            {
                byte* e = s_clusterBuffer + i * 32;
                if (e[0] == 0) return 0;
                if (e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) continue;

                bool match = true;
                for (int k = 0; k < 11; k++)
                {
                    if (e[k] != name11[k]) { match = false; break; }
                }
                if (match) return 1;
            }

            s_hasIoError = false;
            current = NextCluster(current);
            if (current == 0 && s_hasIoError) return -1;
        }

        return 0;
    }

    private static int GenerateShortAlias(uint dirCluster, byte* name, int length, byte* out11)
    {
        int start = 0;
        while (start < length && (name[start] == (byte)'.' || name[start] == (byte)' ')) start++;
        int dot = -1;
        for (int i = length - 1; i >= start; i--)
        {
            if (name[i] == (byte)'.') { dot = i; break; }
        }

        int baseEnd = dot < 0 ? length : dot;
        byte* base6 = stackalloc byte[8];
        byte* ext3 = stackalloc byte[4];
        byte* digits = stackalloc byte[8];
        int baseLen = 0, extLen = 0;

        for (int i = start; i < baseEnd && baseLen < 6; i++)
        {
            byte c = name[i];
            if (c == (byte)'.' || c == (byte)' ') continue;
            base6[baseLen++] = SanitizeShortChar(c);
        }

        if (baseLen == 0) base6[baseLen++] = (byte)'_';
        if (dot >= 0)
        {
            for (int i = dot + 1; i < length && extLen < 3; i++)
            {
                if (name[i] == (byte)' ') continue;
                ext3[extLen++] = SanitizeShortChar(name[i]);
            }
        }

        for (uint attempt = 1; attempt < 10000; attempt++)
        {
            int digitCount = 0;
            uint v = attempt;
            while (v != 0)
            {
                digits[digitCount++] = (byte)('0' + (int)(v % 10));
                v /= 10;
            }

            int keep = 8 - 1 - digitCount;
            if (keep > baseLen) keep = baseLen;

            for (int i = 0; i < 11; i++) out11[i] = (byte)' ';
            for (int i = 0; i < keep; i++) out11[i] = base6[i];
            out11[keep] = (byte)'~';
            for (int i = 0; i < digitCount; i++) out11[keep + 1 + i] = digits[digitCount - 1 - i];
            for (int i = 0; i < extLen; i++) out11[8 + i] = ext3[i];

            int occupied = IsShortNameOccupied(dirCluster, out11);
            if (occupied < 0) return (int)KernelStatus.IOError;
            if (occupied == 0) return 0;
        }

        return (int)KernelStatus.AlreadyExists;
    }

    private static void BuildLfnEntry(byte* dest, byte* name, int nameLen, uint ordinal, bool isLast, byte checksum)
    {
        MemoryOperations.Zero(dest, 32);
        dest[0] = (byte)(ordinal | (isLast ? 0x40u : 0u));
        dest[11] = 0x0F;
        dest[13] = checksum;

        int baseIdx = (int)(ordinal - 1) * 13;
        for (int k = 0; k < 13; k++)
        {
            int off = k < 5 ? 1 + k * 2 : (k < 11 ? 14 + (k - 5) * 2 : 28 + (k - 11) * 2);
            int charIdx = baseIdx + k;
            uint ch = charIdx < nameLen ? (uint)name[charIdx] : (charIdx == nameLen ? 0u : 0xFFFFu);
            dest[off] = (byte)ch;
            dest[off + 1] = (byte)(ch >> 8);
        }
    }

    private static void BuildShortEntry(byte* dest, byte* name11, byte ntFlags, byte attributes, uint cluster, uint fileSize)
    {
        MemoryOperations.Zero(dest, 32);
        for (int i = 0; i < 11; i++) dest[i] = name11[i];
        dest[11] = attributes;
        dest[12] = ntFlags;
        *(ushort*)(dest + 16) = 0x21; // Baseline DOS date (1980-01-01)
        *(ushort*)(dest + 18) = 0x21;
        *(ushort*)(dest + 24) = 0x21;
        *(ushort*)(dest + 20) = (ushort)(cluster >> 16);
        *(ushort*)(dest + 26) = (ushort)cluster;
        *(uint*)(dest + 28) = fileSize;
    }

    private static int WriteDirectorySlot(uint cluster, uint slotIndex, byte* entryData)
    {
        if (!ReadCluster(cluster)) return (int)KernelStatus.IOError;
        for (int i = 0; i < 32; i++)
        {
            s_clusterBuffer[slotIndex * 32 + (uint)i] = entryData[i];
        }
        return StoreRange(cluster, slotIndex * 32, 32);
    }

    private static int FindFreeSlots(uint dirCluster, uint count, uint* outClusters, uint* outIndices)
    {
        uint entriesPerCluster = s_clusterBytes / 32;
        uint current = dirCluster;
        uint run = 0;
        uint hops = 0;
        bool foundEnd = false;

        while (true)
        {
            if (current < 2 || hops++ > 0x100000) return (int)KernelStatus.NoSpace;
            if (!ReadCluster(current)) return (int)KernelStatus.IOError;

            for (uint i = 0; i < entriesPerCluster; i++)
            {
                byte flag = s_clusterBuffer[i * 32];
                if (flag == 0) foundEnd = true;

                if (foundEnd || flag == 0xE5)
                {
                    outClusters[run] = current;
                    outIndices[run] = i;
                    run++;
                    if (run == count) return 0;
                }
                else
                {
                    run = 0;
                }
            }

            s_hasIoError = false;
            uint next = NextCluster(current);
            if (next == 0)
            {
                if (s_hasIoError) return (int)KernelStatus.IOError;
                next = AllocateCluster();
                if (next == 0) return s_writeErrorCode;
                if (ZeroCluster(next) != 0) return (int)KernelStatus.IOError;
                if (SetFatEntry(current, next) != 0) return (int)KernelStatus.IOError;
            }
            current = next;
        }
    }

    private static int IsDirectoryEmpty(uint dirCluster)
    {
        uint entriesPerCluster = s_clusterBytes / 32;
        uint current = dirCluster;
        uint hops = 0;

        while (current >= 2 && hops++ < 0x100000)
        {
            if (!ReadCluster(current)) return (int)KernelStatus.IOError;
            for (uint i = 0; i < entriesPerCluster; i++)
            {
                byte* e = s_clusterBuffer + i * 32;
                if (e[0] == 0) return 1;
                if (e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0) continue;
                if (e[0] == (byte)'.' && (e[1] == (byte)' ' || (e[1] == (byte)'.' && e[2] == (byte)' '))) continue;
                return 0;
            }

            s_hasIoError = false;
            current = NextCluster(current);
            if (current == 0 && s_hasIoError) return (int)KernelStatus.IOError;
        }

        return 1;
    }

    private static int CreateInDirectory(
        uint dirCluster,
        byte* name,
        int nameLen,
        bool isDirectory,
        out uint outCluster,
        out uint outAttributes,
        out uint outDirCluster,
        out uint outDirIndex)
    {
        outCluster = 0;
        outAttributes = 0;
        outDirCluster = 0;
        outDirIndex = 0;

        if (!IsValidFileName(name, nameLen)) return (int)KernelStatus.Invalid;

        uint existingAttr = 0, existingClu = 0, existingSize = 0;
        int lookupRc = Lookup(dirCluster, name, nameLen, &existingAttr, &existingClu, &existingSize);
        if (lookupRc == 0) return (int)KernelStatus.AlreadyExists;
        if (lookupRc != (int)KernelStatus.NotFound) return lookupRc;

        byte* shortName11 = stackalloc byte[12];
        byte ntFlags = 0;
        uint lfnEntryCount = 0;

        if (TryFormat8Dot3(name, nameLen, shortName11, &ntFlags))
        {
            int occupied = IsShortNameOccupied(dirCluster, shortName11);
            if (occupied < 0) return (int)KernelStatus.IOError;
            if (occupied == 1) return (int)KernelStatus.AlreadyExists;
        }
        else
        {
            int r = GenerateShortAlias(dirCluster, name, nameLen, shortName11);
            if (r != 0) return r;
            lfnEntryCount = (uint)((nameLen + 12) / 13);
        }

        uint* slotClusters = stackalloc uint[24];
        uint* slotIndices = stackalloc uint[24];
        int allocRc = FindFreeSlots(dirCluster, lfnEntryCount + 1, slotClusters, slotIndices);
        if (allocRc != 0) return allocRc;

        uint newCluster = 0;
        if (isDirectory)
        {
            newCluster = AllocateCluster();
            if (newCluster == 0) return s_writeErrorCode;
            if (ZeroCluster(newCluster) != 0) return (int)KernelStatus.IOError;

            byte* dotName = stackalloc byte[12];
            for (int i = 0; i < 11; i++) dotName[i] = (byte)' ';
            dotName[0] = (byte)'.';
            BuildShortEntry(s_clusterBuffer, dotName, 0, 0x10, newCluster, 0);

            dotName[1] = (byte)'.';
            BuildShortEntry(s_clusterBuffer + 32, dotName, 0, 0x10, dirCluster == s_rootCluster ? 0u : dirCluster, 0);
            if (StoreRange(newCluster, 0, 64) != 0) return (int)KernelStatus.IOError;
        }

        byte* entryBytes = stackalloc byte[32];
        byte chk = ComputeShortChecksum(shortName11);

        for (uint k = 0; k < lfnEntryCount; k++)
        {
            BuildLfnEntry(entryBytes, name, nameLen, lfnEntryCount - k, k == 0, chk);
            if (WriteDirectorySlot(slotClusters[k], slotIndices[k], entryBytes) != 0) return (int)KernelStatus.IOError;
        }

        byte finalAttr = isDirectory ? (byte)0x10 : (byte)0x20;
        BuildShortEntry(entryBytes, shortName11, ntFlags, finalAttr, newCluster, 0);
        if (WriteDirectorySlot(slotClusters[lfnEntryCount], slotIndices[lfnEntryCount], entryBytes) != 0)
        {
            return (int)KernelStatus.IOError;
        }

        outCluster = newCluster;
        outAttributes = finalAttr;
        outDirCluster = slotClusters[lfnEntryCount];
        outDirIndex = slotIndices[lfnEntryCount];
        s_currentEpoch++;
        return 0;
    }

    private static int UnlinkEntry(uint dirCluster, byte* name, int nameLen, bool wantDirectory)
    {
        uint attr = 0, cluster = 0, size = 0;
        int lookupRc = Lookup(dirCluster, name, nameLen, &attr, &cluster, &size);
        if (lookupRc != 0) return lookupRc;

        bool isDir = (attr & 0x10) != 0;
        if (isDir != wantDirectory) return (int)KernelStatus.WrongType;

        if (isDir)
        {
            int empty = IsDirectoryEmpty(cluster < 2 ? s_rootCluster : cluster);
            if (empty < 0) return (int)KernelStatus.IOError;
            if (empty == 0) return (int)KernelStatus.NotEmpty;
        }

        for (uint i = 0; i < s_locationEntryCount; i++)
        {
            if (!ReadCluster(s_locationClusters[i])) return (int)KernelStatus.IOError;
            s_clusterBuffer[s_locationIndices[i] * 32] = 0xE5;
            if (StoreRange(s_locationClusters[i], s_locationIndices[i] * 32, 1) != 0) return (int)KernelStatus.IOError;
        }

        if (cluster >= 2 && FreeClusterChain(cluster) != 0) return (int)KernelStatus.IOError;
        s_currentEpoch++;
        return 0;
    }

    private static bool TryGetDirectoryEntry(uint dirCluster, uint slotIndex, out uint attributes, out uint cluster, out uint size)
    {
        attributes = 0;
        cluster = 0;
        size = 0;

        if (slotIndex >= s_clusterBytes / 32 || dirCluster < 2 || dirCluster >= s_totalClusters + 2)
        {
            return false;
        }

        if (!ReadCluster(dirCluster)) return false;

        byte* e = s_clusterBuffer + slotIndex * 32;
        if (e[0] == 0 || e[0] == 0xE5 || e[11] == 0x0F || (e[11] & 0x08) != 0)
        {
            return false;
        }

        attributes = e[11];
        cluster = ((uint)(*(ushort*)(e + 20)) << 16) | *(ushort*)(e + 26);
        size = *(uint*)(e + 28);
        return true;
    }

    private static bool IsNodeFresh(FsClientSession* c, uint node)
    {
        if (!IsNodeValid(c, node)) return false;
        if (node == 0 || c->Nodes[node].CachedEpoch == s_currentEpoch) return true;

        if (!TryGetDirectoryEntry(c->Nodes[node].DirectoryCluster, c->Nodes[node].DirectoryIndex, out uint attr, out uint clu, out uint sz))
        {
            return false;
        }

        bool isDir = (c->Nodes[node].Attributes & 0x10) != 0;
        if (((attr & 0x10) != 0) != isDir) return false;
        if (c->Nodes[node].Cluster >= 2 && clu != c->Nodes[node].Cluster) return false;

        c->Nodes[node].Cluster = clu;
        c->Nodes[node].Size = sz;
        c->Nodes[node].CurrentCluster = 0;
        c->Nodes[node].CurrentClusterIndex = 0;
        c->Nodes[node].CachedEpoch = s_currentEpoch;
        return true;
    }

    private static int AllocateNode(FsClientSession* c, uint cluster, uint size, uint attributes, uint dirCluster, uint dirIndex)
    {
        for (int i = 1; i < MaxNodesPerClient; i++)
        {
            if (c->Nodes[i].IsUsed != 0) continue;

            c->Nodes[i].IsUsed = 1;
            c->Nodes[i].Cluster = cluster;
            c->Nodes[i].Size = size;
            c->Nodes[i].Attributes = attributes;
            c->Nodes[i].CurrentCluster = 0;
            c->Nodes[i].CurrentClusterIndex = 0;
            c->Nodes[i].DirectoryCluster = dirCluster;
            c->Nodes[i].DirectoryIndex = dirIndex;
            c->Nodes[i].CachedEpoch = s_currentEpoch;
            return i;
        }
        return -1;
    }

    private static int WriteFileContent(FsClientSession* c, uint node, ulong offset64, byte* source, uint length)
    {
        if (length == 0) return 0;
        uint dirClu = c->Nodes[node].DirectoryCluster;
        uint dirIdx = c->Nodes[node].DirectoryIndex;

        if (!TryGetDirectoryEntry(dirClu, dirIdx, out uint entryAttr, out uint startClu, out uint entrySize) || (entryAttr & 0x10) != 0)
        {
            return (int)KernelStatus.BadObject;
        }

        if (offset64 > entrySize) return (int)KernelStatus.OutOfRange;
        if (offset64 + length > 0xFFFFFFFFu) return (int)KernelStatus.TooBig;
        uint offset = (uint)offset64;

        uint firstCluster = startClu;
        bool isNewlyAllocated = false;
        if (firstCluster < 2)
        {
            firstCluster = AllocateCluster();
            if (firstCluster == 0) return s_writeErrorCode;
            if (ZeroCluster(firstCluster) != 0) return (int)KernelStatus.IOError;
            isNewlyAllocated = true;
        }

        uint targetStartIdx = offset / s_clusterBytes;
        uint targetEndIdx = (uint)(((ulong)offset + length + s_clusterBytes - 1) / s_clusterBytes) - 1;
        uint curIdx = 0;
        uint currentClu = firstCluster;

        if (!isNewlyAllocated && c->Nodes[node].CurrentCluster >= 2 && c->Nodes[node].CurrentClusterIndex <= targetStartIdx)
        {
            currentClu = c->Nodes[node].CurrentCluster;
            curIdx = c->Nodes[node].CurrentClusterIndex;
        }

        uint writeStartClu = curIdx == targetStartIdx ? currentClu : 0;
        while (curIdx < targetEndIdx)
        {
            s_hasIoError = false;
            uint next = NextCluster(currentClu);
            if (next == 0)
            {
                if (s_hasIoError) return (int)KernelStatus.IOError;
                next = AllocateCluster();
                if (next == 0)
                {
                    if (s_writeErrorCode != (int)KernelStatus.NoSpace) return s_writeErrorCode;
                    break;
                }
                if (ZeroCluster(next) != 0) return (int)KernelStatus.IOError;
                if (SetFatEntry(currentClu, next) != 0) return (int)KernelStatus.IOError;
            }

            currentClu = next;
            curIdx++;
            if (curIdx == targetStartIdx) writeStartClu = currentClu;
        }

        if (writeStartClu == 0) return (int)KernelStatus.NoSpace;
        if (curIdx < targetEndIdx) length = (uint)(((ulong)curIdx + 1) * s_clusterBytes - offset);

        uint completed = 0;
        uint intraOffset = offset % s_clusterBytes;
        currentClu = writeStartClu;
        curIdx = targetStartIdx;
        int errorOccurred = 0;

        while (completed < length)
        {
            uint chunk = s_clusterBytes - intraOffset;
            if (chunk > length - completed) chunk = length - completed;

            if (chunk != s_clusterBytes)
            {
                if (!ReadCluster(currentClu)) { errorOccurred = (int)KernelStatus.IOError; break; }
            }
            else
            {
                s_cachedCluster = 0;
            }

            MemoryOperations.Copy(s_clusterBuffer + intraOffset, source + completed, chunk);
            ulong lba = (s_dataOffsetBytes + (ulong)(currentClu - 2) * s_clusterBytes) / s_blockSize;
            if (s_block.Write(lba, s_clusterBytes / s_blockSize, 0) != 0)
            {
                s_cachedCluster = 0;
                errorOccurred = (int)KernelStatus.IOError;
                break;
            }

            s_cachedCluster = currentClu;
            completed += chunk;
            intraOffset = 0;
            c->Nodes[node].CurrentCluster = currentClu;
            c->Nodes[node].CurrentClusterIndex = curIdx;

            if (completed == length) break;
            s_hasIoError = false;
            currentClu = NextCluster(currentClu);
            if (currentClu == 0) break;
            curIdx++;
        }

        uint newSize = (offset + completed > entrySize) ? offset + completed : entrySize;
        if (newSize != entrySize || isNewlyAllocated)
        {
            if (!ReadCluster(dirClu)) return completed > 0 ? (int)completed : (int)KernelStatus.IOError;
            byte* e = s_clusterBuffer + dirIdx * 32;
            if (isNewlyAllocated)
            {
                *(ushort*)(e + 20) = (ushort)(firstCluster >> 16);
                *(ushort*)(e + 26) = (ushort)firstCluster;
            }
            e[11] |= 0x20; // Archive
            *(uint*)(e + 28) = newSize;
            if (StoreRange(dirClu, dirIdx * 32, 32) != 0) return completed > 0 ? (int)completed : (int)KernelStatus.IOError;
            s_currentEpoch++;
        }

        c->Nodes[node].Cluster = firstCluster;
        c->Nodes[node].Size = newSize;
        c->Nodes[node].CachedEpoch = s_currentEpoch;

        if (completed == 0) return errorOccurred != 0 ? errorOccurred : (int)KernelStatus.NoSpace;
        return (int)completed;
    }

    private static int TruncateFile(FsClientSession* c, uint node, uint newSize)
    {
        uint dirClu = c->Nodes[node].DirectoryCluster;
        uint dirIdx = c->Nodes[node].DirectoryIndex;

        if (!TryGetDirectoryEntry(dirClu, dirIdx, out uint attr, out uint startClu, out uint currentSize) || (attr & 0x10) != 0)
        {
            return (int)KernelStatus.BadObject;
        }

        if (newSize > currentSize) return (int)KernelStatus.Invalid;
        if (newSize == currentSize) return 0;

        uint keepStart = startClu;
        uint keepLast = 0;
        uint tailCluster = 0;

        if (newSize == 0)
        {
            keepStart = 0;
            tailCluster = startClu;
        }
        else
        {
            uint lastIndexToKeep = (newSize - 1) / s_clusterBytes;
            uint cursor = startClu;

            for (uint i = 0; i < lastIndexToKeep && cursor != 0; i++)
            {
                s_hasIoError = false;
                cursor = NextCluster(cursor);
                if (cursor == 0 && s_hasIoError) return (int)KernelStatus.IOError;
            }

            keepLast = cursor;
            if (cursor != 0)
            {
                s_hasIoError = false;
                tailCluster = NextCluster(cursor);
                if (tailCluster == 0 && s_hasIoError) return (int)KernelStatus.IOError;
            }
        }

        if (!ReadCluster(dirClu)) return (int)KernelStatus.IOError;
        byte* e = s_clusterBuffer + dirIdx * 32;
        *(ushort*)(e + 20) = (ushort)(keepStart >> 16);
        *(ushort*)(e + 26) = (ushort)keepStart;
        *(uint*)(e + 28) = newSize;
        if (StoreRange(dirClu, dirIdx * 32, 32) != 0) return (int)KernelStatus.IOError;

        if (keepLast != 0 && SetFatEntry(keepLast, 0x0FFFFFFFu) != 0) return (int)KernelStatus.IOError;
        if (tailCluster >= 2 && FreeClusterChain(tailCluster) != 0) return (int)KernelStatus.IOError;

        s_currentEpoch++;
        c->Nodes[node].Cluster = keepStart;
        c->Nodes[node].Size = newSize;
        c->Nodes[node].CurrentCluster = 0;
        c->Nodes[node].CurrentClusterIndex = 0;
        c->Nodes[node].CachedEpoch = s_currentEpoch;
        return 0;
    }

    private static int ExtractPathName(FsClientSession* c, FileSystemRequest* request, byte* destination)
    {
        if (request->Length == 0 || request->Length > 255 || !IsInBufferRange(c, request->BufferOffset, request->Length))
        {
            return (int)KernelStatus.OutOfRange;
        }

        int len = (int)request->Length;
        for (int i = 0; i < len; i++)
        {
            byte ch = c->Buffer[request->BufferOffset + (uint)i];
            if (ch == (byte)'/' || ch == (byte)'\\' || ch == 0) return (int)KernelStatus.Invalid;
            destination[i] = ch;
        }
        destination[len] = 0;

        if ((len == 1 && destination[0] == (byte)'.') || (len == 2 && destination[0] == (byte)'.' && destination[1] == (byte)'.'))
        {
            return (int)KernelStatus.Invalid;
        }

        return len;
    }

    private static void HandleCreate(FsClientSession* c, FileSystemRequest* request)
    {
        if (!s_isVolumeWritable) { SendReply(c, (uint)FileSystemOperation.Create, request->Tag, (int)KernelStatus.ReadOnly); return; }
        if (!IsNodeFresh(c, request->Node)) { SendReply(c, (uint)FileSystemOperation.Create, request->Tag, (int)KernelStatus.BadObject); return; }
        if ((c->Nodes[request->Node].Attributes & 0x10) == 0) { SendReply(c, (uint)FileSystemOperation.Create, request->Tag, (int)KernelStatus.WrongType); return; }

        byte* name = stackalloc byte[264];
        int nameLen = ExtractPathName(c, request, name);
        if (nameLen < 0) { SendReply(c, (uint)FileSystemOperation.Create, request->Tag, nameLen); return; }

        int rc = CreateInDirectory(
            GetDirectoryCluster(c, request->Node),
            name,
            nameLen,
            isDirectory: (request->Offset & 1) != 0,
            out uint cluster,
            out uint attributes,
            out uint dirClu,
            out uint dirIdx);

        if (rc != 0) { SendReply(c, (uint)FileSystemOperation.Create, request->Tag, rc); return; }

        int nodeSlot = AllocateNode(c, cluster, 0, attributes, dirClu, dirIdx);
        if (nodeSlot < 0)
        {
            SendReply(c, (uint)FileSystemOperation.Create, request->Tag, (int)KernelStatus.Full);
            return;
        }

        SendReply(c, (uint)FileSystemOperation.Create, request->Tag, nodeSlot, 0, attributes);
    }

    private static void HandleWrite(FsClientSession* c, FileSystemRequest* request)
    {
        if (!s_isVolumeWritable) { SendReply(c, (uint)FileSystemOperation.Write, request->Tag, (int)KernelStatus.ReadOnly); return; }
        if (!IsNodeFresh(c, request->Node)) { SendReply(c, (uint)FileSystemOperation.Write, request->Tag, (int)KernelStatus.BadObject); return; }
        if ((c->Nodes[request->Node].Attributes & 0x10) != 0) { SendReply(c, (uint)FileSystemOperation.Write, request->Tag, (int)KernelStatus.WrongType); return; }
        if (!IsInBufferRange(c, request->BufferOffset, request->Length)) { SendReply(c, (uint)FileSystemOperation.Write, request->Tag, (int)KernelStatus.OutOfRange); return; }

        int bytesWritten = WriteFileContent(c, request->Node, request->Offset, c->Buffer + request->BufferOffset, request->Length);
        SendReply(c, (uint)FileSystemOperation.Write, request->Tag, bytesWritten);
    }

    private static void HandleTruncate(FsClientSession* c, FileSystemRequest* request)
    {
        if (!s_isVolumeWritable) { SendReply(c, (uint)FileSystemOperation.Truncate, request->Tag, (int)KernelStatus.ReadOnly); return; }
        if (!IsNodeFresh(c, request->Node)) { SendReply(c, (uint)FileSystemOperation.Truncate, request->Tag, (int)KernelStatus.BadObject); return; }
        if ((c->Nodes[request->Node].Attributes & 0x10) != 0) { SendReply(c, (uint)FileSystemOperation.Truncate, request->Tag, (int)KernelStatus.WrongType); return; }
        if (request->Offset > 0xFFFFFFFFu) { SendReply(c, (uint)FileSystemOperation.Truncate, request->Tag, (int)KernelStatus.OutOfRange); return; }

        int rc = TruncateFile(c, request->Node, (uint)request->Offset);
        SendReply(c, (uint)FileSystemOperation.Truncate, request->Tag, rc);
    }

    private static void HandleUnlink(FsClientSession* c, FileSystemRequest* request)
    {
        if (!s_isVolumeWritable) { SendReply(c, (uint)FileSystemOperation.Unlink, request->Tag, (int)KernelStatus.ReadOnly); return; }
        if (!IsNodeFresh(c, request->Node)) { SendReply(c, (uint)FileSystemOperation.Unlink, request->Tag, (int)KernelStatus.BadObject); return; }
        if ((c->Nodes[request->Node].Attributes & 0x10) == 0) { SendReply(c, (uint)FileSystemOperation.Unlink, request->Tag, (int)KernelStatus.WrongType); return; }

        byte* name = stackalloc byte[264];
        int nameLen = ExtractPathName(c, request, name);
        if (nameLen < 0) { SendReply(c, (uint)FileSystemOperation.Unlink, request->Tag, nameLen); return; }

        int rc = UnlinkEntry(GetDirectoryCluster(c, request->Node), name, nameLen, wantDirectory: (request->Offset & 1) != 0);
        SendReply(c, (uint)FileSystemOperation.Unlink, request->Tag, rc);
    }

    private static void HandleSync(FsClientSession* c, FileSystemRequest* request)
    {
        int rc = s_isVolumeWritable ? s_block.Flush() : 0;
        SendReply(c, (uint)FileSystemOperation.Sync, request->Tag, rc);
    }
}
