using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace FinalDPI.App.Views;

/// <summary>true → Visible, false → Collapsed. Parameter "Invert" flips it.</summary>
public sealed class BoolToVisibility : IValueConverter
{
    public static BoolToVisibility Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var b = value is true;
        if (parameter as string == "Invert") b = !b;
        return b ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Non-empty string → Visible.</summary>
public sealed class TextToVisibility : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string { Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Number minus the parameter, floored at 0 (fills a scroll viewport so actions sit at the bottom).</summary>
public sealed class Subtract : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var v = value is double d ? d : 0;
        var p = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) ? x : 0;
        return Math.Max(0, v - p);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Enum value equals the parameter (by name) → true / Visible.</summary>
public sealed class EnumIs : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var names = (parameter as string ?? "").Split(',', StringSplitOptions.TrimEntries);
        var match = value is not null && names.Contains(value.ToString());
        return targetType == typeof(Visibility) ? (match ? Visibility.Visible : Visibility.Collapsed) : match;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>true → "Invalid" (FieldBox warn outline tag).</summary>
public sealed class InvalidTag : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? "Invalid" : null;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>24 DIP above the Siteler/Ayrıntılar group when a primary key sits above it (tokens §5), else 0.</summary>
public sealed class NavMargin : IValueConverter
{
    public static NavMargin Instance { get; } = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? new Thickness(0, 24, 0, 0) : new Thickness(0);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
