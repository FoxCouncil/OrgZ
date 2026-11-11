// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

using System.Globalization;
using Avalonia.Data.Converters;

namespace OrgZ.Converters;

/// <summary>
/// A track's length as a list shows it: <c>3:41</c> under an hour, <c>1:05:00</c> from an hour
/// up. A fixed <c>m:ss</c> format cannot do this: its minutes stop at 59, so a 65-minute track
/// read as <c>5:00</c>.
/// </summary>
public sealed class DurationConverter : IValueConverter
{
    public static readonly DurationConverter Instance = new();

    /// <summary>The text for <paramref name="duration"/>. Empty when there is none.</summary>
    public static string Format(TimeSpan? duration)
    {
        if (duration is not TimeSpan value)
        {
            return string.Empty;
        }

        if (value < TimeSpan.Zero)
        {
            value = TimeSpan.Zero;
        }

        var hours = (int)value.TotalHours;

        return hours > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{hours}:{value.Minutes:00}:{value.Seconds:00}")
            : string.Create(CultureInfo.InvariantCulture, $"{value.Minutes}:{value.Seconds:00}");
    }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Format(value as TimeSpan?);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
