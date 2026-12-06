using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace ThinMarketMonitor;

internal sealed record PlayerShortcut(Key Key, ModifierKeys Modifiers)
{
    public bool Matches(KeyEventArgs e) => !e.IsRepeat && Key == ActualKey(e) && Modifiers == Keyboard.Modifiers;
    public string Label => Modifiers == ModifierKeys.None ? Key.ToString() : $"{Modifiers.ToString().Replace(", ", "+")}+{Key}";
    public static Key ActualKey(KeyEventArgs e) => e.Key == Key.System ? e.SystemKey : e.Key;
}

internal static class PlayerAppearance
{
    private static readonly Lazy<Dictionary<string, FontFamily>> installedFonts = new(() => Fonts.SystemFontFamilies
        .DistinctBy(font => font.Source, StringComparer.CurrentCultureIgnoreCase)
        .ToDictionary(font => font.Source, StringComparer.CurrentCultureIgnoreCase));

    public static IEnumerable<string> FontNames => installedFonts.Value.Keys.Order(StringComparer.CurrentCultureIgnoreCase);

    public static FontFamily BookFont(string? family) =>
        family != null && installedFonts.Value.TryGetValue(family, out var font)
            ? font : (FontFamily)Application.Current.FindResource("TerminalFont");

    public static string Ticker(Market market)
    {
        if (market.Contract == null) return $"{market.Base}/{market.Quote}";
        string asset = market.Contract.NativeBase is { Length: > 0 } native && native != "XBT" ? native : market.Base;
        return asset + market.Quote;
    }

    public static readonly IReadOnlyDictionary<PlayerSetting, (string Label, string Hex)> Colors =
        new Dictionary<PlayerSetting, (string, string)>
        {
            [PlayerSetting.TapeColor] = ("Фон панели", "#27292B"),
            [PlayerSetting.BookColor] = ("Фон стакана", "#393B3D"),
            [PlayerSetting.FillColor] = ("Полоса объёма", "#919395"),
            [PlayerSetting.TierOneColor] = ("Плотность 1", "#FFC542"),
            [PlayerSetting.TierTwoColor] = ("Плотность 2", "#CC83ED"),
            [PlayerSetting.TierThreeColor] = ("Плотность 3", "#52AFBE"),
            [PlayerSetting.TierFourColor] = ("Плотность 4", "#DB8276"),
            [PlayerSetting.BestBidColor] = ("Лучшая покупка", "#369F68"),
            [PlayerSetting.BestAskColor] = ("Лучшая продажа", "#D16858"),
            [PlayerSetting.BuyPrintColor] = ("Принт покупки", "#48AF70"),
            [PlayerSetting.SellPrintColor] = ("Принт продажи", "#DF7D69"),
            [PlayerSetting.HoverColor] = ("Подсветка строки", "#8E54CE"),
        };

    public static Brush Brush(PlayerLadderSettings settings, PlayerSetting field) => DensityTint.Read(settings.Color(field));

    public static Brush Ink(Brush fill)
    {
        if (fill is not SolidColorBrush solid) return Brushes.White;
        var color = solid.Color;
        double luminance = .2126 * Channel(color.R) + .7152 * Channel(color.G) + .0722 * Channel(color.B);
        return luminance > .179 ? Brushes.Black : Brushes.White;

        static double Channel(byte component)
        {
            double s = component / 255d;
            return s <= .04045 ? s / 12.92 : Math.Pow((s + .055) / 1.055, 2.4);
        }
    }

    public static string Price(decimal price, PlayerLadderSettings options)
    {
        string full = PlayerLadder.Number(price);
        if (options.CompactPrices && full.StartsWith("0.", StringComparison.Ordinal))
        {
            int leading = 0;
            while (2 + leading < full.Length && full[2 + leading] == '0') leading++;
            if (leading > 0)
                return $"({leading}){full.Substring(2 + leading, Math.Min(Math.Max(1, options.PriceDecimals), full.Length - 2 - leading))}";
        }
        decimal rounded = decimal.Round(price, options.PriceDecimals, MidpointRounding.AwayFromZero);
        return rounded == 0 && price != 0 ? full : PlayerLadder.Number(rounded);
    }

    public static string LadderPrice(decimal price, int decimals, bool compact)
    {
        decimal rounded = decimal.Round(price, decimals, MidpointRounding.AwayFromZero);
        string label = rounded.ToString($"F{decimals}", CultureInfo.InvariantCulture);
        if (!compact || rounded <= 0 || rounded >= .1m) return label;
        int zeros = FractionLeadingZeros(rounded);
        return $"({zeros}){label[(2 + zeros)..]}";
    }

    public static int LadderPriceDecimals(decimal tick, decimal? bid, decimal? ask, PlayerLadderSettings options)
    {
        decimal lowestQuote = bid ?? ask ?? 0;
        if (ask is { } sell) lowestQuote = Math.Min(lowestQuote, sell);
        int limit = options.CompactPrices && lowestQuote is > 0 and < .1m
            ? Math.Min(28, Math.Max(1, options.PriceDecimals) + FractionLeadingZeros(lowestQuote))
            : options.PriceDecimals;
        int tickDecimals = DecimalPlaces(tick);
        int quoteDecimals = Math.Max(DecimalPlaces(bid ?? 0), DecimalPlaces(ask ?? 0));
        // A display limit must not erase the exchange tick or turn a positive quote into zero.
        int precision = Math.Max(tickDecimals, Math.Min(limit, quoteDecimals));
        if (RoundsToZero(bid, precision) || RoundsToZero(ask, precision)) precision = Math.Max(precision, quoteDecimals);
        if (bid is { } b && ask is { } a && a != b)
            while (precision < 28 && decimal.Round(a, precision, MidpointRounding.AwayFromZero) ==
                decimal.Round(b, precision, MidpointRounding.AwayFromZero))
                precision++;
        return precision;

        static bool RoundsToZero(decimal? quote, int decimals) =>
            quote is > 0 && decimal.Round(quote.Value, decimals, MidpointRounding.AwayFromZero) == 0;
    }

    private static int DecimalPlaces(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        int scale = (bits[3] >> 16) & 0xFF;
        while (scale > 0 && decimal.Round(value, scale - 1) == value) scale--;
        return scale;
    }

    private static int FractionLeadingZeros(decimal value)
    {
        int zeros = 0;
        while (value < .1m)
        {
            value *= 10;
            zeros++;
        }
        return zeros;
    }

    public static string Amount(double value) => PlayerLadder.Compact(value);

    public static string LimitAmount(double value) =>
        PlayerLadder.Compact(Math.Round(value, MidpointRounding.AwayFromZero));
}
