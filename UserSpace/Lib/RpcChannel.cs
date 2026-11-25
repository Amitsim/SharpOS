// Tagged synchronous RPC request/reply helper over IPC channels.

using System.Runtime.InteropServices;
using SharpKernel.Abi;

namespace UserSpace;

public static unsafe class RpcChannel
{
    public const uint ReplyFlag = 0x80;

    /// <summary>
    /// Sends a tagged request and waits for the matching reply. Both structs must place a <c>uint Tag</c> at offset 0.
    /// </summary>
    public static int Call<TRequest, TReply>(
        int channel,
        uint op,
        in TRequest request,
        int sendHandle,
        out TReply reply,
        out int receivedHandle)
        where TRequest : unmanaged
        where TReply : unmanaged
    {
        reply = default;
        receivedHandle = -1;

        uint expectedTag;
        int sendResult;
        fixed (TRequest* reqPtr = &request)
        {
            expectedTag = *(uint*)reqPtr;
            sendResult = Syscall.SendChannel(channel, reqPtr, sizeof(TRequest), op, sendHandle, rightsMask: 0);
        }

        if (sendResult < 0)
        {
            return sendResult;
        }

        ChannelMessageRecord record = default;
        while (true)
        {
            int status = Syscall.ReceiveChannel(channel, &record);
            if (status == 1)
            {
                TReply* repPtr = (TReply*)record.Data;
                if (record.Type == (op | ReplyFlag) && *(uint*)repPtr == expectedTag)
                {
                    reply = *repPtr;
                    if (record.HandleSlot >= 0)
                    {
                        receivedHandle = record.HandleSlot;
                    }

                    return 0;
                }

                // Discard stray reply without leaking handles
                if (record.HandleSlot >= 0)
                {
                    Syscall.Close(record.HandleSlot);
                }

                continue;
            }

            if (status < 0)
            {
                return status; // EClosed or error
            }

            Syscall.WaitForChannel(channel);
        }
    }

    public static int Call<TRequest, TReply>(
        int channel,
        uint op,
        in TRequest request,
        out TReply reply)
        where TRequest : unmanaged
        where TReply : unmanaged
    {
        int rc = Call(channel, op, in request, sendHandle: -1, out reply, out int extraHandle);
        if (extraHandle >= 0)
        {
            Syscall.Close(extraHandle);
        }
        return rc;
    }
}
