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
                void Rules(string name, Threshold[] rules, Action<Threshold[]> set, bool turnover = false)
                {
                    Label(name + (turnover ? " · минуты, минимум $" : " · секунды, порог в %"));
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
                            if (!int.TryParse(((TextBox)row.Children[1]).Text,out int seconds) || seconds is <1 or >3600 || turnover && seconds > 1440 ||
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
                        Toggle("Карточки поверх окон",Options.Popup,v=>Options.Popup=v);
                        Toggle("Звук",Options.Sound,v=>Options.Sound=v);
                        Tone("Цена",Options.PriceTone,v=>Options.PriceTone=v);
                        Tone("Объём",Options.VolumeTone,v=>Options.VolumeTone=v);
                        Rules("Цена",Options.Prices,v=>Options.Prices=v);
                        Rules("Рост объёма",Options.Volumes,v=>Options.Volumes=v);
                        Rules("Оборот",Options.Filters.Select(f=>new Threshold(f.Seconds/60,f.Enabled,f.Usd)).ToArray(),
                            v=>Options.Filters=v.Select(t=>new VolumeRule(t.Seconds*60,t.Enabled,t.Percent)).ToArray(),true);
                        bool useSpread = Options.Spread.Enabled;
                        double min = Options.Spread.Minimum ?? 0, max = Options.Spread.Maximum ?? 200;
                        Toggle("Фильтр спреда",useSpread,v=>useSpread=v);
                        Number("Спред от, %",min,0,200,v=>min=v,false);
                        Number("Спред до, %",max,0,200,v=>max=v,false);
                        actions.Add(()=>Options.Spread=new(useSpread,Math.Min(min,max),Math.Max(min,max)));
                        Number("База объёма, мин",Options.Reference/60,1,60,v=>Options.Reference=(int)v*60);
                        Number("Пауза по монете, мин",Options.Cooldown,0,1440,v=>Options.Cooldown=(int)v);
                        Number("Строк истории",Options.Limit,10,10000,v=>Options.Limit=(int)v);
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
                        var box = new CheckBox { Content = source.Label, IsChecked = sources.Contains(source),
                            Width = 148, Margin = new Thickness(0,4,0,3) };
                        box.Click += (_,_) => { if (box.IsChecked == true) sources.Add(source); else sources.Remove(source); };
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
                    var volumes = Options.Volumes;
                    int reference = Options.Reference;
                    foreach (var action in actions) action();
                    if (reference != Options.Reference || !prices.SequenceEqual(Options.Prices) || !volumes.SequenceEqual(Options.Volumes))
                    {
                        feed?.Dispose();
                        feed = null;
                    }
                    desk.popup.IsOpen = false;
                    Configure();
                    Host.Save();
                }, "Сохранить настройки панели"));
                desk.Show(panel);
            }
        }
    }
}
