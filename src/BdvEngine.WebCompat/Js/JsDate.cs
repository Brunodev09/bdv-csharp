using System.Diagnostics;

namespace BdvEngine.Js;

/// <summary>
/// JS <c>Date</c> (UTC-only subset: <c>Date.now()</c>, <c>new Date()</c>, <c>new Date(ms)</c>, <c>getTime</c>, the
/// <c>getUTC*</c> getters, <c>toISOString</c>) and <c>performance.now()</c>. Wall-clock values differ between runs by
/// nature; <see cref="Clock"/> can be replaced for deterministic replays.
/// </summary>
public sealed class JsDate : IJsObject, IJsToString
{
    /// <summary>Milliseconds since the epoch "now" (replaceable).</summary>
    public static Func<double> Clock = () => Math.Floor((DateTime.UtcNow - DateTime.UnixEpoch).TotalMilliseconds);
    private static readonly Stopwatch _sw = Stopwatch.StartNew();
    /// <summary><c>performance.now()</c> source (replaceable).</summary>
    public static Func<double> PerfClock = () => _sw.Elapsed.TotalMilliseconds;

    public static double now() => Clock();
    public static double performanceNow() => PerfClock();

    private double _t;
    public JsDate() => _t = Clock();
    public JsDate(double ms) => _t = TimeClip(ms);
    public JsDate(double year, double month, double day = 1, double h = 0, double m = 0, double s = 0, double ms = 0)
        => _t = TimeClip(UTC(year, month, day, h, m, s, ms));

    private static double TimeClip(double t) => double.IsFinite(t) && Math.Abs(t) <= 8.64e15 ? Math.Truncate(t) + 0 : double.NaN;
    public static double UTC(double year, double month, double day = 1, double h = 0, double m = 0, double s = 0, double ms = 0)
    {
        if (!double.IsFinite(year + month + day + h + m + s + ms))
            return double.NaN;
        double y = Math.Truncate(year);
        if (y >= 0 && y <= 99)
            y += 1900;
        double mm = Math.Truncate(month);
        double ym = y + Math.Floor(mm / 12), mn = ((mm % 12) + 12) % 12;
        var dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        try
        {
            dt = new DateTime((int)ym, (int)mn + 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }
        catch { return double.NaN; }
        double days = (dt - DateTime.UnixEpoch).TotalDays + Math.Truncate(day) - 1;
        return days * 86400000 + Math.Truncate(h) * 3600000 + Math.Truncate(m) * 60000 + Math.Truncate(s) * 1000 + Math.Truncate(ms);
    }

    /// <summary>MakeDate(MakeDay(y, m, d), MakeTime(h, mi, s, ms)) — no 0..99 → 19xx rule (the setters' path).</summary>
    private static double Make(double year, double month, double day, double h, double m, double s, double ms)
    {
        if (!double.IsFinite(year + month + day + h + m + s + ms))
            return double.NaN;
        double y = Math.Truncate(year), mm = Math.Truncate(month);
        double ym = y + Math.Floor(mm / 12), mn = ((mm % 12) + 12) % 12;
        DateTime dt;
        try
        {
            dt = new DateTime((int)ym, (int)mn + 1, 1, 0, 0, 0, DateTimeKind.Utc);
        }
        catch { return double.NaN; }
        double days = (dt - DateTime.UnixEpoch).TotalDays + Math.Truncate(day) - 1;
        return days * 86400000 + Math.Truncate(h) * 3600000 + Math.Truncate(m) * 60000 + Math.Truncate(s) * 1000 + Math.Truncate(ms);
    }
    /// <summary>The Date setters (local time = UTC here): the given fields replace the current ones (NaN date: only
    /// setFullYear starts from +0, like JS).</summary>
    private double SetFields(double? y, double? mo, double? d, double? h, double? mi, double? s, double? ms, bool fromYear = false)
    {
        double t = _t;
        if (double.IsNaN(t))
        {
            if (!fromYear)
                return double.NaN;
            t = 0;
        }
        var dt = DateTime.UnixEpoch.AddMilliseconds(t);
        return _t = TimeClip(Make(y ?? dt.Year, mo ?? dt.Month - 1, d ?? dt.Day, h ?? dt.Hour, mi ?? dt.Minute, s ?? dt.Second, ms ?? dt.Millisecond));
    }
    public double setFullYear(double y, double? m = null, double? d = null) => SetFields(y, m, d, null, null, null, null, true);
    public double setMonth(double m, double? d = null) => SetFields(null, m, d, null, null, null, null);
    public double setDate(double d) => SetFields(null, null, d, null, null, null, null);
    public double setHours(double h, double? m = null, double? s = null, double? ms = null) => SetFields(null, null, null, h, m, s, ms);
    public double setMinutes(double m, double? s = null, double? ms = null) => SetFields(null, null, null, null, m, s, ms);
    public double setSeconds(double s, double? ms = null) => SetFields(null, null, null, null, null, s, ms);
    public double setMilliseconds(double ms) => SetFields(null, null, null, null, null, null, ms);
    public double setUTCFullYear(double y, double? m = null, double? d = null) => setFullYear(y, m, d);
    public double setUTCMonth(double m, double? d = null) => setMonth(m, d);
    public double setUTCDate(double d) => setDate(d);
    public double setUTCHours(double h, double? m = null, double? s = null, double? ms = null) => setHours(h, m, s, ms);
    public double setUTCMinutes(double m, double? s = null, double? ms = null) => setMinutes(m, s, ms);
    public double setUTCSeconds(double s, double? ms = null) => setSeconds(s, ms);
    public double setUTCMilliseconds(double ms) => setMilliseconds(ms);

    public double getTime() => _t;
    public double valueOf() => _t;
    public double setTime(double t) => _t = TimeClip(t);
    private DateTime Dt => DateTime.UnixEpoch.AddMilliseconds(_t);
    public double getUTCFullYear() => double.IsNaN(_t) ? double.NaN : Dt.Year;
    public double getUTCMonth() => double.IsNaN(_t) ? double.NaN : Dt.Month - 1;
    public double getUTCDate() => double.IsNaN(_t) ? double.NaN : Dt.Day;
    public double getUTCDay() => double.IsNaN(_t) ? double.NaN : (int)Dt.DayOfWeek;
    public double getUTCHours() => double.IsNaN(_t) ? double.NaN : Dt.Hour;
    public double getUTCMinutes() => double.IsNaN(_t) ? double.NaN : Dt.Minute;
    public double getUTCSeconds() => double.IsNaN(_t) ? double.NaN : Dt.Second;
    public double getUTCMilliseconds() => double.IsNaN(_t) ? double.NaN : Dt.Millisecond;
    // local time = UTC in tsnet (no time zones)
    public double getFullYear() => getUTCFullYear();
    public double getMonth() => getUTCMonth();
    public double getDate() => getUTCDate();
    public double getDay() => getUTCDay();
    public double getHours() => getUTCHours();
    public double getMinutes() => getUTCMinutes();
    public double getSeconds() => getUTCSeconds();
    public double getMilliseconds() => getUTCMilliseconds();
    public double getTimezoneOffset() => 0;

    public string toISOString()
    {
        if (double.IsNaN(_t))
            throw new JsError.RangeError("Invalid time value");
        return Dt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }
    public string toJSON() => toISOString();
    /// <summary>en-US formats (Chrome's default locale), in UTC like the rest of this Date.</summary>
    public string toLocaleDateString() => double.IsNaN(_t) ? "Invalid Date" : Dt.ToString("M/d/yyyy", System.Globalization.CultureInfo.InvariantCulture);
    /// <summary><c>toLocaleDateString(locales, { weekday, day, month, year })</c>: the date-only Intl formats of en-US and
    /// en-GB as Chrome's ICU writes them (other locales format as en-US; time zone UTC like the rest of this Date).</summary>
    public string toLocaleDateString(object? locales, object? options = null)
    {
        if (double.IsNaN(_t))
            return "Invalid Date";
        var loc = locales is string ls ? ls : locales is System.Collections.IEnumerable le && locales is not string ? le.Cast<object?>().FirstOrDefault() as string : null;
        bool gb = loc != null && loc.StartsWith("en-GB", StringComparison.OrdinalIgnoreCase);
        string? Opt(string k) => options == null ? null : JsDyn.Get(options, k) as string;
        string? wd = Opt("weekday"), d = Opt("day"), m = Opt("month"), y = Opt("year");
        if (wd == null && d == null && m == null && y == null)
            d = m = y = "numeric";
        var dt = Dt;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string? W = wd == null ? null : wd == "long" ? dt.ToString("dddd", inv) : wd == "narrow" ? dt.ToString("dddd", inv)[..1] : dt.ToString("ddd", inv);
        string? Y = y == null ? null : y == "2-digit" ? (dt.Year % 100).ToString("00", inv) : dt.Year.ToString(inv);
        bool textMonth = m is "short" or "long" or "narrow";
        if (m != null && !textMonth)
        {
            // numeric: en-US M/D/Y, en-GB DD/MM/Y (two-digit day and month)
            string Mn = gb || m == "2-digit" ? dt.Month.ToString("00", inv) : dt.Month.ToString(inv);
            string? Dn = d == null ? null : gb || d == "2-digit" ? dt.Day.ToString("00", inv) : dt.Day.ToString(inv);
            var parts = gb ? new[] { Dn, Mn, Y } : new[] { Mn, Dn, Y };
            var num = string.Join("/", parts.Where(p => p != null));
            return W != null ? W + ", " + num : num;
        }
        string? M = m == null ? null : m == "long" ? dt.ToString("MMMM", inv) : m == "narrow" ? dt.ToString("MMMM", inv)[..1] : dt.ToString("MMM", inv);
        string? D = d == null ? null : d == "2-digit" ? dt.Day.ToString("00", inv) : dt.Day.ToString(inv);
        string body;
        if (gb)
            body = string.Join(" ", new[] { D, M, Y }.Where(p => p != null));
        else
        {
            body = M == null ? string.Join(" ", new[] { D, Y }.Where(p => p != null)) : M + (D != null ? " " + D : "") + (Y != null ? (D != null ? ", " : " ") + Y : "");
        }
        if (W == null)
            return body;
        if (body.Length == 0)
            return W;
        return W + (gb && Y == null ? " " : ", ") + body;
    }
    public string toLocaleTimeString() => double.IsNaN(_t) ? "Invalid Date" : Dt.ToString("h:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture);
    /// <summary><c>toLocaleTimeString(locales, { hour, minute, second, hour12 })</c>: en-US (12-hour, "09:05 PM" for
    /// 2-digit hours) and en-GB (24-hour) as Chrome writes them; UTC like the rest of this Date.</summary>
    public string toLocaleTimeString(object? locales, object? options = null)
    {
        if (double.IsNaN(_t))
            return "Invalid Date";
        var loc = locales is string ls ? ls : locales is System.Collections.IEnumerable le && locales is not string ? le.Cast<object?>().FirstOrDefault() as string : null;
        bool gb = loc != null && loc.StartsWith("en-GB", StringComparison.OrdinalIgnoreCase);
        string? Opt(string k) => options == null ? null : JsDyn.Get(options, k) as string;
        string? h = Opt("hour"), mi = Opt("minute"), se = Opt("second");
        if (h == null && mi == null && se == null)
        {
            h = "numeric";
            mi = "2-digit";
            se = "2-digit";
        }
        bool h12 = options != null && JsDyn.Get(options, "hour12") is bool b12 ? b12 : !gb;
        var dt = Dt;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        int hh = h12 ? (dt.Hour % 12 == 0 ? 12 : dt.Hour % 12) : dt.Hour;
        var parts = new List<string>();
        if (h != null)
            parts.Add(h == "2-digit" || (!h12 && mi != null) ? hh.ToString("00", inv) : hh.ToString(inv));
        if (mi != null)
            parts.Add(h != null || mi == "2-digit" ? dt.Minute.ToString("00", inv) : dt.Minute.ToString(inv));
        if (se != null)
            parts.Add(h != null || mi != null || se == "2-digit" ? dt.Second.ToString("00", inv) : dt.Second.ToString(inv));
        var body = string.Join(":", parts);
        return h12 && h != null ? body + (dt.Hour < 12 ? " AM" : " PM") : body;
    }
    /// <summary>"Sun Oct 19 2026" (UTC like the rest of this Date).</summary>
    public string toDateString() => double.IsNaN(_t) ? "Invalid Date" : Dt.ToString("ddd MMM dd yyyy", System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>"21:05:03 GMT+0000 (Coordinated Universal Time)".</summary>
    public string toTimeString() => double.IsNaN(_t) ? "Invalid Date" : Dt.ToString("HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", System.Globalization.CultureInfo.InvariantCulture);
    public string toLocaleString() => double.IsNaN(_t) ? "Invalid Date" : Dt.ToString("M/d/yyyy, h:mm:ss tt", System.Globalization.CultureInfo.InvariantCulture);
    public string toString() => double.IsNaN(_t) ? "Invalid Date" : Dt.ToString("ddd MMM dd yyyy HH:mm:ss 'GMT+0000 (Coordinated Universal Time)'", System.Globalization.CultureInfo.InvariantCulture);
    public override string ToString() => toString();

    string? IJsObject.__className => "Date";
    void IJsObject.__keys(List<string> into)
    {
    }
    bool IJsObject.__tryGet(string key, out object? value)
    {
        value = null;
        return false;
    }
    bool IJsObject.__trySet(string key, object? value) => false;
}
