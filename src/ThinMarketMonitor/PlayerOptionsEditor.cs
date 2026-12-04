using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed class PlayerOptionsEditor : StackPanel
{
    private readonly MarketSource? source;
    private readonly Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> changed;
    private PlayerLadderSettings values;

    public PlayerOptionsEditor(PlayerLadderSettings settings, MarketSource? source,
        Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> changed)
    {
        this.source = source;
        this.changed = changed;
        values = settings;

        Section("Движение стакана");
        Toggle("Автоцентрирование", PlayerSetting.AutoCenter, values.AutoCenter, (o, v) => o with { AutoCenter = v });
        Integer("Прокрутка, строк за шаг", PlayerSetting.ScrollRows, values.ScrollRows, 1, 1000, (o, v) => o with { ScrollRows = v });
        Choice("Сжатие цены", PlayerSetting.Aggregation, values.Aggregation,
            [(PlayerAggregation.Ticks, "Кратность ×"), (PlayerAggregation.Percent, "Процент %")], (o, v) => o with { Aggregation = v });
        Integer("Кратность цены", PlayerSetting.Group, values.Group, 1, 100_000, (o, v) => o with { Group = v });
        Amount("Глубина каждой стороны, %", PlayerSetting.Percent, values.Percent, (o, v) => o with { Percent = v }, value => value is > 0 and <= 100);
        Amount("Шаг цены для старых записей", PlayerSetting.PriceTick, values.PriceTick, (o, v) => o with { PriceTick = v },
            value => value <= 1_000_000_000m, hint: "Ноль использует шаг биржи или шаг, восстановленный по записи.");
        Presets("Пресеты сжатия, ×", PlayerSetting.TickPresets, values.TickPresets,
            PlayerLadderSettings.IsTickPreset, (o, v) => o with { TickPresets = v });
        Presets("Пресеты сжатия, %", PlayerSetting.PercentPresets, values.PercentPresets,
            PlayerLadderSettings.IsPercentPreset, (o, v) => o with { PercentPresets = v });

        Section("Объёмы стакана");
        Choice("Единицы объёма", PlayerSetting.Dollars, values.Dollars, [(false, "Монеты"), (true, "Доллары")],
            (o, v) => o with { Dollars = v });
        Amount("Полная полоса, $", PlayerSetting.FullCell, values.FullCell, (o, v) => o with { FullCell = v }, value => value > 0);
        Toggle("Автошкала полос", PlayerSetting.AutoVolume, values.AutoVolume, (o, v) => o with { AutoVolume = v });
        Amount("Объём 1 от, $", PlayerSetting.VolumeOne, values.VolumeOne, (o, v) => o with { VolumeOne = v }, brush: PlayerLadderPlot.TierColors[0]);
        Amount("Объём 2 от, $", PlayerSetting.VolumeTwo, values.VolumeTwo, (o, v) => o with { VolumeTwo = v }, brush: PlayerLadderPlot.TierColors[1]);
        Amount("Объём 3 от, $", PlayerSetting.VolumeThree, values.VolumeThree, (o, v) => o with { VolumeThree = v }, brush: PlayerLadderPlot.TierColors[2]);
        Amount("Объём 4 от, $", PlayerSetting.VolumeFour, values.VolumeFour, (o, v) => o with { VolumeFour = v }, brush: PlayerLadderPlot.TierColors[3]);
        Amount("Показывать объём от, $", PlayerSetting.LevelMinimum, values.LevelMinimum, (o, v) => o with { LevelMinimum = v });
        Amount("Показывать объём от, монеты", PlayerSetting.LevelCoinMinimum, values.LevelCoinMinimum, (o, v) => o with { LevelCoinMinimum = v });

        Section("Лента сделок");
        (PlayerAmountUnit Value, string Label)[] units = [(PlayerAmountUnit.Auto, "По рынку"),
            (PlayerAmountUnit.Coins, "Монеты"), (PlayerAmountUnit.Dollars, "Доллары")];
        Choice("Единицы сделок", PlayerSetting.TapeUnit, values.TapeUnit, units, (o, v) => o with { TapeUnit = v });
        Amount("Показывать сделки от", PlayerSetting.TradeMinimum, values.TradeMinimum, (o, v) => o with { TradeMinimum = v },
            hint: "Порог использует выбранные единицы сделок.");
        Amount("Полная заливка принта, $", PlayerSetting.FullPrint, values.FullPrint, (o, v) => o with { FullPrint = v },
            hint: "Сумма для полной интенсивности цвета. Размер задают ценовые ступени исполнения.");
        Integer("Объединять сделки за, мс", PlayerSetting.StackMilliseconds, values.StackMilliseconds, 0, 6000,
            (o, v) => o with { StackMilliseconds = v });
        Choice("Движение сделок", PlayerSetting.TapeMotion, values.TapeMotion,
            [(PlayerTapeMotion.Normal, "Обычное"), (PlayerTapeMotion.Fast, "Быстрое")], (o, v) => o with { TapeMotion = v });
        Toggle("Линия скрытых принтов", PlayerSetting.MarkHiddenTrades, values.MarkHiddenTrades, (o, v) => o with { MarkHiddenTrades = v });
        Amount("Крупный принт от", PlayerSetting.LargeTradeFrom, values.LargeTradeFrom, (o, v) => o with { LargeTradeFrom = v });
        Amount("Крупный принт до", PlayerSetting.LargeTradeTo, values.LargeTradeTo, (o, v) => o with { LargeTradeTo = v });

        Section("Учебные заявки");
        Choice("Единицы заявки", PlayerSetting.OrderUnit, values.OrderUnit, units, (o, v) => o with { OrderUnit = v });
        OrderSize("Рабочий объём, $", PlayerSetting.OrderDollars, values.OrderDollars, o => o.DollarPresets, (o, v) => o with { OrderDollars = v });
        OrderSize("Рабочий объём, монеты", PlayerSetting.OrderCoins, values.OrderCoins, o => o.CoinPresets, (o, v) => o with { OrderCoins = v });
        Presets("Пресеты заявок, $", PlayerSetting.DollarPresets, values.DollarPresets, value => value > 0,
            (o, v) => o with { DollarPresets = v });
        Presets("Пресеты заявок, монеты", PlayerSetting.CoinPresets, values.CoinPresets, value => value > 0,
            (o, v) => o with { CoinPresets = v });
    }

    private void Section(string title)
    {
        var heading = Terminal.Heading(title);
        if (Children.Count > 0) heading.Margin = new(0, 13, 0, 4);
        Children.Add(heading);
    }

    private void Integer(string label, PlayerSetting field, int initial, int min, int max,
        Func<PlayerLadderSettings, int, PlayerLadderSettings> update) =>
        Amount(label, field, initial, (o, v) => update(o, (int)v), value => value >= min && value <= max && decimal.Truncate(value) == value);

    private TextBox Amount(string label, PlayerSetting field, decimal initial, Func<PlayerLadderSettings, decimal, PlayerLadderSettings> update,
        Func<decimal, bool>? valid = null, Brush? brush = null, string? hint = null) =>
        AddTextField(label, field, PlayerPanel.AmountLabel(initial), (o, text) =>
            PlayerPanel.TryAmount(text, out decimal amount) && valid?.Invoke(amount) != false ? update(o, amount) : null, hint, brush);

    private void Presets(string label, PlayerSetting field, string initial, Func<decimal, bool> valid,
        Func<PlayerLadderSettings, string, PlayerLadderSettings> update) =>
        AddTextField(label, field, initial, (o, text) => PlayerLadderSettings.TryPresets(text, valid, out _) ? update(o, text) : null,
            "Разделяйте значения пробелами.");

    private void OrderSize(string label, PlayerSetting field, decimal initial, Func<PlayerLadderSettings, string> presets,
        Func<PlayerLadderSettings, decimal, PlayerLadderSettings> update)
    {
        var input = Amount(label, field, initial, update, value => value > 0,
            hint: "Щёлкните правой кнопкой, чтобы выбрать пресет.");
        var menu = new ContextMenu { MaxHeight = 400 };
        menu.Opened += (_, _) =>
        {
            menu.Items.Clear();
            if (!PlayerLadderSettings.TryPresets(presets(values), value => value > 0, out var sizes)) return;
            foreach (decimal size in sizes)
            {
                var pick = new MenuItem { Header = PlayerPanel.AmountLabel(size) };
                pick.Click += (_, _) =>
                {
                    input.Text = PlayerPanel.AmountLabel(size);
                    CommitField(field, update(values, size), PlayerSettingScope.Instrument);
                };
                menu.Items.Add(pick);
            }
        };
        input.ContextMenu = menu;
    }

    private TextBox AddTextField(string label, PlayerSetting field, string initial,
        Func<PlayerLadderSettings, string, PlayerLadderSettings?> update, string? hint, Brush? brush = null)
    {
        var input = new TextBox { Text = initial, ToolTip = hint, TextAlignment = TextAlignment.Right };
        bool Commit(PlayerSettingScope scope)
        {
            if (update(values, input.Text) is not { } next)
            {
                input.BorderBrush = Terminal.Brush("Falling");
                return false;
            }
            input.ClearValue(Control.BorderBrushProperty);
            CommitField(field, next, scope);
            return true;
        }
        bool dirty = false;
        input.TextChanged += (_, _) => dirty = true;
        void Local()
        {
            if (dirty && Commit(PlayerSettingScope.Instrument)) dirty = false;
        }
        input.LostKeyboardFocus += (_, _) => Local();
        input.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Local(); e.Handled = true; } };
        Row(label, input, scope => { if (Commit(scope)) dirty = false; }, brush);
        return input;
    }

    private void Toggle(string label, PlayerSetting field, bool initial, Func<PlayerLadderSettings, bool, PlayerLadderSettings> update)
    {
        var control = new CheckBox { IsChecked = initial, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        void Apply(PlayerSettingScope scope) => CommitField(field, update(values, control.IsChecked == true), scope);
        control.Click += (_, _) => Apply(PlayerSettingScope.Instrument);
        Row(label, control, Apply);
    }

    private void Choice<T>(string label, PlayerSetting field, T initial, (T Value, string Label)[] choices,
        Func<PlayerLadderSettings, T, PlayerLadderSettings> update)
    {
        var box = new ComboBox { ItemsSource = choices.Select(choice => choice.Label).ToArray(),
            SelectedIndex = Array.FindIndex(choices, choice => EqualityComparer<T>.Default.Equals(choice.Value, initial)) };
        void Apply(PlayerSettingScope scope)
        {
            if (box.SelectedIndex >= 0) CommitField(field, update(values, choices[box.SelectedIndex].Value), scope);
        }
        box.SelectionChanged += (_, _) => Apply(PlayerSettingScope.Instrument);
        Row(label, box, Apply);
    }

    private void Row(string label, Control input, Action<PlayerSettingScope> apply, Brush? brush = null)
    {
        var row = new DockPanel { Margin = new(0, 2, 0, 3) };
        if (source is { } market)
        {
            var copy = new Button { Content = "⋯", Width = 25, MinHeight = 24, Padding = new(0),
                Margin = new(0, 0, 6, 0), ToolTip = "Применить это значение к другим стаканам" };
            AutomationProperties.SetName(copy, $"Распространить настройку «{label}»");
            var menu = new ContextMenu { Placement = PlacementMode.Bottom, PlacementTarget = copy };
            var sameSource = new MenuItem { Header = $"Применить ко всем стаканам {market.Label}" };
            var all = new MenuItem { Header = "Применить ко всем стаканам" };
            sameSource.Click += (_, _) => apply(PlayerSettingScope.Source);
            all.Click += (_, _) => apply(PlayerSettingScope.All);
            menu.Items.Add(sameSource);
            menu.Items.Add(all);
            copy.ContextMenu = menu;
            copy.Click += (_, _) => menu.IsOpen = true;
            row.Children.Add(copy);
        }
        input.MinHeight = 25;
        input.Width = 108;
        input.Margin = new(8, 0, 0, 0);
        AutomationProperties.SetName(input, label);
        DockPanel.SetDock(input, Dock.Right);
        row.Children.Add(input);
        row.Children.Add(new TextBlock { Text = label, Foreground = brush ?? Terminal.Brush("Text"),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, ToolTip = input.ToolTip });
        Children.Add(row);
    }

    private void CommitField(PlayerSetting field, PlayerLadderSettings next, PlayerSettingScope scope)
    {
        if (scope == PlayerSettingScope.Instrument && next == values) return;
        values = next.Normalize();
        changed(field, values, scope);
    }
}
