// Bootstrap capability handshake. Slot 0 of a spawned process is a channel from its parent.
// The parent sends one GrantCapability message per capability (attached handle + role name), then BootstrapComplete.

using SharpKernel.Abi;

namespace SharpOS;

public static unsafe class ProcessBootstrap
{
    public const int MaxCapabilities = 12;

    private unsafe struct CapabilitySlot
    {
        public fixed byte RoleName[16];
        public int Handle;
    }

    private static CapabilitySlot* s_capabilities;
    private static int s_count;

    // ---- Child side

    public static bool Initialize()
    {
        s_count = 0;
        if (s_capabilities == null)
        {
            s_capabilities = (CapabilitySlot*)Heap.AllocateZeroed(MaxCapabilities, (ulong)sizeof(CapabilitySlot));
            if (s_capabilities == null) return false;
        }

        ChannelMessageRecord record = default;
        while (true)
        {
            int status = Syscall.ReceiveChannel(0, &record);
            if (status == 0) { Syscall.WaitForChannel(0); continue; }
            if (status < 0) return false;

            if (record.Type == (uint)ProcessMessageType.BootstrapComplete)
            {
                if (record.HandleSlot >= 0) Syscall.Close(record.HandleSlot);
                Syscall.Close(0);
                return true;
            }

            if (record.Type == (uint)ProcessMessageType.GrantCapability && record.HandleSlot >= 0 && s_count < MaxCapabilities)
            {
                CapabilitySlot* entry = s_capabilities + s_count++;
                int length = 0;
                for (; length < 15 && length < (int)record.Length && record.Data[length] != 0; length++)
                {
                    entry->RoleName[length] = record.Data[length];
                }
                entry->RoleName[length] = 0;
                entry->Handle = record.HandleSlot;
            }
            else if (record.HandleSlot >= 0)
            {
                Syscall.Close(record.HandleSlot);
            }
        }
    }

    /// <summary>Returns the handle slot granted under <paramref name="roleName"/>, or -1 if absent.</summary>
    public static int FindCapability(string roleName)
    {
        for (int i = 0; i < s_count; i++)
        {
            if (Ascii.Equals(s_capabilities[i].RoleName, roleName)) return s_capabilities[i].Handle;
        }
        return -1;
    }

    // ---- Parent side

    public static KernelResult GrantCapability(
        int bootstrapChannel,
        string roleName,
        int handle,
        HandleRights rightsMask = HandleRights.None)
    {
        byte* nameBuffer = stackalloc byte[16];
        int length = Ascii.Copy(roleName, nameBuffer, 16);
        return (KernelResult)Syscall.SendChannel(
            bootstrapChannel,
            nameBuffer,
            length + 1,
            (uint)ProcessMessageType.GrantCapability,
            handle,
            (uint)rightsMask);
    }

    public static KernelResult Complete(int bootstrapChannel) =>
        (KernelResult)Syscall.SendChannel(bootstrapChannel, null, 0, (uint)ProcessMessageType.BootstrapComplete);
}
