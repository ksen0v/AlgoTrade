using AlgoTrade.Core;
using AlgoTrade.KuCoin;
using System.Text.Json;

internal static class ChainChecks
{
    internal static async Task Run(Action<bool,string> check)
    {
        foreach (var bid in new[] {99.8m,100.2m})
        {
            var t = new GridTest();
            t.Rule.Config = t.Rule.Config with { Threshold = .2m };
            await t.Start();
            var ids = t.Exchange.Open.Keys.ToHashSet();
            await t.Tick(bid);
            var legs = t.Rule.Basket!.Levels;
            var edge = bid < 100 ? legs[^1] : legs[0];
            check(t.Exchange.Cancels == 1 && t.Exchange.Open.Keys.Count(ids.Contains) == 4 &&
                !ids.Contains(edge.Live!.ClientId) && edge.Level.Price == (bid < 100 ? 96.81m : 98.19m) &&
                legs.All(s => GridPlan.InBand(s.Level.Price,t.Exchange.Quote,t.Rule.Config,t.Rule.Grid!)),
                $"rolling {bid}: move only one edge, preserve four orders, same tick");
        }
        var jump = new GridTest();
        await jump.Start();
        var initial = jump.Exchange.Open.Keys.ToList();
        await jump.Tick(97);
        check(jump.Exchange.Open.Keys.Count(initial.Contains) == 1 && jump.Exchange.Open.Count == 5 &&
            jump.Rule.Basket!.Relaying, "jump retains cover until replacement group accepted");
        jump.Restart();
        await jump.Tick(97);
        check(jump.Exchange.Open.Count == 5 && jump.Exchange.Open.Keys.All(x => !initial.Contains(x)) &&
            !jump.Rule.Basket!.Relaying && jump.Exchange.Open.Values.All(o => GridPlan.InBand(o.Price,jump.Exchange.Quote,jump.Rule.Config,jump.Rule.Grid!)),
            "rolling completes after restart without clearing the whole book");

        var lastLevel = new GridTest(count:2);
        await lastLevel.Start();
        await lastLevel.Tick(95);
        var replacement = lastLevel.Exchange.Batches.Last().Single();
        lastLevel.Exchange.Fill(replacement,replacement.Size);
        lastLevel.Engine.Invalidate();
        await lastLevel.Tick(95);
        check(lastLevel.Exchange.Open.Count == 1 && GridPlan.InBand(lastLevel.Exchange.Open.Values.Single().Price,
            lastLevel.Exchange.Quote,lastLevel.Rule.Config,lastLevel.Rule.Grid!),
            "last old level can move even if its replacement fills immediately");
        var failed = new GridTest(count:2);
        await failed.Start();
        var backup = failed.Rule.Entries.Select(o => o.ClientId).ToArray();
        failed.Exchange.Refuse = 0;
        await failed.Tick(93);
        await failed.Tick(93);
        check(failed.Exchange.Open.Count == 1 && failed.Exchange.Cancels == 1 && backup.Contains(failed.Exchange.Open.Keys.Single()),
            "rejected first group does not remove last old order");
        failed.Clock.Step();
        await failed.Tick(93);
        await failed.Tick(93);
        check(failed.Exchange.Open.Count == 2 && failed.Exchange.Open.Keys.All(x => !backup.Contains(x)),
            "last cover order moves after successful retry");

        foreach (bool shortSide in new[] { false, true })
        {
            var rolling = new GridTest(shortSide:shortSide);
            await rolling.Start();
            foreach (var price in new[] {100.7m,101.4m,101.99m,100m,99.1m,110m,89m,90m,93m,93.89m,99.93m})
            {
                await rolling.Tick(price);
                await rolling.Tick(price);
                var orders = rolling.Exchange.Open.Values.ToArray();
                if (orders.Length != 5 || orders.Select(o => o.Price).Distinct().Count() != 5 ||
                    orders.Sum(o => o.Size * o.Price * o.Multiplier) > 100 ||
                    !orders.All(o => GridPlan.InBand(o.Price,rolling.Exchange.Quote,rolling.Rule.Config,rolling.Rule.Grid!)))
                    throw new Exception($"Invalid rolling grid {shortSide} at {price}, {rolling.Rule.Status}");
            }
            check(true,$"repeated bid/ask shifts preserve size cap and distinct in-band prices, short={shortSide}");
        }

        var market = new GridTest();
        market.Rule.Exit = new(ExitMethod.Market,10);
        market.Exchange.Qty = 2000;
        await market.Start();
        var entry = market.Rule.Entries.First();
        market.Exchange.Fill(entry,100);
        await market.Tick(100);
        check(market.Exchange.Closes.Count == 0 && market.Rule.Closing!.Value == 9.8m, "USDT trigger waits below 10%");
        market.Exchange.Fill(entry,103);
        market.Engine.Invalidate(orderId:entry.Id);
        await market.Tick(100);
        var close = market.Rule.Closing!.Live!;
        check(close is { Size:103, MarketExit:true, ExitSide:Direction.Long } && market.Rule.Entries.Count() == 5,
            "threshold closes whole acquired quantity while keeping five entries");
        market.Exchange.Fill(close,103);
        market.Engine.Invalidate(orderId:close.Id);
        await market.Tick(100);
        market.Exchange.Fill(entry,104);
        market.Engine.Invalidate(orderId:entry.Id);
        await market.Tick(100);
        check(market.Rule.Closing is { Closed:103, Live.Size:1 } && market.Exchange.Closes.Count == 2,
            "threshold stays armed, new fill closes only its delta");
        market.Engine.Stop();
        await market.Tick(100);
        check(!market.Rule.Locked && market.Exchange.Open.Count == 0 && market.Exchange.Closes.Count == 2,
            "stop cancels entries and exit without new trades");

        var follow = new GridTest(shortSide:true);
        follow.Exchange.Qty = 500;
        follow.Rule.Exit = new(ExitMethod.Follow,0);
        await follow.Start();
        var opening = follow.Rule.Entries.First();
        follow.Exchange.Fill(opening,50);
        await follow.Tick(100);
        var first = follow.Exchange.Closes.Single();
        check(first is { ExitSide:Direction.Short, Price:100, Size:50 }, "short follows bid");
        follow.Exchange.Fill(first,15);
        follow.Exchange.Hold = first.ClientId;
        await follow.Tick(99,101);
        check(follow.Exchange.Closes.Count == 1 && first.Canceling, "following exit waits for terminal cancellation");
        follow.Exchange.Fill(first,25);
        follow.Exchange.Hold = null;
        follow.Clock.Step();
        await follow.Tick(98,101);
        check(follow.Exchange.Closes.Last() is { Size:25, Price:98 } && follow.Rule.Closing!.Closed == 25 &&
            follow.Rule.Entries.Count() == 5, "late close fill reduces replacement at fresh bid");

        var lost = new GridTest();
        lost.Exchange.LoseClose = true;
        lost.Exchange.Qty = 2000;
        lost.Rule.Exit = new(ExitMethod.Follow,100);
        await lost.Start();
        foreach (var o in lost.Rule.Entries.ToArray()) lost.Exchange.Fill(o,o.Size);
        await lost.Tick(100);
        check(lost.Rule.Closing is { Live.Id:null, EntriesDone:true } && lost.Rule.Locked, "unknown closing ACK saved");
        lost.Restart();
        await lost.Tick(100);
        check(lost.Exchange.Closes.Count == 1 && lost.Rule.Closing?.Live?.Id != null, "lost closing ACK reconciles once");
        var done = lost.Rule.Closing!.Live!;
        lost.Exchange.Fill(done,done.Size);
        lost.Engine.Invalidate(orderId:done.Id);
        await lost.Tick(100);
        check(!lost.Rule.Locked && lost.Rule.Closing.Remaining == 0, "rule finishes only after close fill");

        var one = new GridTest();
        one.Rule.Grid = null;
        one.Rule.Exit = new(ExitMethod.Follow,0);
        one.Exchange.Qty = 100;
        await one.Start();
        one.Exchange.Fill(one.Rule.Order!,10);
        await one.Tick(100);
        check(one.Rule.Closing!.Live is { Size:10, Price:101 } && one.Rule.Order != null, "single entry exits at ask");
        var net = new GridTest();
        net.card.OneWay = true;
        net.Rule.Exit = new(ExitMethod.Market,0);
        net.Exchange.Qty = 4;
        await net.Start();
        net.Exchange.Fill(net.Rule.Entries.First(),10);
        await net.Tick(100);
        net.Clock.Step();
        await net.Tick(100);
        check(net.Rule.Closing is { Netted:6, Live.Size:4, Live.NetPosition:true },
            "One-Way offsets 6 and closes only 4 of 10");
        var flat = new GridTest();
        flat.card.OneWay = true;
        flat.Rule.Exit = new(ExitMethod.Market,0);
        await flat.Start();
        flat.Exchange.Fill(flat.Rule.Entries.First(),10);
        await flat.Tick(100);
        flat.Clock.Step();
        await flat.Tick(100);
        check(flat.Exchange.Closes.Count == 0 && flat.Rule.Closing!.Netted == 10,
            "One-Way shared position already flat cannot trigger a reversal");
        var retry = new GridTest();
        retry.Exchange.RejectClose = true;
        retry.Exchange.Qty = 1000;
        retry.Rule.Exit = new(ExitMethod.Follow,0);
        await retry.Start();
        retry.Exchange.Fill(retry.Rule.Entries.First(),15);
        await retry.Tick(100);
        retry.Exchange.RejectClose = false;
        retry.Clock.Step();
        await retry.Tick(100);
        check(retry.Exchange.Closes.Single().Size == 15 && retry.Rule.Entries.Count() == 5, "definitive exit rejection retries, entry stays active");

        var order = new Order("cid",100,98,10,.001m) { Id="123", Canceling=true };
        JsonElement Terminal(long fill) => JsonSerializer.SerializeToElement(new { orderId="123", symbol="TESTUSDTM",
            type="canceled", status="done", filledSize=fill, size=10, canceledSize=10-fill, remainSize=0, price="98" });
        check(Exchange.ConfirmedCancel(Terminal(0),"TESTUSDTM",order) is { Active:false } &&
            Exchange.ConfirmedCancel(Terminal(1),"TESTUSDTM",order) == null &&
            Exchange.ConfirmedCancel(Terminal(0),"OTHER",order) == null, "WebSocket terminal fast path excludes stale or changed fills");
    }
}
