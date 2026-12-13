using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace ThinMarketMonitor;

internal sealed class OverviewPresetBar : DockPanel
{
    private readonly Settings settings;
    private readonly Action<FrameworkElement> showDialog;
    private readonly Action closeDialog, sourcesChanged, save;
    private readonly StackPanel tabs = new() { Orientation = Orientation.Horizontal };
    private readonly Button edit, remove;
    private OverviewMarketPreset? Active => settings.OverviewMarketPresets
        .FirstOrDefault(preset => preset.Id == settings.ActiveOverviewMarketPreset);

    internal OverviewPresetBar(Settings settings, Action<FrameworkElement> showDialog, Action closeDialog,
        Action sourcesChanged, Action save)
    {
        this.settings = settings;
        this.showDialog = showDialog;
        this.closeDialog = closeDialog;
        this.sourcesChanged = sourcesChanged;
        this.save = save;

        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        SetDock(actions, Dock.Right);
        Children.Add(actions);
        AddAction("Новый пресет", () => Edit());
        edit = AddAction("Изменить пресет", () => { if (Active is { } preset) Edit(preset); });
        remove = Terminal.IconButton("close", "Удалить активный пресет");
        remove.Width = 26;
        remove.Click += (_, _) =>
        {
            if (Active is not { } preset) return;
            settings.OverviewMarketPresets = settings.OverviewMarketPresets.Where(item => item.Id != preset.Id).ToArray();
            settings.ActiveOverviewMarketPreset = null;
            Rebuild();
            save();
        };
        actions.Children.Add(remove);
        Children.Add(new ScrollViewer { Content = tabs, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled });
        Rebuild();

        Button AddAction(string label, Action click)
        {
            var button = new Button { Content = label, MinHeight = 25, FontSize = 11, Margin = new Thickness(4, 0, 0, 0) };
            button.Click += (_, _) => click();
            actions.Children.Add(button);
            return button;
        }
    }

    internal void RefreshSelection()
    {
        edit.IsEnabled = remove.IsEnabled = Active != null;
        foreach (var button in tabs.Children.OfType<Button>())
        {
            bool active = button.Tag is Guid id && id == settings.ActiveOverviewMarketPreset;
            button.Background = Terminal.Brush(active ? "AccentSurface" : "Surface");
            button.BorderBrush = Terminal.Brush(active ? "Accent" : "Outline");
            button.Foreground = Terminal.Brush(active ? "Accent" : "Text");
            AutomationProperties.SetItemStatus(button, active ? "Активный пресет" : "");
        }
    }

    private void Rebuild()
    {
        tabs.Children.Clear();
        foreach (var preset in settings.OverviewMarketPresets)
        {
            var button = new Button { Content = preset.Name, Tag = preset.Id, MinHeight = 25, FontSize = 11,
                Margin = new Thickness(0, 0, 4, 0), ToolTip = "Двойной щелчок для переименования" };
            button.Click += (_, _) =>
            {
                if (settings.ActiveOverviewMarketPreset == preset.Id) return;
                settings.ApplyOverviewMarketPreset(preset);
                button.BringIntoView();
                sourcesChanged();
            };
            button.MouseDoubleClick += (_, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return;
                e.Handled = true;
                Edit(preset, nameOnly: true);
            };
            tabs.Children.Add(button);
        }
        RefreshSelection();
    }

    private void Edit(OverviewMarketPreset? existing = null, bool nameOnly = false)
    {
        var draft = existing ?? new OverviewMarketPreset(Guid.NewGuid(), "", settings.EnabledOverviewSources(),
            settings.OverviewExcludedSources ?? []);
        var shell = Terminal.Rule(new Thickness(1));
        shell.Width = nameOnly ? 360 : 615;
        shell.Background = Terminal.Brush("Shell");
        var layout = new DockPanel();
        var header = Terminal.DialogHeader(nameOnly ? "Переименовать пресет" : existing == null ? "Новый пресет" : "Изменить пресет",
            "Закрыть пресет", closeDialog);
        SetDock(header, Dock.Top);
        layout.Children.Add(header);
        shell.Child = layout;
        var fields = new StackPanel { Margin = new Thickness(16, 0, 16, 12) };
        layout.Children.Add(fields);
        var name = new TextBox { Text = draft.Name, MaxLength = 60, Margin = new Thickness(0, 0, 0, 8), MinHeight = 28 };
        AutomationProperties.SetName(name, "Название пресета");
        fields.Children.Add(name);
        if (!nameOnly)
        {
            fields.Children.Add(Terminal.Copy("Зелёный — брать инструменты · Красный — исключать монеты с листингом"));
            fields.Children.Add(new ScrollViewer { MaxHeight = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Content = new VenueSourceStrip("Рынок пресета", Rule, Cycle, () => { }),
                Margin = new Thickness(0, 8, 0, 4) });
        }
        var status = Terminal.Copy("");
        var confirm = new Button { Content = "Сохранить", IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right,
            MinWidth = 100, Margin = new Thickness(0, 6, 0, 0) };
        fields.Children.Add(status);
        fields.Children.Add(confirm);
        name.TextChanged += (_, _) => Validate();
        shell.Loaded += (_, _) => { name.Focus(); name.SelectAll(); };
        confirm.Click += (_, _) =>
        {
            if (!Validate()) return;
            draft = (draft with { Name = name.Text }).Normalize();
            settings.OverviewMarketPresets = existing == null ? [.. settings.OverviewMarketPresets, draft] :
                settings.OverviewMarketPresets.Select(item => item.Id == draft.Id ? draft : item).ToArray();
            bool apply = existing == null || settings.ActiveOverviewMarketPreset == draft.Id;
            if (apply && !nameOnly) settings.ApplyOverviewMarketPreset(draft);
            closeDialog();
            Rebuild();
            if (apply && !nameOnly) sourcesChanged();
            else save();
        };
        Validate();
        showDialog(shell);

        ListingRule Rule(MarketSource source) => draft.Excluded.Contains(source) ? ListingRule.Exclude :
            draft.Included.Contains(source) ? ListingRule.Require : ListingRule.Ignore;
        void Cycle(MarketSource source)
        {
            var next = ListingFilter.Next(Rule(source));
            draft = draft with { Included = ListingFilter.SetSource(draft.Included, source, next == ListingRule.Require),
                Excluded = ListingFilter.SetSource(draft.Excluded, source, next == ListingRule.Exclude) };
        }
        bool Validate()
        {
            string value = name.Text.Trim();
            bool duplicate = settings.OverviewMarketPresets.Any(item => item.Id != draft.Id &&
                item.Name.Equals(value, StringComparison.OrdinalIgnoreCase));
            status.Text = duplicate ? "Пресет с таким названием уже есть" : "";
            status.Visibility = duplicate ? Visibility.Visible : Visibility.Collapsed;
            return confirm.IsEnabled = value.Length is > 0 and <= 60 && !duplicate;
        }
    }
}
