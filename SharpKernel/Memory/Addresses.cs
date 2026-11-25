using SharpKernel.Abi;

namespace SharpKernel.Memory;

/// <summary>
/// Strongly-typed physical memory address (zero-overhead wrapper over <see cref="ulong"/>).
/// </summary>
public readonly unsafe struct PhysicalAddress
{
    public static readonly PhysicalAddress Zero = new(0);

    public readonly ulong Value;

    public PhysicalAddress(ulong value) => Value = value;

    public bool IsZero => Value == 0;
    public bool IsPageAligned => (Value & 0xFFFUL) == 0;
    public ulong PageNumber => Value >> 12;

    public T* ToPointer<T>() where T : unmanaged => (T*)Value;
    public PhysicalAddress AlignDown(ulong alignment) => new(Value & ~(alignment - 1));
    public PhysicalAddress AlignUp(ulong alignment) => new((Value + alignment - 1) & ~(alignment - 1));

    public static PhysicalAddress operator +(PhysicalAddress a, ulong offset) => new(a.Value + offset);
    public static PhysicalAddress operator -(PhysicalAddress a, ulong offset) => new(a.Value - offset);
    public static ulong operator -(PhysicalAddress a, PhysicalAddress b) => a.Value - b.Value;

    public static bool operator ==(PhysicalAddress a, PhysicalAddress b) => a.Value == b.Value;
    public static bool operator !=(PhysicalAddress a, PhysicalAddress b) => a.Value != b.Value;
    public static bool operator <(PhysicalAddress a, PhysicalAddress b) => a.Value < b.Value;
    public static bool operator >(PhysicalAddress a, PhysicalAddress b) => a.Value > b.Value;
    public static bool operator <=(PhysicalAddress a, PhysicalAddress b) => a.Value <= b.Value;
    public static bool operator >=(PhysicalAddress a, PhysicalAddress b) => a.Value >= b.Value;

    public bool Equals(PhysicalAddress other) => Value == other.Value;
}

/// <summary>
/// Strongly-typed virtual memory address (zero-overhead wrapper over <see cref="ulong"/>).
/// </summary>
public readonly unsafe struct VirtualAddress
{
    public static readonly VirtualAddress Zero = new(0);

    public readonly ulong Value;

    public VirtualAddress(ulong value) => Value = value;

    public bool IsZero => Value == 0;
    public bool IsNull => Value == 0;
    public bool IsPageAligned => (Value & 0xFFFUL) == 0;

    public T* ToPointer<T>() where T : unmanaged => (T*)Value;
    public VirtualAddress AlignDown(ulong alignment) => new(Value & ~(alignment - 1));
    public VirtualAddress AlignUp(ulong alignment) => new((Value + alignment - 1) & ~(alignment - 1));

    public bool IsInUserRange(ulong byteLength) =>
        Value >= KernelMemoryLayout.UserLow &&
        Value < KernelMemoryLayout.UserTop &&
        byteLength <= KernelMemoryLayout.UserTop - Value;

    public static VirtualAddress operator +(VirtualAddress a, ulong offset) => new(a.Value + offset);
    public static VirtualAddress operator -(VirtualAddress a, ulong offset) => new(a.Value - offset);
    public static ulong operator -(VirtualAddress a, VirtualAddress b) => a.Value - b.Value;

    public static bool operator ==(VirtualAddress a, VirtualAddress b) => a.Value == b.Value;
    public static bool operator !=(VirtualAddress a, VirtualAddress b) => a.Value != b.Value;
    public static bool operator <(VirtualAddress a, VirtualAddress b) => a.Value < b.Value;
    public static bool operator >(VirtualAddress a, VirtualAddress b) => a.Value > b.Value;
    public static bool operator <=(VirtualAddress a, VirtualAddress b) => a.Value <= b.Value;
    public static bool operator >=(VirtualAddress a, VirtualAddress b) => a.Value >= b.Value;

    public bool Equals(VirtualAddress other) => Value == other.Value;
}
