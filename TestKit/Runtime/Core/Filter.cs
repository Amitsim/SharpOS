namespace SharpOS.TestKit;

/// <summary>
/// Comma-separated patterns. "foo" and "Chan*Full" match anywhere in "Suite.Case" (implicit leading/trailing *),
/// "#7" selects the global case index, a leading "!" excludes.
/// </summary>
internal unsafe struct TestFilter
{
    public char* Text;
    public int Length;

    public bool Matches(string suite, string name, uint index)
    {
        if (Length == 0) return true;
        bool anyPositive = false, matched = false;
        int i = 0;
        while (i <= Length)
        {
            int start = i;
            while (i < Length && Text[i] != ',') i++;
            int end = i; i++;
            while (start < end && Text[start] == ' ') start++;
            while (end > start && Text[end - 1] == ' ') end--;
            if (end == start) continue;

            bool negate = Text[start] == '!';
            if (negate) start++;
            if (end == start) continue;

            bool hit = One(Text + start, end - start, suite, name, index);
            if (negate) { if (hit) return false; }
            else { anyPositive = true; if (hit) matched = true; }
        }
        return !anyPositive || matched;
    }

    private static bool One(char* p, int n, string suite, string name, uint index)
    {
        if (p[0] == '#')
        {
            if (n == 1) return false;
            uint v = 0;
            for (int i = 1; i < n; i++)
            {
                if (p[i] < '0' || p[i] > '9') return false;
                v = v * 10 + (uint)(p[i] - '0');
            }
            return v == index;
        }
        return Glob(p, n, suite, name);
    }

    private static char T(string a, string b, int i) => i < a.Length ? a[i] : (i == a.Length ? '.' : b[i - a.Length - 1]);
    private static char P(char* p, int n, int i) => (i == 0 || i == n + 1) ? '*' : p[i - 1];

    private static bool Glob(char* p, int n, string a, string b)
    {
        int pl = n + 2, tl = a.Length + 1 + b.Length, pi = 0, ti = 0, star = -1, mark = 0;
        while (ti < tl)
        {
            char pc = pi < pl ? P(p, n, pi) : '\0';
            if (pi < pl && pc == '*') { star = pi++; mark = ti; }
            else if (pi < pl && (pc == '?' || pc == T(a, b, ti))) { pi++; ti++; }
            else if (star >= 0) { pi = star + 1; ti = ++mark; }
            else return false;
        }
        while (pi < pl && P(p, n, pi) == '*') pi++;
        return pi == pl;
    }
}
