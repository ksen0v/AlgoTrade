using System.Text.Json.Serialization;

namespace AlgoTrade.Core;

public enum BinanceMarket { Futures, Spot }
public sealed record OrderNotice(string Symbol, string Id, string ClientId, long Filled, DateTimeOffset? MatchedAt = null);

public sealed record SpreadOptions
{
    public BinanceMarket Market { get; init; }
    public string Pair { get; init; } = "";
    public bool AutoLimit { get; init; }
    public bool MarketOnTimeout { get; init; }
    public decimal ReturnSeconds { get; init; } = 1;
    public decimal Tolerance { get; init; } = .05m;

    public static string DefaultPair(string symbol) => symbol == "XBTUSDTM" ? "BTCUSDT" : symbol[..^1];

    public void Validate()
    {
        if (!Enum.IsDefined(Market) || Pair.Length is < 5 or > 32 ||
            !Pair.EndsWith("USDT", StringComparison.Ordinal) || !Pair.All(char.IsAsciiLetterOrDigit))
            throw new Rejected("Проверьте пару Binance, например BTCUSDT.");
        if (ReturnSeconds is < .1m or > 3600 || Tolerance is < 0 or >= 100)
            throw new Rejected("Окно от 0,1 до 3600 с, допуск от 0 до 100% (не включая 100).");
    }
}

public readonly record struct DepthLevel(decimal Price, long Size);
public sealed record MarketDepth(long Sequence, DepthLevel[] Bids, DepthLevel[] Asks, DateTimeOffset? At = null)
{
    public Book Top => new(Bids[0].Price, Asks[0].Price);
    public decimal Mid => (Bids[0].Price + Asks[0].Price) / 2;
}

public sealed record LiquidityZone(decimal Start, decimal Price, decimal Ahead, decimal Depth);

public sealed class SpreadLeg
{
    public Order? Entry { get; set; }
    public ExitProgress Exit { get; init; } = new();
    public long Reserve { get; set; }
    public decimal ReferenceMid { get; set; }
    public DateTimeOffset? FirstFill { get; set; }
    public bool Returned { get; set; }
    public bool TimedOut { get; set; }
    [JsonIgnore] public LiquidityZone? Zone { get; set; }
}

public sealed class SpreadState
{
    public SpreadLeg Long { get; init; } = new();
    public SpreadLeg Short { get; init; } = new();
    public SpreadLeg Leg(Direction side) => side == Direction.Long ? Long : Short;
    [JsonIgnore] public IEnumerable<Order> Entries => new[] { Long.Entry, Short.Entry }.OfType<Order>();
    [JsonIgnore] public IEnumerable<Order> Exits => new[] { Long.Exit.Live, Short.Exit.Live }.OfType<Order>();
    [JsonIgnore] public bool Entered => Long.FirstFill != null || Short.FirstFill != null;
}

public static class SpreadPricing
{
    public static bool Allowed(Direction side, decimal price, Book book, decimal offset) =>
        price > 0 && (side == Direction.Long ? price <= book.Bid * (1 - offset / 100)
            : price >= book.Ask * (1 + offset / 100));

    public static LiquidityZone? Find(Contract contract, MarketDepth book, Direction side,
        decimal offset, IEnumerable<Order> own)
    {
        bool buy = side == Direction.Long;
        var levels = buy ? book.Bids : book.Asks;
        var reserved = own.GroupBy(o => o.Price).ToDictionary(g => g.Key, g => g.Sum(o => o.Size - o.Seen));
        decimal ahead = 0, prior = 0, first = 0, start = 0;
        foreach (var level in levels)
        {
            long quantity = level.Size - reserved.GetValueOrDefault(level.Price);
            if (quantity <= 0) continue;
            decimal value = level.Price * quantity * contract.Multiplier;
            if (prior > 0 && Math.Min(first, value) >= 2 * prior && ahead * 2 <= first + value)
            {
                var ticks = start / contract.Tick;
                var price = (buy ? decimal.Floor(ticks) + 1 : decimal.Ceiling(ticks) - 1) * contract.Tick;
                if (Allowed(side,price,book.Top,offset))
                    return new(start,price,ahead,first + value);
            }
            ahead += first;
            prior = first;
            first = value;
            start = level.Price;
        }
        return null;
    }

    public static decimal? Inside(Book book, decimal tick, Direction side)
    {
        var price = side == Direction.Long ? book.Ask - tick : book.Bid + tick;
        return price > book.Bid && price < book.Ask && price % tick == 0 ? price : null;
    }
}
