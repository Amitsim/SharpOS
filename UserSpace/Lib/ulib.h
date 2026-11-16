// ulib.h - freestanding user library for SharpKernel. Include from exactly one .c file per program.
#ifndef ULIB_H
#define ULIB_H

typedef unsigned char u8;
typedef unsigned int u32;
typedef unsigned long u64;
typedef long i64;

#define RING_VA   0x10000001000UL
#define STUB_VA   0x10000000000UL

#define RREAD 1u
#define RLOOKUP 2u
#define RTRANSFER 32u
#define ECLOSED (-13)
#define EQUOTA  (-14)

enum { OP_WRITE = 1, OP_EXIT = 2, OP_SLEEP = 4, OP_CHANWAIT = 5, OP_READ = 11, OP_CLOSE = 13,
       OP_READDIR = 14, OP_OPENAT = 15, OP_CHANRECV = 17, OP_HANDLEINFO = 22, OP_SPAWN = 24,
       OP_WAIT = 25, OP_KILL = 26, OP_INPUTOPEN = 27, OP_CLEAR = 28 };

typedef struct { u32 Op, Flags; u64 UserData, A0, A1, A2, A3, A4, A5; } Sqe;   // 64 bytes
typedef struct { u64 UserData; int Result; u32 Flags; } Cqe;                   // 16 bytes
typedef struct { u32 Slot, Mask; } SpawnH;

// ---- freestanding helpers the compiler may call ----
void *memcpy(void *d, const void *s, u64 n) { void *r = d; __asm__ volatile("rep movsb" : "+D"(d), "+S"(s), "+c"(n) :: "memory"); return r; }
void *memset(void *d, int c, u64 n) { void *r = d; __asm__ volatile("rep stosb" : "+D"(d), "+c"(n) : "a"(c) : "memory"); return r; }

// ---- syscall layer ----
static u32 sq_tail, cq_head;
static int sys_argc;
static char **sys_argv;
static u32 sys_nhandles;

static long sys_call(u32 op, u64 a0, u64 a1, u64 a2, u64 a3, u64 a4, u64 a5)
{
    volatile u32 *h = (volatile u32 *)RING_VA;                 // [1] SqTail, [2] CqHead
    volatile Sqe *s = (volatile Sqe *)(RING_VA + 0x1000) + (sq_tail & 63);
    s->Op = op; s->Flags = 0; s->UserData = sq_tail;
    s->A0 = a0; s->A1 = a1; s->A2 = a2; s->A3 = a3; s->A4 = a4; s->A5 = a5;
    sq_tail++;
    h[1] = sq_tail;
    __asm__ volatile("" ::: "memory");
    ((u64 (*)(u64))(STUB_VA + 0x10))(0x101);                    // doorbell + wait
    __asm__ volatile("" ::: "memory");
    volatile Cqe *c = (volatile Cqe *)(RING_VA + 0x100) + (cq_head & 127);
    int r = c->Result;
    cq_head++;
    h[2] = cq_head;
    return r;
}

static long sys_write(const void *p, int n)      { return sys_call(OP_WRITE, (u64)p, (u64)n, 0, 0, 0, 0); }
static void sys_exit(u64 code)                   { sys_call(OP_EXIT, code, 0, 0, 0, 0, 0); for (;;) { } }
static long sys_sleep(u64 ms)                    { return sys_call(OP_SLEEP, ms, 0, 0, 0, 0, 0); }
static long sys_openat(int dir, const char *p, int n) { return sys_call(OP_OPENAT, (u64)dir, (u64)p, (u64)n, 0, 0, 0); }
static long sys_read(int h, void *b, int n)      { return sys_call(OP_READ, (u64)h, (u64)b, (u64)n, 0, 0, 0); }
static long sys_close(int h)                     { return sys_call(OP_CLOSE, (u64)h, 0, 0, 0, 0, 0); }
static long sys_readdir(int h, u32 *rec)         { return sys_call(OP_READDIR, (u64)h, (u64)rec, 0, 0, 0, 0); }   // 272 bytes
static long sys_chanwait(int h)                  { return sys_call(OP_CHANWAIT, (u64)h, 0, 0, 0, 0, 0); }
static long sys_chanrecv(int h, u32 *rec)        { return sys_call(OP_CHANRECV, (u64)h, (u64)rec, 0, 0, 0, 0); }  // 64 bytes
static long sys_info(int h, u32 *rec)            { return sys_call(OP_HANDLEINFO, (u64)h, (u64)rec, 0, 0, 0, 0); } // 16 bytes
static long sys_inputopen(void)                  { return sys_call(OP_INPUTOPEN, 0, 0, 0, 0, 0, 0); }
static long sys_clear(void)                      { return sys_call(OP_CLEAR, 0, 0, 0, 0, 0, 0); }
static long sys_wait(int ph)                     { return sys_call(OP_WAIT, (u64)ph, 0, 0, 0, 0, 0); }
static long sys_kill(int ph)                     { return sys_call(OP_KILL, (u64)ph, 0, 0, 0, 0, 0); }
static long sys_spawn(int file, const char *args, int alen, SpawnH *hl, int hn, u64 quota)
{ return sys_call(OP_SPAWN, (u64)file, (u64)args, (u64)alen, (u64)hl, (u64)hn, quota); }

static void sys_print(const char *s) { int n = 0; while (s[n]) n++; if (n) sys_write(s, n); }

// ---- entry ----
int main(void);

// Kernel enters with rsp -> argc (16-byte aligned): argc | argv[] | NULL | envp NULL | auxv pairs | AT_NULL
__attribute__((used, noreturn)) void __cstart(u64 *w)
{
    sys_argc = (int)w[0];
    sys_argv = (char **)(w + 1);
    u64 *aux = w + 1 + sys_argc + 2;
    for (; aux[0] != 0; aux += 2)
        if (aux[0] == 0x100) sys_nhandles = (u32)aux[1];
    sys_exit((u64)main());
}

__asm__(
    ".text\n"
    ".globl _start\n"
    "_start:\n"
    "    xor %ebp, %ebp\n"
    "    mov %rsp, %rdi\n"
    "    and $-16, %rsp\n"
    "    call __cstart\n"
    "    ud2\n"
);

#endif