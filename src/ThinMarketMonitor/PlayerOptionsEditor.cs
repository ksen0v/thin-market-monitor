using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal enum PlayerOptionsSection { Book, Appearance, Tape, Trading }

internal sealed class PlayerOptionsEditor : StackPanel
{
    private static readonly (PlayerAmountUnit Value, string Label)[] Units = [(PlayerAmountUnit.Auto, "По рынку"),
        (PlayerAmountUnit.Coins, "Монеты"), (PlayerAmountUnit.Dollars, "Доллары")];
    private readonly MarketSource? source;
    private readonly bool showSectionHeadings;
    private readonly Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> changed;
    private PlayerLadderSettings values;
    internal bool CapturingShortcut { get; private set; }

    public PlayerOptionsEditor(PlayerLadderSettings settings, MarketSource? source,
        Action<PlayerSetting, PlayerLadderSettings, PlayerSettingScope> changed, PlayerOptionsSection? section = null)
    {
        this.source = source;
        this.changed = changed;
        values = settings;
        showSectionHeadings = section == null;

        if (section is null or PlayerOptionsSection.Book) Book();
        if (section is null or PlayerOptionsSection.Appearance) Appearance();
        if (section is null or PlayerOptionsSection.Tape) Tape();
        if (section is null or PlayerOptionsSection.Trading) Trading();
    }

    private void Book()
    {
        Section("Движение стакана");
        Toggle("Автоцентрирование", PlayerSetting.AutoCenter, values.AutoCenter, (o, v) => o with { AutoCenter = v });
        Integer("Прокрутка, строк за шаг", PlayerSetting.ScrollRows, values.ScrollRows, 1, 1000, (o, v) => o with { ScrollRows = v });
        Choice("Сжатие цены", PlayerSetting.Aggregation, values.Aggregation,
            [(PlayerAggregation.Ticks, "Кратность ×"), (PlayerAggregation.Percent, "Процент %")], (o, v) => o with { Aggregation = v });
        Integer("Кратность цены", PlayerSetting.Group, values.Group, 1, 100_000, (o, v) => o with { Group = v });
        Amount("Глубина каждой стороны, %", PlayerSetting.Percent, values.Percent, (o, v) => o with { Percent = v }, value => value is > 0 and <= 100);
        Amount("Шаг цены для старых записей", PlayerSetting.PriceTick, values.PriceTick, (o, v) => o with { PriceTick = v },
            value => value <= 1_000_000_000m, hint: "Ноль использует шаг биржи или шаг, восстановленный по записи.");
        PresetChips("Пресеты сжатия, ×", "×", PlayerSetting.TickPresets, values.TickPresets,
            PlayerLadderSettings.IsTickPreset, (o, v) => o with { TickPresets = v });
        PresetChips("Пресеты сжатия, %", "%", PlayerSetting.PercentPresets, values.PercentPresets,
            PlayerLadderSettings.IsPercentPreset, (o, v) => o with { PercentPresets = v });

        Section("Объёмы стакана");
        Choice("Единицы объёма", PlayerSetting.Dollars, values.Dollars, [(false, "Монеты"), (true, "Доллары")],
            (o, v) => o with { Dollars = v });
        Amount("Полная полоса, $", PlayerSetting.FullCell, values.FullCell, (o, v) => o with { FullCell = v }, value => value > 0);
        Toggle("Автошкала полос", PlayerSetting.AutoVolume, values.AutoVolume, (o, v) => o with { AutoVolume = v });
        Amount("Объём 1 от, $", PlayerSetting.VolumeOne, values.VolumeOne, (o, v) => o with { VolumeOne = v });
        Amount("Объём 2 от, $", PlayerSetting.VolumeTwo, values.VolumeTwo, (o, v) => o with { VolumeTwo = v });
        Amount("Объём 3 от, $", PlayerSetting.VolumeThree, values.VolumeThree, (o, v) => o with { VolumeThree = v });
        Amount("Объём 4 от, $", PlayerSetting.VolumeFour, values.VolumeFour, (o, v) => o with { VolumeFour = v });
        Amount("Показывать объём от, $", PlayerSetting.LevelMinimum, values.LevelMinimum, (o, v) => o with { LevelMinimum = v });
        Amount("Показывать объём от, монеты", PlayerSetting.LevelCoinMinimum, values.LevelCoinMinimum, (o, v) => o with { LevelCoinMinimum = v });
    }

    private void Appearance()
    {
        if (showSectionHeadings) Section("Внешний вид стакана");
        if (source == null)
        {
            BookFont();
            Integer("Масштаб стаканов, %", PlayerSetting.BookScale, values.BookScale, 65, 150,
                (o, v) => o with { BookScale = v });
        }
        Integer("Знаков после точки", PlayerSetting.PriceDecimals, values.PriceDecimals, 0, 28, (o, v) => o with { PriceDecimals = v });
        Toggle("Сокращать нули в цене", PlayerSetting.CompactPrices, values.CompactPrices, (o, v) => o with { CompactPrices = v });
        Integer("Ширина ленты, %", PlayerSetting.TapePercent, values.TapePercent, 15, 80, (o, v) => o with { TapePercent = v });
        foreach (var (field, color) in PlayerAppearance.Colors)
        {
            var picker = new DensityColorPicker { Hex = values.Color(field), FontSize = 10, Padding = new(3, 0, 2, 0) };
            void Apply(PlayerSettingScope scope) =>
                CommitField(field, values.Take(field, new() { Colors = new() { [field] = picker.Hex } }), scope);
            picker.ColorCommitted += () => Apply(PlayerSettingScope.Instrument);
            Row(color.Label, picker, Apply);
        }
    }

    private void Tape()
    {
        if (showSectionHeadings) Section("Лента сделок");
        Choice("Единицы фильтров ленты", PlayerSetting.TapeUnit, values.TapeUnit, Units, (o, v) => o with { TapeUnit = v });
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
    }

    private void Trading()
    {
        if (showSectionHeadings) Section("Учебные заявки");
        if (source == null) Shortcut();
        Choice("Единицы заявки", PlayerSetting.OrderUnit, values.OrderUnit, Units, (o, v) => o with { OrderUnit = v });
        OrderSize("Рабочий объём, $", PlayerSetting.OrderDollars, values.OrderDollars, o => o.DollarPresets, (o, v) => o with { OrderDollars = v });
        OrderSize("Рабочий объём, монеты", PlayerSetting.OrderCoins, values.OrderCoins, o => o.CoinPresets, (o, v) => o with { OrderCoins = v });
        WorkingVolumeSlots(PlayerAmountUnit.Dollars, PlayerSetting.DollarPresets, "$");
        WorkingVolumeSlots(PlayerAmountUnit.Coins, PlayerSetting.CoinPresets, "монеты");
    }

    private void WorkingVolumeSlots(PlayerAmountUnit unit, PlayerSetting field, string units)
    {
        Section($"Пять кнопок, {units}");
        if (source != null) Row("Весь набор", null, scope => CommitField(field, values, scope));
        var amounts = values.WorkingVolumes(unit);
        for (int i = 0; i < amounts.Length; i++)
        {
            int slot = i;
            Amount($"Кнопка {i + 1}, {units}", field, amounts[i], (o, value) => o.WithWorkingVolume(unit, slot, value),
                value => value > 0, allowScope: false);
        }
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
        Func<decimal, bool>? valid = null, Brush? brush = null, string? hint = null, bool allowScope = true) =>
        AddTextField(label, field, PlayerPanel.AmountLabel(initial), (o, text) =>
            PlayerPanel.TryAmount(text, out decimal amount) && valid?.Invoke(amount) != false ? update(o, amount) : null, hint, brush, allowScope);

    private void PresetChips(string label, string suffix, PlayerSetting field, string initial, Func<decimal, bool> valid,
        Func<PlayerLadderSettings, string, PlayerLadderSettings> update)
    {
        PlayerLadderSettings.TryPresets(initial, valid, out var parsed);
        var choices = parsed.ToList();
        var chips = new WrapPanel { Margin = new(8, 2, 0, 4) };
        var input = new TextBox { Width = 92, Margin = new(0, 0, 5, 0),
            ToolTip = "Введите значение и нажмите Enter." };
        AutomationProperties.SetName(input, $"Добавить значение — {label}");
        AutomationProperties.SetHelpText(input, "Введите значение и нажмите Enter.");
        void Apply(PlayerSettingScope scope) =>
            CommitField(field, update(values, string.Join(" ", choices.Select(PlayerLadder.Number))), scope);
        void Draw()
        {
            chips.Children.Clear();
            foreach (decimal value in choices)
            {
                string text = $"{PlayerLadder.Number(value)}{suffix}";
                var button = new Button { Content = "×", Padding = new(4, 0, 4, 0), MinHeight = 20,
                    Background = Brushes.Transparent, BorderThickness = new(0) };
                AutomationProperties.SetName(button, $"Удалить пресет {text}");
                button.Click += (_, _) => { choices.Remove(value); Apply(PlayerSettingScope.Instrument); Draw(); };
                var chip = new StackPanel { Orientation = Orientation.Horizontal };
                chip.Children.Add(new TextBlock { Text = text, Margin = new(6, 0, 1, 0), VerticalAlignment = VerticalAlignment.Center });
                chip.Children.Add(button);
                chips.Children.Add(new Border { CornerRadius = new(10), Background = Terminal.Brush("Surface"),
                    BorderBrush = Terminal.Brush("Outline"), BorderThickness = new(1), Margin = new(0, 0, 4, 4), Child = chip });
            }
        }
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Add();
        };
        var add = new Button { Content = "Добавить", Padding = new(6, 1, 6, 1) };
        add.Click += (_, _) => Add();
        var entry = new StackPanel { Orientation = Orientation.Horizontal, Margin = new(8, 0, 0, 5) };
        entry.Children.Add(input);
        entry.Children.Add(add);
        Row(label, null, Apply);
        Children.Add(chips);
        Children.Add(entry);
        Draw();

        void Add()
        {
            if (!PlayerPanel.TryAmount(input.Text, out decimal amount) || !valid(amount) || choices.Contains(amount))
            {
                input.BorderBrush = Terminal.Brush("Falling");
                return;
            }
            input.ClearValue(Control.BorderBrushProperty);
            input.Clear();
            choices.Add(amount);
            Apply(PlayerSettingScope.Instrument);
            Draw();
        }
    }

    private void Shortcut()
    {
        const string label = "Закрыть позицию по рынку";
        var button = new Button { Content = values.ClosePositionShortcut?.Label ?? "Назначить", Padding = new(2, 0, 2, 0) };
        button.Click += (_, _) => { CapturingShortcut = true; button.Content = "Нажмите клавиши"; button.Focus(); };
        button.LostKeyboardFocus += (_, _) => { CapturingShortcut = false; Show(); };
        button.PreviewKeyDown += (_, e) =>
        {
            if (!CapturingShortcut) return;
            var key = PlayerShortcut.ActualKey(e);
            e.Handled = true;
            if (key == Key.Escape) { CapturingShortcut = false; Show(); return; }
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
                Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin or Key.None) return;
            var shortcut = key is Key.Delete or Key.Back && Keyboard.Modifiers == ModifierKeys.None
                ? null : new PlayerShortcut(key, Keyboard.Modifiers);
            CommitField(PlayerSetting.ClosePositionShortcut, values with { ClosePositionShortcut = shortcut }, PlayerSettingScope.All);
            CapturingShortcut = false;
            Show();
        };
        button.ToolTip = "Нажмите кнопку, затем сочетание. Delete снимает назначение.";
        Row(label, button, _ => { });
        void Show() => button.Content = values.ClosePositionShortcut?.Label ?? "Назначить";
    }

    private void BookFont()
    {
        string[] names = ["Шрифт приложения", .. PlayerAppearance.FontNames];
        var picker = new ComboBox
        {
            ItemsSource = names,
            SelectedIndex = Math.Max(0, Array.IndexOf(names, values.BookFontFamily)),
            MaxDropDownHeight = 300,
            IsTextSearchEnabled = true
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (picker.SelectedIndex < 0) return;
            CommitField(PlayerSetting.BookFontFamily,
                values with { BookFontFamily = picker.SelectedIndex == 0 ? null : names[picker.SelectedIndex] }, PlayerSettingScope.All);
        };
        Row("Шрифт стакана", picker, _ => { }, width: 168);
    }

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
        Func<PlayerLadderSettings, string, PlayerLadderSettings?> update, string? hint, Brush? brush = null, bool allowScope = true)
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
        Row(label, input, scope => { if (Commit(scope)) dirty = false; }, brush, allowScope: allowScope);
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

    private void Row(string label, Control? input, Action<PlayerSettingScope> apply, Brush? brush = null, double width = 108,
        bool allowScope = true)
    {
        var row = new DockPanel { Margin = new(0, 2, 0, 3) };
        if (allowScope && source is { } market)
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
        if (input != null)
        {
            input.MinHeight = 25;
            input.Width = width;
            input.Margin = new(8, 0, 0, 0);
            AutomationProperties.SetName(input, label);
            DockPanel.SetDock(input, Dock.Right);
            row.Children.Add(input);
        }
        row.Children.Add(new TextBlock { Text = label, Foreground = brush ?? Terminal.Brush("Text"),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, ToolTip = input?.ToolTip });
        Children.Add(row);
    }

    private void CommitField(PlayerSetting field, PlayerLadderSettings next, PlayerSettingScope scope)
    {
        if (scope == PlayerSettingScope.Instrument && next == values) return;
        values = next.Normalize();
        changed(field, values, scope);
    }
}
