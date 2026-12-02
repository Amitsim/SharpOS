// mousetest [seconds]: prints the mouse state published in the shared info page whenever a packet arrives.

using SharpKernel.Abi;

namespace SharpOS.Mousetest;

internal static unsafe class Program
{
    private static void Main()
    {
        Syscall.InitializeArguments();
        uint seconds = Syscall.Argc >= 2 ? Ascii.ParseUInt32(Syscall.Argv[1]) : 10;
        if (seconds == 0) seconds = 10;

        SharedSystemInfo* info = (SharedSystemInfo*)MemoryLayout.InfoVa;
        Deadline end = Deadline.AfterMilliseconds(seconds * 1000UL);
        byte* storage = stackalloc byte[96];
        ulong lastPackets = ~0UL;

        Syscall.Print("mousetest: move, click, scroll\n");

        while (!end.IsExpired)
        {
            ulong x, y, buttons, wheel, packets;
            uint s1, s2;
            do
            {
                s1 = info->Sequence;
                Syscall.MemoryBarrier();
                x = info->MouseX;
                y = info->MouseY;
                buttons = info->MouseButtons;
                wheel = info->MouseWheel;
                packets = info->MousePackets;
                Syscall.MemoryBarrier();
                s2 = info->Sequence;
            }
            while (s1 != s2 || (s1 & 1) != 0);

            if (packets != lastPackets)
            {
                lastPackets = packets;
                TextBuffer text = new TextBuffer(storage, 96);
                text.Append("x="); text.AppendUInt(x);
                text.Append(" y="); text.AppendUInt(y);
                text.Append(" btn="); text.AppendUInt(buttons);
                text.Append(" wheel="); text.AppendInt((long)wheel);
                text.Append(" pkts="); text.AppendUInt(packets);
                text.Append("\n");
                Syscall.Print(ref text);
            }

            Syscall.Sleep(10);
        }

        Syscall.Exit(0);
    }
}