using AlgoTrade.Core;
using System.Text.Json;

internal static class GridChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        await ChainChecks.Run(check);
        foreach (var mode in Enum.GetValues<GridPartial>())
        {
            var t = new GridTest(mode);
            await t.Start();
            var legs = t.Rule.Basket!.Levels;
            var first = legs[0].Live!;
            var second = legs[1].Live!;
            t.Exchange.Fill(first, first.Size);
            t.Exchange.Fill(second, second.Size / 2);
            t.Engine.Invalidate();
            await t.Tick(100.2m);
            t.Engine.Invalidate();
            await t.Tick(100.4m);
            var paid = t.Rule.FilledValue;
            check(paid is > 29 and < 31 && t.Alerts.Count == 1 && t.Exchange.Cancels == 0,
                $"{mode}: total fills, early alert and cumulative anchor");
            t.Exchange.Hold = legs[3].Live!.ClientId;
            await t.Tick(100.5m);
            check(t.Exchange.Cancels == 2 && t.Exchange.Open.Count == 3 && t.Exchange.Batches.Count == 1,
                $"{mode}: replacement blocked until last terminal ACK");
            t.Exchange.Hold = null;
            t.Clock.Step();
            await t.Tick(100.5m);
            await t.Tick(100.5m);
            var current = t.Rule.Basket!;
            var amount = current.Levels.Sum(s => s.Remaining * s.Level.Price * current.Multiplier);
            check(current.Reference == 100.5m && t.Exchange.Batches.Count == 2 && mode switch
            {
                GridPartial.Keep => current.Levels.Length == 4 && current.Levels.Any(s => s.Live?.ClientId == second.ClientId &&
                    s.Remaining == second.Size - second.Size / 2) && amount + paid <= 100,
                GridPartial.Redistribute => current.Levels.Length == 5 && amount + paid is > 99.8m and <= 100 &&
                    current.Levels.Count(s => s.Live?.ClientId == second.ClientId) == 1,
                _ => current.Levels.Length == 5 && amount is > 99.8m and <= 100 && t.Rule.PreviousValue == paid
            }, $"{mode}: rebase with fresh prices and correct remaining nominal");
        }

        var retry = new GridTest();
        retry.Exchange.Refuse = 2;
        await retry.Start();
        var sent = retry.Exchange.Batches.Single();
        var liveIds = retry.Exchange.Open.Keys.ToArray();
        await retry.Tick(100);
        check(liveIds.Length == 4 && retry.Exchange.Batches.Count == 1, "grid preserves accepted levels, delays retry");
        retry.Restart();
        retry.Clock.Step();
        await retry.Tick(100.1m);
        var again = retry.Exchange.Batches[1].Single();
        check(again.Price == sent[2].Price && again.Size == sent[2].Size && again.ClientId != sent[2].ClientId &&
            liveIds.All(retry.Exchange.Open.ContainsKey) && retry.Exchange.Open.Count == 5 && retry.Exchange.Cancels == 0,
            "grid retries only refused level at original price after restart");

        var lost = new GridTest();
        lost.Exchange.Lose = true;
        await lost.Start();
        check(lost.Rule.ActiveOrders.Count(x => x.Id == null) == 5 && lost.Exchange.Open.Count == 5,
            "uncertain response retains every clientOid");
        lost.Restart();
        lost.Exchange.Online = false;
        await lost.Tick(98);
        check(lost.Exchange.Cancels == 0, "offline grid is paused");
        lost.Exchange.Online = true;
        lost.Clock.Step();
        await lost.Tick(100);
        check(lost.Exchange.Batches.Count == 1 && lost.Rule.ActiveOrders.All(x => x.Id != null), "reconcile lost batch, no duplicate");

        var stop = new GridTest();
        stop.Exchange.Refuse = 3;
        await stop.Start();
        stop.Engine.Stop();
        stop.Restart();
        await stop.Tick(98);
        check(!stop.Rule.Locked && stop.Exchange.Open.Count == 0 && stop.Exchange.Batches.Count == 1 &&
            stop.Exchange.Cancels == 4, "persisted grid stop suppresses retries");

        var blocked = new GridTest();
        blocked.Exchange.Gate = new();
        var inFlight = blocked.Start();
        blocked.Engine.Stop();
        blocked.Exchange.Gate.SetResult();
        await inFlight;
        await blocked.Tick(100);
        check(!blocked.Rule.Locked && blocked.Exchange.Open.Count == 0, "stop while sending a batch");

        var external = new GridTest();
        await external.Start();
        var firstId = external.Rule.ActiveOrders.First().ClientId;
        external.Exchange.Open.Remove(firstId);
        await external.Tick(99);
        check(external.Rule.Intent == Intent.Observe && external.Exchange.Open.Count == 4 && external.Exchange.Cancels == 0,
            "external cancellation preserves remaining orders, no blind resubmission");

        var complete = new GridTest(GridPartial.Refill);
        await complete.Start();
        complete.Exchange.FillOnCancel = true;
        foreach (var o in complete.Rule.ActiveOrders.Skip(1).ToArray()) complete.Exchange.Fill(o,o.Size);
        await complete.Tick(98.5m);
        await complete.Tick(98);
        check(!complete.Rule.Locked && complete.Rule.Status == "Исполнена" && complete.Alerts.Count == 2 &&
            complete.Exchange.Batches.Count == 1, "full grid filled during cancellation, no refill");

        // Simulate process loss after saving the final match but before marking completion.
        complete.RestartBeforeCompletion();
        await complete.Tick(97);
        check(!complete.Rule.Locked && complete.Rule.Status == "Исполнена" && complete.Exchange.Batches.Count == 1,
            "restart between last fill and completion cannot replenish");

        var stubborn = new GridTest();
        await stubborn.Start();
        stubborn.Exchange.Hold = stubborn.Rule.ActiveOrders.Last().ClientId;
        stubborn.Engine.Stop();
        for (int retryIndex = 0; retryIndex < 4; ++retryIndex)
        {
            await stubborn.Tick(100);
            stubborn.Clock.Step();
        }
        check(stubborn.Alerts.Count == 1 && stubborn.Rule.Intent == Intent.Stop && stubborn.Exchange.Open.Count == 1,
            "third failed cancellation alerts once, fourth attempt still pending");
        stubborn.Exchange.Hold = null;
        await stubborn.Tick(100);
        check(!stubborn.Rule.Locked && stubborn.Exchange.Cancels == 9, "grid stop retries only unconfirmed orders");

        var repeat = new GridTest(repeat:true);
        await repeat.Start();
        foreach (var o in repeat.Rule.ActiveOrders.ToArray()) repeat.Exchange.Fill(o, o.Size);
        await repeat.Tick(100);
        repeat.Exchange.Qty = 20;
        repeat.Clock.Step();
        await repeat.Tick(100);
        repeat.Exchange.Qty = 0;
        repeat.Clock.Step();
        await repeat.Tick(100);
        check(repeat.Rule.Waiting && repeat.Exchange.Batches.Count == 1, "grid waits for position closure");
        repeat.Clock.Step();
        await repeat.Tick(100);
        await repeat.Tick(100);
        check(repeat.Exchange.Batches.Count == 2 && repeat.Rule.Filled == 0, "grid repeats only after confirmed flat");

        var suggest = new GridTest();
        suggest.Exchange.Free = 3;
        await suggest.Start();
        suggest.Restart();
        await suggest.Tick(100);
        check(suggest.Rule.Suggested?.Levels.Length == 3 && suggest.Rule.Suggested.Actual <= 100 &&
            suggest.Exchange.Batches.Count == 0, "grid reduction needs persisted approval");
        suggest.Engine.ApproveGrid();
        await suggest.Tick(100);
        check(suggest.Exchange.Open.Count == 3 && suggest.Rule.Grid?.Count == 3, "approved count submitted");
        var minimum = GridPlan.Suggest(suggest.Exchange.Contract with { Multiplier = .45m },
            new(100,101),suggest.Rule.Config,new(3,5,GridPartial.Keep),100);
        check(minimum.Levels.Length == 2 && minimum.Actual < 100, "lot-limited grid proposes actual size");

        var exact = GridPlan.Suggest(suggest.Exchange.Contract with { Multiplier = 1m },
            new(100, 101), suggest.Rule.Config, new(3, 5, GridPartial.Keep), 195);
        check(exact.Levels.Length == 2 && exact.Actual == 195 && exact.Levels.All(l => l.Size == 1),
            "minimum nominal fits uneven lot prices at both boundaries");
        var narrow = GridPlan.Suggest(suggest.Exchange.Contract with { Tick = .5m },
            new(100, 101), suggest.Rule.Config, new(3, 5, GridPartial.Keep), 100);
        check(narrow.Levels.Select(l => l.Price).SequenceEqual([98m, 97.5m, 97m]) && narrow.Actual <= 100,
            "tick collisions yield the nearest smaller count");

        var large = new GridTest(count:45);
        await large.Start();
        check(large.Exchange.Batches.Select(x=>x.Length).SequenceEqual([20,20,5]) && large.Exchange.Open.Count == 45,
            "KuCoin batch size and unique client identifiers");

        large.Engine.Stop();
        await large.Tick(100);
        check(large.Exchange.CancelGroups.SequenceEqual([10,10,10,10,5]) && !large.Rule.Locked &&
            large.Exchange.Cancels == 45 && large.Exchange.Open.Count == 0, "bulk cancellation scoped to grid in groups of ten");

        var shortGrid = new GridTest(shortSide:true);
        await shortGrid.Start();
        await shortGrid.Tick(90,101);
        check(shortGrid.Exchange.Cancels == 0, "short grid ignores bid");
        await shortGrid.Tick(90,100.49m);
        check(shortGrid.Exchange.Cancels == 3, "short grid reprices only edges on ask");

        var legacy = JsonSerializer.Deserialize<Rule>(@"{""Config"":{""Side"":0,""Notional"":100,""Offset"":0.2,""Threshold"":0.5}}")!;
        check(legacy.Grid == null && !legacy.Locked, "legacy settings remain single-order rules");
    }
}

internal sealed class GridTest
{
    public readonly Clock Clock = new();
    public readonly GridFake Exchange = new();
    public readonly List<string> Alerts = [];
    public Rule Rule;
    public Engine Engine;
    public readonly Card card = new() { Symbol = "TESTUSDTM" };
    private string saved = "", lastFill = "";
    private void Save()
    {
        saved = JsonSerializer.Serialize(Rule);
        if (Rule.Basket is { Finished: false } basket && basket.Levels.All(s => s.Remaining == 0) && !Rule.HasOrders)
            lastFill = saved;
    }
    public void RestartBeforeCompletion()
    {
        saved = lastFill;
        Restart();
    }
    public GridTest(GridPartial mode = GridPartial.Keep, bool repeat = false, int count = 5, bool shortSide = false)
    {
        Rule = new() { Config = new(shortSide ? Direction.Short : Direction.Long, 100, 2, .5m, Partial.Remainder,repeat,20),
            Grid = new(3,count,mode) };
        Engine = Create();
        Exchange.IsSaved = key => saved.Contains(key);
    }
    private Engine Create() => new(card, Rule, Exchange, Save,
        (msg,_) => Alerts.Add(msg),Clock);
    public void Restart()
    {
        Rule = JsonSerializer.Deserialize<Rule>(saved)!;
        Engine = Create();
    }
    public Task Start() { Engine.Start(); return Tick(100); }
    public Task Tick(decimal bid, decimal? ask=null)
    {
        Exchange.Quote = new(bid, ask ?? bid + 1);
        return Engine.Tick(Exchange.Quote);
    }
}

internal sealed class GridFake : IGridExchange
{
    public readonly Contract Contract = new("TESTUSDTM",.01m,1,.001m,0,0,125,true,100000);
    public readonly Dictionary<string,Order> Open = [];
    public readonly List<Order[]> Batches = [];
    public Book Quote = new(100,101);
    public int Free = 100, Refuse = -1, Cancels;
    public bool Online = true, Lose, FillOnCancel;
    public string? Hold;
    public long Qty;
    public Func<string,bool> IsSaved = null!;
    public TaskCompletionSource? Gate;
    private readonly Dictionary<string,long> fills = [];
    public void Fill(Order o, long qty)
    {
        fills[o.ClientId] = qty;
        if (qty == o.Size) Open.Remove(o.ClientId);
    }
    public Task<int> FreeLevels(string symbol) => Task.FromResult(Free);
    public readonly List<int> CancelGroups = [];
    public async Task CancelGridBatch(string symbol, Order[] orders)
    {
        CancelGroups.Add(orders.Length);
        foreach (var o in orders) await Cancel(symbol, o);
    }
    public async Task<Dictionary<string,Snapshot>> OpenGrid(string symbol, Order[] orders)
    {
        var result = new Dictionary<string,Snapshot>();
        foreach (var o in orders)
            if (Open.ContainsKey(o.ClientId)) result.Add(o.ClientId, await Lookup(symbol, o));
        return result;
    }
    public bool Ready(string symbol) => Online;
    public Task<Book> Book(string symbol) => Task.FromResult(Quote);
    public Task<Contract> Instrument(string symbol) => Task.FromResult(Contract);
    public Task Prepare(Card c, bool allowChanges) => Task.CompletedTask;
    public Task<long> Position(string symbol, Direction side, bool oneWay = false) => Task.FromResult(Qty);
    public bool LoseClose, RejectClose;
    public List<Order> Closes = [];
    public Task<string> Submit(Card c, Direction side, Order order, Func<bool> allowed)
    {
        if (!allowed() || !IsSaved(order.ClientId)) throw new InvalidOperationException();
        if (order.ExitSide != null)
        {
            if (order.ExitSide != side || Open.Values.Any(o => o.ExitSide != null)) throw new InvalidOperationException();
            if (RejectClose) throw new Rejected("test close rejection");
            Closes.Add(order);
        }
        Open.Add(order.ClientId,order);
        if (LoseClose && order.ExitSide != null) { LoseClose = false; throw new TimeoutException(); }
        return Task.FromResult("K" + order.ClientId);
    }
    public async Task<Placement[]> SubmitGrid(Card card, Direction direction, Order[] orders, Func<bool> allowed)
    {
        if (!allowed() || !orders.All(o => IsSaved(o.ClientId))) throw new InvalidOperationException();
        Batches.Add(orders);
        var result = orders.Select((o,i) =>
        {
            if (i == Refuse) return new Placement(o.ClientId,null,"Declined");
            Open.Add(o.ClientId,o);
            return new Placement(o.ClientId, "K" + o.ClientId, null);
        }).Reverse().ToArray();
        Refuse = -1;
        if (Gate != null) await Gate.Task;
        if (Lose) throw new TimeoutException();
        return result;
    }
    public Task<Snapshot> Lookup(string symbol, Order order)
    {
        long qty = fills.GetValueOrDefault(order.ClientId);
        return Task.FromResult(new Snapshot("K" + order.ClientId, qty, qty * order.Price * order.Multiplier, Open.ContainsKey(order.ClientId)));
    }
    public Task Cancel(string symbol, Order order)
    {
        Cancels++;
        if (order.ClientId != Hold) Open.Remove(order.ClientId);
        if (FillOnCancel) Fill(order, order.Size);
        return Task.CompletedTask;
    }
}
