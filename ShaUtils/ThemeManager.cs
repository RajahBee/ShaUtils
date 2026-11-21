using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace ShaUtils
{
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
        }

        [LibraryImport("dwmapi.dll")]
        private static partial int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        /// <summary>
        /// Loads the saved theme preference from LocalAppData, defaulting to <see cref="AppTheme.Medium"/> if unavailable.
        /// </summary>
        /// <returns>The persisted <see cref="AppTheme"/> or <see cref="AppTheme.Medium"/> on first run or read failure.</returns>
        public static AppTheme LoadSavedTheme()
        {
            try
            {
                if (!File.Exists(SettingsFilePath))
                {
                    return AppTheme.Medium;
                }

                string json = File.ReadAllText(SettingsFilePath);
                var settings = JsonSerializer.Deserialize<UserSettings>(json);
                if (settings != null && Enum.TryParse<AppTheme>(settings.Theme, ignoreCase: true, out var parsed))
                {
                    return parsed;
                }
            }
            catch
            {
                // Fall back to default theme if settings file is unreadable or malformed.
            }

            return AppTheme.Medium;
        }

        /// <summary>
        /// Persists the selected theme to LocalAppData so it is restored on next launch.
        /// </summary>
        /// <param name="theme">The theme to save.</param>
        public static void SaveTheme(AppTheme theme)
        {
            try
            {
                Directory.CreateDirectory(SettingsDirectory);
                var settings = new UserSettings { Theme = theme.ToString() };
                string json = JsonSerializer.Serialize(settings, SerializerOptions);
                File.WriteAllText(SettingsFilePath, json);
            }
            catch
            {
                // Ignore persistence failures (e.g., restricted permissions) so UI switching still works.
            }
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
}
