using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace LuMemo.App.Services;

/// <summary>
/// Manages System / Light / Dark dynamic WPF ResourceDictionary theming with live updates.
/// </summary>
public static class ThemeManager
{
    private static ResourceDictionary? _activeThemeDict;
    private static string _currentMode = "system";
    private static bool _systemHooked;

    public static bool IsDarkActive { get; private set; }
    public static event EventHandler? ThemeChanged;

    public static void Apply(string? mode)
    {
        _currentMode = string.IsNullOrWhiteSpace(mode) ? "system" : mode.Trim().ToLowerInvariant();
        if (!_systemHooked)
        {
            _systemHooked = true;
            SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        }

        bool dark = _currentMode switch
        {
            "dark" => true,
            "light" => false,
            _ => ReadSystemUsesDarkTheme()
        };

        ApplyInternal(dark);
    }

    public static SolidColorBrush GetBrush(string resourceKey, string fallbackHex = "#1E293B")
    {
        if (Application.Current?.TryFindResource(resourceKey) is SolidColorBrush brush)
            return brush;
        return new SolidColorBrush((Color)ColorConverter.ConvertFromString(fallbackHex));
    }

    private static void OnSystemPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        if (_currentMode != "system")
            return;

        if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color)
        {
            Application.Current?.Dispatcher.BeginInvoke(() => ApplyInternal(ReadSystemUsesDarkTheme()));
        }
    }

    private static void ApplyInternal(bool dark)
    {
        var app = Application.Current;
        if (app == null)
            return;

        string uriStr = dark ? "Themes/DarkTheme.xaml" : "Themes/LightTheme.xaml";
        var nextDict = new ResourceDictionary { Source = new Uri(uriStr, UriKind.Relative) };

        if (_activeThemeDict != null)
            app.Resources.MergedDictionaries.Remove(_activeThemeDict);
        else if (app.Resources.MergedDictionaries.Count > 0)
            app.Resources.MergedDictionaries.Clear();

        app.Resources.MergedDictionaries.Add(nextDict);
        _activeThemeDict = nextDict;
        IsDarkActive = dark;
        ThemeChanged?.Invoke(null, EventArgs.Empty);
    }

    private static bool ReadSystemUsesDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val)
                return val == 0;
        }
        catch { }

        return false;
    }

    public static void Cleanup()
    {
        if (_systemHooked)
        {
            SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
            _systemHooked = false;
        }
    }
}
