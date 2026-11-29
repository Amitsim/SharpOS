// Network client tool: info, arp (QEMU user-net gateway probe), rx [count].

using SharpKernel.Abi;

namespace SharpOS.Nettool;

internal static unsafe class Program
{
    private static void Fail(string operation, KernelResult status)
    {
        Syscall.Print("nettool: ");
        Syscall.Print(operation);
        Syscall.Print(" failed: ");
        Syscall.PrintInt64((int)status);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static void PrintMac(byte* mac)
    {
        byte* hex = stackalloc byte[3];
        for (int i = 0; i < 6; i++)
        {
            Ascii.FormatByteHex(mac[i], hex);
            Syscall.Print(hex);
            if (i < 5) Syscall.Print(":");
        }
    }

    private static void PrintIp(byte* ip)
    {
        for (int i = 0; i < 4; i++)
        {
            Syscall.PrintInt64(ip[i]);
            if (i < 3) Syscall.Print(".");
        }
    }

    private static void Describe(byte* frame, uint length)
    {
        Syscall.Print("  ");
        Syscall.PrintInt64(length);
        Syscall.Print(" bytes ");
        PrintMac(frame + 6);
        Syscall.Print(" -> ");
        PrintMac(frame);

        uint type = ((uint)frame[12] << 8) | frame[13];
        Syscall.Print(" type ");
        Syscall.PrintHex(type, 4);

        if (type == 0x0806 && length >= 42 && frame[21] == 2)
        {
            Syscall.Print("  ARP reply: ");
            PrintIp(frame + 28);
            Syscall.Print(" is at ");
            PrintMac(frame + 22);
        }

        Syscall.Print("\n");
    }

    private static void Listen(ref NetworkClient client, uint maxPackets, ulong milliseconds)
    {
        Deadline end = Deadline.AfterMilliseconds(milliseconds);
        uint seen = 0;

        while (seen < maxPackets && !end.IsExpired)
        {
            if (!client.TryReceive(out uint slot, out uint length, out KernelResult status))
            {
                if (status != KernelResult.Ok) break;
                Syscall.Sleep(5);
                continue;
            }

            Describe(client.GetReceiveBuffer(slot), length);
            client.Release(slot);
            seen++;
        }

        Syscall.PrintInt64(seen);
        Syscall.Print(" frames received\n");
    }

    private static void SendArpRequest(ref NetworkClient client)
    {
        byte* f = stackalloc byte[60];
        for (int i = 0; i < 60; i++) f[i] = 0;

        for (int i = 0; i < 6; i++) { f[i] = 0xFF; f[6 + i] = client.Mac[i]; }
        f[12] = 0x08; f[13] = 0x06;          // ARP
        f[14] = 0; f[15] = 1;                // Ethernet
        f[16] = 0x08; f[17] = 0x00;          // IPv4
        f[18] = 6; f[19] = 4;
        f[20] = 0; f[21] = 1;                // request
        for (int i = 0; i < 6; i++) f[22 + i] = client.Mac[i];
        f[28] = 10; f[29] = 0; f[30] = 2; f[31] = 15;   // sender 10.0.2.15
        f[38] = 10; f[39] = 0; f[40] = 2; f[41] = 2;    // target 10.0.2.2 (QEMU gateway)

        KernelResult rc = client.SendFrame(f, 60);
        if (rc != KernelResult.Ok) Fail("send", rc);
        Syscall.Print("arp who-has 10.0.2.2 sent\n");
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        byte* cmd = Syscall.Argc >= 2 ? Syscall.Argv[1] : null;
        if (cmd == null)
        {
            Syscall.Print("usage: nettool info|arp|rx [count]\n");
            Syscall.Exit(2);
        }

        KernelResult rc = NetworkClient.Open(channel: 0, out NetworkClient client);
        if (rc != KernelResult.Ok) Fail("open", rc);

        rc = client.Attach(pages: 8);
        if (rc != KernelResult.Ok) Fail("attach", rc);

        if (Ascii.Equals(cmd, "info"))
        {
            Syscall.Print("mac ");
            PrintMac(client.Mac);
            Syscall.Print(client.IsLinkUp ? ", link up, rx/tx slots " : ", link down, rx/tx slots ");
            Syscall.PrintInt64(client.RxSlots);
            Syscall.Print("/");
            Syscall.PrintInt64(client.TxSlots);
            Syscall.Print("\n");
        }
        else if (Ascii.Equals(cmd, "arp"))
        {
            SendArpRequest(ref client);
            Listen(ref client, 8, 3000);
        }
        else if (Ascii.Equals(cmd, "rx"))
        {
            uint count = Syscall.Argc >= 3 ? Ascii.ParseUInt32(Syscall.Argv[2]) : 5;
            Listen(ref client, count == 0 ? 5 : count, 10000);
        }
        else
        {
            Syscall.Print("nettool: unrecognized command\n");
            Syscall.Exit(2);
        }

        client.Dispose();
        Syscall.Exit(0);
    }
}
