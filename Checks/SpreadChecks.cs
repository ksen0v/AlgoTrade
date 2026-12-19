using AlgoTrade.Core;
using AlgoTrade.KuCoin;
using System.Text.Json;

internal static class SpreadChecks
{
    static readonly Contract Contract = new("XBTUSDTM",.1m,1,.01m,0,0,100,true,10000);
    static readonly MarketDepth Book = new(1,
        [new(100,300),new(99.9m,45),new(99.8m,2),new(99.7m,1),new(99.5m,1000),new(99.4m,1000)],
        [new(100.4m,700),new(100.5m,600),new(100.6m,45),new(101,1000),new(101.1m,2500)]);

    public static async Task Run(Action<bool,string> check)
    {
        LiquidityZone? Find(MarketDepth b, Direction side = Direction.Long, decimal offset = .3m, params Order[] own) =>
            SpreadPricing.Find(Contract,b,side,offset,own);
        check(Find(Book) is { Start:99.5m, Price:99.6m, Ahead: > 347 and < 348 } &&
            Find(Book,Direction.Short) is { Start:101, Price:100.9m }, "relative USDT zones on both sides");
        check(Find(Book with { Bids = [..Book.Bids[..5],new(99.4m,1)] }) == null &&
            Find(Book with { Bids = [new(100,1200),..Book.Bids[1..]] }) == null,
            "single spike and cumulative cost above half of the zone blocked");
        var near = Book with { Bids = [new(100,1),new(99.7m,100),new(99.6m,100)] };
        check(Find(near) == null && Find(near,Direction.Long,.2m)?.Price == 99.8m &&
            Find(near with { Bids = [..near.Bids,new(99.5m,1),new(99.4m,900),new(99.3m,900)] })?.Price == 99.5m &&
            Find(Book,Direction.Short,.5m) == null, "rounded quote spacing, inclusive equality, skip too-close zone");
        var ownOrder = new Order("own",100,99.6m,1000,.01m);
        var withOwn = Book with { Bids = [..Book.Bids[..4],new(99.6m,1000),..Book.Bids[4..]] };
        check(Find(withOwn,Direction.Long,.3m,ownOrder) == Find(Book), "exclude own liquidity");
        var old = JsonSerializer.Deserialize<Rule>("""{"Config":{"Side":1,"Notional":15,"Offset":0.8,"Threshold":1}}""")!;
        check(old is { Spread:null, Capture:null, Config.Side:Direction.Short, Config.Offset:.8m } &&
            !old.HasOrders && old.Side == "Шорт", "legacy rule unchanged");
        var time = DateTimeOffset.UtcNow;
        var guard = new BinanceGuard();
        for (int i = 0; i < 80; i++) guard.Add(time.AddMilliseconds(i * 100),i % 2 == 0 ? 100m : 100.15m);
        check(guard.Threshold == .6m && guard.Ready && guard.Add(time.AddSeconds(8),99) && !guard.Ready,
            "Binance per-symbol volatility, adverse impulse interrupts stability");
        var l2 = new DepthStream(Contract.Symbol);
        JsonElement Frame(string type,long start,long end,long qty) => JsonSerializer.SerializeToElement(new Dictionary<string,object>
        {
            ["T"] = "obu.FUTURES", ["t"] = type, ["dp"] = "increment@10ms", ["P"] = time.ToUnixTimeMilliseconds() * 1_000_000,
            ["d"] = new { s = Contract.Symbol, O = start, C = end, b = new long[][] { [100,qty], [99,2] }, a = new long[][] { [101,5] } }
        });
        check(l2.Read(Frame("snapshot",20,20,1),time)?.Bids.Length == 2 &&
            l2.Read(Frame("delta",21,23,0),time)?.Top.Bid == 99 && l2.Read(Frame("delta",21,23,0),time) == null,
            "KuCoin L2 initial snapshot, absolute removal, duplicate");
        try { l2.Read(Frame("delta",25,25,1),time); throw new Exception("gap"); }
        catch (IOException) { check(true,"reject KuCoin L2 gap"); }
        try { l2.Read(Frame("delta",24,24,1),time.AddSeconds(5)); throw new Exception("age"); }
        catch (IOException) { check(true,"reject stale depth"); }

        var t = await Start();
        check(t.Rule.Entries.Count() == 2 && t.State.Long.Entry!.Size == 100 && t.State.Short.Entry!.Size == 99 &&
            t.Rule.Config.Offset == .3m, "two passive entries with independent notional and one start");
        t.Depth(Book with { Bids = [new(99.85m,3),..Book.Bids[2..]] });
        check(t.Api.Cancelled.Count == 1 && t.State.Long.Entry!.Canceling && !t.State.Short.Entry!.Canceling,
            "forbidden band immediately cancels just that side");
        t.Api.Hold = true;
        await t.Tick();
        check(t.Api.Submitted.Count == 2,"no duplicate during cancel");
        t.Api.Hold = false;
        t.Time.Add(300);
        t.Depth(Book);
        await t.Tick();
        await t.Tick();
        check(t.Api.Submitted.Count == 3 && t.Rule.Entries.Count() == 2,"replace only after terminal lookup");
        t.Depth(Book with { Asks = [Book.Asks[0]] });
        await t.Tick();
        await t.Tick();
        check(t.State.Short.Entry == null && t.State.Long.Entry != null,"zone loss withdraws only matching entry");
        t.Engine.Stop();
        await t.Tick();
        check(!t.Rule.Locked && !t.Rule.HasOrders,"stop removes spread orders");

        var sibling = await Start();
        var neighbor = new Rule { Config = sibling.Rule.Config, Intent = Intent.Run,
            Order = new("other",100,98,8,.01m) { Id = "neighbor" } };
        sibling.Card.Rules.Add(neighbor);
        sibling.Engine.OnOrder(new(Contract.Symbol,"neighbor","other",2));
        sibling.Depth(Book with { Bids = [new(99.95m,1),..Book.Bids[2..]] });
        await sibling.Tick();
        check(sibling.Api.Cancelled.Count == 0 && !sibling.State.Entered,"local KuCoin move with valid spacing and unrelated fill leaves entries alone");
        sibling.Engine.OnBinance(null);
        check(sibling.Api.Cancelled.Count == 2 && !sibling.Api.Cancelled.Contains("other") && !neighbor.Order.Canceling,
            "Binance disconnect cancels only this strategy");
        var early = new Scenario(false,false,false);
        early.Api.BeforeAck = o =>
        {
            early.Api.Long = early.Api.Fill[o.ClientId] = 2;
            early.Engine.OnOrder(new(Contract.Symbol,"id-" + o.ClientId,"",2));
        };
        await ScenarioStart(early);
        check(early.State.Long.Exit.Opened == 2 && early.Api.Submitted.Count == 1 && early.Alerts.Count == 1,
            "match before POST response without clientOid stops the other entry");

        var impulse = await Start();
        impulse.Api.BlockLookup = new();
        impulse.Engine.Invalidate();
        var pending = impulse.Tick();
        impulse.Engine.OnBinance(101);
        check(impulse.Engine.Busy && impulse.Api.Cancelled.Count == 2 && impulse.Engine.SpreadPause!.Contains("Импульс"),
            "Binance interrupt while REST lookup is pending");
        impulse.Api.BlockLookup.SetResult();
        await pending;
        await impulse.Tick();
        check(!impulse.Rule.HasOrders && impulse.Rule.History.Any(s => s.Contains("отправка → подтверждение")),
            "confirmation measured separately from dispatch");
        await impulse.Warm(101,4);
        check(!impulse.Rule.HasEntries,"pause while quote unstable");
        await impulse.Warm(101,3);
        check(impulse.Rule.Entries.Count() == 2,"stable Binance resumes entries");
        impulse.Engine.OnDepth(null);
        check(impulse.Rule.Entries.All(o => o.Canceling) && impulse.Api.Cancelled.Count == 4,"depth disconnect cancels both");
        await impulse.Tick();
        await impulse.Warm(101,6);
        impulse.Api.Online = false;
        impulse.Engine.Invalidate(true);
        check(impulse.Api.Cancelled.Count == 6,"private disconnect preempts orders");

        var manual = await Start();
        manual.Fill(4,0);
        check(manual.Api.Cancelled.Count == 2 && manual.Alerts.Count == 1,"first WS partial notifies and cancels immediately");
        await manual.Tick();
        check(manual.State.Long.Exit.Opened == 4 && !manual.Rule.HasOrders && manual.Api.Submitted.Count == 2,
            "manual mode sends no exit");
        manual.Time.Add(1000);
        await manual.Tick();
        await manual.Tick();
        check(manual.Alerts.Count(a => a) == 1 && manual.Api.Submitted.Count == 2, "one urgent alert, market disabled");
        manual.Api.Long = 0;
        for (int i = 0; i < 4; i++) await manual.Warm(100,1);
        check(manual.Rule.Entries.Count() == 2, "manual flat confirmed before new cycle");

        var hedge = await Start(auto:true,reserve:20);
        hedge.Fill(8,3);
        await hedge.Tick();
        check(hedge.State.Long.Exit.Live is { Size:8,Price:100.3m,ExitSide:Direction.Long } &&
            hedge.State.Short.Exit.Live is { Size:3,Price:100.1m,ExitSide:Direction.Short } &&
            hedge.Rule.Filled == 11 && !hedge.Rule.HasEntries, "hedge race closes each fill only, preserving reserve");
        var net = await Start(auto:true,oneWay:true);
        net.Fill(8,3);
        await net.Tick();
        check(net.State.Long.Exit.Live?.Size == 5 && net.State.Short.Exit.Live == null &&
            net.State.Short.Exit.Netted == 3, "one-way race reduces only net amount");
        var busyNet = await Start(oneWay:true,reserve:6);
        check(!busyNet.Rule.HasEntries && busyNet.Rule.Status.Contains("One-Way"),"existing net position protected from opposing entry");

        var oneTick = await Start(auto:true);
        oneTick.Depth(Book with { Asks = [new(100.2m,1),..Book.Asks] });
        oneTick.Fill(7,3);
        await oneTick.Tick();
        check(oneTick.State.Exits.Count() == 1,"two hedge exits cannot cross on one free tick");

        var follow = await Start(auto:true);
        follow.Depth(Book with { Asks = [new(100.1m,1),..Book.Asks] });
        follow.Fill(8,0);
        await follow.Tick();
        check(!follow.Rule.HasOrders, "wait without free tick");
        follow.Depth(Book);
        await follow.Tick();
        var first = follow.State.Long.Exit.Live!;
        follow.Depth(Book with { Asks = [new(first.Price,first.Size),..Book.Asks] });
        await follow.Tick();
        check(!first.Canceling && follow.State.Long.Returned,"own close excluded from midpoint and repricing");
        follow.Api.Fill[first.ClientId] = 3;
        follow.Api.Long = 5;
        follow.Depth(Book with { Asks = [new(100.5m,3),..Book.Asks[2..]] });
        await follow.Tick();
        await follow.Tick();
        check(follow.State.Long.Exit.Live is { Price:100.4m,Size:5 } && follow.State.Long.Exit.Closed == 3,
            "reprice only residual after late close execution");
        follow.Time.Add(1200);
        await follow.Tick();
        check(follow.Alerts.All(a => !a), "timely midpoint recovery suppresses urgent alert");

        var market = await Start(auto:true,market:true);
        market.Fill(10,0);
        await market.Tick();
        var closing = market.State.Long.Exit.Live!;
        market.Api.Fill[closing.ClientId] = 6;
        market.Api.Long = 4;
        market.Time.Add(1001);
        market.Api.Hold = true;
        await market.Tick();
        check(closing.Canceling && market.Api.Submitted.Count == 3, "no market before terminal close cancel");
        market.Api.Hold = false;
        market.Api.Fill[closing.ClientId] = 7;
        market.Api.Long = 3;
        market.Time.Add(300);
        await market.Tick();
        await market.Tick();
        check(market.State.Long.Exit.Live is { MarketExit:true,Size:3 } && market.Api.Submitted.Count == 4 &&
            market.Alerts.Count(a => a) == 1,"market only on opt-in after reconciliation, late fill deducted");
        market.Engine.Stop();
        await market.Tick();
        check(!market.Rule.HasOrders && market.Api.Submitted.Count == 4,"stop cannot replace close");
        var delayed = await Start(market:true);
        delayed.Fill(5,0);
        await delayed.Tick();
        delayed.Time.Add(1001);
        delayed.Depth(Book);
        await delayed.Tick();
        check(delayed.State.Long.Exit.Live is { MarketExit:true,Size:5 } && delayed.Alerts.Count(a => a) == 1,
            "late return cannot suppress separately enabled market fallback");
        var stale = await Start(auto:true,market:true);
        stale.Fill(9,0);
        await stale.Tick();
        var liveClose = stale.State.Long.Exit.Live!;
        stale.Engine.OnOrder(new(Contract.Symbol,liveClose.Id!,liveClose.ClientId,7));
        stale.Time.Add(1200);
        await stale.Tick();
        check(stale.Api.Submitted.Count == 3 && stale.State.Long.Exit.Live == liveClose,
            "stale terminal REST may not release size already reported on private WS");
        stale.Api.Fill[liveClose.ClientId] = 7;
        stale.Api.Long = 2;
        stale.Time.Add(300);
        await stale.Tick();
        check(stale.State.Long.Exit.Live is { MarketExit:true, Size:2 },"REST catch-up releases only confirmed residual");

        var lost = await Start(timeout:true);
        var restored = JsonSerializer.Deserialize<Rule>(lost.Saved)!;
        var recovery = new Engine(lost.Card,restored,lost.Api,() => {},(_,_) => {},lost.Time);
        await recovery.Tick();
        check(lost.Api.Submitted.Count == 1 && !restored.HasEntries && restored.Spread?.Tolerance == .05m,
            "lost entry ack fenced by clientOid after restart");
        var detach = await Start();
        detach.Engine.Detach();
        var observation = new Engine(detach.Card,detach.Rule,detach.Api,() => {},(_,_) => {},detach.Time);
        for (int i = 0; i < 10; i++) await observation.Tick();
        check(detach.Rule.Intent == Intent.Observe && detach.Api.Cancelled.Count == 0 &&
            detach.Api.Submitted.Count == 2 && detach.Api.Lookups == 2,"observe after restart checks once without moving or cancelling");
        var lostExit = await Start(auto:true);
        lostExit.Api.Timeout = true;
        lostExit.Fill(6,0);
        await lostExit.Tick();
        var savedClose = JsonSerializer.Deserialize<Rule>(lostExit.Saved)!;
        check(savedClose.Capture!.Long.Exit.Live is { Id:null } && !savedClose.HasEntries,
            "unknown close persisted with no new entries");
        var resume = new Engine(lostExit.Card,savedClose,lostExit.Api,() => {},(_,_) => {},lostExit.Time);
        resume.OnDepth(Book);
        await resume.Tick();
        check(savedClose.Capture.Long.Exit.Live?.Id != null && lostExit.Api.Submitted.Count == 3,
            "restore in-flight exit without doubling");
        resume.Stop();
        var stopped = JsonSerializer.Deserialize<Rule>(JsonSerializer.Serialize(savedClose))!;
        await new Engine(lostExit.Card,stopped,lostExit.Api,() => {},(_,_) => {},lostExit.Time).Tick();
        check(!stopped.Locked && !stopped.HasOrders && lostExit.Api.Submitted.Count == 3,"restart keeps stop intent for a pending exit");
    }

    private static async Task ScenarioStart(Scenario t)
    {
        t.Engine.Start();
        await t.Warm(100,5);
    }

    private static async Task<Scenario> Start(bool auto = false,bool market = false,bool oneWay = false,
        long reserve = 0,bool timeout = false)
    {
        var t = new Scenario(auto,market,oneWay);
        t.Api.Long = reserve;
        t.Api.Timeout = timeout;
        await ScenarioStart(t);
        return t;
    }

    private sealed class Scenario
    {
        public readonly Rule Rule;
        public readonly Card Card;
        public readonly Api Api = new();
        public readonly ManualClock Time = new();
        public readonly Engine Engine;
        public SpreadState State => Rule.Capture!;
        public readonly List<bool> Alerts = [];
        public string Saved = "";
        private long sequence;
        public Scenario(bool auto,bool market,bool oneWay)
        {
            Rule = new()
            {
                Config = new(Direction.Long,100,.3m,.5m,Partial.Remainder,true,null),
                Spread = new() { AutoLimit = auto, MarketOnTimeout = market, Pair = "BTCUSDT" }
            };
            Card = new() { Symbol = Contract.Symbol, OneWay = oneWay, Rules = [Rule] };
            Engine = new(Card,Rule,Api,() => Saved = JsonSerializer.Serialize(Rule),(_,urgent) => Alerts.Add(urgent),Time);
            Api.Saved = () => Saved;
        }
        public void Depth(MarketDepth book) => Engine.OnDepth(book with { Sequence = ++sequence });
        public async Task Warm(decimal mid,int seconds)
        {
            for (int i = 0; i <= seconds; i++)
            {
                if (i > 0) Time.Add(1000);
                Depth(Book);
                Engine.OnBinance(mid);
                await Tick();
            }
        }
        public Task Tick() => Engine.Tick();
        public void Fill(long buy,long sell)
        {
            var order = State.Long.Entry!;
            Api.Fill[order.ClientId] = buy;
            Api.Fill[State.Short.Entry!.ClientId] = sell;
            Api.Long += Card.OneWay ? Math.Max(0,buy-sell) : buy;
            Api.Short += Card.OneWay ? Math.Max(0,sell-buy) : sell;
            Engine.OnOrder(new(Contract.Symbol,order.Id!,order.ClientId,buy));
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => now;
        public void Add(int ms) => now = now.AddMilliseconds(ms);
    }

    private sealed class Api : IExchange
    {
        public Func<string> Saved = null!;
        public readonly List<Order> Submitted = [];
        public readonly List<string> Cancelled = [];
        public readonly Dictionary<string,long> Fill = [];
        public TaskCompletionSource? BlockLookup;
        public Action<Order>? BeforeAck;
        public bool Online = true, Hold, Timeout;
        public long Long, Short, Lookups;
        public bool Ready(string symbol) => Online;
        public Task<Contract> Instrument(string symbol) => Task.FromResult(Contract);
        public Task<Book> Book(string symbol) => throw new InvalidOperationException();
        public Task Prepare(Card card,bool allowChanges) => Task.CompletedTask;
        public Task<long> Position(string symbol,Direction side,bool oneWay) => Task.FromResult(side == Direction.Long ? Long : Short);
        public Task<string> Submit(Card card,Direction side,Order order,Func<bool> allowed)
        {
            if (!Saved().Contains(order.ClientId) || !allowed()) throw new InvalidOperationException();
            Submitted.Add(order);
            BeforeAck?.Invoke(order);
            if (Timeout) throw new TimeoutException();
            return Task.FromResult("id-" + order.ClientId);
        }
        public async Task<Snapshot> Lookup(string symbol,Order order)
        {
            Lookups++;
            if (BlockLookup != null) await BlockLookup.Task;
            var filled = Fill.GetValueOrDefault(order.ClientId);
            return new("id-" + order.ClientId,filled,filled * order.Price * order.Multiplier,
                filled < order.Size && (Hold || !Cancelled.Contains(order.ClientId)));
        }
        public Task Cancel(string symbol,Order order)
        {
            Cancelled.Add(order.ClientId);
            return Task.CompletedTask;
        }
    }
}
