// Syscall.cs - the ONE way into the kernel from ring 3.
//
// `syscall` lands in a small stub (hand-assembled, emitted by Cpu.Prepare through Syscall.Emit) that
//   1. switches to this thread's own kernel stack and saves the user registers,
//   2. enables interrupts and calls Syscall.Entry(nr, a1, a2, a3) in ordinary thread context
//      (IrqDepth == 0, so mutexes sleep properly and the thread can be preempted like any other),
//   3. returns with sysretq.
// There is no InterruptFrame, no FXSAVE and no context switch on this path.
//
// Numbers (eax; the user stub at Rings.StubVa+0x10 is `mov eax,edi ; syscall ; ret`):
//   0x100 / 0x101  doorbell (async / wait), see Rings.Doorbell
//   0              exit this thread (hand-assembled test programs)
//   1..5           test reports printed on behalf of the ring-3 test programs
// a1, a2, a3 are the user's rdx, rsi, rdi (only the test reports use them).
//
// Register contract: all user registers come back unchanged except rax (result), rcx and r11 (clobbered by
// the syscall instruction itself). xmm0-5 are zeroed (kernel code may have used them; this also stops kernel
// data leaking). xmm6-15, x87 and MXCSR are not touched by the kernel.
//
// Kill rule: a thread inside this path may hold RingMutex, so nobody may mark it Dead from outside.
// Sched.Kill sets Thread.KillPending instead and the thread dies itself once it holds no lock
// (see Sched.BeginKernelOp / EndKernelOp).

static unsafe class Syscall
{
    public const ulong EntryOff = 0x680;       // free area of the code page

    public const ulong NrDoorbell = 0x100, NrDoorbellWait = 0x101;

    // Called once from Cpu.Prepare. Stack layout at the call, from rsp (= rbp) upward:
    //   r15 r14 r13 r12 r10 r9 r8 rdx rsi rdi rbp rbx r11(user rflags) rcx(user rip, at +104) user rsp
    public static void Emit(byte* code)
    {
        void* handler = (void*)(delegate*<ulong, ulong, ulong, ulong, ulong>)&Entry;
        byte* q = Cpu.Put(code + EntryOff,
            "0F01F8 " +                                   // swapgs
            "6548892425 00000000 " +                      // mov gs:[0], rsp
            "65488B2425 08000000 " +                      // mov rsp, gs:[8]       this thread's kernel stack top
            "65FF3425 00000000 " +                        // push gs:[0]           user rsp
            "51 4153 " +                                  // push rcx (rip) ; push r11 (rflags)
            "53 55 57 56 52 4150 4151 4152 " +            // rbx rbp rdi rsi rdx r8 r9 r10
            "4154 4155 4156 4157 " +                      // r12 r13 r14 r15
            "4889E5 " +                                   // mov rbp, rsp
            "4889C1 4989F0 4989F9 " +                     // rcx = nr (rax), rdx = a1 (already), r8 = rsi, r9 = rdi
            "4883E4F0 4883EC20 " +                        // and rsp,-16 ; sub rsp,32 (shadow space)
            "FB " +                                       // sti
            "48B8");                                      // mov rax, imm64
        *(ulong*)q = (ulong)handler;
        q += 8;

        Cpu.Put(q,
            "FFD0 " +                                     // call rax              Entry(...) -> rax
            "FA " +                                       // cli
            "4889EC " +                                   // mov rsp, rbp
            "488B4D68 48C1E92F 7408 48C74568 00000000 " + // user rip must be < 2^47, else sysret faults in ring 0 (Intel): rip = 0
            "660FEFC0 660FEFC9 660FEFD2 660FEFDB 660FEFE4 660FEFED " +   // pxor xmm0..xmm5
            "415F 415E 415D 415C 415A 4159 4158 5A 5E 5F 5D 5B " +       // r15 r14 r13 r12 r10 r9 r8 rdx rsi rdi rbp rbx
            "415B " +                                     // pop r11  (user rflags)
            "59 " +                                       // pop rcx  (user rip)
            "5C " +                                       // pop rsp  (user rsp)
            "0F01F8 " +                                   // swapgs
            "480F07");                                    // sysretq
    }

    // Thread context, IF on. The return value goes to the user in rax.
    static ulong Entry(ulong nr, ulong a1, ulong a2, ulong a3)
    {
        if (nr == NrDoorbellWait) return Rings.Doorbell(true);
        if (nr == NrDoorbell) return Rings.Doorbell(false);

        if (nr == 0)
        {
            Efi.Print("  [ring3] exit, thread "); Efi.PrintDec((uint)Sched.Current->Id); Efi.Print("\n");
            Sched.Exit();                                 // never returns
        }
        if (nr == 3)                                      // perf: cycles in a1
        {
            Perf.Report = a1;
            Efi.Print("  [ring3] thread "); Efi.PrintDec((uint)Sched.Current->Id);
            Efi.Print(": "); Efi.PrintDec((uint)a1); Efi.Print(" cycles\n");
            return 0;
        }
        if (nr == 1 || nr == 2)                           // ring3two: what the process read back
        {
            Efi.Print("  [ring3] thread "); Efi.PrintDec((uint)Sched.Current->Id);
            Efi.Print(nr == 1 ? " PASS, read back " : " FAIL, read back ");
            Efi.PrintHex(a1); Efi.Print("\n");
            return 0;
        }
        if (nr == 4)                                      // ring3info
        {
            Efi.Print("  [ring3] thread "); Efi.PrintDec((uint)Sched.Current->Id);
            Efi.Print(": info page, ticks advanced "); Efi.PrintDec((uint)a1);
            Efi.Print(", screen "); Efi.PrintDec((uint)a2); Efi.Print("x"); Efi.PrintDec((uint)a3); Efi.Print("\n");
            return 0;
        }
        if (nr == 5)                                      // ring3chanbad
        {
            Efi.Print("  [ring3] thread "); Efi.PrintDec((uint)Sched.Current->Id);
            Efi.Print(": bad channel index caught, avail "); Efi.PrintHex(a1); Efi.Print("\n");
            return 0;
        }

        Efi.Print("  [ring3] unknown syscall "); Efi.PrintDec((uint)nr); Efi.Print("\n");
        return ~0UL;
    }
}
