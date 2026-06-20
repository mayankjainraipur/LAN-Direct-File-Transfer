using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using LanDrop.Models;

namespace LanDrop.Ui;

/// <summary>Human-readable byte sizes, e.g. 1536 -> "1.5 KB".</summary>
public static class ByteFormatter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB" };

    public static string Format(double bytes)
    {
        if (bytes < 0) bytes = 0;
        int unit = 0;
        while (bytes >= 1024 && unit < Units.Length - 1) { bytes /= 1024; unit++; }
        return unit == 0 ? $"{bytes:0} {Units[unit]}" : $"{bytes:0.0} {Units[unit]}";
    }
}

/// <summary>long/double byte count -> "1.5 GB".</summary>
public sealed class ByteSizeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is null ? "" : ByteFormatter.Format(System.Convert.ToDouble(value));

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bytes/second -> "102 MB/s" (blank when idle).</summary>
public sealed class SpeedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        double bps = value is null ? 0 : System.Convert.ToDouble(value);
        return bps < 1 ? "" : $"{ByteFormatter.Format(bps)}/s";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>TimeSpan -> "45 s" / "2 m 05 s" (blank when zero).</summary>
public sealed class EtaConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not TimeSpan ts || ts <= TimeSpan.Zero) return "";
        if (ts.TotalHours >= 1) return $"{(int)ts.TotalHours} h {ts.Minutes:00} m";
        if (ts.TotalMinutes >= 1) return $"{ts.Minutes} m {ts.Seconds:00} s";
        return $"{Math.Max(1, ts.Seconds)} s";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>bool -> one of two brushes. ConverterParameter "true|false" names two palette keys.</summary>
public sealed class BoolToBrushConverter : IValueConverter
{
    public Brush TrueBrush { get; set; } = Brushes.SeaGreen;
    public Brush FalseBrush { get; set; } = Brushes.IndianRed;

    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? TrueBrush : FalseBrush;

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>TransferStatus -> status text colour.</summary>
public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is TransferStatus s
            ? s switch
            {
                TransferStatus.Completed => new SolidColorBrush(Color.FromRgb(0x1E, 0x7E, 0x34)),
                TransferStatus.Failed => new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B)),
                TransferStatus.Rejected => new SolidColorBrush(Color.FromRgb(0xC0, 0x39, 0x2B)),
                TransferStatus.Cancelled => new SolidColorBrush(Color.FromRgb(0x88, 0x88, 0x88)),
                TransferStatus.Sending or TransferStatus.Receiving => new SolidColorBrush(Color.FromRgb(0x1B, 0x6E, 0xC2)),
                _ => new SolidColorBrush(Color.FromRgb(0x66, 0x66, 0x66))
            }
            : Brushes.Gray;

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>true -> Collapsed, false -> Visible (inverse of the built-in converter).</summary>
public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
