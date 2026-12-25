using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Zyro.App.Services;

public static class WindowsAccentService
{
    private static bool _isDark = true;
    private static bool _subscribed;

    public static event Action<Color>? AccentChanged;

    public static Color CurrentAccent => NormalizeAccent(SystemParameters.WindowGlassColor);

    public static void Initialize(bool isDark)
    {
        _isDark = isDark;

        if (!_subscribed)
        {
            SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
            _subscribed = true;
        }

        ApplyToApplication(_isDark);
    }

    public static void ApplyToApplication(bool isDark)
    {
        _isDark = isDark;
        Application? app = Application.Current;
        if (app is null) return;

        Color baseAccent = CurrentAccent;

        Color primary = isDark
            ? Blend(baseAccent, Colors.White, 0.14)
            : Blend(baseAccent, Colors.Black, 0.06);

        Color secondary = isDark
            ? ShiftSoft(Blend(baseAccent, Colors.White, 0.28))
            : ShiftSoft(Blend(baseAccent, Colors.White, 0.14));

        Color hover = isDark
            ? Blend(primary, Colors.White, 0.14)
            : Blend(primary, Colors.Black, 0.10);

        Color pressed = isDark
            ? Blend(primary, Colors.Black, 0.16)
            : Blend(primary, Colors.Black, 0.22);

        Color softBg = Color.FromArgb(isDark ? (byte)42 : (byte)28, primary.R, primary.G, primary.B);
        Color softBorder = Color.FromArgb(isDark ? (byte)115 : (byte)85, primary.R, primary.G, primary.B);
        Color glow = Color.FromArgb(isDark ? (byte)52 : (byte)36, primary.R, primary.G, primary.B);

        double luminance = (0.299 * primary.R + 0.587 * primary.G + 0.114 * primary.B) / 255.0;
        Color foreground = luminance > 0.66 ? Color.FromRgb(18, 20, 26) : Colors.White;

        var gradient = new LinearGradientBrush(primary, secondary, new Point(0, 0), new Point(1, 1));
        gradient.Freeze();

        var hoverGradient = new LinearGradientBrush(hover, Blend(secondary, Colors.White, 0.12), new Point(0, 0), new Point(1, 1));
        hoverGradient.Freeze();

        ResourceDictionary res = app.Resources;
        res["AccentColor"] = primary;
        res["AccentBrush"] = CreateFrozenBrush(primary);
        res["AccentGradientBrush"] = gradient;
        res["AccentHoverBrush"] = hoverGradient;
        res["AccentPressedBrush"] = CreateFrozenBrush(pressed);
        res["AccentSubtleBrush"] = CreateFrozenBrush(softBg);
        res["AccentBorderBrush"] = CreateFrozenBrush(softBorder);
        res["AccentGlowBrush"] = CreateFrozenBrush(glow);
        res["AccentForegroundBrush"] = CreateFrozenBrush(foreground);
    }

    private static void OnSystemParametersChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(SystemParameters.WindowGlassColor)) return;

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            ApplyToApplication(_isDark);
            AccentChanged?.Invoke(CurrentAccent);
        });
    }

    private static Color NormalizeAccent(Color raw)
    {
        if (raw.A == 0 && raw.R == 0 && raw.G == 0 && raw.B == 0)
        {
            return Color.FromRgb(10, 132, 255);
        }

        return Color.FromRgb(raw.R, raw.G, raw.B);
    }

    private static Color Blend(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        byte r = (byte)Math.Clamp(from.R + (to.R - from.R) * amount, 0, 255);
        byte g = (byte)Math.Clamp(from.G + (to.G - from.G) * amount, 0, 255);
        byte b = (byte)Math.Clamp(from.B + (to.B - from.B) * amount, 0, 255);
        return Color.FromRgb(r, g, b);
    }

    private static Color ShiftSoft(Color c)
    {
        byte r = (byte)Math.Clamp(c.R + 10, 0, 255);
        byte g = (byte)Math.Clamp(c.G + 14, 0, 255);
        byte b = (byte)Math.Clamp(c.B + 22, 0, 255);
        return Color.FromRgb(r, g, b);
    }

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}