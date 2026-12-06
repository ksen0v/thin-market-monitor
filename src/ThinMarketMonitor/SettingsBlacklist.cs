using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace ThinMarketMonitor;

internal sealed partial class SettingsPanel
{
    private static readonly (MarketKind Kind, string Label)[] DensityExclusionLabels =
    [
        (MarketKind.LeveragedToken, "Токен с плечом"), (MarketKind.StockOrFund, "Акция или ETF"),
        (MarketKind.Index, "Индекс"), (MarketKind.Stablecoin, "Стейблкоин"), (MarketKind.Currency, "Валюта или FX")
    ];
    private readonly ListBox densityBlacklistList = new() { MaxHeight = 340, Visibility = Visibility.Collapsed };
    private readonly TextBlock densityBlacklistEmpty = Terminal.Copy("Автоматических исключений пока нет");
    private IReadOnlyList<DensityMarketExclusion> densityBlacklistEntries = [];

    internal void UpdateDensityBlacklist(IReadOnlyList<DensityMarketExclusion> entries)
    {
        if (ReferenceEquals(densityBlacklistEntries, entries)) return;
        densityBlacklistEntries = entries;
        densityBlacklistList.ItemsSource = entries.Select(entry =>
            $"{entry.Market.Ticker} · {entry.Market.Source.Label}\n" +
            string.Join(" · ", DensityExclusionLabels.Where(item => entry.Reasons.HasFlag(item.Kind)).Select(item => item.Label)))
            .ToArray();
        densityBlacklistList.Visibility = entries.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        densityBlacklistEmpty.Visibility = entries.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private StackPanel BlacklistOptions(bool densities, Action save)
    {
        var panel = new StackPanel();
        panel.Children.Add(Terminal.Heading(densities ? "Чёрный список плотностей" : "Чёрный список сигналов"));
        panel.Children.Add(Terminal.Copy(densities ? "Вручную"
            : "Монеты, исключённые из сигналов на всех биржах."));
        if (!densities)
            AddDiagnostic(panel, "Кнопка ⊘ на графике исключает монету во всех парах и сегментах. Удаление из списка возвращает сигналы.");
        var list = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        panel.Children.Add(list);
        if (densities)
        {
            panel.Children.Add(Terminal.Heading("По фильтрам сканирования"));
            panel.Children.Add(densityBlacklistEmpty);
            AutomationProperties.SetName(densityBlacklistList, "Автоматические исключения плотностей");
            ScrollViewer.SetCanContentScroll(densityBlacklistList, true);
            VirtualizingPanel.SetIsVirtualizing(densityBlacklistList, true);
            VirtualizingPanel.SetVirtualizationMode(densityBlacklistList, VirtualizationMode.Recycling);
            var label = new FrameworkElementFactory(typeof(TextBlock));
            label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
            label.SetBinding(TextBlock.TextProperty, new Binding());
            densityBlacklistList.ItemTemplate = new DataTemplate { VisualTree = label };
            panel.Children.Add(densityBlacklistList);
        }
        Render();
        return panel;

        void Render()
        {
            list.Children.Clear();
            var coins = densities ? settings.Densities.Blacklist : settings.SignalBlacklist;
            if (coins.Length == 0)
            {
                list.Children.Add(Terminal.Copy("Список пуст"));
                return;
            }
            foreach (string coin in coins)
            {
                var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6), MinHeight = 30 };
                var remove = Terminal.IconButton("close", $"Вернуть {coin} в {(densities ? "плотности" : "сигналы")}");
                remove.Click += (_, _) =>
                {
                    var next = coins.Where(c => c != coin).ToArray();
                    if (densities) settings.Densities.Blacklist = next;
                    else settings.SignalBlacklist = next;
                    save();
                    Render();
                };
                DockPanel.SetDock(remove, Dock.Right);
                row.Children.Add(remove);
                var label = Terminal.Copy(coin, false);
                label.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(label);
                list.Children.Add(row);
            }
        }
    }
}
