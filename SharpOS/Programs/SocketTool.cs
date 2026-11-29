// Socket client tool: info, resolve, ping, http, udp, listen over a SocketClient channel.

using SharpKernel.Abi;

namespace SharpOS.Socktool;

internal static unsafe class Program
{
    private static void Fail(string operation, KernelResult status)
    {
        Syscall.Print("socktool: ");
        Syscall.Print(operation);
        Syscall.Print(" failed: ");
        Syscall.PrintInt64((int)status);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static int Append(byte* dst, int pos, int max, string s)
    {
        for (int i = 0; i < s.Length && pos < max; i++) dst[pos++] = (byte)s[i];
        return pos;
    }

    private static int AppendBytes(byte* dst, int pos, int max, byte* src)
    {
        for (int i = 0; src[i] != 0 && pos < max; i++) dst[pos++] = src[i];
        return pos;
    }

    private static IPv4Address ResolveOrFail(ref SocketClient client, byte* host)
    {
        KernelResult rc = client.Resolve(host, 8000, out IPv4Address address);
        if (rc != KernelResult.Ok) Fail("resolve", rc);
        return address;
    }

    private static void CmdInfo(ref SocketClient client)
    {
        Syscall.Print("configured: ");
        Syscall.Print(client.IsConfigured ? "yes\n" : "no\n");
        Syscall.Print("ip:   "); client.LocalIp.Print(); Syscall.Print("\n");
        Syscall.Print("mask: "); client.Netmask.Print(); Syscall.Print("\n");
        Syscall.Print("gw:   "); client.Gateway.Print(); Syscall.Print("\n");
        Syscall.Print("dns:  "); client.Dns.Print(); Syscall.Print("\n");
    }

    private static void CmdResolve(ref SocketClient client, byte* host)
    {
        IPv4Address address = ResolveOrFail(ref client, host);
        Syscall.Print(host);
        Syscall.Print(" -> ");
        address.Print();
        Syscall.Print("\n");
    }

    private static void CmdPing(ref SocketClient client, byte* host, uint count)
    {
        IPv4Address address = ResolveOrFail(ref client, host);
        if (count == 0) count = 4;

        for (uint seq = 1; seq <= count; seq++)
        {
            KernelResult rc = client.Ping(address, seq, 32, 2000, out uint rtt, out uint ttl);
            if (rc != KernelResult.Ok)
            {
                Syscall.Print("ping seq ");
                Syscall.PrintInt64(seq);
                Syscall.Print(" error ");
                Syscall.PrintInt64((int)rc);
                Syscall.Print("\n");
            }
            else
            {
                Syscall.Print("reply from ");
                address.Print();
                Syscall.Print(": seq=");
                Syscall.PrintInt64(seq);
                Syscall.Print(" ttl=");
                Syscall.PrintInt64(ttl);
                Syscall.Print(" time=");
                Syscall.PrintInt64(rtt);
                Syscall.Print(" ms\n");
            }

            if (seq < count) Syscall.Sleep(250);
        }
    }

    private static void CmdHttp(ref SocketClient client, byte* host, uint port, byte* path)
    {
        IPv4Address address = ResolveOrFail(ref client, host);
        KernelResult rc = client.CreateSocket(SocketKind.Tcp, out SocketHandle socket);
        if (rc != KernelResult.Ok) Fail("socket", rc);

        rc = client.Connect(socket, address, port, 5000);
        if (rc != KernelResult.Ok) { client.Close(socket); Fail("connect", rc); }

        byte* req = stackalloc byte[512];
        int len = 0;
        len = Append(req, len, 512, "GET ");
        len = AppendBytes(req, len, 512, path);
        len = Append(req, len, 512, " HTTP/1.0\r\nHost: ");
        len = AppendBytes(req, len, 512, host);
        len = Append(req, len, 512, "\r\nConnection: close\r\n\r\n");

        rc = client.Send(socket, req, (uint)len, out _);
        if (rc != KernelResult.Ok) { client.Close(socket); Fail("send", rc); }

        byte* buf = stackalloc byte[2048];
        while (true)
        {
            rc = client.Receive(socket, buf, 2048, 5000, out uint got);
            if (rc != KernelResult.Ok) { client.Close(socket); Fail("recv", rc); }
            if (got == 0) break;
            Syscall.Write(buf, (int)got);
        }

        Syscall.Print("\n");
        client.Close(socket);
    }

    private static void CmdUdp(ref SocketClient client, byte* host, uint port)
    {
        IPv4Address address = ResolveOrFail(ref client, host);
        KernelResult rc = client.CreateSocket(SocketKind.Udp, out SocketHandle socket);
        if (rc != KernelResult.Ok) Fail("socket", rc);

        rc = client.Bind(socket, 0);
        if (rc != KernelResult.Ok) { client.Close(socket); Fail("bind", rc); }

        byte* msg = stackalloc byte[512];
        int len = 0;
        for (int a = 4; a < Syscall.Argc && len < 500; a++)
        {
            if (a > 4) msg[len++] = (byte)' ';
            len = AppendBytes(msg, len, 510, Syscall.Argv[a]);
        }
        msg[len++] = (byte)'\n';

        rc = client.SendTo(socket, address, port, msg, (uint)len, out _);
        if (rc != KernelResult.Ok) { client.Close(socket); Fail("sendto", rc); }

        byte* buf = stackalloc byte[2048];
        rc = client.Receive(socket, buf, 2048, 2000, out uint got, out IPv4Address peerAddress, out uint peerPort);
        if (rc == KernelResult.Ok && got > 0)
        {
            Syscall.Print("from "); peerAddress.Print(); Syscall.Print(":"); Syscall.PrintInt64(peerPort); Syscall.Print(": ");
            Syscall.Write(buf, (int)got);
            Syscall.Print("\n");
        }
        else if (rc != KernelResult.Ok)
        {
            Syscall.Print("recv rc "); Syscall.PrintInt64((int)rc); Syscall.Print("\n");
        }

        client.Close(socket);
    }

    private static void CmdListen(ref SocketClient client, uint port)
    {
        KernelResult rc = client.CreateSocket(SocketKind.Tcp, out SocketHandle listener);
        if (rc != KernelResult.Ok) Fail("socket", rc);

        rc = client.Bind(listener, port);
        if (rc != KernelResult.Ok) { client.Close(listener); Fail("bind", rc); }

        rc = client.Listen(listener, 2);
        if (rc != KernelResult.Ok) { client.Close(listener); Fail("listen", rc); }

        Syscall.Print("listening on port "); Syscall.PrintInt64(port); Syscall.Print(" (30s timeout)...\n");
        rc = client.Accept(listener, 30000, out SocketHandle peer, out IPv4Address peerAddress, out uint peerPort);
        if (rc != KernelResult.Ok) { client.Close(listener); Fail("accept", rc); }

        Syscall.Print("accepted "); peerAddress.Print(); Syscall.Print(":"); Syscall.PrintInt64(peerPort); Syscall.Print("\n");

        byte* buf = stackalloc byte[2048];
        rc = client.Receive(peer, buf, 2048, 5000, out uint got);
        if (rc == KernelResult.Ok && got > 0)
        {
            Syscall.Write(buf, (int)got);
            Syscall.Print("\n");
        }

        byte* reply = stackalloc byte[32];
        int rlen = Append(reply, 0, 32, "hello from SharpOS\n");
        client.Send(peer, reply, (uint)rlen, out _);

        client.Close(peer);
        client.Close(listener);
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.Argc < 2)
        {
            Syscall.Print("usage: sock info | resolve <host> | ping <host> [n] | http <host> <port> [path] | udp <host> <port> <msg> | listen <port>\n");
            Syscall.Exit(2);
        }

        KernelResult rc = SocketClient.Open(channel: 0, bufferPages: 4, out SocketClient client);
        if (rc != KernelResult.Ok) Fail("attach", rc);

        byte* cmd = Syscall.Argv[1];
        if (Ascii.Equals(cmd, "info"))
        {
            CmdInfo(ref client);
        }
        else if (Ascii.Equals(cmd, "resolve") && Syscall.Argc >= 3)
        {
            CmdResolve(ref client, Syscall.Argv[2]);
        }
        else if (Ascii.Equals(cmd, "ping") && Syscall.Argc >= 3)
        {
            uint count = Syscall.Argc >= 4 ? Ascii.ParseUInt32(Syscall.Argv[3]) : 4;
            CmdPing(ref client, Syscall.Argv[2], count);
        }
        else if (Ascii.Equals(cmd, "http") && Syscall.Argc >= 4)
        {
            byte* root = stackalloc byte[2];
            root[0] = (byte)'/'; root[1] = 0;
            byte* path = Syscall.Argc >= 5 ? Syscall.Argv[4] : root;
            CmdHttp(ref client, Syscall.Argv[2], Ascii.ParseUInt32(Syscall.Argv[3]), path);
        }
        else if (Ascii.Equals(cmd, "udp") && Syscall.Argc >= 5)
        {
            CmdUdp(ref client, Syscall.Argv[2], Ascii.ParseUInt32(Syscall.Argv[3]));
        }
        else if (Ascii.Equals(cmd, "listen") && Syscall.Argc >= 3)
        {
            CmdListen(ref client, Ascii.ParseUInt32(Syscall.Argv[2]));
        }
        else
        {
            Syscall.Print("socktool: bad arguments\n");
            Syscall.Exit(2);
        }

        client.Dispose();
        Syscall.Exit(0);
    }
}
