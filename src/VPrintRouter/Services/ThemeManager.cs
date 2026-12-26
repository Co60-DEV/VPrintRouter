using System.Windows;
using Microsoft.Win32;

namespace VPrintRouter.Services;

/// <summary>Switches the application colour theme at runtime (dark, light or system/auto).</summary>
public static class ThemeManager
{
    public const string Dark = "Dark";
    public const string Light = "Light";
    public const string System = "System";

    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsUseLightThemeValue = "AppsUseLightTheme";

    private static ResourceDictionary? _current;

    /// <summary>Theme selected by the user: Dark, Light or System (auto).</summary>
    public static string CurrentTheme { get; private set; } = Dark;

    /// <summary>Palette actually applied to the UI: Dark or Light.
    /// For the System (auto) option it follows the Windows app theme.</summary>
    public static string EffectiveTheme { get; private set; } = Dark;

    public static string Normalize(string? theme)
    {
        if (string.Equals(theme, Light, StringComparison.OrdinalIgnoreCase))
        {
            return Light;
        }
        if (string.Equals(theme, System, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(theme, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            return System;
        }
        return Dark;
    }

    /// <summary>Reads the Windows app theme (AppsUseLightTheme): Light when enabled, Dark otherwise.</summary>
    public static string GetWindowsTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKey);
            var raw = key?.GetValue(AppsUseLightThemeValue);
            if (raw is int value)
            {
                return value != 0 ? Light : Dark;
            }
            if (raw != null && int.TryParse(raw.ToString(), out var parsed))
            {
                return parsed != 0 ? Light : Dark;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Could not read the Windows app theme: {ex.Message}");
        }

        // Windows uses the light app theme by default when the value is missing.
        return Light;
    }

    /// <summary>Returns the palette (Dark or Light) that corresponds to the requested theme.</summary>
    public static string Resolve(string? theme)
    {
        var normalized = Normalize(theme);
        return normalized == System ? GetWindowsTheme() : normalized;
    }

    /// <summary>Replaces the merged theme dictionary; DynamicResource bindings update open windows.</summary>
    public static void Apply(string? theme)
    {
        var normalized = Normalize(theme);
        var effective = normalized == System ? GetWindowsTheme() : normalized;
        CurrentTheme = normalized;
        EffectiveTheme = effective;

        var app = Application.Current;
        if (app == null)
        {
            return;
        }

        var uri = new Uri(
            $"pack://application:,,,/VPrintRouter;component/Themes/{effective}.xaml",
            UriKind.Absolute);
        var dictionary = new ResourceDictionary { Source = uri };

        var merged = app.Resources.MergedDictionaries;
        if (_current != null && merged.Contains(_current))
        {
            merged[merged.IndexOf(_current)] = dictionary;
        }
        else
        {
            merged.Clear();
            merged.Add(dictionary);
        }

        _current = dictionary;
    }

    /// <summary>Re-checks the Windows app theme when the System (auto) option is active.
    /// Returns true when the applied palette changed.</summary>
    public static bool RefreshSystemTheme()
    {
        if (CurrentTheme != System)
        {
            return false;
        }

        var effective = GetWindowsTheme();
        if (string.Equals(effective, EffectiveTheme, StringComparison.Ordinal))
        {
            return false;
        }

        Apply(System);
        return true;
    }
}
