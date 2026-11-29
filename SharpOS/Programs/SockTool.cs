// Socket client tool: info, resolve, ping, http, udp, listen over a SockClient channel.

using SharpKernel.Abi;

namespace SharpOS.Socktool;

internal static unsafe class Program
{
    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("socktool: ");
        Syscall.Print(operation);
        Syscall.Print(" failed: ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static void PrintIp(uint ip)
    {
        Syscall.PrintInt64((ip >> 24) & 255); Syscall.Print(".");
        Syscall.PrintInt64((ip >> 16) & 255); Syscall.Print(".");
        Syscall.PrintInt64((ip >> 8) & 255); Syscall.Print(".");
        Syscall.PrintInt64(ip & 255);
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

    private static uint ResolveOrFail(ref SockClient client, byte* host)
    {
        int rc = client.Resolve(host, 8000, out uint ip);
        if (rc < 0) Fail("resolve", rc);
        return ip;
    }

    private static void CmdInfo(ref SockClient client)
    {
        Syscall.Print("configured: ");
        Syscall.Print(client.Configured ? "yes\n" : "no\n");
        Syscall.Print("ip:   "); PrintIp(client.LocalIp); Syscall.Print("\n");
        Syscall.Print("mask: "); PrintIp(client.Netmask); Syscall.Print("\n");
        Syscall.Print("gw:   "); PrintIp(client.Gateway); Syscall.Print("\n");
        Syscall.Print("dns:  "); PrintIp(client.Dns); Syscall.Print("\n");
    }

    private static void CmdResolve(ref SockClient client, byte* host)
    {
        uint ip = ResolveOrFail(ref client, host);
        Syscall.Print(host);
        Syscall.Print(" -> ");
        PrintIp(ip);
        Syscall.Print("\n");
    }

    private static void CmdPing(ref SockClient client, byte* host, uint count)
    {
        uint ip = ResolveOrFail(ref client, host);
        if (count == 0) count = 4;

        for (uint seq = 1; seq <= count; seq++)
        {
            int rc = client.Ping(ip, seq, 32, 2000, out uint rtt, out uint ttl);
            if (rc < 0)
            {
                Syscall.Print("ping seq ");
                Syscall.PrintInt64(seq);
                Syscall.Print(" error ");
                Syscall.PrintInt64(rc);
                Syscall.Print("\n");
            }
            else
            {
                Syscall.Print("reply from ");
                PrintIp(ip);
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

    private static void CmdHttp(ref SockClient client, byte* host, uint port, byte* path)
    {
        uint ip = ResolveOrFail(ref client, host);
        int s = client.Socket(SockClient.Tcp);
        if (s < 0) Fail("socket", s);

        int rc = client.Connect((uint)s, ip, port, 5000);
        if (rc < 0) { client.Close((uint)s); Fail("connect", rc); }

        byte* req = stackalloc byte[512];
        int len = 0;
        len = Append(req, len, 512, "GET ");
        len = AppendBytes(req, len, 512, path);
        len = Append(req, len, 512, " HTTP/1.0\r\nHost: ");
        len = AppendBytes(req, len, 512, host);
        len = Append(req, len, 512, "\r\nConnection: close\r\n\r\n");

        rc = client.Send((uint)s, req, (uint)len);
        if (rc < 0) { client.Close((uint)s); Fail("send", rc); }

        byte* buf = stackalloc byte[2048];
        while (true)
        {
            int got = client.Recv((uint)s, buf, 2048, 5000, out _, out _);
            if (got < 0) { client.Close((uint)s); Fail("recv", got); }
            if (got == 0) break;
            Syscall.Write(buf, got);
        }

        Syscall.Print("\n");
        client.Close((uint)s);
    }

    private static void CmdUdp(ref SockClient client, byte* host, uint port)
    {
        uint ip = ResolveOrFail(ref client, host);
        int s = client.Socket(SockClient.Udp);
        if (s < 0) Fail("socket", s);

        int rc = client.Bind((uint)s, 0);
        if (rc < 0) { client.Close((uint)s); Fail("bind", rc); }

        byte* msg = stackalloc byte[512];
        int len = 0;
        for (int a = 4; a < Syscall.Argc && len < 500; a++)
        {
            if (a > 4) msg[len++] = (byte)' ';
            len = AppendBytes(msg, len, 510, Syscall.Argv[a]);
        }
        msg[len++] = (byte)'\n';

        rc = client.SendTo((uint)s, ip, port, msg, (uint)len);
        if (rc < 0) { client.Close((uint)s); Fail("sendto", rc); }

        byte* buf = stackalloc byte[2048];
        int got = client.Recv((uint)s, buf, 2048, 2000, out uint rip, out uint rport);
        if (got > 0)
        {
            Syscall.Print("from "); PrintIp(rip); Syscall.Print(":"); Syscall.PrintInt64(rport); Syscall.Print(": ");
            Syscall.Write(buf, got);
            Syscall.Print("\n");
        }
        else if (got < 0)
        {
            Syscall.Print("recv rc "); Syscall.PrintInt64(got); Syscall.Print("\n");
        }

        client.Close((uint)s);
    }

    private static void CmdListen(ref SockClient client, uint port)
    {
        int s = client.Socket(SockClient.Tcp);
        if (s < 0) Fail("socket", s);

        int rc = client.Bind((uint)s, port);
        if (rc < 0) { client.Close((uint)s); Fail("bind", rc); }

        rc = client.Listen((uint)s, 2);
        if (rc < 0) { client.Close((uint)s); Fail("listen", rc); }

        Syscall.Print("listening on port "); Syscall.PrintInt64(port); Syscall.Print(" (30s timeout)...\n");
        int c = client.Accept((uint)s, 30000, out uint peerIp, out uint peerPort);
        if (c < 0) { client.Close((uint)s); Fail("accept", c); }

        Syscall.Print("accepted "); PrintIp(peerIp); Syscall.Print(":"); Syscall.PrintInt64(peerPort); Syscall.Print("\n");

        byte* buf = stackalloc byte[2048];
        int got = client.Recv((uint)c, buf, 2048, 5000, out _, out _);
        if (got > 0)
        {
            Syscall.Write(buf, got);
            Syscall.Print("\n");
        }

        byte* reply = stackalloc byte[32];
        int rlen = Append(reply, 0, 32, "hello from SharpOS\n");
        client.Send((uint)c, reply, (uint)rlen);

        client.Close((uint)c);
        client.Close((uint)s);
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.Argc < 2)
        {
            Syscall.Print("usage: sock info | resolve <host> | ping <host> [n] | http <host> <port> [path] | udp <host> <port> <msg> | listen <port>\n");
            Syscall.Exit(2);
        }

        int rc = SockClient.Open(channel: 0, bufferPages: 4, out SockClient client);
        if (rc < 0) Fail("attach", rc);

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

        Syscall.Exit(0);
    }
}
