// V8's Array.prototype.sort, comparator call for comparator call (so comparators with side effects — an RNG roll,
// a counter — behave exactly like JS). Two generations of V8 are implemented:
//  * Classic (V8 14.x, Node 25): < 8 elements binary insertion sort, else TimSort with the classic minrun and the
//    "run invariant" merge-collapse rules.
//  * Powersort (Chrome ≥ ~150): ≤ 15 elements binary insertion sort, CPython-3.14 minrun spreading, powersort merges.
// JsSort.Mode picks one; the default is Classic (what Node 25 runs). The galloping merge is shared.
// Ported from src/Examples/Netherreign/Core/JsSort.cs (powersort, verified against Chrome) + V8 third_party array-sort.tq.
namespace BdvEngine.Js;

public static partial class JsSort
{
    private const int MinGallopWins = 7;

    private sealed class State<T>
    {
        public required T[] A;
        public required Func<T, T, double> Cmp;
        public int MinGallop = MinGallopWins;
        public readonly List<(int Base, int Len, int Power)> Runs = [];
        public int Calls;
        public double Compare(T x, T y)
        {
            Calls++;
            double v = Cmp(x, y);
            return double.IsNaN(v) ? 0 : v;
        }
    }

    /// <summary>[malleus-kernel] Chrome's variant regardless of <see cref="Mode"/> (see <see cref="BdvEngine.ChromeSort"/>).</summary>
    public static int SortChrome<T>(T[] arr, int n, System.Func<T, T, double> cmp) => SortPowersort(arr, n, cmp);

    private static int SortPowersort<T>(T[] arr, int length, Func<T, T, double> cmp)
    {
        if (length < 2)
            return 0;
        var s = new State<T> { A = arr, Cmp = cmp };
        if (length <= 15)
        {
            BinaryInsertionSort(s, 0, 0, length);
            return s.Calls;
        }
        int mrE = 0;
        while ((length >> mrE) >= 64)
            ++mrE;
        int mrMask = (1 << mrE) - 1, mrCur = 0;
        int remaining = length, low = 0;
        while (remaining != 0)
        {
            int cur = CountAndMakeRun(s, low, low + remaining);
            mrCur += length;
            int minRun = mrCur >> mrE;
            mrCur &= mrMask;
            if (cur < minRun)
            {
                int forced = remaining <= minRun ? remaining : minRun;
                BinaryInsertionSort(s, low, low + cur, low + forced);
                cur = forced;
            }
            // powersort: merge pending runs whose power exceeds the power of the boundary to the new run
            if (s.Runs.Count > 0)
            {
                var top = s.Runs[^1];
                int power = PowerLoop(top.Base, top.Len, cur, length);
                while (s.Runs.Count > 1 && s.Runs[^2].Power > power)
                    MergeAt(s, s.Runs.Count - 2);
                var t2 = s.Runs[^1];
                s.Runs[^1] = (t2.Base, t2.Len, power);
            }
            s.Runs.Add((low, cur, 0));
            low += cur;
            remaining -= cur;
        }
        MergeForceCollapse(s);
        return s.Calls;
    }

    private static int PowerLoop(int s1, int n1, int n2, int n)
    {
        int result = 0;
        long a = 2L * s1 + n1, b = a + n1 + n2;
        while (true)
        {
            ++result;
            if (a >= n)
            {
                a -= n;
                b -= n;
            }
            else if (b >= n)
                break;
            a <<= 1;
            b <<= 1;
        }
        return result;
    }

    private static int CountAndMakeRun<T>(State<T> s, int lowArg, int high)
    {
        var a = s.A;
        int low = lowArg + 1;
        if (low == high)
            return 1;
        int runLength = 2;
        T elementLow = a[low], elementLowPre = a[low - 1];
        double order = s.Compare(elementLow, elementLowPre);
        bool isDescending = order < 0;
        T previous = elementLow;
        for (int idx = low + 1; idx < high; ++idx)
        {
            T current = a[idx];
            order = s.Compare(current, previous);
            if (isDescending)
            {
                if (order >= 0)
                    break;
            }
            else
            {
                if (order < 0)
                    break;
            }
            previous = current;
            ++runLength;
        }
        if (isDescending)
            Array.Reverse(a, lowArg, runLength);
        return runLength;
    }

    private static void BinaryInsertionSort<T>(State<T> s, int low, int startArg, int high)
    {
        var a = s.A;
        int start = low == startArg ? startArg + 1 : startArg;
        for (; start < high; ++start)
        {
            int left = low, right = start;
            T pivot = a[start];
            while (left < right)
            {
                int mid = left + ((right - left) >> 1);
                double order = s.Compare(pivot, a[mid]);
                if (order < 0)
                    right = mid;
                else
                    left = mid + 1;
            }
            for (int p = start; p > left; --p)
                a[p] = a[p - 1];
            a[left] = pivot;
        }
    }

    private static void MergeForceCollapse<T>(State<T> s)
    {
        while (s.Runs.Count > 1)
        {
            int n = s.Runs.Count - 2;
            if (n > 0 && s.Runs[n - 1].Len < s.Runs[n + 1].Len)
                --n;
            MergeAt(s, n);
        }
    }

    private static void MergeAt<T>(State<T> s, int i)
    {
        int stackSize = s.Runs.Count;
        var a = s.A;
        int baseA = s.Runs[i].Base, lengthA = s.Runs[i].Len;
        int baseB = s.Runs[i + 1].Base, lengthB = s.Runs[i + 1].Len;
        s.Runs[i] = (baseA, lengthA + lengthB, s.Runs[i].Power);
        if (i == stackSize - 3)
            s.Runs[i + 1] = s.Runs[i + 2];
        s.Runs.RemoveAt(stackSize - 1);

        T keyRight = a[baseB];
        int k = GallopRight(s, a, keyRight, baseA, lengthA, 0);
        baseA += k;
        lengthA -= k;
        if (lengthA == 0)
            return;
        T keyLeft = a[baseA + lengthA - 1];
        lengthB = GallopLeft(s, a, keyLeft, baseB, lengthB, lengthB - 1);
        if (lengthB == 0)
            return;
        if (lengthA <= lengthB)
            MergeLow(s, baseA, lengthA, baseB, lengthB);
        else
            MergeHigh(s, baseA, lengthA, baseB, lengthB);
    }

    private static int GallopLeft<T>(State<T> s, T[] array, T key, int baseI, int length, int hint)
    {
        int lastOfs = 0, offset = 1;
        double order = s.Compare(array[baseI + hint], key);
        if (order < 0)
        {
            int maxOfs = length - hint;
            while (offset < maxOfs)
            {
                order = s.Compare(array[baseI + hint + offset], key);
                if (order >= 0)
                    break;
                lastOfs = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                    offset = maxOfs;
            }
            if (offset > maxOfs)
                offset = maxOfs;
            lastOfs += hint;
            offset += hint;
        }
        else
        {
            int maxOfs = hint + 1;
            while (offset < maxOfs)
            {
                order = s.Compare(array[baseI + hint - offset], key);
                if (order < 0)
                    break;
                lastOfs = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                    offset = maxOfs;
            }
            if (offset > maxOfs)
                offset = maxOfs;
            int tmp = lastOfs;
            lastOfs = hint - offset;
            offset = hint - tmp;
        }
        lastOfs++;
        while (lastOfs < offset)
        {
            int m = lastOfs + ((offset - lastOfs) >> 1);
            order = s.Compare(array[baseI + m], key);
            if (order < 0)
                lastOfs = m + 1;
            else
                offset = m;
        }
        return offset;
    }

    private static int GallopRight<T>(State<T> s, T[] array, T key, int baseI, int length, int hint)
    {
        int lastOfs = 0, offset = 1;
        double order = s.Compare(key, array[baseI + hint]);
        if (order < 0)
        {
            int maxOfs = hint + 1;
            while (offset < maxOfs)
            {
                order = s.Compare(key, array[baseI + hint - offset]);
                if (order >= 0)
                    break;
                lastOfs = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                    offset = maxOfs;
            }
            if (offset > maxOfs)
                offset = maxOfs;
            int tmp = lastOfs;
            lastOfs = hint - offset;
            offset = hint - tmp;
        }
        else
        {
            int maxOfs = length - hint;
            while (offset < maxOfs)
            {
                order = s.Compare(key, array[baseI + hint + offset]);
                if (order < 0)
                    break;
                lastOfs = offset;
                offset = (offset << 1) + 1;
                if (offset <= 0)
                    offset = maxOfs;
            }
            if (offset > maxOfs)
                offset = maxOfs;
            lastOfs += hint;
            offset += hint;
        }
        lastOfs++;
        while (lastOfs < offset)
        {
            int m = lastOfs + ((offset - lastOfs) >> 1);
            order = s.Compare(key, array[baseI + m]);
            if (order < 0)
                offset = m;
            else
                lastOfs = m + 1;
        }
        return offset;
    }

    private static void MergeLow<T>(State<T> s, int baseA, int lengthA, int baseB, int lengthB)
    {
        var w = s.A;
        var temp = new T[lengthA];
        Array.Copy(w, baseA, temp, 0, lengthA);
        int dest = baseA, cursorTemp = 0, cursorB = baseB;
        w[dest++] = w[cursorB++];
        if (--lengthB == 0)
            goto Succeed;
        if (lengthA == 1)
            goto CopyB;
        int minGallop = s.MinGallop;
        while (true)
        {
            int winsA = 0, winsB = 0;
            while (true)
            {
                double order = s.Compare(w[cursorB], temp[cursorTemp]);
                if (order < 0)
                {
                    w[dest++] = w[cursorB++];
                    ++winsB;
                    --lengthB;
                    winsA = 0;
                    if (lengthB == 0)
                        goto Succeed;
                    if (winsB >= minGallop)
                        break;
                }
                else
                {
                    w[dest++] = temp[cursorTemp++];
                    ++winsA;
                    --lengthA;
                    winsB = 0;
                    if (lengthA == 1)
                        goto CopyB;
                    if (winsA >= minGallop)
                        break;
                }
            }
            ++minGallop;
            bool first = true;
            while (winsA >= MinGallopWins || winsB >= MinGallopWins || first)
            {
                first = false;
                minGallop = Math.Max(1, minGallop - 1);
                s.MinGallop = minGallop;
                winsA = GallopRight(s, temp, w[cursorB], cursorTemp, lengthA, 0);
                if (winsA > 0)
                {
                    Array.Copy(temp, cursorTemp, w, dest, winsA);
                    dest += winsA;
                    cursorTemp += winsA;
                    lengthA -= winsA;
                    if (lengthA == 1)
                        goto CopyB;
                    if (lengthA == 0)
                        goto Succeed;
                }
                w[dest++] = w[cursorB++];
                if (--lengthB == 0)
                    goto Succeed;
                winsB = GallopLeft(s, w, temp[cursorTemp], cursorB, lengthB, 0);
                if (winsB > 0)
                {
                    Array.Copy(w, cursorB, w, dest, winsB);
                    dest += winsB;
                    cursorB += winsB;
                    lengthB -= winsB;
                    if (lengthB == 0)
                        goto Succeed;
                }
                w[dest++] = temp[cursorTemp++];
                if (--lengthA == 1)
                    goto CopyB;
            }
            ++minGallop;
            s.MinGallop = minGallop;
        }
    Succeed:
        if (lengthA > 0)
            Array.Copy(temp, cursorTemp, w, dest, lengthA);
        return;
    CopyB:
        Array.Copy(w, cursorB, w, dest, lengthB);
        w[dest + lengthB] = temp[cursorTemp];
    }

    private static void MergeHigh<T>(State<T> s, int baseA, int lengthA, int baseB, int lengthB)
    {
        var w = s.A;
        var temp = new T[lengthB];
        Array.Copy(w, baseB, temp, 0, lengthB);
        int dest = baseB + lengthB - 1, cursorTemp = lengthB - 1, cursorA = baseA + lengthA - 1;
        w[dest--] = w[cursorA--];
        if (--lengthA == 0)
            goto Succeed;
        if (lengthB == 1)
            goto CopyA;
        int minGallop = s.MinGallop;
        while (true)
        {
            int winsA = 0, winsB = 0;
            while (true)
            {
                double order = s.Compare(temp[cursorTemp], w[cursorA]);
                if (order < 0)
                {
                    w[dest--] = w[cursorA--];
                    ++winsA;
                    --lengthA;
                    winsB = 0;
                    if (lengthA == 0)
                        goto Succeed;
                    if (winsA >= minGallop)
                        break;
                }
                else
                {
                    w[dest--] = temp[cursorTemp--];
                    ++winsB;
                    --lengthB;
                    winsA = 0;
                    if (lengthB == 1)
                        goto CopyA;
                    if (winsB >= minGallop)
                        break;
                }
            }
            ++minGallop;
            bool first = true;
            while (winsA >= MinGallopWins || winsB >= MinGallopWins || first)
            {
                first = false;
                minGallop = Math.Max(1, minGallop - 1);
                s.MinGallop = minGallop;
                int k = GallopRight(s, w, temp[cursorTemp], baseA, lengthA, lengthA - 1);
                winsA = lengthA - k;
                if (winsA > 0)
                {
                    dest -= winsA;
                    cursorA -= winsA;
                    Array.Copy(w, cursorA + 1, w, dest + 1, winsA);
                    lengthA -= winsA;
                    if (lengthA == 0)
                        goto Succeed;
                }
                w[dest--] = temp[cursorTemp--];
                if (--lengthB == 1)
                    goto CopyA;
                k = GallopLeft(s, temp, w[cursorA], 0, lengthB, lengthB - 1);
                winsB = lengthB - k;
                if (winsB > 0)
                {
                    dest -= winsB;
                    cursorTemp -= winsB;
                    Array.Copy(temp, cursorTemp + 1, w, dest + 1, winsB);
                    lengthB -= winsB;
                    if (lengthB == 1)
                        goto CopyA;
                    if (lengthB == 0)
                        goto Succeed;
                }
                w[dest--] = w[cursorA--];
                if (--lengthA == 0)
                    goto Succeed;
            }
            ++minGallop;
            s.MinGallop = minGallop;
        }
    Succeed:
        if (lengthB > 0)
            Array.Copy(temp, 0, w, dest - (lengthB - 1), lengthB);
        return;
    CopyA:
        dest -= lengthA;
        cursorA -= lengthA;
        Array.Copy(w, cursorA + 1, w, dest + 1, lengthA);
        w[dest] = temp[cursorTemp];
    }
}
