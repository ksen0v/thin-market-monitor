namespace ThinMarketMonitor;

internal sealed record PlayerLadderSettings(int Group = 1, bool Dollars = false, decimal TradeMinimum = 0,
    decimal FullCell = 10_000, decimal VolumeOne = 5_000, decimal VolumeTwo = 25_000, double? Width = null,
    string? TradeMinimumUnit = null, decimal LevelMinimum = 0)
{
    public static readonly int[] Groups = [1, 2, 5, 10, 25];

    public PlayerLadderSettings Normalize() => this with
    {
        Group = Groups.Contains(Group) ? Group : 1,
        TradeMinimum = Math.Max(0, TradeMinimum),
        LevelMinimum = Math.Max(0, LevelMinimum),
        FullCell = FullCell > 0 ? FullCell : 10_000,
        VolumeOne = Math.Max(0, VolumeOne),
        VolumeTwo = Math.Max(0, VolumeTwo),
        Width = Width is { } width && double.IsFinite(width) ? Math.Clamp(width, 208, 560) : null
    };
}

internal readonly struct PlayerVolume(PlayerMarket source)
{
    private Market Market => source.Market;
    private double Multiplier => Market.Venue == Venue.Lighter ? 1 : Market.Contract?.Multiplier ?? 1;
    private bool ConvertsToCoins => double.IsFinite(Multiplier) && Multiplier > 0;
    private bool Inverse => Market.Contract?.Unit == QuantityUnit.Quote;
    public bool CanShowDollars => ConvertsToCoins && UsdQuotes.Supported(Market.Quote) && Market.Identifiers?.TrustedUsdQuote != false;
    public string CoinUnit => ConvertsToCoins ? Market.Base : source.Quantity;
    public string FilterUnit => CanShowDollars ? "$" : CoinUnit;
    public string RecordingPreference => CanShowDollars ? Market.Key : $"{Market.Key}|{CoinUnit}";

    public double Dollars(decimal price, decimal size) => CanShowDollars
        ? Market.Venue == Venue.Lighter ? (double)size * (double)price : Market.Turnover((double)size, (double)price)
        : 0;

    public double Coins(decimal price, decimal size)
    {
        if (!ConvertsToCoins) return (double)size;
        double coinSize = (double)size * Multiplier;
        if (Inverse) coinSize = price > 0 ? coinSize / (double)price : 0;
        return coinSize * ExchangeApi.PriceDenomination(Market);
    }

    public double Budget(decimal price, decimal size) => CanShowDollars ? Dollars(price, size) : Coins(price, size);

    public bool Retain(PlayerPrint print, decimal minimum) => minimum <= 0 || Budget(print.Price, print.Size) >= (double)minimum;
}
