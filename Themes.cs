using System;
using System.Windows.Media;

namespace FileExpImproved;

/// Color themes. Each theme gives one color per brush key in Keys, in the same order.
/// The HUD theme is the futuristic one: near-black blue base with a cyan accent. The colors were picked with the
/// ui-ux-pro-max "hud-sci-fi-fui" and "dark-mode-oled" guidance. The self-test checks every text pair for 4.5:1 contrast.
internal static class Themes
{
    public static readonly string[] Keys = { "WinBg", "PanelBg", "FieldBg", "TextFg", "MutedFg", "BorderFg", "HoverBg", "SelectedBg", "FocusFg", "DisabledFg" };

    public static readonly (string Name, string[] Colors)[] All =
    {
        ("Dark",    new[] { "#1B1D22", "#23262D", "#1B1D22", "#E6E8EE", "#8B93A3", "#343843", "#2E323B", "#2D4A7A", "#6AA5FF", "#6B7280" }),
        ("Light",   new[] { "#FFFFFF", "#F3F4F6", "#FFFFFF", "#1F2328", "#5B6372", "#C9CDD6", "#E2E6EE", "#CFE0FF", "#1F6FEB", "#9AA1AD" }),
        ("HUD",     new[] { "#050A14", "#0A1322", "#03070E", "#D8F6FF", "#8FB3C9", "#163A55", "#0E2236", "#0B4A5E", "#00E5FF", "#4C6475" }),
        ("Sunset",  new[] { "#1A1014", "#241820", "#150D11", "#FBE9DC", "#C9AFA3", "#4A2F3A", "#33212A", "#5A2E3F", "#FFB347", "#7A6470" }),
        ("High contrast", new[] { "#000000", "#000000", "#000000", "#FFFFFF", "#FFFFFF", "#FFFFFF", "#1F1F1F", "#003D99", "#FFD400", "#A0A0A0" }),
    };

    /// WCAG contrast ratio between two #RRGGBB colors.
    public static double Contrast(string a, string b)
    {
        double la = Luminance(a), lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    static double Luminance(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        static double Linear(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }
}
