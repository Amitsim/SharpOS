// xHCI USB host controller daemon (userspace). Slot 0 = xHCI Device handle, slot 1 = InputSink handle.
// Usage: xhcid.elf [-p]   (-p forces polling instead of MSI-X)

using SharpKernel.Abi;

namespace UserSpace.Xhcid;

internal static unsafe partial class Program
{
    private static void Fail(string operation, int statusCode)
    {
        Syscall.Print("xhcid: ");
        Syscall.Print(operation);
        Syscall.Print(" failed, rc ");
        Syscall.PrintInt64(statusCode);
        Syscall.Print("\n");
        Syscall.Exit(1);
    }

    private static void Main()
    {
        Syscall.InitializeArguments();
        if (Syscall.HandleCount < 2)
        {
            Fail("requires Device handle in slot 0 and InputSink in slot 1", -1);
        }

        bool forcePolling = Syscall.Argc >= 2 && Syscall.Argv[1][0] == (byte)'-' && Syscall.Argv[1][1] == (byte)'p';

        int rc = InitializeController();
        if (rc < 0) Fail("InitializeController", rc);

        rc = ResetController();
        if (rc < 0) Fail("ResetController", rc);

        s_irq = -1;
        if (!forcePolling)
        {
            int irq = Syscall.BindInterrupt(DeviceHandle, 0);
            if (irq >= 0) s_irq = irq;
        }

        rc = StartController(useInterrupts: s_irq >= 0);
        if (rc < 0) Fail("StartController", rc);

        if (s_irq >= 0 && !InterruptsWork())
        {
            FallBackToPolling();
        }

        Syscall.Print("xhcid: ");
        Syscall.PrintInt64(s_portCount);
        Syscall.Print(" ports, ");
        Syscall.Print(s_irq >= 0 ? "MSI-X\n" : "polled\n");

        if (!FindKeyboard())
        {
            Syscall.Print("xhcid: no keyboard on this controller\n");
            Syscall.Exit(1);
        }

        while (!s_keyboardFailed)
        {
            if (s_irq >= 0)
            {
                // Ack first, then clear IP, then drain: an event arriving after the drain re-asserts the vector.
                if (Syscall.AcknowledgeInterrupt(s_irq) < 0)
                {
                    FallBackToPolling();
                    continue;
                }

                ClearInterrupterPending();
                DrainEvents();
                if (s_keyboardFailed) break;
                Syscall.WaitAny(1UL << s_irq);
            }
            else
            {
                DrainEvents();
                Syscall.Sleep(8);
            }
        }

        Syscall.Print("xhcid: keyboard endpoint failed, exiting\n");
        Syscall.Exit(1);
    }
}