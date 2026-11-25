// Filesystem client tool: ls, cat, write, fill, mkdir, rm, rmdir, and sync over a FileSystemClient channel.

using SharpKernel.Abi;

namespace UserSpace.Fstool;

internal static unsafe class Program
{
    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("fstool: ");
        Syscall.Print(operation);
        Syscall.Print(" failed: ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static void Mutate(ref FileSystemClient client, byte* path)
    {
        byte* command = Syscall.Argv[1];
        if (!client.IsWritable)
        {
            Fail("volume is read-only", (int)KernelStatus.ReadOnly);
        }

        if (Ascii.Equals(command, "sync"))
        {
            int syncRc = client.Sync();
            if (syncRc < 0) Fail("sync", syncRc);
            Syscall.Print("synced\n");
            Syscall.Exit(0);
        }

        int parentNode = client.OpenParentPath(path, out byte* leafName, out uint leafLength);
        if (parentNode < 0) Fail("open parent directory", parentNode);

        if (Ascii.Equals(command, "mkdir"))
        {
            int node = client.Create((uint)parentNode, leafName, leafLength, isDirectory: true);
            if (node < 0) Fail("mkdir", node);
            client.CloseNode((uint)node);
        }
        else if (Ascii.Equals(command, "rm") || Ascii.Equals(command, "rmdir"))
        {
            int r = client.Unlink((uint)parentNode, leafName, leafLength, isDirectory: Ascii.Equals(command, "rmdir"));
            if (r < 0) Fail(Ascii.Equals(command, "rm") ? "rm" : "rmdir", r);
        }
        else
        {
            int node = client.Lookup((uint)parentNode, leafName, leafLength, out ulong size, out _);
            if (node == (int)KernelStatus.NotFound)
            {
                node = client.Create((uint)parentNode, leafName, leafLength, isDirectory: false);
            }
            else if (node >= 0 && size != 0)
            {
                int tr = client.Truncate((uint)node, 0);
                if (tr < 0) Fail("truncate", tr);
            }

            if (node < 0) Fail("create file", node);

            if (Ascii.Equals(command, "fill"))
            {
                uint kib = Syscall.Argc >= 4 ? Ascii.ParseUInt32(Syscall.Argv[3]) : 1;
                byte* block = stackalloc byte[4096];
                ulong offset = 0;

                for (uint k = 0; k < kib; k += 4)
                {
                    for (int i = 0; i < 4096; i++) block[i] = (byte)('A' + ((offset / 4096) % 26));
                    uint toWrite = (kib - k) < 4 ? (kib - k) * 1024 : 4096;

                    int written = client.Write((uint)node, offset, block, toWrite);
                    if (written != (int)toWrite) Fail("write", written);
                    offset += toWrite;
                }

                Syscall.PrintInt64((long)offset);
                Syscall.Print(" bytes written\n");
            }
            else
            {
                byte* textBuffer = stackalloc byte[512];
                int bufferLength = 0;

                for (int a = 3; a < Syscall.Argc; a++)
                {
                    if (a > 3) textBuffer[bufferLength++] = (byte)' ';
                    for (byte* t = Syscall.Argv[a]; *t != 0 && bufferLength < 500; t++)
                    {
                        textBuffer[bufferLength++] = *t;
                    }
                }
                textBuffer[bufferLength++] = (byte)'\n';

                int written = client.Write((uint)node, 0, textBuffer, (uint)bufferLength);
                if (written != bufferLength) Fail("write", written);

                Syscall.PrintInt64(written);
                Syscall.Print(" bytes written\n");
            }

            client.CloseNode((uint)node);
        }

        if (parentNode != 0)
        {
            client.CloseNode((uint)parentNode);
        }
        Syscall.Exit(0);
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.Argc < 2)
        {
            Syscall.Print("usage: fstool ls|cat|write|fill|mkdir|rm|rmdir|sync <path>\n");
            Syscall.Exit(2);
        }

        int rc = FileSystemClient.Open(channel: 0, bufferPages: 17, out FileSystemClient client);
        if (rc < 0)
        {
            Syscall.Print("fstool: attach failed ");
            Syscall.PrintInt64(rc);
            Syscall.Print("\n");
            Syscall.Exit(1);
        }

        byte* empty = stackalloc byte[1];
        empty[0] = 0;
        byte* path = Syscall.Argc >= 3 ? Syscall.Argv[2] : empty;
        byte* cmd = Syscall.Argv[1];

        if (Ascii.Equals(cmd, "write") || Ascii.Equals(cmd, "fill") || Ascii.Equals(cmd, "mkdir") ||
            Ascii.Equals(cmd, "rm") || Ascii.Equals(cmd, "rmdir") || Ascii.Equals(cmd, "sync"))
        {
            Mutate(ref client, path);
            return;
        }

        int node = client.OpenPath(path, out ulong size, out uint attributes);
        if (node < 0)
        {
            Syscall.Print("fstool: cannot open: ");
            Syscall.PrintInt64(node);
            Syscall.Print("\n");
            Syscall.Exit(1);
        }

        if (Ascii.Equals(cmd, "ls"))
        {
            if ((attributes & 0x10) == 0)
            {
                Syscall.Print("fstool: not a directory\n");
                Syscall.Exit(1);
            }

            DirectoryEntryRecord record = default;
            ulong cookie = 0;
            int count = 0;

            while (client.ReadDirectory((uint)node, ref cookie, &record) == 1)
            {
                Syscall.Print((record.Attributes & 0x10) != 0 ? "  <DIR>  " : "  ");
                if ((record.Attributes & 0x10) == 0)
                {
                    Syscall.PrintInt64(record.Size);
                    Syscall.Print("  ");
                }

                Syscall.Print(record.Name);
                Syscall.Print("\n");
                count++;
            }

            Syscall.PrintInt64(count);
            Syscall.Print(" entries\n");
        }
        else if (Ascii.Equals(cmd, "cat"))
        {
            if ((attributes & 0x10) != 0)
            {
                Syscall.Print("fstool: is a directory\n");
                Syscall.Exit(1);
            }

            byte* chunk = stackalloc byte[2048];
            ulong offset = 0;

            while (true)
            {
                int read = client.Read((uint)node, offset, chunk, 2048);
                if (read < 0) Fail("read", read);
                if (read == 0) break;

                Syscall.Write(chunk, read);
                offset += (ulong)read;
            }
            Syscall.Print("\n");
        }
        else
        {
            Syscall.Print("fstool: unrecognized command\n");
            Syscall.Exit(2);
        }

        client.CloseNode((uint)node);
        Syscall.Exit(0);
    }
}
