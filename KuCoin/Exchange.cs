using System.Text.Json;
using AlgoTrade.Core;

namespace AlgoTrade.KuCoin;

public sealed class Exchange(Credentials? keys = null, HttpClient? client = null) : IGridExchange, IDisposable
{
    internal const string HedgeAdvice = "Режим позиции изменился. Проверьте KuCoin Futures → Preferences → Position Mode и переподключитесь.";
    private readonly Rest api = new(keys, client);
    private readonly SemaphoreSlim changes = new(1);
    private Feed? feed;
    public void Watch(IEnumerable<string> symbols, Action<string?, string?> changed, Action<OrderNotice>? notice = null)
    {
        feed ??= new Feed(api, changed, keys != null, notice);
        feed.Watch(symbols);
    }
    public bool Ready(string symbol) => feed?.Ready(symbol) == true;
    public Book? Latest(string symbol) => feed?.Latest(symbol);
    public string? FeedError => feed?.Error;
    public void Dispose() => feed?.Dispose();

    private static bool Tradable(JsonElement c) =>
        c.Str("status") == "Open" && c.Str("quoteCurrency") == "USDT" && c.Str("settleCurrency") == "USDT"
        && c.Str("type") == "FFWCSX" && c.Str("marketStage") == "NORMAL" &&
        c.GetProperty("expireDate").ValueKind == JsonValueKind.Null && !c.GetProperty("isInverse").GetBoolean()
        && c.Str("symbol").EndsWith("USDTM", StringComparison.Ordinal);

    private static Contract Parse(JsonElement c)
    {
        if (!Tradable(c)) throw new Rejected("Контракт недоступен для обычной торговли.");
        var result = new Contract(c.Str("symbol"), c.Num("tickSize"), c.Int("lotSize"), c.Num("multiplier"),
            c.Str("turnoverOf24h") == "" ? 0 : c.Num("turnoverOf24h"),
            c.Str("priceChgPct") == "" ? 0 : c.Num("priceChgPct") * 100,
            (int)c.Num("maxLeverage"), c.GetProperty("supportCross").GetBoolean(), c.Int("maxOrderQty"), c.Int("marketMaxOrderQty"));
        if (result.Tick <= 0 || result.Lot <= 0 || result.Multiplier <= 0) throw new IOException("Contract");
        return result;
    }

    public async Task<Contract[]> Contracts()
    {
        var list = await api.Call("/api/v1/contracts/active", auth: false);
        return list.EnumerateArray().Where(Tradable).Select(Parse).ToArray();
    }

    public async Task<Contract> Instrument(string symbol)
    {
        var c = Parse(await api.Call("/api/v1/contracts/" + Uri.EscapeDataString(symbol), auth: false));
        return c.Symbol == symbol ? c : throw new IOException("Symbol");
    }

    public Task<Book> FreshBook(string symbol) => feed?.Latest(symbol, 500) is { } b ? Task.FromResult(b) : Book(symbol);

    public async Task<Book> Book(string symbol)
    {
        var b = await api.Call("/api/v1/ticker?symbol=" + Uri.EscapeDataString(symbol), auth: false);
        if (b.Str("symbol") != symbol) throw new IOException("Ticker");
        feed?.ForgetBook(symbol);
        return new(b.Num("bestBidPrice"), b.Num("bestAskPrice"));
    }

    public async Task<decimal> Balance() =>
        (await api.Call("/api/v1/account-overview?currency=USDT")).Num("availableMargin");

    private async Task<bool> Hedge() =>
        (await api.Call("/api/v2/position/getPositionMode")).Str("positionMode") switch
        {
            "1" => true,
            "0" => false,
            _ => throw new Rejected("Неизвестный режим позиции KuCoin.")
        };

    public async Task<Account> Verify()
    {
        var mode = await api.Call("/api/ua/v2/account/mode", general: true);
        if (mode.Str("selfAccountMode") != "CLASSIC")
            throw new Rejected("Поддерживается только KuCoin Classic. UTA требует отдельного API.");
        var info = await api.Call("/api/v1/user/api-key", general: true);
        if (!info.Str("permission").Split(',', StringSplitOptions.TrimEntries).Contains("Futures", StringComparer.OrdinalIgnoreCase))
            throw new Rejected("У ключа нет разрешения Futures.");
        if (info.Str("uid").Length == 0) throw new IOException("UID");
        return new(info.Str("uid"), await Balance(), await Hedge());
    }

    private async Task<JsonElement> PositionRows(string symbol, bool oneWay)
    {
        var positions = await api.Call("/api/v2/position?symbol=" + Uri.EscapeDataString(symbol));
        foreach (var row in positions.EnumerateArray())
            if (row.Str("symbol") != symbol || (oneWay ? row.Str("positionSide") != "BOTH" : row.Str("positionSide") is not ("LONG" or "SHORT")))
                throw new Rejected(HedgeAdvice);
        return positions;
    }

    public async Task<long> Position(string symbol, Direction side, bool oneWay = false)
    {
        var sizes = await Positions(symbol,oneWay);
        return side == Direction.Long ? sizes.Long : sizes.Short;
    }

    public async Task<(long Long, long Short)> Positions(string symbol, bool oneWay)
    {
        var rows = await PositionRows(symbol,oneWay);
        if (oneWay)
        {
            if (rows.GetArrayLength() > 1) throw new IOException("Multiple net positions");
            long net = rows.GetArrayLength() == 0 ? 0 : rows[0].Int("currentQty");
            return (Math.Max(0,net), Math.Max(0,checked(-net)));
        }
        long Total(Direction side) => rows.EnumerateArray().Where(x => x.Str("positionSide") == side.Value())
            .Sum(x => Math.Abs(x.Int("currentQty")));
        return (Total(Direction.Long),Total(Direction.Short));
    }

    public async Task Prepare(Card card, bool allowChanges)
    {
        await changes.WaitAsync();
        try
        {
            if (await Hedge() == card.OneWay) throw new Rejected(HedgeAdvice);
            string symbol = card.Symbol, suffix = "?symbol=" + Uri.EscapeDataString(symbol);
            var marginMode = card.Margin.ToString().ToUpperInvariant();
            async Task<string> Mode() => (await api.Call("/api/v2/position/getMarginMode" + suffix)).Str("marginMode");
            async Task<decimal> Cross() => (await api.Call("/api/v2/getCrossUserLeverage" + suffix)).Num("leverage");
            async Task EnsureIdle()
            {
                if (!allowChanges) throw new Rejected("Параметры на KuCoin изменились. Проверьте и запустите заново.");
                if ((await PositionRows(symbol,card.OneWay)).EnumerateArray().Any(x => x.Int("currentQty") != 0) ||
                    (await api.Call("/api/v1/orders" + suffix + "&status=active")).Int("totalNum") != 0)
                    throw new Rejected("На контракте есть позиции или заявки. Согласуйте режим и плечо на KuCoin.");
            }
            if (await Mode() != marginMode)
            {
                await EnsureIdle();
                await api.Call("/api/v2/position/changeMarginMode", "POST", new { symbol, marginMode });
                if (await Mode() != marginMode) throw new Rejected("Режим маржи не подтверждён.");
            }
            if (card.Margin == Margin.Cross && await Cross() != card.Leverage)
            {
                await EnsureIdle();
                await api.Call("/api/v2/changeCrossUserLeverage", "POST", new { symbol, leverage = card.Leverage.ToString(System.Globalization.CultureInfo.InvariantCulture) });
                if (await Cross() != card.Leverage) throw new Rejected("Плечо Cross не подтверждено.");
            }
        }
        finally { changes.Release(); }
    }

    private static object Payload(Card card, Direction direction, Order o) => new
    {
        clientOid = o.ClientId, symbol = card.Symbol, marginMode = card.Margin.ToString().ToUpperInvariant(),
        leverage = card.Leverage, positionSide = card.OneWay ? "BOTH" : direction.Value(), side = direction == Direction.Long ? "buy" : "sell",
        type = "limit", size = o.Size, price = o.Price.Number(), timeInForce = "GTC", reduceOnly = false, postOnly = true
    };

    public async Task<int> FreeLevels(string symbol)
    {
        var active = await api.Call("/api/v1/orders?symbol=" + Uri.EscapeDataString(symbol) + "&status=active&pageSize=1");
        return (int)Math.Clamp(100 - active.Int("totalNum"), 0, 100);
    }

    public async Task<Dictionary<string,Snapshot>> OpenGrid(string symbol, Order[] orders)
    {
        var open = await api.Call("/api/v1/orders?symbol=" + Uri.EscapeDataString(symbol) + "&status=active&pageSize=100");
        var expected = orders.ToDictionary(o => o.ClientId);
        var found = new Dictionary<string,Snapshot>();
        foreach (var row in open.GetProperty("items").EnumerateArray())
        {
            var key = row.Str("clientOid");
            if (!expected.TryGetValue(key, out var order)) continue;
            var state = ParseOrder(row, symbol, order);
            if (state.Active) found.Add(key, state);
        }
        return found;
    }

    public async Task CancelGridBatch(string symbol, Order[] orders)
    {
        if (orders.Length is < 2 or > 10 || orders.Any(o => string.IsNullOrWhiteSpace(o.Id)))
            throw new ArgumentException("Expected 2–10 known orders.", nameof(orders));
        await api.Call("/api/v1/orders/multi-cancel", "DELETE", new { orderIdsList = orders.Select(o => o.Id).ToArray() });
    }

    public async Task<Placement[]> SubmitGrid(Card card, Direction direction, Order[] orders, Func<bool> allowed)
    {
        if (orders.Length is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(orders));
        if (orders.Length == 1)
        {
            string id = await Submit(card, direction, orders[0], allowed);
            return [new(orders[0].ClientId, id, null)];
        }
        var rows = await api.Call("/api/v1/orders/multi", "POST",
            orders.Select(o => Payload(card, direction, o)).ToArray(), allowed: allowed);
        // KuCoin may return a mix of successful and refused orders in any order.
        return rows.EnumerateArray().Select(row =>
        {
            string key = row.Str("clientOid"), id = row.Str("orderId"), code = row.Str("code");
            if (row.Str("symbol") != "" && row.Str("symbol") != card.Symbol) return new Placement(key,null,null);
            if (code == "200000" && id != "") return new Placement(key,id,null);
            if (id != "" || code == "200000" || Rest.Uncertain(code, row)) return new Placement(key,null,null);
            return new Placement(key, null, Rest.Refusal(code, row));
        }).ToArray();
    }

    public async Task<string> Submit(Card card, Direction direction, Order o, Func<bool> stillRunning)
    {
        object payload = Payload(card, direction, o);
        if (o.ExitSide is { } leg)
        {
            if (leg != direction || o.Size <= 0 || o.Price < 0) throw new Rejected("Некорректный выход.");
            var close = new Dictionary<string,object>
            {
                ["clientOid"] = o.ClientId, ["symbol"] = card.Symbol,
                ["marginMode"] = card.Margin.ToString().ToUpperInvariant(),
                ["positionSide"] = card.OneWay ? "BOTH" : leg.Value(), ["side"] = leg == Direction.Long ? "sell" : "buy",
                ["type"] = o.MarketExit ? "market" : "limit", ["size"] = o.Size, ["reduceOnly"] = true
            };
            if (!o.MarketExit)
            {
                close["price"] = o.Price.Number();
                close["timeInForce"] = "GTC";
                close["postOnly"] = true;
            }
            payload = close;
        }
        var result = await api.Call("/api/v1/orders", "POST", payload, allowed: stillRunning);
        if (result.Str("orderId").Length == 0 || result.Str("clientOid") != o.ClientId)
            throw new IOException("Confirmation");
        return result.Str("orderId");
    }

    public static Snapshot? ConfirmedCancel(JsonElement row, string symbol, Order order)
    {
        if (order.Id == null || order.MarketExit || row.Str("orderId") != order.Id || row.Str("symbol") != symbol ||
            row.Str("status") != "done" || row.Str("type") != "canceled" || row.Str("remainSize") != "0" ||
            row.Str("clientOid") is { Length: > 0 } key && key != order.ClientId ||
            !long.TryParse(row.Str("size"),out var size) || size != order.Size ||
            !long.TryParse(row.Str("filledSize"),out var filled) || filled != order.Seen ||
            !long.TryParse(row.Str("canceledSize"),out var cancelled) || cancelled != size - filled ||
            !decimal.TryParse(row.Str("price"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var price) || price != order.Price) return null;
        return new(order.Id,filled,order.SeenValue,false);
    }

    public async Task<Snapshot> Lookup(string symbol, Order order)
    {
        if (order.Canceling && feed?.Terminal(symbol,order) is { } done) return done;
        var row = await api.Call("/api/v1/orders/" +
            (order.Id == null ? "byClientOid?clientOid=" + order.ClientId : Uri.EscapeDataString(order.Id)));
        return ParseOrder(row, symbol, order);
    }

    private static Snapshot ParseOrder(JsonElement row, string symbol, Order order)
    {
        if (row.Str("clientOid") != order.ClientId || row.Str("symbol") != symbol ||
            row.Int("size") != order.Size || !order.MarketExit && row.Num("price") != order.Price ||
            order.ExitSide is { } leg && (row.Str("side") != (leg == Direction.Long ? "sell" : "buy") ||
                row.Str("positionSide") != (order.NetPosition ? "BOTH" : leg.Value()) || row.Str("type") != (order.MarketExit ? "market" : "limit")))
            throw new IOException("Order identity");
        bool active = row.GetProperty("isActive").GetBoolean();
        long filled = row.Int("dealSize");
        if (row.Str("filledSize") != "" && row.Int("filledSize") != filled ||
            !active && row.Str("status") is not ("done" or "match" or "filled" or "canceled" or "cancelled"))
            throw new IOException("Inconsistent order");
        return new(row.Str("id"), filled, row.Num("dealValue"), active);
    }

    public async Task Cancel(string symbol, Order order)
    {
        if (string.IsNullOrEmpty(order.Id)) throw new IOException("No order id");
        await api.Call("/api/v1/orders/" + Uri.EscapeDataString(order.Id), "DELETE");
    }

    public async Task CancelPriority(string symbol, Order order, Action sending, bool urgent = true)
    {
        var path = order.Id is { } id ? Uri.EscapeDataString(id) :
            "client-order/" + Uri.EscapeDataString(order.ClientId) + "?symbol=" + Uri.EscapeDataString(symbol);
        await api.Call("/api/v1/orders/" + path, "DELETE", sending: sending, priority: urgent);
    }
}
