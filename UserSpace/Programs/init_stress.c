/* init_stress.c - Phase 8c, user side. Add to init.c, after cmd_selftest. */

static int fails;                        /* reset at the start of every selftest round */

/* In your existing check(): add "if (!cond) fails++;" before it prints ok/FAIL. */

static unsigned parse_uint(const char* s)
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
static void cmd_stress(const char* arg)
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

/* In main(), before the "unknown command" branch:
 *   else if (streq(line, "stress")) cmd_stress("");
 *   else if (starts_with(line, "stress ")) cmd_stress(line + 7);
 * and add "stress [rounds]" to the help text. */