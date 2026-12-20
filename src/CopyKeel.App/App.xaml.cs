using System.Windows;
using System.Windows.Media;
using CopyKeel.Core;

namespace CopyKeel.App;

public partial class App : Application
{
    static App() => DropDowns.RegisterComboBoxes();

    private AppTheme theme;

    protected override void OnStartup(StartupEventArgs e)
    {
        ApplyTheme(AppTheme.System);
        SystemParameters.StaticPropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(SystemParameters.HighContrast))
                ApplyTheme(theme);
            else if (theme == AppTheme.System || SystemParameters.HighContrast)
                ApplyColors();
        };
        base.OnStartup(e);
    }

    internal void ApplyTheme(AppTheme value)
    {
        theme = value;
#pragma warning disable WPF0001 // CopyKeel targets the .NET 10 WPF Fluent theme API.
        ThemeMode = SystemParameters.HighContrast ? ThemeMode.System : value switch
        {
            AppTheme.Dark => ThemeMode.Dark,
            AppTheme.Light => ThemeMode.Light,
            _ => ThemeMode.System
        };
#pragma warning restore WPF0001
        ApplyColors();
    }

    private void ApplyColors()
    {
        var dark = theme == AppTheme.Dark || (theme == AppTheme.System && UsesDarkApps());
        if (SystemParameters.HighContrast)
        {
            Resources["WindowSurface"] = SystemColors.WindowBrush;
            Resources["CardBackground"] = SystemColors.WindowBrush;
            Resources["SubtleBorder"] = SystemColors.WindowTextBrush;
            Resources["MutedText"] = SystemColors.WindowTextBrush;
            Resources["KeelAccent"] = SystemColors.HighlightBrush;
            Resources["KeelAccentForeground"] = SystemColors.HighlightTextBrush;
            foreach (var tone in Enum.GetValues<ComparisonTone>())
            {
                Resources[$"Comparison{tone}Surface"] = SystemColors.WindowBrush;
                Resources[$"Comparison{tone}Accent"] = SystemColors.WindowTextBrush;
            }
            return;
        }
        Resources["WindowSurface"] = Brush(dark ? "#FF14181D" : "#FFF3F5F7");
        Resources["CardBackground"] = Brush(dark ? "#FF1D242A" : "#FFFFFFFF");
        Resources["SubtleBorder"] = Brush(dark ? "#FF3A454D" : "#FFD8E0E6");
        Resources["MutedText"] = Brush(dark ? "#FFB9C5CB" : "#FF465864");
        Resources["KeelAccent"] = Brush(dark ? "#FF187469" : "#FF12665E");
        Resources["KeelAccentForeground"] = Brushes.White;
        ComparisonColors(ComparisonTone.Green, dark ? "#FF19382B" : "#FFEAF7EE", dark ? "#FF89E0AE" : "#FF11603B");
        ComparisonColors(ComparisonTone.Yellow, dark ? "#FF43341A" : "#FFFFF5D6", dark ? "#FFFFD176" : "#FF754A00");
        ComparisonColors(ComparisonTone.Red, dark ? "#FF48242A" : "#FFFCECED", dark ? "#FFFFA5AB" : "#FFA32828");

        void ComparisonColors(ComparisonTone tone, string surface, string accent)
        {
            Resources[$"Comparison{tone}Surface"] = Brush(surface);
            Resources[$"Comparison{tone}Accent"] = Brush(accent);
        }

        static SolidColorBrush Brush(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
    }

    private static bool UsesDarkApps() =>
        Microsoft.Win32.Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
}
