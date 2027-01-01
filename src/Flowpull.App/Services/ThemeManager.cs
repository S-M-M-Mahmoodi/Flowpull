using System.Windows;

namespace Flowpull.App.Services;

public enum AppThemeKind
{
    MidnightSapphire = 0,
    Dark = 1,
    Light = 2,
    AbyssalTeal = 3,
    ArcticSlate = 4
}

/// <summary>
/// Switches live between Flowpull's bundled WPF theme dictionaries.
/// </summary>
public static class ThemeManager
{
    public static AppThemeKind CurrentTheme { get; private set; } = AppThemeKind.MidnightSapphire;
    public static bool IsDarkTheme => CurrentTheme != AppThemeKind.Light;

    public static void ApplyTheme(bool isDark) =>
        ApplyTheme(isDark ? AppThemeKind.MidnightSapphire : AppThemeKind.Light);

    public static void ApplyTheme(AppThemeKind theme)
    {
        CurrentTheme = theme;
        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        string targetSource = theme switch
        {
            AppThemeKind.Light => "Themes/LightTheme.xaml",
            AppThemeKind.Dark => "Themes/DarkTheme.xaml",
            AppThemeKind.AbyssalTeal => "Themes/AbyssalTealTheme.xaml",
            AppThemeKind.ArcticSlate => "Themes/ArcticSlateTheme.xaml",
            _ => "Themes/MidnightSapphireTheme.xaml"
        };

        var dicts = app.Resources.MergedDictionaries;
        var newDict = new ResourceDictionary { Source = new Uri(targetSource, UriKind.Relative) };

        int existingIndex = -1;
        for (int i = 0; i < dicts.Count; i++)
        {
            string? src = dicts[i].Source?.OriginalString;
            if (src is not null && src.EndsWith("Theme.xaml", StringComparison.OrdinalIgnoreCase))
            {
                existingIndex = i;
                break;
            }
        }

        if (existingIndex >= 0)
        {
            dicts[existingIndex] = newDict;
        }
        else
        {
            dicts.Insert(0, newDict);
        }

        bool darkChrome = theme != AppThemeKind.Light;
        foreach (Window win in app.Windows)
        {
            DarkTitleBarHelper.Apply(win, darkChrome);
        }
    }

    public static AppThemeKind? ParseThemeArg(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "sapphire" or "midnight" or "midnightsapphire" or "3" => AppThemeKind.MidnightSapphire,
            "dark" => AppThemeKind.Dark,
            "light" => AppThemeKind.Light,
            "abyssal" or "teal" or "abyssalteal" or "1" => AppThemeKind.AbyssalTeal,
            "arctic" or "slate" or "arcticslate" or "2" => AppThemeKind.ArcticSlate,
            _ => null
        };
    }
}
