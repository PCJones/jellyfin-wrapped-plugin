using System.Numerics;
using System.Text;

namespace Jellyfin.Plugin.Wrapped.Calc;

/// <summary>Python semantics the original calculation relied on (rounding, sums, word characters), so the numbers stay identical.</summary>
internal static class Py
{
    /// <summary>round(x): to the nearest integer, ties to even.</summary>
    public static long Round(double x) => (long)Math.Round(x, MidpointRounding.ToEven);

    /// <summary>round(x, n): decides on the exact binary value, ties to even.</summary>
    public static double Round(double x, int digits)
    {
        if (x == 0 || double.IsNaN(x) || double.IsInfinity(x)) return x;
        long bits = BitConverter.DoubleToInt64Bits(Math.Abs(x));
        int e = (int)(bits >> 52) & 0x7FF;
        long m = bits & 0xFFFFFFFFFFFFFL;
        if (e == 0) e++; else m |= 1L << 52;
        e -= 1075;
        BigInteger scale = BigInteger.Pow(10, digits), num = m * scale, q;
        if (e >= 0) q = num << e;
        else
        {
            BigInteger den = BigInteger.One << -e;
            q = BigInteger.DivRem(num, den, out var rem);
            int c = (rem << 1).CompareTo(den);
            if (c > 0 || (c == 0 && !q.IsEven)) q++;
        }
        return Math.Sign(x) * ((double)q / (double)scale);
    }

    /// <summary>sum() of floats: compensated, like CPython since 3.12.</summary>
    public static double Sum(IEnumerable<double> xs)
    {
        double sum = 0, c = 0;
        foreach (double x in xs)
        {
            double t = sum + x;
            c += Math.Abs(sum) >= Math.Abs(x) ? (sum - t) + x : (x - t) + sum;
            sum = t;
        }
        return sum + c;
    }

    /// <summary>statistics.mean(): exact sum of the binary values, rounded once at the end.</summary>
    public static double Mean(IReadOnlyCollection<double> xs)
    {
        const int Shift = 1074;   // every finite double is a multiple of 2^-1074
        BigInteger sum = 0;
        foreach (double x in xs)
        {
            long bits = BitConverter.DoubleToInt64Bits(Math.Abs(x)); int e = (int)(bits >> 52) & 0x7FF; long m = bits & 0xFFFFFFFFFFFFFL;
            if (e == 0) e++; else m |= 1L << 52;
            sum += (x < 0 ? -(BigInteger)m : m) << (e - 1075 + Shift);
        }
        if (sum.IsZero) return 0;
        BigInteger num = BigInteger.Abs(sum), den = (BigInteger)xs.Count << Shift;
        int k = 53 - (int)(num.GetBitLength() - den.GetBitLength());   // quotient with 53 or 54 bits
        if (k > 0) num <<= k; else den <<= -k;
        if (num / den >= BigInteger.One << 53) { den <<= 1; k--; }
        BigInteger q = BigInteger.DivRem(num, den, out var rem); int c = (rem << 1).CompareTo(den);
        if (c > 0 || (c == 0 && !q.IsEven)) q++;
        return sum.Sign * Math.ScaleB((double)q, -k);
    }

    public static double Median(IEnumerable<double> xs)
    {
        double[] a = xs.Order().ToArray();
        if (a.Length == 0) return 0;
        int n = a.Length / 2;
        return a.Length % 2 == 1 ? a[n] : (a[n - 1] + a[n]) / 2;
    }

    /// <summary>\w of Python: letters, every kind of number, underscore (unlike .NET: no combining marks).</summary>
    public static bool IsWord(Rune r) => r.Value == '_' || Rune.IsLetter(r) || Rune.GetUnicodeCategory(r) is
        System.Globalization.UnicodeCategory.DecimalDigitNumber or System.Globalization.UnicodeCategory.LetterNumber or System.Globalization.UnicodeCategory.OtherNumber;

    /// <summary>Title without case, spaces and punctuation: the key under which titles of different sources match.</summary>
    public static string Norm(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        var b = new StringBuilder(s.Length);
        foreach (Rune r in s.ToLowerInvariant().EnumerateRunes()) if (IsWord(r)) b.Append(r.ToString());
        return b.ToString();
    }

    /// <summary>Lower case words with at least <paramref name="min"/> characters.</summary>
    public static HashSet<string> Words(string s, int min)
    {
        var res = new HashSet<string>();
        var b = new StringBuilder(); int n = 0;
        foreach (Rune r in (s + " ").ToLowerInvariant().EnumerateRunes())
        {
            if (IsWord(r)) { b.Append(r.ToString()); n++; continue; }
            if (n >= min) res.Add(b.ToString());
            b.Clear(); n = 0;
        }
        return res;
    }

    /// <summary>First element with the largest key (max() and most_common(1) keep the first one on ties).</summary>
    public static int CompareLists(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        for (int i = 0; i < Math.Min(a.Count, b.Count); i++) { int c = string.CompareOrdinal(a[i], b[i]); if (c != 0) return c; }
        return a.Count.CompareTo(b.Count);
    }
}

/// <summary>collections.Counter: keeps the order of first insertion, ties in MostCommon stay in that order.</summary>
internal sealed class Counter<T> where T : notnull
{
    private readonly Dictionary<T, double> _d = [];
    private readonly List<T> _order = [];

    public Counter() { }
    public Counter(IEnumerable<T> xs) { foreach (T x in xs) Add(x); }

    public double this[T k] => _d.GetValueOrDefault(k);
    public int Count => _order.Count;
    public IReadOnlyList<T> Keys => _order;
    public IEnumerable<double> Values => _order.Select(k => _d[k]);
    public IEnumerable<(T Key, double N)> Items => _order.Select(k => (k, _d[k]));

    public void Add(T k, double n = 1)
    {
        if (_d.TryGetValue(k, out double v)) _d[k] = v + n;
        else { _d[k] = n; _order.Add(k); }
    }

    public List<(T Key, double N)> MostCommon() => Items.OrderByDescending(x => x.N).ToList();
}

/// <summary>defaultdict(list) with insertion order.</summary>
internal sealed class Groups<TK, TV> where TK : notnull
{
    private readonly Dictionary<TK, List<TV>> _d = [];
    private readonly List<TK> _order = [];
    private static readonly List<TV> Empty = [];

    public Groups() { }
    public Groups(IEnumerable<TV> xs, Func<TV, TK> key) { foreach (TV x in xs) Add(key(x), x); }

    public List<TV> this[TK k] => _d.TryGetValue(k, out var l) ? l : Empty;
    public IReadOnlyList<TK> Keys => _order;
    public IEnumerable<(TK Key, List<TV> List)> Items => _order.Select(k => (k, _d[k]));
    public bool Has(TK k) => _d.ContainsKey(k);

    public void Add(TK k, TV v)
    {
        if (!_d.TryGetValue(k, out var l)) { _d[k] = l = []; _order.Add(k); }
        l.Add(v);
    }
}
