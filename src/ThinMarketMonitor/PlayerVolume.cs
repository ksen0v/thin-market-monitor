namespace ThinMarketMonitor;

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

    public PlayerAmountUnit Unit(PlayerAmountUnit unit) => unit == PlayerAmountUnit.Coins ||
        unit == PlayerAmountUnit.Auto && !CanShowDollars ? PlayerAmountUnit.Coins : PlayerAmountUnit.Dollars;

    public string Label(PlayerAmountUnit unit) => Unit(unit) == PlayerAmountUnit.Dollars ? "$" : CoinUnit;

    public double Amount(decimal price, decimal size, PlayerAmountUnit unit) =>
        Unit(unit) == PlayerAmountUnit.Dollars ? Dollars(price, size) : Coins(price, size);

    public bool Retain(PlayerPrint print, decimal minimum) => minimum <= 0 || Budget(print.Price, print.Size) >= (double)minimum;

    // Futures with a fixed quote face value reduce the position by face value, even when the coin equivalent changes.
    public double PositionSize(decimal price, double coins) => Inverse ? coins * (double)price : coins;
    public double EntryCost(decimal price, double size) => Inverse ? size / (double)price : size * (double)price;
    public decimal AverageEntry(double size, double cost) => (decimal)(Inverse ? size / cost : cost / size);

    public PlayerSimPosition MarkPosition(PlayerSide side, double size, decimal entry, decimal? exit)
    {
        double mark = (double)(exit ?? entry);
        int denomination = ExchangeApi.PriceDenomination(Market);
        double coins = Inverse ? size / mark : size;
        double entryCoins = Inverse ? size / (double)entry : size;
        double? dollars = CanShowDollars ? coins * mark / denomination : null;
        double? profit = exit is { } price
            ? (side == PlayerSide.Buy ? 1 : -1) * entryCoins * (double)(price - entry) / denomination : null;
        return new(side, entry, exit, coins, dollars, profit, CanShowDollars ? "$" : Market.Quote);
    }
}
