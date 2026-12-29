using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;

namespace ThinMarketMonitor;

public partial class MainWindow
{
    private sealed partial class Studio
    {
        private sealed partial class Tile
        {
            private const double CoinFlagWidth = 24;

            private static Button CoinFlag() => new()
            {
                Style = Terminal.Style("OverviewBookmarkButton"), Width = CoinFlagWidth
            };

            private DockPanel CoinHeader(string label)
            {
                var button = CoinFlag();
                UpdateFilterFlag();
                button.Click += (_, _) => OpenCoinBookmarkMenu(button, Options.CoinBookmarkFilter, "Все монеты", color =>
                {
                    Options.CoinBookmarkFilter = color;
                    UpdateFilterFlag();
                    Fill();
                    Host.Save();
                });
                DockPanel.SetDock(button, Dock.Left);
                return new DockPanel
                {
                    Children = { button, new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center } }
                };

                void UpdateFilterFlag()
                {
                    var color = Options.CoinBookmarkFilter;
                    var fill = color is { } selected ? OverviewPanel.ColorBrush(selected) : null;
                    button.Tag = fill;
                    button.Foreground = fill ?? Terminal.Brush("Muted");
                    string state = color is { } current ? OverviewPanel.ColorName(current) : "Все монеты";
                    button.ToolTip = $"Фильтр по флажку · {state}";
                    AutomationProperties.SetName(button, $"Фильтр по флажку · {state}");
                }
            }

            private void EditCoinBookmark(Button button, Entry row)
            {
                OpenCoinBookmarkMenu(button, row.Bookmark, "Снять флажок", color =>
                {
                    if (color is { } chosen) Options.CoinBookmarks[row.Market.Key] = chosen;
                    else Options.CoinBookmarks.Remove(row.Market.Key);
                    Fill();
                    Host.Save();
                });
            }

            private static void OpenCoinBookmarkMenu(Button button, BookmarkColor? current, string clear, Action<BookmarkColor?> select)
            {
                var menu = new ContextMenu
                {
                    Style = Terminal.Style("TerminalMenu"), PlacementTarget = button, Placement = PlacementMode.Bottom
                };
                Add(null, clear);
                foreach (var color in Enum.GetValues<BookmarkColor>()) Add(color, OverviewPanel.ColorName(color));
                menu.IsOpen = true;

                void Add(BookmarkColor? color, string label)
                {
                    var item = new MenuItem
                    {
                        Header = label, Style = Terminal.Style("TerminalMenuItem"), IsCheckable = true, IsChecked = current == color
                    };
                    if (color is { } chosen)
                        item.Icon = new Border { Width = 10, Height = 10, Background = OverviewPanel.ColorBrush(chosen) };
                    item.Click += (_, _) => { if (color != current) select(color); };
                    menu.Items.Add(item);
                }
            }

            private sealed class CoinColumn(Tile tile) : DataGridTextColumn
            {
                protected override FrameworkElement GenerateElement(DataGridCell cell, object dataItem)
                {
                    var flag = CoinFlag();
                    flag.SetBinding(FrameworkElement.TagProperty, new Binding(nameof(Entry.BookmarkFill)));
                    flag.SetBinding(Control.ForegroundProperty, new Binding(nameof(Entry.BookmarkBrush)));
                    var name = new Binding(nameof(Entry.Ticker)) { StringFormat = "Флажок · {0}" };
                    flag.SetBinding(FrameworkElement.ToolTipProperty, name);
                    flag.SetBinding(AutomationProperties.NameProperty, new Binding(nameof(Entry.Ticker)) { StringFormat = "Флажок · {0}" });
                    flag.Click += (_, _) => { if (flag.DataContext is Entry row) tile.EditCoinBookmark(flag, row); };
                    DockPanel.SetDock(flag, Dock.Left);
                    var ticker = (TextBlock)base.GenerateElement(cell, dataItem);
                    ticker.VerticalAlignment = VerticalAlignment.Center;
                    ticker.TextTrimming = TextTrimming.CharacterEllipsis;
                    return new DockPanel { Children = { flag, ticker } };
                }
            }
        }
    }
}
