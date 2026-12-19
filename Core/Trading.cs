using System.Text.Json.Serialization;

namespace AlgoTrade.Core;

public enum Direction { Long, Short }
public enum Margin { Cross, Isolated }
public enum Partial { Remainder, NewOrder }
public enum Intent { Off, Run, Stop, Observe }

public record Parameters(Direction Side, decimal Notional, decimal Offset, decimal Threshold,
    Partial Partial, bool Repeat, decimal? Early)
{
    public void Validate()
    {
        if (Notional <= 0 || Offset is < 0 or >= 100 || Threshold <= 0 || Early is <= 0 or >= 100)
            throw new Rejected("Проверьте номинал, отступ и пороги. Ранний сигнал должен быть между 0 и 100%.");
    }
}

public record Contract(string Symbol, decimal Tick, long Lot, decimal Multiplier, decimal Volume,
    decimal Change, int MaxLeverage, bool Cross, long MaxSize, long MarketMaxSize = long.MaxValue);
public record Book(decimal Bid, decimal Ask)
{
    public decimal Reference(Direction side) => Bid > 0 && Ask >= Bid
        ? side == Direction.Long ? Bid : Ask : throw new IOException("BBO");
}

public record Order(string ClientId, decimal Reference, decimal Price, long Size, decimal Multiplier)
{
    public Direction? ExitSide { get; init; }
    public bool NetPosition { get; init; }
    public long EntryCount { get; init; }
    [JsonIgnore] public bool MarketExit => ExitSide != null && Price == 0;
    public string? Id { get; set; }
    public long Seen { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public long Reported { get; set; }
    public decimal SeenValue { get; set; }
    public bool Canceling { get; set; }
    public int Attempts { get; set; }
}
public record Snapshot(string Id, long Filled, decimal Value, bool Active);
public record Account(string Uid, decimal Available, bool Hedge);
public sealed class Rejected(string message) : Exception(message);

public sealed class Card
{
    public required string Symbol { get; init; }
    public bool OneWay { get; set; }
    public Margin Margin { get; set; }
    public int Leverage { get; set; } = 1;
    public List<Rule> Rules { get; init; } = [];
}

public sealed class Rule
{
    public required Parameters Config { get; set; }
    public Intent Intent { get; set; }
    public Order? Order { get; set; }
    public GridOptions? Grid { get; set; }
    public GridState? Basket { get; set; }
    public GridPlan? Suggested { get; set; }
    public int? ApprovedCount { get; set; }
    public ExitOptions? Exit { get; set; }
    public ExitProgress? Closing { get; set; }
    public SpreadOptions? Spread { get; set; }
    public SpreadState? Capture { get; set; }
    [JsonIgnore] public bool HasOrders => HasEntries || Closing?.Live != null || Capture?.Exits.Any() == true;
    [JsonIgnore] public IEnumerable<Order> ActiveOrders => Capture != null ? Entries.Concat(Capture.Exits) :
        Closing?.Live is { } close ? Entries.Append(close) : Entries;
    [JsonIgnore] public bool HasEntries => Order != null || Basket?.Levels.Any(l => l.Live != null) == true || Capture?.Entries.Any() == true;
    [JsonIgnore] public IEnumerable<Order> Entries => Capture != null ? Capture.Entries : Order != null ? [Order] :
        Basket?.Levels.Select(x => x.Live).OfType<Order>() ?? [];
    public long Target { get; set; }
    public long Filled { get; set; }
    public decimal FilledValue { get; set; }
    public decimal PreviousValue { get; set; }
    public bool EarlySent { get; set; }
    public bool Waiting { get; set; }
    public DateTimeOffset? FlatSince { get; set; }
    public string Status { get; set; } = "Остановлена";
    public List<string> History { get; init; } = [];
    [JsonIgnore] public bool Locked => Intent != Intent.Off || HasOrders;
    [JsonIgnore] public string Side => Spread != null ? "Сбор спреда" : Config.Side == Direction.Long ? "Лонг" : "Шорт";
    public void Log(string text)
    {
        History.Insert(0, $"{DateTime.Now:HH:mm:ss}   {text}");
        if (History.Count > 60) History.RemoveAt(60);
    }

    public void ResetCycle(bool keepExit = false)
    {
        if (!keepExit) Closing = Exit == null ? null : new();
        Capture = Spread == null ? null : new();
        Basket = null;
        Suggested = null;
        ApprovedCount = null;
        Target = Filled = 0;
        FilledValue = 0;
        EarlySent = Waiting = false;
        FlatSince = null;
    }
}

public interface IExchange
{
    bool Ready(string symbol);
    Task<Contract> Instrument(string symbol);
    Task<Book> Book(string symbol);
    Task<Book> FreshBook(string symbol) => Book(symbol);
    Task Prepare(Card card, bool allowChanges);
    Task<long> Position(string symbol, Direction side, bool oneWay = false);
    Task<string> Submit(Card card, Direction side, Order order, Func<bool> stillRunning);
    Task<Snapshot> Lookup(string symbol, Order order);
    Task Cancel(string symbol, Order order);
    Task CancelPriority(string symbol, Order order, Action sending, bool urgent = true)
    {
        sending();
        return Cancel(symbol,order);
    }
    async Task<(long Long, long Short)> Positions(string symbol, bool oneWay) =>
        (await Position(symbol, Direction.Long, oneWay), await Position(symbol, Direction.Short, oneWay));
}

public static class Pricing
{
    public static Order Calculate(Contract c, Book book, Parameters p, long remaining)
    {
        p.Validate();
        var reference = book.Reference(p.Side);
        var buy = p.Side == Direction.Long;
        var ticks = reference * (1 + (buy ? -p.Offset : p.Offset) / 100) / c.Tick;
        var price = (buy ? decimal.Floor(ticks) : decimal.Ceiling(ticks)) * c.Tick;
        return AtPrice(c, reference, price, p.Notional, remaining);
    }

    public static Order AtPrice(Contract c, decimal reference, decimal price, decimal notional, long remaining = 0)
    {
        if (price <= 0) throw new Rejected("Цена меньше одного тика.");
        var lotValue = c.Lot * price * c.Multiplier;
        var size = remaining > 0 ? remaining : decimal.Floor(notional / lotValue) * c.Lot;
        if (size < c.Lot) throw new Rejected($"Минимум один лот ≈ {lotValue:G8} USDT.");
        if (size % c.Lot != 0 || size > c.MaxSize)
            throw new Rejected("Объём вне шага или лимита контрактов KuCoin.");
        return new(Guid.NewGuid().ToString("N"), reference, price, (long)size, c.Multiplier);
    }

    public static bool Moved(Order o, Book b, Parameters p) =>
        Math.Abs(b.Reference(p.Side) - o.Reference) * 100 >= p.Threshold * o.Reference;
}
