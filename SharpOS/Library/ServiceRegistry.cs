// Process-level name -> (master channel handle, ServiceKind) registry for Init.

namespace SharpOS;

public unsafe struct ServiceEntry
{
    public fixed byte Name[16];
    public int MasterHandle;
    public ServiceKind Kind;
    public uint InUse;
}

public unsafe struct ServiceRegistry
{
    public const int Capacity = 16;
    public const int MaxNameLength = 15;

    private ServiceEntry* _entries;

    public void Initialize(ServiceEntry* storage)
    {
        _entries = storage;
        for (int i = 0; i < Capacity; i++) _entries[i].InUse = 0;
    }

    public readonly int Count
    {
        get
        {
            int count = 0;
            if (_entries == null) return 0;
            for (int i = 0; i < Capacity; i++) if (_entries[i].InUse != 0) count++;
            return count;
        }
    }

    public static bool IsValidName(byte* name)
    {
        int length = 0;
        for (; name[length] != 0; length++)
        {
            byte ch = name[length];
            bool valid = (ch >= (byte)'a' && ch <= (byte)'z') || (ch >= (byte)'0' && ch <= (byte)'9') ||
                         ch == (byte)'_' || ch == (byte)'-';
            if (!valid || length >= MaxNameLength) return false;
        }
        return length > 0;
    }

    private static bool NameEquals(ServiceEntry* entry, byte* name)
    {
        for (int i = 0; i < 16; i++)
        {
            if (entry->Name[i] != name[i]) return false;
            if (name[i] == 0) return true;
        }
        return true;
    }

    private static bool CopyAsciiName(string source, byte* destination)
    {
        if (source.Length > MaxNameLength) return false;
        for (int i = 0; i < source.Length; i++) destination[i] = (byte)source[i];
        destination[source.Length] = 0;
        return true;
    }

    public bool Register(byte* name, int masterHandle, ServiceKind kind)
    {
        if (_entries == null || masterHandle < 0 || kind == ServiceKind.None || !IsValidName(name)) return false;

        int freeIndex = -1;
        for (int i = 0; i < Capacity; i++)
        {
            ServiceEntry* entry = _entries + i;
            if (entry->InUse == 0) { if (freeIndex < 0) freeIndex = i; continue; }
            if (NameEquals(entry, name)) { entry->MasterHandle = masterHandle; entry->Kind = kind; return true; }
        }

        if (freeIndex < 0) return false;

        ServiceEntry* slot = _entries + freeIndex;
        for (int i = 0; i < 16; i++) slot->Name[i] = 0;
        for (int i = 0; name[i] != 0; i++) slot->Name[i] = name[i];
        slot->MasterHandle = masterHandle;
        slot->Kind = kind;
        slot->InUse = 1;
        return true;
    }

    public bool Register(string name, int masterHandle, ServiceKind kind)
    {
        byte* buffer = stackalloc byte[16];
        return CopyAsciiName(name, buffer) && Register(buffer, masterHandle, kind);
    }

    public bool Unregister(byte* name)
    {
        if (_entries == null) return false;
        for (int i = 0; i < Capacity; i++)
        {
            ServiceEntry* entry = _entries + i;
            if (entry->InUse != 0 && NameEquals(entry, name)) { entry->InUse = 0; return true; }
        }
        return false;
    }

    public bool Unregister(string name)
    {
        byte* buffer = stackalloc byte[16];
        return CopyAsciiName(name, buffer) && Unregister(buffer);
    }

    public readonly bool Find(byte* name, out int masterHandle, out ServiceKind kind)
    {
        masterHandle = -1;
        kind = ServiceKind.None;
        if (_entries == null) return false;

        for (int i = 0; i < Capacity; i++)
        {
            ServiceEntry* entry = _entries + i;
            if (entry->InUse != 0 && NameEquals(entry, name))
            {
                masterHandle = entry->MasterHandle;
                kind = entry->Kind;
                return true;
            }
        }
        return false;
    }

    public readonly bool Find(string name, out int masterHandle, out ServiceKind kind)
    {
        byte* buffer = stackalloc byte[16];
        if (!CopyAsciiName(name, buffer))
        {
            masterHandle = -1;
            kind = ServiceKind.None;
            return false;
        }
        return Find(buffer, out masterHandle, out kind);
    }

    public readonly bool TryGetNth(uint index, byte* name16, out ServiceKind kind, out int masterHandle)
    {
        kind = ServiceKind.None;
        masterHandle = -1;
        if (_entries == null) return false;

        uint seen = 0;
        for (int i = 0; i < Capacity; i++)
        {
            ServiceEntry* entry = _entries + i;
            if (entry->InUse == 0) continue;
            if (seen++ != index) continue;

            for (int k = 0; k < 16; k++) name16[k] = entry->Name[k];
            kind = entry->Kind;
            masterHandle = entry->MasterHandle;
            return true;
        }
        return false;
    }
}
