namespace ThinMarketMonitor;

internal enum PlayerAggregation { Ticks, Percent }
internal enum PlayerAmountUnit { Auto, Coins, Dollars }
internal enum PlayerTapeMotion { Normal, Fast }
internal enum PlayerSettingScope { Instrument, Source, All }
internal enum PlayerSetting
{
    AutoCenter, ScrollRows, Aggregation, Group, Percent, PriceTick, TickPresets, PercentPresets, Dollars,
    FullCell, AutoVolume, VolumeOne, VolumeTwo, VolumeThree, VolumeFour, LevelMinimum, LevelCoinMinimum,
    TapeUnit, TradeMinimum, FullPrint, StackMilliseconds, TapeMotion, MarkHiddenTrades, LargeTradeFrom, LargeTradeTo,
    OrderUnit, OrderDollars, OrderCoins, DollarPresets, CoinPresets,
    PriceDecimals, CompactPrices, TapePercent, ClosePositionShortcut,
    TapeColor, BookColor, FillColor, TierOneColor, TierTwoColor, TierThreeColor, TierFourColor, BestBidColor, BestAskColor, BuyPrintColor, SellPrintColor, HoverColor,
    BookFontFamily, BookScale
}

internal sealed record PlayerLadderSettings(int Group = 1, bool Dollars = false, decimal TradeMinimum = 0,
    decimal FullCell = 10_000, decimal VolumeOne = 5_000, decimal VolumeTwo = 25_000,
    string? TradeMinimumUnit = null, decimal LevelMinimum = 0)
{
    internal const string DefaultTickPresets = "1 2 5 10 25 50 100";
    internal const string DefaultPercentPresets = "0.05 0.1 0.25 0.5 1 2";
    internal const int OrderPresetCount = 5;
    internal const string DefaultDollarPresets = "5 10 25 50 100";
    internal const string DefaultCoinPresets = "0.001 0.01 0.1 1 10";
    public bool AutoCenter { get; init; } = true;
    public int ScrollRows { get; init; } = 4;
    public PlayerAggregation Aggregation { get; init; }
    public decimal Percent { get; init; } = .1m;
    public decimal PriceTick { get; init; }
    public string TickPresets { get; init; } = DefaultTickPresets;
    public string PercentPresets { get; init; } = DefaultPercentPresets;
    public bool AutoVolume { get; init; }
    public decimal VolumeThree { get; init; }
    public decimal VolumeFour { get; init; }
    public decimal LevelCoinMinimum { get; init; }
    public PlayerAmountUnit TapeUnit { get; init; }
    public decimal FullPrint { get; init; }
    public int StackMilliseconds { get; init; }
    public PlayerTapeMotion TapeMotion { get; init; }
    public bool MarkHiddenTrades { get; init; } = true;
    public decimal LargeTradeFrom { get; init; }
    public decimal LargeTradeTo { get; init; }
    public PlayerAmountUnit OrderUnit { get; init; }
    public decimal OrderDollars { get; init; } = 100;
    public decimal OrderCoins { get; init; } = 1;
    public string DollarPresets { get; init; } = DefaultDollarPresets;
    public string CoinPresets { get; init; } = DefaultCoinPresets;
    public int PriceDecimals { get; init; } = 28;
    public bool CompactPrices { get; init; }
    public int TapePercent { get; init; } = 43;
    public string? BookFontFamily { get; init; }
    public int BookScale { get; init; } = 85;
    public PlayerShortcut? ClosePositionShortcut { get; init; }
    public Dictionary<PlayerSetting, string>? Colors { get; init; }

    public string Color(PlayerSetting field) =>
        Colors?.GetValueOrDefault(field) is { Length: 7 } hex && hex[0] == '#' && hex.Skip(1).All(Uri.IsHexDigit)
            ? hex : PlayerAppearance.Colors[field].Hex;

    public PlayerLadderSettings Normalize() => this with
    {
        Group = Math.Clamp(Group, 1, 100_000),
        ScrollRows = Math.Clamp(ScrollRows, 1, 1000),
        PriceDecimals = Math.Clamp(PriceDecimals, 0, 28),
        TapePercent = Math.Clamp(TapePercent, 15, 80),
        BookFontFamily = string.IsNullOrWhiteSpace(BookFontFamily) ? null : BookFontFamily.Trim(),
        BookScale = Math.Clamp(BookScale, 65, 150),
        Percent = Percent is > 0 and <= 100 ? Percent : .1m,
        PriceTick = Math.Clamp(PriceTick, 0, 1_000_000_000m),
        TickPresets = TickPresets == "" ? "" : NormalizePresets(TickPresets, DefaultTickPresets, IsTickPreset),
        PercentPresets = PercentPresets == "" ? "" : NormalizePresets(PercentPresets, DefaultPercentPresets, IsPercentPreset),
        Aggregation = Enum.IsDefined(Aggregation) ? Aggregation : PlayerAggregation.Ticks,
        TapeUnit = Enum.IsDefined(TapeUnit) ? TapeUnit : PlayerAmountUnit.Auto,
        TapeMotion = Enum.IsDefined(TapeMotion) ? TapeMotion : PlayerTapeMotion.Normal,
        OrderUnit = Enum.IsDefined(OrderUnit) ? OrderUnit : PlayerAmountUnit.Auto,
        TradeMinimum = Math.Max(0, TradeMinimum),
        LevelMinimum = Math.Max(0, LevelMinimum),
        LevelCoinMinimum = Math.Max(0, LevelCoinMinimum),
        FullCell = FullCell > 0 ? FullCell : 10_000,
        FullPrint = Math.Max(0, FullPrint),
        StackMilliseconds = Math.Clamp(StackMilliseconds, 0, 6000),
        VolumeOne = Math.Max(0, VolumeOne),
        VolumeTwo = Math.Max(0, VolumeTwo),
        VolumeThree = Math.Max(0, VolumeThree),
        VolumeFour = Math.Max(0, VolumeFour),
        LargeTradeFrom = Math.Max(0, LargeTradeFrom),
        LargeTradeTo = Math.Max(0, LargeTradeTo),
        OrderDollars = OrderDollars > 0 ? OrderDollars : 100,
        OrderCoins = OrderCoins > 0 ? OrderCoins : 1,
        DollarPresets = FormatOrderPresets(WorkingVolumes(PlayerAmountUnit.Dollars)),
        CoinPresets = FormatOrderPresets(WorkingVolumes(PlayerAmountUnit.Coins))
    };

    public PlayerLadderSettings Take(PlayerSetting field, PlayerLadderSettings from) => field switch
    {
        PlayerSetting.AutoCenter => this with { AutoCenter = from.AutoCenter },
        PlayerSetting.ScrollRows => this with { ScrollRows = from.ScrollRows },
        PlayerSetting.Aggregation => this with { Aggregation = from.Aggregation },
        PlayerSetting.Group => this with { Group = from.Group },
        PlayerSetting.Percent => this with { Percent = from.Percent },
        PlayerSetting.PriceTick => this with { PriceTick = from.PriceTick },
        PlayerSetting.TickPresets => this with { TickPresets = from.TickPresets },
        PlayerSetting.PercentPresets => this with { PercentPresets = from.PercentPresets },
        PlayerSetting.Dollars => this with { Dollars = from.Dollars },
        PlayerSetting.FullCell => this with { FullCell = from.FullCell },
        PlayerSetting.AutoVolume => this with { AutoVolume = from.AutoVolume },
        PlayerSetting.VolumeOne => this with { VolumeOne = from.VolumeOne },
        PlayerSetting.VolumeTwo => this with { VolumeTwo = from.VolumeTwo },
        PlayerSetting.VolumeThree => this with { VolumeThree = from.VolumeThree },
        PlayerSetting.VolumeFour => this with { VolumeFour = from.VolumeFour },
        PlayerSetting.LevelMinimum => this with { LevelMinimum = from.LevelMinimum },
        PlayerSetting.LevelCoinMinimum => this with { LevelCoinMinimum = from.LevelCoinMinimum },
        PlayerSetting.TapeUnit => this with { TapeUnit = from.TapeUnit },
        PlayerSetting.TradeMinimum => this with { TradeMinimum = from.TradeMinimum },
        PlayerSetting.FullPrint => this with { FullPrint = from.FullPrint },
        PlayerSetting.StackMilliseconds => this with { StackMilliseconds = from.StackMilliseconds },
        PlayerSetting.TapeMotion => this with { TapeMotion = from.TapeMotion },
        PlayerSetting.MarkHiddenTrades => this with { MarkHiddenTrades = from.MarkHiddenTrades },
        PlayerSetting.LargeTradeFrom => this with { LargeTradeFrom = from.LargeTradeFrom },
        PlayerSetting.LargeTradeTo => this with { LargeTradeTo = from.LargeTradeTo },
        PlayerSetting.OrderUnit => this with { OrderUnit = from.OrderUnit },
        PlayerSetting.OrderDollars => this with { OrderDollars = from.OrderDollars },
        PlayerSetting.OrderCoins => this with { OrderCoins = from.OrderCoins },
        PlayerSetting.DollarPresets => this with { DollarPresets = from.DollarPresets },
        PlayerSetting.CoinPresets => this with { CoinPresets = from.CoinPresets },
        PlayerSetting.PriceDecimals => this with { PriceDecimals = from.PriceDecimals },
        PlayerSetting.CompactPrices => this with { CompactPrices = from.CompactPrices },
        PlayerSetting.TapePercent => this with { TapePercent = from.TapePercent },
        PlayerSetting.BookFontFamily => this with { BookFontFamily = from.BookFontFamily },
        PlayerSetting.BookScale => this with { BookScale = from.BookScale },
        PlayerSetting.ClosePositionShortcut => this with { ClosePositionShortcut = from.ClosePositionShortcut },
        _ when PlayerAppearance.Colors.ContainsKey(field) => Color(field) == from.Color(field) ? this :
            this with { Colors = new Dictionary<PlayerSetting, string>(Colors ?? []) { [field] = from.Color(field) } },
        _ => this
    };

    public static bool IsTickPreset(decimal value) => value is >= 1 and <= 100_000 && decimal.Truncate(value) == value;
    public static bool IsPercentPreset(decimal value) => value is > 0 and <= 100;

    public decimal[] WorkingVolumes(PlayerAmountUnit unit)
    {
        bool dollars = unit == PlayerAmountUnit.Dollars;
        var defaults = (dollars ? DefaultDollarPresets : DefaultCoinPresets).Split(' ');
        var saved = ((dollars ? DollarPresets : CoinPresets) ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var result = new decimal[OrderPresetCount];
        for (int i = 0; i < result.Length; i++)
            result[i] = i < saved.Length && PlayerPanel.TryAmount(saved[i], out decimal value) && value > 0
                ? value : decimal.Parse(defaults[i], System.Globalization.CultureInfo.InvariantCulture);
        return result;
    }

    public PlayerLadderSettings WithWorkingVolume(PlayerAmountUnit unit, int index, decimal amount)
    {
        var values = WorkingVolumes(unit);
        values[index] = amount;
        string presets = FormatOrderPresets(values);
        return unit == PlayerAmountUnit.Dollars ? this with { DollarPresets = presets } : this with { CoinPresets = presets };
    }

    private static string FormatOrderPresets(decimal[] values) => string.Join(" ", values.Select(PlayerLadder.Number));

    public static bool TryPresets(string? text, Func<decimal, bool> valid, out decimal[] values)
    {
        var parsed = new List<decimal>();
        foreach (string item in (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (!PlayerPanel.TryAmount(item, out decimal value) || !valid(value)) { values = []; return false; }
            parsed.Add(value);
        }
        values = parsed.Distinct().ToArray();
        return values.Length > 0;
    }

    private static string NormalizePresets(string? text, string defaults, Func<decimal, bool> valid) =>
        TryPresets(text, valid, out var values) ? string.Join(" ", values.Select(PlayerLadder.Number)) : defaults;
}

internal sealed class PlayerLadderPreferences
{
    public PlayerLadderSettings Defaults { get; set; } = new();
    public Dictionary<string, PlayerLadderProfile> Sources { get; set; } = new(StringComparer.Ordinal);
    public Dictionary<string, PlayerLadderProfile> Instruments { get; set; } = new(StringComparer.Ordinal);

    public PlayerLadderSettings Get(Market market)
    {
        var source = Sources.GetValueOrDefault(SourceKey(market.Source));
        var instrument = Instruments.GetValueOrDefault(market.Key);
        var baseline = source?.Apply(Defaults) ?? Defaults;
        return (instrument?.Apply(baseline) ?? baseline).Normalize();
    }

    public void Set(Market market, PlayerSetting field, PlayerLadderSettings value, PlayerSettingScope scope)
    {
        if (scope == PlayerSettingScope.All)
        {
            SetForAll(field, value);
            return;
        }
        SetField(scope == PlayerSettingScope.Instrument ? Instruments : Sources,
            scope == PlayerSettingScope.Instrument ? market.Key : SourceKey(market.Source), field, value);
        if (scope == PlayerSettingScope.Source)
            RemoveField(Instruments, Instruments.Keys.Where(key => SourceKey(key) == SourceKey(market.Source)).ToArray(), field);
    }

    public void SetForAll(PlayerSetting field, PlayerLadderSettings value)
    {
        Defaults = Defaults.Take(field, value);
        RemoveField(Sources, Sources.Keys.ToArray(), field);
        RemoveField(Instruments, Instruments.Keys.ToArray(), field);
    }

    public void Normalize(Dictionary<string, PlayerLadderSettings>? old)
    {
        Defaults = (Defaults ?? new()).Normalize();
        Sources ??= new(StringComparer.Ordinal);
        Instruments ??= new(StringComparer.Ordinal);
        foreach (var profile in Sources.Values.Concat(Instruments.Values).OfType<PlayerLadderProfile>())
        {
            profile.Fields ??= [];
            profile.Values ??= new();
        }
        if (old == null) return;
        foreach (var (key, value) in old.Where(pair => pair.Value != null))
        {
            var profile = new PlayerLadderProfile { Values = value.Normalize(),
                Fields = [PlayerSetting.Group, PlayerSetting.Dollars, PlayerSetting.FullCell, PlayerSetting.VolumeOne,
                    PlayerSetting.VolumeTwo, PlayerSetting.LevelMinimum, PlayerSetting.TradeMinimum] };
            if (value.TradeMinimum > 0 && value.TradeMinimumUnit != null)
            {
                profile.Values = profile.Values with { TapeUnit = value.TradeMinimumUnit == "$" ? PlayerAmountUnit.Dollars : PlayerAmountUnit.Coins };
                profile.Fields.Add(PlayerSetting.TapeUnit);
            }
            Instruments.TryAdd(key, profile);
        }
    }

    private static void SetField(Dictionary<string, PlayerLadderProfile> table, string key, PlayerSetting field,
        PlayerLadderSettings value)
    {
        if (!table.TryGetValue(key, out var profile) || profile == null) table[key] = profile = new();
        profile.Values = profile.Values.Take(field, value);
        profile.Fields.Add(field);
    }

    private static void RemoveField(Dictionary<string, PlayerLadderProfile> table, string[] keys, PlayerSetting field)
    {
        foreach (string key in keys)
        {
            if (!table.TryGetValue(key, out var profile) || profile == null) continue;
            profile.Fields.Remove(field);
            if (profile.Fields.Count == 0) table.Remove(key);
        }
    }

    private static string SourceKey(MarketSource source) => $"{source.Venue}/{source.Segment}";

    private static string SourceKey(string marketKey)
    {
        int separator = marketKey.IndexOf(':');
        if (separator < 0) return "";
        var segment = marketKey.AsSpan(separator).StartsWith(":Futures:", StringComparison.Ordinal) ? Segment.Futures : Segment.Spot;
        return $"{marketKey[..separator]}/{segment}";
    }
}

internal sealed class PlayerLadderProfile
{
    public PlayerLadderSettings Values { get; set; } = new();
    public HashSet<PlayerSetting> Fields { get; set; } = [];

    public PlayerLadderSettings Apply(PlayerLadderSettings settings)
    {
        foreach (var field in Fields) settings = settings.Take(field, Values);
        return settings;
    }
}
