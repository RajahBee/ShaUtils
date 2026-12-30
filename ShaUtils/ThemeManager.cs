using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ShaUtils;

/// <summary>
/// Identifies the visual color themes supported by ShaUtils.
/// </summary>
public enum AppTheme
{
    Light = 0,
    Medium = 1,
    Dark = 2
}

/// <summary>
/// Manages theme resource switching, Windows title bar tinting, and user preference persistence.
/// </summary>
public static partial class ThemeManager
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaCaptionColor = 35;
    private const int DwmwaTextColor = 36;

    private static readonly string SettingsDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ShaUtils");

    private static readonly string SettingsFilePath = Path.Combine(SettingsDirectory, "settings.json");

    private static readonly JsonSerializerOptions SerializerOptions = new() { WriteIndented = true };

    /// <summary>
    /// Gets the currently active application theme.
    /// </summary>
    public static AppTheme CurrentTheme { get; private set; } = AppTheme.Medium;

    private sealed class UserSettings
    {
        public string? Theme { get; set; }
        public double? PaneSplitRatio { get; set; }
    }

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    /// <summary>
    /// Reads and deserializes the persisted settings file from LocalAppData, returning defaults if absent or malformed.
    /// </summary>
    /// <returns>The loaded <see cref="UserSettings"/> instance (never <see langword="null"/>).</returns>
    private static UserSettings LoadSettings()
    {
        try
        {
            if (!File.Exists(SettingsFilePath))
            {
                return new UserSettings();
            }

            string json = File.ReadAllText(SettingsFilePath);
            return JsonSerializer.Deserialize<UserSettings>(json) ?? new UserSettings();
        }
        catch
        {
            // Fall back to defaults if the settings file is unreadable or malformed.
            return new UserSettings();
        }
    }

    /// <summary>
    /// Serializes and writes <paramref name="settings"/> to LocalAppData, ignoring restricted-permission failures.
    /// </summary>
    /// <param name="settings">The settings payload to persist.</param>
    private static void SaveSettings(UserSettings settings)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            string json = JsonSerializer.Serialize(settings, SerializerOptions);
            File.WriteAllText(SettingsFilePath, json);
        }
        catch
        {
            // Ignore persistence failures (e.g., restricted permissions) so UI interaction still works.
        }
    }

    /// <summary>
    /// Loads the saved theme preference from LocalAppData, defaulting to <see cref="AppTheme.Medium"/> if unavailable.
    /// </summary>
    /// <returns>The persisted <see cref="AppTheme"/> or <see cref="AppTheme.Medium"/> on first run or read failure.</returns>
    public static AppTheme LoadSavedTheme()
    {
        UserSettings settings = LoadSettings();
        return Enum.TryParse<AppTheme>(settings.Theme, ignoreCase: true, out var parsed)
            ? parsed
            : AppTheme.Medium;
    }

    /// <summary>
    /// Persists the selected theme to LocalAppData while preserving other saved preferences.
    /// </summary>
    /// <param name="theme">The theme to save.</param>
    public static void SaveTheme(AppTheme theme)
    {
        UserSettings settings = LoadSettings();
        settings.Theme = theme.ToString();
        SaveSettings(settings);
    }

    /// <summary>
    /// Loads the persisted proportional split ratio between the top Directories pane and bottom Status Log pane.
    /// </summary>
    /// <returns>A finite ratio clamped to <c>[0.05, 0.95]</c>, defaulting to <c>0.5</c> (50/50 split).</returns>
    public static double LoadSavedPaneSplitRatio()
    {
        UserSettings settings = LoadSettings();
        return settings.PaneSplitRatio is double ratio && double.IsFinite(ratio)
            ? Math.Clamp(ratio, 0.05, 0.95)
            : 0.5;
    }

    /// <summary>
    /// Persists the proportional split ratio between the top Directories pane and bottom Status Log pane
    /// while preserving other saved preferences such as the active theme.
    /// </summary>
    /// <param name="ratio">Fraction of shared height allocated to the top Directories pane; clamped to <c>[0.05, 0.95]</c>.</param>
    public static void SavePaneSplitRatio(double ratio)
    {
        double clamped = double.IsFinite(ratio) ? Math.Clamp(ratio, 0.05, 0.95) : 0.5;
        UserSettings settings = LoadSettings();
        settings.PaneSplitRatio = clamped;
        SaveSettings(settings);
    }

    /// <summary>
    /// Applies the specified theme to <see cref="Application.Current"/> resources and all open windows.
    /// </summary>
    /// <param name="theme">The theme to activate.</param>
    public static void ApplyTheme(AppTheme theme)
    {
        CurrentTheme = theme;

        // 1. Resolve the theme ResourceDictionary URI.
        string themeFile = theme switch
        {
            AppTheme.Light => "Themes/LightTheme.xaml",
            AppTheme.Dark => "Themes/DarkTheme.xaml",
            _ => "Themes/MediumTheme.xaml"
        };

        var newDictionary = new ResourceDictionary
        {
            Source = new Uri(themeFile, UriKind.Relative)
        };

        // 2. Replace any existing theme palette dictionary so ControlStyles.xaml remains loaded and DynamicResource bindings update in place.
        var merged = Application.Current.Resources.MergedDictionaries;
        for (int i = merged.Count - 1; i >= 0; i--)
        {
            string? source = merged[i].Source?.OriginalString;
            if (source != null && source.EndsWith("Theme.xaml", StringComparison.OrdinalIgnoreCase))
            {
                merged.RemoveAt(i);
            }
        }

        merged.Insert(0, newDictionary);

        // 3. Update Windows title bar colors for all currently open windows.
        foreach (Window window in Application.Current.Windows)
        {
            ApplyWindowTitleBarTheme(window);
        }
    }

    /// <summary>
    /// Tints the native Windows 10/11 title bar of <paramref name="window"/> to match the active theme.
    /// </summary>
    /// <param name="window">The window whose non-client caption bar should be styled.</param>
    public static void ApplyWindowTitleBarTheme(Window window)
    {
        var interop = new WindowInteropHelper(window);
        if (interop.Handle == IntPtr.Zero)
        {
            // Defer DWM styling until the Win32 HWND exists.
            window.SourceInitialized -= Window_SourceInitialized;
            window.SourceInitialized += Window_SourceInitialized;
            return;
        }

        ApplyDwmAttributes(interop.Handle);
    }

    private static void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (sender is Window window)
        {
            window.SourceInitialized -= Window_SourceInitialized;
            var handle = new WindowInteropHelper(window).Handle;
            if (handle != IntPtr.Zero)
            {
                ApplyDwmAttributes(handle);
            }
        }
    }

    private static void ApplyDwmAttributes(IntPtr hwnd)
    {
        try
        {
            int useDarkMode = CurrentTheme == AppTheme.Dark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDarkMode, sizeof(int));

            // Windows 11 supports custom caption background and text colors via COLORREF (0x00BBGGRR).
            if (Application.Current.TryFindResource("WindowBackgroundColor") is Color bgColor)
            {
                int captionColorRef = ToColorRef(bgColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaCaptionColor, ref captionColorRef, sizeof(int));
            }

            if (Application.Current.TryFindResource("PrimaryTextColor") is Color textColor)
            {
                int textColorRef = ToColorRef(textColor);
                _ = DwmSetWindowAttribute(hwnd, DwmwaTextColor, ref textColorRef, sizeof(int));
            }
        }
        catch
        {
            // Older Windows versions do not support DWM caption color attributes; ignore safely.
        }
    }

    private static int ToColorRef(Color color)
    {
        return (color.B << 16) | (color.G << 8) | color.R;
    }
}
