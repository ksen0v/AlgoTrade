using AlgoTrade.Core;
using AlgoTrade.KuCoin;
using System.Net;
using System.Text;
using System.Text.Json;

if (args.SequenceEqual(["--public"]))
{
    using var market = new Exchange();
    var contracts = await market.Contracts();
    var btc = await market.Instrument("XBTUSDTM");
    var quote = await market.Book(btc.Symbol);
    Console.WriteLine($"{contracts.Length} contracts | {btc} | {quote}");
    Check(contracts.Contains(contracts.Single(c => c.Symbol == btc.Symbol)) && quote.Bid > 0, "KuCoin public");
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
api.OnCancel = () => api.Fill = 40;
await engine.Tick(new(100.5m, 101));
Check(api.Submits == 1 && r.Order == null && r.Filled == 40, "cancel race at cumulative threshold");
api.Quote = new(101, 102);
await engine.Tick();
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

var handler = new Recorded();
using var adapter = new Exchange(new Credentials { Key = "sample", Secret = "sample", Passphrase = "sample" }, new HttpClient(handler));
var account = await adapter.Verify();
Check(account.Hedge && handler.Writes == 0 && account.Available == 10m, "signed verification reads only");
handler.Classic = false;
try { await adapter.Verify(); throw new Exception(); } catch (Rejected) { Check(handler.Writes == 0, "UTA blocked"); }
handler.Classic = true;
handler.Hedge = false;
try { await adapter.Prepare(stop.Card, true); throw new Exception(); } catch (Rejected) { Check(handler.Writes == 0, "one-way blocked"); }
handler.Hedge = true;
await adapter.Prepare(stop.Card, true);
await adapter.Submit(stop.Card, Direction.Short, sell, () => true);
Check(handler.Writes == 1, "short side and post-only JSON");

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
    public Task<long> Position(string symbol, Direction side) => Task.FromResult(Qty);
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
sealed class Recorded : HttpMessageHandler
{
    public int Writes;
    public bool Classic = true, Hedge = true;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
    {
        if (!req.Headers.Contains("KC-API-SIGN")) throw new Exception("signature");
        if (req.Method != HttpMethod.Get) Writes++;
        using var body = JsonDocument.Parse(req.Method == HttpMethod.Get ? "{}" : await req.Content!.ReadAsStringAsync(token));
        var b = body.RootElement;
        object data = req.RequestUri!.AbsolutePath switch
        {
            "/api/ua/v2/account/mode" => new { selfAccountMode = Classic ? "CLASSIC" : "UNIFIED" },
            "/api/v1/user/api-key" => new { permission = "General,Futures", uid = 1 },
            "/api/v1/account-overview" => new { availableMargin = 10 },
            "/api/v2/position/getPositionMode" => new { positionMode = Hedge ? 1 : 0 },
            "/api/v2/position/getMarginMode" => new { marginMode = "CROSS" },
            "/api/v2/getCrossUserLeverage" => new { leverage = "1" },
            "/api/v1/orders" when b.GetProperty("positionSide").GetString() == "SHORT" &&
              b.GetProperty("side").GetString() == "sell" && b.GetProperty("postOnly").GetBoolean() =>
                new { clientOid = b.GetProperty("clientOid").GetString(), orderId = "1" },
            _ => throw new Exception("Unexpected API call")
        };
        return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new { code = "200000", data }), Encoding.UTF8, "application/json") };
    }
}
