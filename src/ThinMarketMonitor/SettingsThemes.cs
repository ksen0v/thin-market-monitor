using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal enum AppTheme { Olive, Obsidian }

internal static class ThemePalette
{
    internal static Color ColorFor(AppTheme theme, string role) =>
        (Color)Application.Current.FindResource($"{theme}.{role}");

    public static void Apply(AppTheme theme)
    {
        // Keep shared brushes alive for existing pens, templates and open windows.
        foreach (var key in Application.Current.Resources.Keys.OfType<string>()
                     .Where(key => key.StartsWith("Olive.", StringComparison.Ordinal)).ToArray())
        {
            string role = key["Olive.".Length..];
            var brush = (SolidColorBrush)Terminal.Brush(role);
            Color color = ColorFor(theme, role);
            if (brush.Color != color)
                BindingOperations.SetBinding(brush, SolidColorBrush.ColorProperty, new Binding { Source = color });
        }
    }
}

internal sealed partial class SettingsPanel
{
    private StackPanel ThemeOptions()
    {
        var panel = new StackPanel();
        panel.Children.Add(Terminal.Heading("Темы"));
        var choices = new Dictionary<AppTheme, Button>();
        foreach (var theme in Enum.GetValues<AppTheme>())
        {
            var name = theme == AppTheme.Olive ? "Олива" : "Обсидиан";
            SolidColorBrush Ink(string role) => new(ThemePalette.ColorFor(theme, role));
            var content = new DockPanel { Background = Ink("Plot"), Height = 68 };
            var palette = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12) };
            foreach (var role in new[] { "Surface", "Control", "Accent", "Rising", "Falling" })
                palette.Children.Add(new Border { Background = Ink(role), Width = 24, Height = 24,
                    Margin = new Thickness(4, 0, 0, 0), CornerRadius = new CornerRadius(4) });
            DockPanel.SetDock(palette, Dock.Right);
            content.Children.Add(palette);
            content.Children.Add(new TextBlock { Text = name, Foreground = Ink("Text"), FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) });
            var button = new Button { Content = content, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, BorderThickness = new Thickness(2),
                Margin = new Thickness(0, 12, 0, 0) };
            AutomationProperties.SetName(button, name);
            choices.Add(theme, button);
            panel.Children.Add(button);
            button.Click += (_, _) =>
            {
                if (settings.Theme == theme) return;
                ThemePalette.Apply(theme);
                settings.Theme = theme;
                if (Window.GetWindow(this) is MainWindow main) main.ApplyCaptionTheme();
                UpdateSelection();
                savePreferences();
            };
        }
        UpdateSelection();
        return panel;

        void UpdateSelection()
        {
            foreach (var (theme, button) in choices)
            {
                bool active = theme == settings.Theme;
                button.BorderBrush = Terminal.Brush(active ? "Accent" : "Outline");
                AutomationProperties.SetItemStatus(button, active ? "Выбрана" : "");
            }
        }
    }

    internal void CheckThemeSwitch()
    {
        navigation[ThemesPage].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var plot = (SolidColorBrush)Terminal.Brush("Plot");
        var buttons = ((StackPanel)pages[ThemesPage]).Children.OfType<Button>().ToArray();
        foreach (var theme in new[] { AppTheme.Obsidian, AppTheme.Olive })
        {
            buttons[(int)theme].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            UpdateLayout();
            if (plot.Color != ThemePalette.ColorFor(theme, "Plot") ||
                ((SolidColorBrush)Background).Color != ThemePalette.ColorFor(theme, "Shell") ||
                ((SolidColorBrush)buttons[0].Background).Color != ThemePalette.ColorFor(theme, "Surface") ||
                ((SolidColorBrush)buttons[0].Foreground).Color != ThemePalette.ColorFor(theme, "Text") ||
                Settings.Deserialize(System.Text.Json.JsonSerializer.Serialize(settings)).Theme != theme)
                throw new InvalidOperationException("Theme switching or persistence failed.");
        }
    }
}
