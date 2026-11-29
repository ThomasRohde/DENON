namespace Denon.App.Core.Services;

/// <summary>
/// Sunrise and sunset for a place, computed here with no web call (the "Almanac for Computers" method, zenith
/// 90.833°: the top of the sun at the horizon, with refraction). Good to a minute or two away from the poles.
/// </summary>
public static class SunTimes
{
    private const double Zenith = 90.833;

    /// <summary>
    /// Sunrise and sunset in UTC on the calendar <paramref name="date"/> at the place. A null time: the sun does not
    /// rise (polar night) or does not set (midnight sun) that day.
    /// </summary>
    public static (DateTimeOffset? Sunrise, DateTimeOffset? Sunset) For(DateOnly date, double latitude, double longitude) =>
        (Compute(date, latitude, longitude, rising: true), Compute(date, latitude, longitude, rising: false));

    /// <summary>True when the latitude (−90 to 90) and longitude (−180 to 180) can be used.</summary>
    public static bool IsValidLocation(double? latitude, double? longitude) =>
        latitude is >= -90 and <= 90 && longitude is >= -180 and <= 180 &&
        double.IsFinite(latitude.Value) && double.IsFinite(longitude.Value);

    private static DateTimeOffset? Compute(DateOnly date, double latitude, double longitude, bool rising)
    {
        var dayOfYear = date.DayOfYear;
        var lngHour = longitude / 15;
        var approx = dayOfYear + (((rising ? 6 : 18) - lngHour) / 24);

        var meanAnomaly = (0.9856 * approx) - 3.289;
        var trueLongitude = Normalize(meanAnomaly + (1.916 * Sin(meanAnomaly)) + (0.020 * Sin(2 * meanAnomaly)) + 282.634, 360);

        var rightAscension = Normalize(Atan(0.91764 * Tan(trueLongitude)), 360);
        rightAscension += (Math.Floor(trueLongitude / 90) * 90) - (Math.Floor(rightAscension / 90) * 90);
        rightAscension /= 15;

        var sinDeclination = 0.39782 * Sin(trueLongitude);
        var cosDeclination = Math.Cos(Math.Asin(sinDeclination));
        var cosHour = (Cos(Zenith) - (sinDeclination * Sin(latitude))) / (cosDeclination * Cos(latitude));
        if (cosHour is > 1 or < -1 || double.IsNaN(cosHour))
        {
            return null; // > 1: the sun stays below the horizon all day; < -1: above it all day.
        }

        var hourAngle = (rising ? 360 - Acos(cosHour) : Acos(cosHour)) / 15;
        var localMean = hourAngle + rightAscension - (0.06571 * approx) - 6.622;
        var utcHours = Normalize(localMean - lngHour, 24);

        // The UTC hour belongs to the UTC day nearest the rough guess (06:00 or 18:00 local mean time): east of
        // about 90° a sunrise falls on the UTC day before.
        var guess = (rising ? 6 : 18) - lngHour;
        var dayShift = Math.Round((guess - utcHours) / 24);
        var midnight = new DateTimeOffset(date.Year, date.Month, date.Day, 0, 0, 0, TimeSpan.Zero);
        return midnight.AddHours(utcHours + (24 * dayShift));
    }

    private static double Normalize(double value, double range)
    {
        var result = value % range;
        return result < 0 ? result + range : result;
    }

    private static double Sin(double degrees) => Math.Sin(degrees * Math.PI / 180);

    private static double Cos(double degrees) => Math.Cos(degrees * Math.PI / 180);

    private static double Tan(double degrees) => Math.Tan(degrees * Math.PI / 180);

    private static double Atan(double value) => Math.Atan(value) * 180 / Math.PI;

    private static double Acos(double value) => Math.Acos(value) * 180 / Math.PI;
}
