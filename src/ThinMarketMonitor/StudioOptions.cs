using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace ThinMarketMonitor;

public partial class MainWindow
{
    private sealed partial class Studio
    {
        private sealed partial class Tile
        {
            private void Edit()
            {
                var panel = new StackPanel();
                panel.Children.Add(Terminal.Heading(Title(Kind)));
                var actions = new List<Action>();
                var checks = new List<Func<bool>>();
                void Label(string text) => panel.Children.Add(new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0,8,0,4), Foreground = Terminal.Brush("Muted") });
                void Toggle(string text, bool initial, Action<bool> set)
                {
                    var toggle = new CheckBox { Content = text, IsChecked = initial, Margin = new Thickness(0,6,0,4) };
                    panel.Children.Add(toggle);
                    actions.Add(() => set(toggle.IsChecked == true));
                }
                void Number(string text, double initial, double min, double max, Action<double> set, bool integer = true)
                {
                    Label($"{text} ({min}–{max})");
                    var input = new TextBox { Text = initial.ToString(CultureInfo.InvariantCulture) };
                    panel.Children.Add(input);
                    double value = 0;
                    checks.Add(() => double.TryParse(input.Text.Replace(',','.'),NumberStyles.Float,CultureInfo.InvariantCulture,out value)
                        && value >= min && value <= max && (!integer || value == Math.Truncate(value)));
                    actions.Add(() => set(value));
                }
                void Tone(string name, SignalTone initial, Action<SignalTone> set)
                {
                    Label(name);
                    var combo = new ComboBox { ItemsSource = SignalSound.Options, DisplayMemberPath = "Label",
                        SelectedValuePath = "Tone", SelectedValue = initial };
                    combo.SelectionChanged += (_,_) => { if (combo.SelectedValue is SignalTone tone) Host.notifications.PreviewSound(tone); };
                    panel.Children.Add(combo);
                    actions.Add(() => set((SignalTone)combo.SelectedValue));
                }
                void Rules(string name, Threshold[] rules, Action<Threshold[]> set)
                {
                    Label(name + " · секунды, порог в %");
                    var rows = new StackPanel();
                    panel.Children.Add(rows);
                    var values = new List<Threshold>();
                    void AddRule(Threshold t)
                    {
                        var enabled = new CheckBox { IsChecked = t.Enabled, VerticalAlignment = VerticalAlignment.Center };
                        var seconds = new TextBox { Width = 90, Text = t.Seconds.ToString() };
                        var percent = new TextBox { Width = 105, Text = t.Percent.ToString(CultureInfo.InvariantCulture) };
                        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,2,0,2),
                            Children = { enabled,seconds,percent } };
                        row.Children.Add(Button("×", () => rows.Children.Remove(row), "Удалить порог"));
                        rows.Children.Add(row);
                    }
                    foreach (var t in rules) AddRule(t);
                    panel.Children.Add(Button("+ Порог", () => AddRule(new(60,true,5)), "Добавить интервал"));
                    checks.Add(() =>
                    {
                        values.Clear();
                        foreach (StackPanel row in rows.Children)
                        {
                            if (!int.TryParse(((TextBox)row.Children[1]).Text,out int seconds) || seconds is <1 or >3600 ||
                                !double.TryParse(((TextBox)row.Children[2]).Text.Replace(',','.'),NumberStyles.Float,
                                    CultureInfo.InvariantCulture,out double pct) || !(pct > 0 && pct <= 1e12) ||
                                values.Any(v => v.Seconds == seconds)) return false;
                            values.Add(new(seconds,((CheckBox)row.Children[0]).IsChecked == true,pct));
                        }
                        return true;
                    });
                    actions.Add(() => set(values.OrderBy(t=>t.Seconds).ToArray()));
                }

                if (Chart != null)
                {
                    Toggle("Следовать за выбором монеты",Options.Follow,v=>Options.Follow=v);
                    Label("Таймфрейм");
                    var frames = new ComboBox { ItemsSource = Frames.All.Select(Frames.Label), SelectedIndex = Array.IndexOf(Frames.All,Chart.Frame) };
                    panel.Children.Add(frames);
                    actions.Add(() => Chart.SetFrame(Frames.All[frames.SelectedIndex]));
                    Label("Рынок · начните вводить тикер");
                    var markets = new ComboBox { IsEditable = true, DisplayMemberPath = "Label",
                        ItemsSource = Host.catalogs.Values.SelectMany(c=>c.Markets).OrderBy(m=>m.Ticker).ToArray(), SelectedItem = Chart.Instrument };
                    panel.Children.Add(markets);
                    actions.Add(() => { if (markets.SelectedItem is Market m) Assign(m); });
                }
                else
                {
                    Toggle("Превью при наведении без графика",Options.Hover,v=>Options.Hover=v);
                    if (Kind == TileKind.Moves)
                    {
                        Toggle("Исключать акции, ETF и индексы",Options.HideStocksAndFunds,v=>Options.HideStocksAndFunds=v);
                        Toggle("Карточки поверх окон",Options.Popup,v=>Options.Popup=v);
                        Toggle("Звук",Options.Sound,v=>Options.Sound=v);
                        Tone("Цена",Options.PriceTone,v=>Options.PriceTone=v);
                        Rules("Цена",Options.Prices,v=>Options.Prices=v);
                        Number("Пауза по монете, мин",Options.Cooldown,0,1440,v=>Options.Cooldown=(int)v);
                    }
                    if (Kind == TileKind.Depth)
                    {
                        Number("Размер от, $",Options.Minimum,1,1e11,v=>Options.Minimum=v);
                        Number("Расстояние до, %",Options.Distance,.01,100,v=>Options.Distance=v,false);
                        Number("Возраст от, с",Options.Age,0,86400,v=>Options.Age=(int)v);
                    }
                    else
                    {
                        Label("Котировка · пусто для всех");
                        var quote = new TextBox { Text = Options.Quote };
                        panel.Children.Add(quote);
                        actions.Add(() => Options.Quote = quote.Text.Trim().ToUpperInvariant());
                    }
                    Label("Биржи и рынки");
                    var sources = Options.Sources.ToHashSet();
                    var list = new WrapPanel();
                    foreach (var source in MarketSource.All)
                    {
                        var content = new StackPanel { Orientation = Orientation.Horizontal };
                        content.Children.Add(Terminal.VenueLogo(source.Venue,17));
                        content.Children.Add(new TextBlock { Text = source.Segment == Segment.Futures ? "F" : "S",
                            FontWeight = FontWeights.SemiBold, Margin = new Thickness(6,0,0,0) });
                        var box = new Button { Content = content, ToolTip = source.Label, Width = 55,
                            Height = 32, Padding = new Thickness(3), Margin = new Thickness(2) };
                        System.Windows.Automation.AutomationProperties.SetName(box,source.Label);
                        void Paint()
                        {
                            bool on = sources.Contains(source);
                            box.Background = Terminal.Brush(on ? "RequiredSurface" : "Plot");
                            box.BorderBrush = Terminal.Brush(on ? "Rising" : "Outline");
                            box.Foreground = Terminal.Brush(on ? "Rising" : "Muted");
                        }
                        box.Click += (_,_) => { if (!sources.Add(source)) sources.Remove(source); Paint(); };
                        Paint();
                        list.Children.Add(box);
                    }
                    panel.Children.Add(list);
                    checks.Add(()=>sources.Count>0);
                    actions.Add(()=>Options.Sources=sources.ToArray());
                }
                var error = Terminal.Copy("");
                error.Foreground = Terminal.Brush("Falling");
                panel.Children.Add(error);
                panel.Children.Add(Button("Применить", () =>
                {
                    if (!checks.All(check=>check()))
                    {
                        error.Text = "Проверьте рынки и числа. Интервалы от 1 до 3600 с без повторов.";
                        return;
                    }
                    var prices = Options.Prices;
                    foreach (var action in actions) action();
                    if (!prices.SequenceEqual(Options.Prices))
                    {
                        feed?.Dispose();
                        feed = null;
                    }
                    desk.popup.IsOpen = false;
                    Configure();
                    if (Kind == TileKind.Moves) Host.notifications.SettingsChanged();
                    Host.Save();
                }, "Сохранить настройки панели"));
                desk.Show(panel);
            }
        }
    }
}
