using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace ThinMarketMonitor;

internal sealed partial class SettingsPanel
{
    private PlayerOptionsEditor? playerOptionsEditor;

    private FrameworkElement PlayerOptions(Action savePlayer)
    {
        var panel = new StackPanel();
        panel.Children.Add(Terminal.Heading("Плеер", accent: true));
        var row = new DockPanel { Margin = new(0, 7, 0, 12) };
        var depth = new TextBox { Text = PlayerPanel.AmountLabel(settings.PlayerDepthPercent), Width = 108, MinHeight = 25,
            TextAlignment = TextAlignment.Right, Margin = new(8, 0, 0, 0) };
        AutomationProperties.SetName(depth, "Глубина записи, %");
        DockPanel.SetDock(depth, Dock.Right);
        row.Children.Add(depth);
        row.Children.Add(new TextBlock { Text = "Глубина записи, %", VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(row);
        depth.LostKeyboardFocus += (_, _) => SaveDepth();
        depth.KeyDown += (_, e) => { if (e.Key == Key.Enter) { SaveDepth(); e.Handled = true; } };
        playerOptionsEditor = new PlayerOptionsEditor(settings.PlayerPreferences.Defaults, null, (field, next, _) =>
        {
            settings.PlayerPreferences.Defaults = settings.PlayerPreferences.Defaults.Take(field, next);
            savePlayer();
        });
        panel.Children.Add(playerOptionsEditor);
        return panel;

        void SaveDepth()
        {
            if (!PlayerPanel.TryAmount(depth.Text, out decimal amount) || amount <= 0)
            {
                depth.BorderBrush = Terminal.Brush("Falling");
                return;
            }
            depth.ClearValue(Control.BorderBrushProperty);
            if (settings.PlayerDepthPercent == amount) return;
            settings.PlayerDepthPercent = amount;
            savePlayer();
        }
    }
}
