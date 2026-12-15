namespace BdvEngine.Js;

public static partial class JsSort
{
    public enum Variant
    {
        Classic, Powersort
    }
    /// <summary>Which V8 generation to replicate (Classic = Node ≤ 25 / V8 ≤ 14).</summary>
    public static Variant Mode = Variant.Classic;

    /// <summary>Sort <c>arr[0..n)</c> in place exactly like V8's <c>Array.prototype.sort(cmp)</c>; returns the
    /// number of comparator calls. A comparator returning NaN counts as 0 (equal).</summary>
    public static int Sort<T>(T[] arr, int n, Func<T, T, double> cmp)
    {
        if (n < 2)
            return 0;
        return Mode == Variant.Classic ? SortClassic(arr, n, cmp) : SortPowersort(arr, n, cmp);
    }

    private static int SortClassic<T>(T[] arr, int length, Func<T, T, double> cmp)
    {
        var s = new State<T> { A = arr, Cmp = cmp };
        // Node 25 (V8 14.1): arrays of fewer than 8 elements skip run detection (plain binary insertion sort);
        // verified call-by-call against node for 2..1000 elements with a random comparator.
        if (length < 8)
        {
            BinaryInsertionSort(s, 0, 0, length);
            return s.Calls;
        }
        int remaining = length, low = 0;
        int minRun = ComputeMinRunLength(remaining);
        while (remaining != 0)
        {
            int cur = CountAndMakeRun(s, low, low + remaining);
            if (cur < minRun)
            {
                int forced = Math.Min(minRun, remaining);
                BinaryInsertionSort(s, low, low + cur, low + forced);
                cur = forced;
            }
            s.Runs.Add((low, cur, 0));
            MergeCollapse(s);
            low += cur;
            remaining -= cur;
        }
        MergeForceCollapse(s);
        return s.Calls;
    }

    private static int ComputeMinRunLength(int n)
    {
        int r = 0;
        while (n >= 64)
        {
            r |= n & 1;
            n >>= 1;
        }
        return n + r;
    }

    private static bool RunInvariantEstablished<T>(State<T> s, int n)
    {
        if (n < 2)
            return true;
        return s.Runs[n - 2].Len > s.Runs[n - 1].Len + s.Runs[n].Len;
    }

    private static void MergeCollapse<T>(State<T> s)
    {
        while (s.Runs.Count > 1)
        {
            int n = s.Runs.Count - 2;
            if (!RunInvariantEstablished(s, n + 1) || !RunInvariantEstablished(s, n))
            {
                if (s.Runs[n - 1].Len < s.Runs[n + 1].Len)
                    --n;
                MergeAt(s, n);
            }
            else if (s.Runs[n].Len <= s.Runs[n + 1].Len)
                MergeAt(s, n);
            else
                break;
        }
    }
}
