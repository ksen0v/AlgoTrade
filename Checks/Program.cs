using AlgoTrade.Core;
using AlgoTrade.KuCoin;
using System.Net;
using System.Text;
using System.Text.Json;

if (args.SequenceEqual(["--spread-public"]))
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(24));
    int books = 0, spot = 0, futures = 0;
    await Task.WhenAll(
        SpreadStreams.Depth("XBTUSDTM", b =>
        {
            if (b == null) Console.WriteLine("KuCoin L2 disconnected");
            else if (++books == 1) Console.WriteLine($"{b.Top} {b.Sequence} {b.Bids.Length}/{b.Asks.Length}");
        }, timeout.Token, Console.WriteLine),
        SpreadStreams.Binance("BTCUSDT", BinanceMarket.Spot, p => { if (p > 0) spot++; },timeout.Token),
        SpreadStreams.Binance("BTCUSDT", BinanceMarket.Futures, p => { if (p > 0) futures++; },timeout.Token));
    Console.WriteLine($"KuCoin L2 {books}, Binance Spot {spot}, Futures {futures}");
    Check(books > 1 && spot > 1 && futures > 1,"public spread feeds");
    return;
}

if (args.SequenceEqual(["--public"]))
{
    using var market = new Exchange();
    var contracts = await market.Contracts();
    var btc = await market.Instrument("XBTUSDTM");
    var quote = await market.Book(btc.Symbol);
    Console.WriteLine($"{contracts.Length} contracts | {btc} | {quote}");
    Check(contracts.Count(c => c.Symbol == btc.Symbol) == 1 && quote.Bid > 0, "KuCoin public");
    market.Watch([btc.Symbol], (_,_) => { });
    for (int i = 0; i < 80 && market.Latest(btc.Symbol) == null; i++) await Task.Delay(250);
    var bbo = market.Latest(btc.Symbol);
    Console.WriteLine(bbo?.ToString() ?? market.FeedError);
    Check(bbo is { Bid: > 0 } && bbo.Ask >= bbo.Bid, "public WebSocket BBO");
    return;
}

static void Check(bool ok, string name)
{
    if (!ok) throw new Exception("FAILED " + name);
    Console.WriteLine("OK " + name);
}
var p = new Parameters(Direction.Long, 100, 0, .5m, Partial.Remainder, false, 20);
var instrument = new Contract("XBTUSDTM", .1m, 1, .01m, 0, 0, 125, true, 100000);
var offers = new Book(100.02m, 100.03m);
var buy = Pricing.Calculate(instrument, offers, p with { Offset = .2m }, 0);
var sell = Pricing.Calculate(instrument, offers, p with { Offset = .2m, Side = Direction.Short }, 0);
Check(buy.Price == 99.8m && sell.Price == 100.3m && sell.Size == 99, "outward ticks and ask/bid");
Check(Pricing.Calculate(instrument with { Lot = 7 }, offers, p, 0).Size == 98, "lot rounding");
Check(!Pricing.Moved(buy, new(100.5m, 150), p) && Pricing.Moved(buy, new(99.5m, 100), p), "both directions on bid");
var gridContract = instrument with { Tick = .01m, Multiplier = .001m };
var grid = GridPlan.Calculate(gridContract, new(100, 101), Direction.Long, 2, 3, 100, 5);
Check(grid.Reference == 100 && grid.Levels.Select(x => x.Price).SequenceEqual([98m, 97.75m, 97.5m, 97.25m, 97m]),
    "grid long uses one bid and includes both bounds");
Check(grid.Actual <= 100 && grid.Unallocated < .098m && grid.Levels.All(x => Math.Abs(x.Value - 20) < .098m),
    "grid equal nominal allocation with a shared cap");
var shorts = GridPlan.Calculate(gridContract with { Lot = 3 }, new(99, 100), Direction.Short, 2, 3, 100, 5);
Check(shorts.Reference == 100 && shorts.Levels.Select(x => x.Price).SequenceEqual([102m, 102.25m, 102.5m, 102.75m, 103m])
    && shorts.Levels.All(x => x.Size % 3 == 0) && shorts.Actual <= 100, "grid short uses ask and lot step");
foreach (var side in new[] { Direction.Long, Direction.Short })
{
    for (int n = 2; n <= 50; n++)
    {
        var plan = GridPlan.Calculate(gridContract, offers, side, 2, 3, 100, n);
        if (plan.Actual > 100 || plan.Levels.Select(x => x.Price).Distinct().Count() != n ||
            plan.Levels.Any(x => x.Price % gridContract.Tick != 0 || x.Size <= 0 ||
                Math.Abs(x.Price - plan.Reference) * 100 / plan.Reference is < 2m or > 3m))
            throw new Exception($"Invalid grid for {side} / {n}");
    }
    Check(true, $"grid {side} tick bounds and distinct prices for 2–50 levels");
}
try { GridPlan.Calculate(instrument, offers, Direction.Long, 2, 2.01m, 100, 5); throw new Exception("Duplicate levels"); }
catch (Rejected) { Check(true, "grid cannot collapse into one tick"); }
try { GridPlan.Calculate(instrument, offers, Direction.Short, 2, 3, 1, 5); throw new Exception("Zero lot"); }
catch (Rejected) { Check(true, "grid cannot contain zero quantity"); }

var fixture = new Fixture(p);
var (r, engine, api) = (fixture.Rule, fixture.Engine, fixture.Api);
engine.Start();
await engine.Tick();
Check(api.Submits == 1 && fixture.LastSaved.Contains(r.Order!.ClientId), "first order persisted");
api.Fill = 30;
engine.Invalidate();
await engine.Tick(new(100.3m, 101));
engine.Invalidate();
await engine.Tick(new(100.4m, 101));
Check(r.Filled == 30 && fixture.Alerts == 1 && api.Cancels == 0, "replayed partial, one early alert");
api.OnCancel = () => { api.Fill = 40; api.Quote = new(101,102); };
await engine.Tick(new(100.5m, 101));
Check(api.Submits == 2 && r.Order != null && r.Filled == 40, "same tick replacement after confirmed cancel and late fill");
Check(r.Order?.Size == 60 && r.Order.Reference == 101, "reprice remaining contracts using new BBO");
api.Fill = 60;
await engine.Tick();
Check(r.Filled == 100 && !r.Locked && fixture.Alerts == 2, "cumulative full fill");

foreach (var complete in new[] { false, true })
{
    var t = new Fixture(p with { Partial = Partial.NewOrder });
    t.Engine.Start();
    await t.Engine.Tick();
    t.Api.Fill = 30;
    t.Api.OnCancel = () => t.Api.Fill = complete ? 100 : 35;
    await t.Engine.Tick();
    await t.Engine.Tick();
    Check(complete ? !t.Rule.Locked && t.Api.Submits == 1 :
        t.Rule.Order?.Size == 100 && t.Rule.PreviousValue == 35 && t.Api.Submits == 2,
        complete ? "full during cancel prevents new order" : "new notional only after confirmed partial cancel");
}

var lost = new Fixture(p);
lost.Api.Timeout = true;
lost.Engine.Start();
await lost.Engine.Tick();
var recovered = JsonSerializer.Deserialize<Rule>(lost.LastSaved)!;
var restored = new Engine(lost.Card, recovered, lost.Api, () => { }, (_, _) => { }, lost.Clock);
lost.Api.Online = false;
await restored.Tick(new(80, 90));
Check(lost.Api.Submits == 1 && lost.Api.Cancels == 0 && recovered.Order?.Id != null, "lost ACK / restart / offline");
lost.Clock.Step();
lost.Api.Online = true;
lost.Api.Hold = true;
restored.Stop();
for (int i = 0; i < 4; i++) { lost.Clock.Step(); await restored.Tick(); }
Check(lost.Api.Cancels == 4 && recovered.Intent == Intent.Stop, "stop retries beyond three");
lost.Api.Hold = false;
lost.Api.Fill = 100;
lost.Clock.Step();
await restored.Tick();
Check(!recovered.Locked && recovered.Filled == 100 && lost.Api.Submits == 1, "stop fill, no replacement");

var wait = new Fixture(p with { Repeat = true });
wait.Engine.Start();
await wait.Engine.Tick();
wait.Api.Fill = 100;
wait.Api.Qty = 10;
await wait.Engine.Tick();
wait.Clock.Step();
await wait.Engine.Tick();
Check(wait.Rule.Waiting && wait.Api.Submits == 1, "wait for direction flat");
wait.Api.Qty = 0;
wait.Clock.Step();
await wait.Engine.Tick();
Check(wait.Api.Submits == 1, "no repeat on first zero");
wait.Clock.Step();
await wait.Engine.Tick();
Check(wait.Api.Submits == 2, "flat confirmed");

var stop = new Fixture(p);
stop.Engine.Start();
stop.Api.Delayed = new();
var pending = stop.Engine.Tick();
await stop.Engine.Tick();
stop.Engine.Stop();
stop.Api.Delayed.SetResult();
await pending;
await stop.Engine.Tick();
Check(!stop.Rule.Locked && stop.Api.Submits == 0, "stop preempts pending preparation");
var cancel = new Fixture(p);
cancel.Engine.Start();
await cancel.Engine.Tick();
cancel.Api.Hold = true;
cancel.Engine.Stop();
for (int i = 0; i < 5; i++) { cancel.Clock.Step(); await cancel.Engine.Tick(); }
Check(cancel.Loud == 1 && cancel.Api.Submits == 1, "one audible emergency alert");

var refused = new Fixture(p);
refused.Api.Reject = true;
refused.Engine.Start();
await refused.Engine.Tick();
Check(!refused.Rule.Locked, "definitive rejection");
refused.Api.Reject = false;
refused.Engine.Start();
await refused.Engine.Tick();
Check(refused.Rule.Order != null, "manual retry");

var stopping = new Fixture(p);
stopping.Engine.Start();
await stopping.Engine.Tick();
stopping.Engine.Stop();
var pendingStop = JsonSerializer.Deserialize<Rule>(stopping.LastSaved)!;
var recoveredStop = new Engine(stopping.Card, pendingStop, stopping.Api, () => { }, (_,_) => { });
await recoveredStop.Tick(new Book(80, 90));
Check(!pendingStop.Locked && stopping.Api.Cancels == 1 && stopping.Api.Submits == 1, "persisted stop wins on restart");

var shared = new Multi();
var card = new Card { Symbol = "XBTUSDTM" };
var up = new Rule { Config = p };
var down = new Rule { Config = p with { Side = Direction.Short } };
card.Rules.AddRange([up, down]);
var longBot = new Engine(card, up, shared, () => {}, (_,_) => {});
var shortBot = new Engine(card, down, shared, () => {}, (_,_) => {});
longBot.Start();
shortBot.Start();
await Task.WhenAll(longBot.Tick(), shortBot.Tick());
Check(shared.Orders.Count == 2 && up.Order?.Reference == 100 && down.Order?.Reference == 101, "independent entries on one contract");
longBot.Stop();
await Task.WhenAll(longBot.Tick(), shortBot.Tick());
Check(shared.Orders.Count == 1 && shared.Orders[down.Order!.ClientId] == Direction.Short && down.Locked, "scoped cancellation");
shortBot.Detach();
await shortBot.Tick(new Book(115, 116));
Check(shared.Orders.Count == 1 && down.Intent == Intent.Observe, "leave active does not reprice");

var hold = new Fixture(p);
hold.Engine.Start();
await hold.Engine.Tick();
hold.Api.Hold = true;
await hold.Engine.Tick(new Book(110, 111));
hold.Clock.Step();
await hold.Engine.Tick(new Book(119, 120));
Check(hold.Api.Submits == 1 && hold.Api.Cancels == 2, "no replacement while cancel pending");

await GridChecks.Run(Check);
try { await SpreadChecks.Run(Check); }
catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; return; }

var handler = new Recorded();
using var adapter = new Exchange(new Credentials { Key = "sample", Secret = "sample", Passphrase = "sample" }, new HttpClient(handler));
var account = await adapter.Verify();
Check(account.Hedge && handler.Writes == 0 && account.Available == 10m, "signed verification reads only");
handler.Classic = false;
try { await adapter.Verify(); throw new Exception(); } catch (Rejected) { Check(handler.Writes == 0, "UTA blocked"); }
handler.Classic = true;
handler.Hedge = false;
try { await adapter.Prepare(stop.Card, true); throw new Exception(); } catch (Rejected) { Check(handler.Writes == 0, "unexpected switch from Hedge to One-Way blocked"); }
handler.Hedge = true;
await adapter.Prepare(stop.Card, true);
await adapter.Submit(stop.Card, Direction.Short, sell, () => true);
Check(handler.Writes == 1, "short side and post-only JSON");

Check(await adapter.FreeLevels(stop.Card.Symbol) == 96, "available grid capacity counts existing orders");
Order[] batch = [new("aa", 100, 98, 10, .01m), new("bb", 100, 97.5m, 10, .01m), new("cc", 100, 97, 10, .01m)];
var results = await adapter.SubmitGrid(stop.Card, Direction.Long, batch, () => true);
Check(handler.Writes == 2 && results.Single(x => x.ClientId == "aa") is { Id: "123", Refusal: null } &&
    results.Single(x => x.ClientId == "bb") is { Refusal: not null, Id: null } &&
    results.Single(x => x.ClientId == "cc") is { Refusal: null, Id: null }, "batch JSON, mixed response, duplicate ID remains uncertain");
var openGrid = await adapter.OpenGrid(stop.Card.Symbol, batch);
Check(openGrid.Count == 1 && openGrid["aa"] is { Id: "123", Filled: 3, Value: 2.94m },
    "bulk reconciliation ignores unrelated orders and missing levels");
await adapter.CancelGridBatch(stop.Card.Symbol, [batch[0] with { Id = "123" }, batch[2] with { Id = "456" }]);
Check(handler.Writes == 3, "batch DELETE uses only the requested IDs");
var closeLong = new Order("close-long",101,101,2,.01m) { ExitSide = Direction.Long };
await adapter.Submit(stop.Card,Direction.Long,closeLong,() => true);
Check(handler.Writes == 4, "Hedge close sells LONG with reduceOnly and postOnly");
handler.Hedge = false;
var netCard = new Card { Symbol = "XBTUSDTM", OneWay = true };
await adapter.Prepare(netCard,true);
await adapter.Submit(netCard,Direction.Short,sell,() => true);
Check(handler.Writes == 5 && await adapter.Position(netCard.Symbol,Direction.Short,true) == 7 &&
    await adapter.Position(netCard.Symbol,Direction.Long,true) == 0, "One-Way signed net position and BOTH entry can reverse");
var closeShort = new Order("close-short",0,0,3,.01m) { ExitSide = Direction.Short, NetPosition = true };
await adapter.Submit(netCard,Direction.Short,closeShort,() => true);
Check(handler.Writes == 6, "One-Way market buy reduces short with no limit price");
var response = await adapter.Lookup(netCard.Symbol,closeShort);
Check(response is { Active: false, Filled: 3 }, "market execution confirms by clientOid with no quoted price");
bool sent = false;
await adapter.CancelPriority(netCard.Symbol,closeShort,() => sent = true);
Check(sent && handler.Writes == 7, "priority DELETE by clientOid includes symbol and send timestamp");

sealed class Fixture
{
    public readonly Rule Rule;
    public readonly Card Card = new() { Symbol = "XBTUSDTM" };
    public readonly Fake Api = new();
    public readonly Clock Clock = new();
    public readonly Engine Engine;
    public int Alerts, Loud;
    public string LastSaved = "";
    public Fixture(Parameters p)
    {
        Rule = new() { Config = p };
        Engine = new(Card, Rule, Api, () => LastSaved = JsonSerializer.Serialize(Rule),
            (_, urgent) => { Alerts++; if (urgent) Loud++; }, Clock);
        Api.Saved = () => LastSaved;
    }
}
sealed class Clock : TimeProvider
{
    DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    public void Step() => now = now.AddSeconds(20);
}
sealed class Fake : IExchange
{
    public Func<string> Saved = null!;
    public Book Quote = new(100, 101);
    public long Fill, Qty;
    public int Submits, Cancels;
    public bool Online = true, Hold, Timeout, Reject;
    public Action? OnCancel;
    public TaskCompletionSource? Delayed;
    bool active;
    public bool Ready(string symbol) => Online;
    public Task<Book> Book(string symbol) => Task.FromResult(Quote);
    public Task<Contract> Instrument(string symbol) => Task.FromResult(new Contract(symbol,.1m,1,.01m,0,0,125,true,100000));
    public Task Prepare(Card c, bool allowChanges) => Delayed?.Task ?? Task.CompletedTask;
    public Task<long> Position(string symbol, Direction side, bool oneWay = false) => Task.FromResult(Qty);
    public Task<string> Submit(Card card, Direction direction, Order o, Func<bool> allowed)
    {
        if (active || !allowed() || !Saved().Contains(o.ClientId)) throw new InvalidOperationException();
        if (Reject) throw new Rejected("Insufficient");
        Submits++;
        active = true;
        Fill = 0;
        if (Timeout) throw new TimeoutException();
        return Task.FromResult(Submits.ToString());
    }
    public Task<Snapshot> Lookup(string symbol, Order order)
    {
        if (Fill == order.Size) active = false;
        return Task.FromResult(new Snapshot(Submits.ToString(), Fill, Fill, active));
    }
    public Task Cancel(string symbol, Order order)
    {
        Cancels++;
        OnCancel?.Invoke();
        active = Hold;
        return Task.CompletedTask;
    }
}
sealed class Multi : IExchange
{
    public readonly Dictionary<string,Direction> Orders = [];
    public bool Ready(string symbol) => true;
    public Task<Book> Book(string symbol) => Task.FromResult(new Book(100, 101));
    public Task<Contract> Instrument(string symbol) => Task.FromResult(new Contract(symbol,.1m,1,.01m,0,0,125,true,100000));
    public Task Prepare(Card c, bool allowChanges) => Task.CompletedTask;
    public Task<long> Position(string symbol, Direction side, bool oneWay = false) => Task.FromResult(0L);
    public Task<string> Submit(Card c, Direction side, Order order, Func<bool> allowed)
    {
        Orders.Add(order.ClientId,side);
        return Task.FromResult(order.ClientId);
    }
    public Task<Snapshot> Lookup(string symbol, Order order) =>
        Task.FromResult(new Snapshot(order.ClientId,0,0,Orders.ContainsKey(order.ClientId)));
    public Task Cancel(string symbol, Order order)
    {
        Orders.Remove(order.ClientId);
        return Task.CompletedTask;
    }
}
sealed class Recorded : HttpMessageHandler
{
    public int Writes;
    public bool Classic = true, Hedge = true;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        if (!req.Headers.Contains("KC-API-SIGN")) throw new Exception("signature");
        if (req.Method != HttpMethod.Get) Writes++;
        using var body = JsonDocument.Parse(req.Content?.Headers.ContentLength is null or 0
            ? "{}" : await req.Content.ReadAsStringAsync(token));
        var b = body.RootElement;
        object data = req.RequestUri!.AbsolutePath switch
        {
            "/api/ua/v2/account/mode" => new { selfAccountMode = Classic ? "CLASSIC" : "UNIFIED" },
            "/api/v1/user/api-key" => new { permission = "General,Futures", uid = 1 },
            "/api/v1/account-overview" => new { availableMargin = 10 },
            "/api/v1/orders/client-order/close-short" when req.Method == HttpMethod.Delete &&
                req.RequestUri.Query == "?symbol=XBTUSDTM" => new { clientOid = "close-short" },
            "/api/v2/position/getPositionMode" => new { positionMode = Hedge ? 1 : 0 },
            "/api/v2/position/getMarginMode" => new { marginMode = "CROSS" },
            "/api/v2/getCrossUserLeverage" => new { leverage = "1" },
            "/api/v1/orders" when req.Method == HttpMethod.Get && req.RequestUri.Query.Contains("symbol=XBTUSDTM&status=active") =>
                new { totalNum = 4, items = new object[] {
                    new { clientOid = "unrelated" },
                    new { clientOid = "aa", symbol = "XBTUSDTM", id = "123", size = 10, price = "98",
                        dealSize = 3, filledSize = 3, dealValue = "2.94", isActive = true }
                } },
            "/api/v1/orders/multi" when req.Method == HttpMethod.Post && b.GetArrayLength() == 3 &&
                b.EnumerateArray().All(row => row.GetProperty("positionSide").GetString() == "LONG" &&
                    row.GetProperty("side").GetString() == "buy" && row.GetProperty("postOnly").GetBoolean() &&
                    !row.GetProperty("reduceOnly").GetBoolean()) && b[1].GetProperty("price").GetString() == "97.5" =>
                new object[] {
                    new { clientOid = "cc", code = "300018" },
                    new { clientOid = "bb", code = "300003" },
                    new { clientOid = "aa", code = "200000", orderId = "123", symbol = "XBTUSDTM" }
                },
            "/api/v1/orders/multi-cancel" when req.Method == HttpMethod.Delete &&
                b.GetProperty("orderIdsList").EnumerateArray().Select(x => x.GetString()).SequenceEqual(["123", "456"]) => new { },
            "/api/v2/position" => new[] { new { symbol = "XBTUSDTM", positionSide = "BOTH", currentQty = -7 } },
            "/api/v1/orders/byClientOid" => new { id = "3", clientOid = "close-short", symbol = "XBTUSDTM",
                positionSide = "BOTH", side = "buy", type = "market", size = 3, dealSize = 3, dealValue = "3", isActive = false, status = "done" },
            "/api/v1/orders" when b.GetProperty("reduceOnly").GetBoolean() &&
                b.GetProperty("positionSide").GetString() == "LONG" && b.GetProperty("side").GetString() == "sell" &&
                b.GetProperty("postOnly").GetBoolean() && b.GetProperty("price").GetString() == "101" =>
                new { clientOid = "close-long", orderId = "2" },
            "/api/v1/orders" when b.GetProperty("positionSide").GetString() == "BOTH" && b.GetProperty("reduceOnly").GetBoolean() &&
                b.GetProperty("side").GetString() == "buy" && b.GetProperty("type").GetString() == "market" &&
                !b.TryGetProperty("price",out _) && !b.TryGetProperty("postOnly",out _) =>
                new { clientOid = "close-short", orderId = "3" },
            "/api/v1/orders" when b.GetProperty("positionSide").GetString() == (Hedge ? "SHORT" : "BOTH") &&
              !b.GetProperty("reduceOnly").GetBoolean() &&
              b.GetProperty("side").GetString() == "sell" && b.GetProperty("postOnly").GetBoolean() =>
                new { clientOid = b.GetProperty("clientOid").GetString(), orderId = "1" },
            _ => throw new Exception("Unexpected API call")
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { code = "200000", data }), Encoding.UTF8, "application/json") };
    }
}
