// Client interface for init's control channel: service lookup, input broker, and admin commands.

using SharpKernel.Abi;

namespace SharpOS;

public static unsafe class ControlClient
{
    private static int s_channel = -1;
    private static uint s_nextTag;

    public static void Bind(int channel) => s_channel = channel;

    private static KernelResult Call(
        ControlOperation operation,
        ref ControlRequest request,
        out ControlReply reply,
        out int receivedHandle)
    {
        request.Tag = ++s_nextTag;
        int rc = ChannelRpc.Call(s_channel, (uint)operation, in request, sendHandle: -1, out reply, out receivedHandle);
        return rc < 0 ? (KernelResult)rc : (KernelResult)reply.Status;
    }

    /// <summary>Requests a new client channel to a named service ("fs", "net", "sock").</summary>
    public static KernelResult Connect(string serviceName, out int channel)
    {
        channel = -1;
        ControlRequest request = default;
        Ascii.Copy(serviceName, request.Text, 32);

        KernelResult status = Call(ControlOperation.Connect, ref request, out _, out int handle);
        if (status != KernelResult.Ok)
        {
            if (handle >= 0) Syscall.Close(handle);
            return status;
        }

        if (handle < 0) return KernelResult.Invalid;
        channel = handle;
        return KernelResult.Ok;
    }

    /// <summary>Requests a fresh keyboard input channel from init (retiring the previous one).</summary>
    public static KernelResult AcquireInput(out int inputHandle, bool mouse = false)
    {
        inputHandle = -1;
        ControlRequest request = default;
        request.Arg0 = mouse ? InputOpenFlags.Mouse : 0u;
        KernelResult status = Call(ControlOperation.AcquireInput, ref request, out _, out int handle);
        if (status != KernelResult.Ok)
        {
            if (handle >= 0) Syscall.Close(handle);
            return status;
        }

        if (handle < 0) return KernelResult.Invalid;
        inputHandle = handle;
        return KernelResult.Ok;
    }

    /// <summary>Executes an init administrative command (at most 31 bytes).</summary>
    public static KernelResult ExecuteAdmin(byte* commandLine)
    {
        ControlRequest request = default;
        int length = 0;
        while (commandLine[length] != 0)
        {
            if (length >= 31) return KernelResult.TooBig;
            request.Text[length] = commandLine[length];
            length++;
        }

        KernelResult status = Call(ControlOperation.ExecuteAdmin, ref request, out _, out int handle);
        if (handle >= 0) Syscall.Close(handle);
        return status;
    }

    /// <summary>Lists the <paramref name="index"/>-th registered service and writes its 16-byte NUL-padded name.</summary>
    public static KernelResult ListService(uint index, byte* name16, out ServiceKind kind)
    {
        kind = ServiceKind.None;
        ControlRequest request = default;
        request.Arg0 = index;

        request.Tag = ++s_nextTag;
        int rc = ChannelRpc.Call(s_channel, (uint)ControlOperation.ListService, in request, sendHandle: -1, out ControlReply reply, out int handle);
        if (handle >= 0) Syscall.Close(handle);
        if (rc < 0) return (KernelResult)rc;
        if (reply.Status < 0) return (KernelResult)reply.Status;

        *(ulong*)name16 = reply.Arg0;
        *(ulong*)(name16 + 8) = reply.Arg1;
        kind = (ServiceKind)reply.Status;
        return KernelResult.Ok;
    }
}
