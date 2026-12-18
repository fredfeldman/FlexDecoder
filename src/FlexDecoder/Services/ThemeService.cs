using System.Windows;
using FlexDecoder.Core.Settings;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace FlexDecoder.Services;

/// <summary>Applies the user's theme choice and, for <see cref="AppTheme.System"/>, follows Windows changes.</summary>
public sealed class ThemeService
{
    private Window? _window;
    private bool _watchingSystem;

    /// <summary>Call once the main window is loaded; theme changes are applied to it.</summary>
    public void Attach(Window window) => _window = window;

    public void Apply(AppTheme theme)
    {
        if (theme == AppTheme.System)
        {
            ApplicationThemeManager.ApplySystemTheme(updateAccent: true);
            if (_window is not null && !_watchingSystem)
            {
                SystemThemeWatcher.Watch(_window, WindowBackdropType.Mica, updateAccents: true);
                _watchingSystem = true;
            }

            return;
        }

        if (_window is not null && _watchingSystem)
        {
            SystemThemeWatcher.UnWatch(_window);
            _watchingSystem = false;
        }

        ApplicationThemeManager.Apply(
            theme == AppTheme.Dark ? ApplicationTheme.Dark : ApplicationTheme.Light,
            WindowBackdropType.Mica,
            updateAccent: true);
    }
}
