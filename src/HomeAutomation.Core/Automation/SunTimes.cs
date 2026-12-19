namespace HomeAutomation.Core.Automation;

/// <summary>Sunrise and sunset times (the classic almanac algorithm; accurate to about a minute outside polar regions).</summary>
public static class SunTimes
{
    private const double Zenith = 90.833; // official sunrise/sunset: centre of the sun 50' below the horizon

    /// <summary>
    /// UTC time of sunrise or sunset for <paramref name="date"/> at the given position, or null when the sun does not
    /// rise or set that day (polar day or night).
    /// </summary>
    public static DateTimeOffset? Compute(DateOnly date, double latitude, double longitude, bool sunrise)
    {
        var lngHour = longitude / 15;
        var t = date.DayOfYear + ((sunrise ? 6 : 18) - lngHour) / 24;
        var m = 0.9856 * t - 3.289;
        var l = Normalize(m + 1.916 * Sin(m) + 0.020 * Sin(2 * m) + 282.634, 360);
        var ra = Normalize(Deg(Math.Atan(0.91764 * Tan(l))), 360);
        ra += Math.Floor(l / 90) * 90 - Math.Floor(ra / 90) * 90; // same quadrant as L
        ra /= 15;
        var sinDec = 0.39782 * Sin(l);
        var cosDec = Math.Cos(Math.Asin(sinDec));
        var cosH = (Cos(Zenith) - sinDec * Sin(latitude)) / (cosDec * Cos(latitude));
        if (cosH is > 1 or < -1 || double.IsNaN(cosH)) return null;
        var h = (sunrise ? 360 - Deg(Math.Acos(cosH)) : Deg(Math.Acos(cosH))) / 15;
        var localMean = h + ra - 0.06571 * t - 6.622;
        var ut = Normalize(localMean - lngHour, 24);
        return new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddHours(ut);
    }

    private static double Rad(double deg) => deg * Math.PI / 180;
    private static double Deg(double rad) => rad * 180 / Math.PI;
    private static double Sin(double deg) => Math.Sin(Rad(deg));
    private static double Cos(double deg) => Math.Cos(Rad(deg));
    private static double Tan(double deg) => Math.Tan(Rad(deg));
    private static double Normalize(double v, double range) => ((v % range) + range) % range;
}
