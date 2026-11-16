#include "ulib.h"

#define ROOT 0
static int in_slot;
static int have_in;

static void print_i(long v)
{
    char b[24];
    int p = 23;
    b[p] = 0;
    int neg = v < 0;
    u64 u = neg ? (u64)(-v) : (u64)v;
    if (u == 0) b[--p] = '0';
    while (u) { b[--p] = (char)('0' + u % 10); u /= 10; }
    if (neg) b[--p] = '-';
    sys_print(b + p);
}

static int streq(const char *a, const char *s)
{
    int i = 0;
    for (; s[i]; i++) if (a[i] != s[i]) return 0;
    return a[i] == 0;
}

static int starts_with(const char *a, const char *s)
{
    for (int i = 0; s[i]; i++) if (a[i] != s[i]) return 0;
    return 1;
}

// The kernel closes our end whenever focus moves, so reopen on EClosed.
static u32 get_key(void)
{
    u32 rec[16];                                   // { type, len, handle slot, pad, data[48] }
    for (;;) {
        if (!have_in) {
            long s = sys_inputopen();
            if (s < 0) { sys_sleep(100); continue; }
            in_slot = (int)s; have_in = 1;
        }
        sys_chanwait(in_slot);
        long r = sys_chanrecv(in_slot, rec);
        if (r == 1 && rec[0] == 1) return rec[4];  // EvKeyDown: payload word 0 = key
        if (r == ECLOSED) { sys_close(in_slot); have_in = 0; }
    }
}

static void read_line(char *line, int max)
{
    int n = 0;
    char c;
    for (;;) {
        u32 k = get_key();
        if (k == '\n') { c = '\n'; sys_write(&c, 1); line[n] = 0; return; }
        if (k == '\b') { if (n > 0) { n--; sys_print("\b \b"); } continue; }
        if (k >= ' ' && k < 0x7F && n < max - 1) { line[n++] = (char)k; c = (char)k; sys_write(&c, 1); }
    }
}

// "a b c" -> "a\0b\0c\0" in place. Returns the byte count including the last NUL.
static int split(char *s)
{
    char *start = s, *d = s;
    int in_word = 0;
    for (; *s; s++) {
        if (*s == ' ') { if (in_word) { *d++ = 0; in_word = 0; } }
        else { in_word = 1; *d++ = *s; }
    }
    if (in_word) *d++ = 0;
    return (int)(d - start);
}

// Runs the first word as a program, other words become argv[1..]. kb = hand it the keyboard.
static long spawn_line(const char *line, int kb, u64 quota)
{
    char blk[256];
    int n = 0;
    while (line[n] && n < 250) n++;
    if (line[n]) return -3;
    for (int i = 0; i <= n; i++) blk[i] = line[i];
    n = split(blk);
    if (n == 0) return -1;

    int name_len = 0;
    while (blk[name_len]) name_len++;
    long f = sys_openat(ROOT, blk, name_len);
    if (f < 0) return f;

    SpawnH hl[2];
    int hn = 0;
    hl[hn].Slot = ROOT; hl[hn].Mask = RREAD | RLOOKUP; hn++;           // child slot 0: the volume
    long ci = -1;
    if (kb) {
        ci = sys_inputopen();                                          // takes the focus
        if (ci >= 0) { hl[hn].Slot = (u32)ci; hl[hn].Mask = 0; hn++; } // child slot 1: the keyboard, moved
    }

    long ph = sys_spawn((int)f, blk, n, hl, hn, quota);
    sys_close((int)f);
    if (kb && ci >= 0) {
        if (have_in) sys_close(in_slot);
        if (ph < 0) { in_slot = (int)ci; have_in = 1; }
        else have_in = 0;
    }
    return ph;
}

static long spawn_lit(const char *s, int kb, u64 quota)
{
    char b[128];
    int n = 0;
    while (s[n] && n < 127) { b[n] = s[n]; n++; }
    b[n] = 0;
    return spawn_line(b, kb, quota);
}

static void cmd_run(const char *line)
{
    long ph = spawn_line(line, 1, 0);
    if (ph < 0) { sys_print("spawn failed: "); print_i(ph); sys_print("\n"); return; }
    sys_wait((int)ph);
    u32 info[4];
    sys_info((int)ph, info);                       // info[2]: 0 running, 1 exited, 2 killed; info[3] = code
    sys_print(info[2] == 1 ? "exited, code " : "killed, code ");
    print_i((long)info[3]);
    sys_print("\n");
    sys_close((int)ph);
}

static void cmd_ls(const char *path)
{
    int n = 0;
    while (path[n]) n++;
    long d = sys_openat(ROOT, path, n);            // empty path = the root
    if (d < 0) { sys_print("cannot open\n"); return; }
    u32 rec[68];                                   // 272 bytes: size, attr, nameLen, name[]
    while (sys_readdir((int)d, rec) == 1) {
        sys_print((rec[1] & 0x10) ? "  <DIR>  " : "         ");
        sys_print((char *)rec + 12);
        sys_print("\n");
    }
    sys_close((int)d);
}

static void cmd_cat(const char *path)
{
    int n = 0;
    while (path[n]) n++;
    long f = sys_openat(ROOT, path, n);
    if (f < 0) { sys_print("cannot open\n"); return; }
    char buf[512];
    long got;
    while ((got = sys_read((int)f, buf, 512)) > 0) sys_write(buf, (int)got);
    sys_print("\n");
    sys_close((int)f);
}

static int fails;                        /* reset at the start of every selftest round */

static void check(const char *name, int ok)
{
    if (!ok) fails++;
    sys_print(ok ? "  ok   " : "  FAIL ");
    sys_print(name);
    sys_print("\n");
}

static void cmd_selftest(void)
{
    u32 info[4];
    long ph = spawn_lit("child.elf one two", 0, 0);
    check("spawn child.elf", ph >= 0);
    if (ph >= 0) {
        sys_wait((int)ph); sys_info((int)ph, info);
        check("exit code 42 through the handle", info[2] == 1 && info[3] == 42);
        sys_close((int)ph);
    }

    ph = spawn_lit("spin.elf", 0, 0);
    if (ph >= 0) {
        sys_sleep(50); sys_info((int)ph, info);
        check("spin.elf running", info[2] == 0);
        check("kill", sys_kill((int)ph) == 0);
        sys_wait((int)ph); sys_info((int)ph, info);
        check("state killed", info[2] == 2);
        sys_close((int)ph);
    }

    check("quota above the parent's budget refused", spawn_lit("child.elf", 0, 1000000) == EQUOTA);
    ph = spawn_lit("child.elf", 0, 64);
    check("minimum quota still runs a child", ph >= 0);
    if (ph >= 0) { sys_wait((int)ph); sys_close((int)ph); }

    long slots[12];
    int n = 0;
    long err = 0;
    while (n < 12) {
        long s = spawn_lit("spin.elf", 0, 0);
        if (s < 0) { err = s; break; }
        slots[n++] = s;
    }
    check("parent budget runs out with EQuota", n >= 4 && n < 12 && err == EQUOTA);
    for (int i = 0; i < n; i++) { sys_kill((int)slots[i]); sys_wait((int)slots[i]); sys_close((int)slots[i]); }
    ph = spawn_lit("child.elf", 0, 0);
    if (ph < 0) {
        char buf[16];
        int v = -ph, k = 15;
        buf[k] = 0;
        if (v == 0) buf[--k] = '0';
        while (v > 0) { buf[--k] = '0' + (v % 10); v /= 10; }
        buf[--k] = '-';
        sys_print("spawn err "); sys_print(buf + k); sys_print("\n");
    }
    check("budget refunded after the children died", ph >= 0);
    if (ph >= 0) { sys_wait((int)ph); sys_close((int)ph); }
    sys_print("selftest done\n");
}

static unsigned parse_uint(const char *s)
{
    unsigned v = 0;
    while (*s == ' ') s++;
    while (*s >= '0' && *s <= '9') v = v * 10 + (unsigned)(*s++ - '0');
    return v;
}

static void print_uint(unsigned v)
{
    char b[12];
    int i = 11;
    b[i] = 0;
    if (v == 0) b[--i] = '0';
    while (v) { b[--i] = (char)('0' + v % 10); v /= 10; }
    sys_print(b + i);
}

/* stress [rounds]: 4 spinners in the background (128-page quota each, so the selftest's own
 * budget checks still hold), then selftest in a loop. Use -smp 4 so the spinners fill the cores. */
static void cmd_stress(const char *arg)
{
    unsigned rounds = parse_uint(arg);
    if (rounds == 0) rounds = 10;

    long bg[8];
    int nbg = 0;
    for (int i = 0; i < 4; i++) {
        long s = spawn_lit("spin.elf", 0, 128);
        if (s < 0) break;
        bg[nbg++] = s;
    }
    sys_print("stress: "); print_uint((unsigned)nbg); sys_print(" background spinners\n");

    unsigned bad = 0;
    for (unsigned r = 1; r <= rounds; r++) {
        fails = 0;
        cmd_selftest();
        if (fails) {
            bad++;
            sys_print("round "); print_uint(r); sys_print(" FAILED, checks failed: ");
            print_uint((unsigned)fails); sys_print("\n");
        }
    }

    for (int i = 0; i < nbg; i++) { sys_kill((int)bg[i]); sys_wait((int)bg[i]); sys_close((int)bg[i]); }

    sys_print("stress: "); print_uint(rounds); sys_print(" rounds, ");
    print_uint(bad); sys_print(bad ? " failed\nstress FAIL\n" : " failed\nstress PASS\n");
}

int main(void)
{
    sys_print("init: ready, type help\n");
    char line[128];
    for (;;) {
        sys_print("# ");
        read_line(line, 128);
        if (line[0] == 0) continue;
        if (streq(line, "help")) sys_print("  ls [path]  cat <path>  run <path> [args]  clear  selftest  stress [rounds]  exit\n");
        else if (streq(line, "ls")) cmd_ls(line + 2);
        else if (starts_with(line, "ls ")) cmd_ls(line + 3);
        else if (starts_with(line, "cat ")) cmd_cat(line + 4);
        else if (starts_with(line, "run ")) cmd_run(line + 4);
        else if (streq(line, "clear")) sys_clear();
        else if (streq(line, "selftest")) cmd_selftest();
        else if (streq(line, "exit")) sys_exit(0);
        else if (streq(line, "stress")) cmd_stress("");
        else if (starts_with(line, "stress ")) cmd_stress(line + 7);
        else sys_print("unknown command\n");
    }
}