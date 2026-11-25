namespace UserSpace.Hello;

internal static class Program
{
    private static void Main()
    {
        Syscall.Print("hello from pure C#!\n");
        Syscall.Exit(7);
    }
}
