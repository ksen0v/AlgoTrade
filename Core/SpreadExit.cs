namespace AlgoTrade.Core;

public sealed partial class Engine
{
    private DateTimeOffset positionPoll;
    private (long Long, long Short)? shortfall;
    private DateTimeOffset shortfallAt;

    // Without removing our own best quote, following the spread would make
    // the closing order walk into the opposite side one tick at a time.
    private Book? ExternalBook()
    {
        if (!DepthFresh) return null;
        static decimal Outside(DepthLevel[] levels, Order? order)
        {
            foreach (var level in levels)
                if (order == null || level.Price != order.Price || level.Size > order.Size - order.Seen)
                    return level.Price;
            return 0;
        }
        var bid = Outside(depth!.Bids,Capture.Short.Exit.Live);
        var ask = Outside(depth.Asks,Capture.Long.Exit.Live);
        return bid > 0 && ask > bid ? new(bid,ask) : null;
    }

    private bool UseMarket(SpreadLeg leg) => Settings.MarketOnTimeout && leg.TimedOut;
    private decimal? Inside(Direction side, Contract c)
    {
        if (ExternalBook() is not { } book) return null;
        var target = SpreadPricing.Inside(book,c.Tick,side);
        // Both hedge legs can fill together. Never cross our other reduce-only order.
        if (side == Direction.Long && Capture.Short.Exit.Live is { MarketExit:false } buy && target <= buy.Price ||
            side == Direction.Short && Capture.Long.Exit.Live is { MarketExit:false } sell && target >= sell.Price)
            return null;
        return target;
    }

    private async Task SpreadExit(bool reconcile)
    {
        rule.Status = "Ждём закрытия";
        if (card.OneWay)
        {
            long crossed = Math.Min(Capture.Long.Exit.Remaining,Capture.Short.Exit.Remaining);
            if (crossed > 0)
            {
                Capture.Long.Exit.Netted += crossed;
                Capture.Short.Exit.Netted += crossed;
                rule.Log($"One-Way · взаимозачёт {crossed} контр.");
                save();
            }
        }
        bool Safe() => Running && Connected && !resync && !rule.HasEntries;
        if (prepared == null && Capture.Exits.Any(o => !o.MarketExit))
        {
            await PrepareMove();
            if (!Safe()) return;
        }
        bool place = false;
        foreach (var side in Sides)
        {
            var leg = Capture.Leg(side);
            if (leg.Exit.Remaining <= 0) continue;
            if (leg.Exit.Live is { } live)
            {
                if (!live.MarketExit && (UseMarket(leg) || prepared != null && DepthFresh && Inside(side,prepared) != live.Price))
                {
                    PullSpread([live],Now,urgent:UseMarket(leg));
                    save();
                }
            }
            else if (UseMarket(leg) || Settings.AutoLimit)
            {
                if (UseMarket(leg) || prepared == null || Inside(side,prepared) != null) place = true;
                else rule.Status = "Ждём тик внутри спреда";
            }
        }
        if (Capture.Exits.Any(o => o.Canceling) || Now < exitRetry) return;
        if (!place && !reconcile && Now < positionPoll) return;
        if (place) await PrepareMove();
        if (!Safe()) return;
        var positions = await exchange.Positions(Symbol,card.OneWay);
        if (!Safe() || dirty) return;
        positionPoll = Now.AddSeconds(1);
        long availableLong = Math.Max(0,positions.Long - Capture.Long.Reserve);
        long availableShort = Math.Max(0,positions.Short - Capture.Short.Reserve);
        bool deficient = availableLong < Capture.Long.Exit.Remaining || availableShort < Capture.Short.Exit.Remaining;

        // A position event may precede the matching order event. Release the
        // live quantity only after cancellation and a terminal cumulative lookup.
        if (deficient && Capture.Exits.Any())
        {
            PullSpread(Capture.Exits,Now);
            save();
            return;
        }
        if (deficient)
        {
            if (shortfall != positions)
            {
                shortfall = positions;
                shortfallAt = Now;
                exitRetry = Now.AddSeconds(1);
                return;
            }
            if (Now - shortfallAt < TimeSpan.FromSeconds(1)) return;
            Capture.Long.Exit.Netted += Math.Max(0,Capture.Long.Exit.Remaining - availableLong);
            Capture.Short.Exit.Netted += Math.Max(0,Capture.Short.Exit.Remaining - availableShort);
            rule.Log("Учтено сокращение позиции на бирже");
            save();
        }
        shortfall = null;
        if (!Capture.Exits.Any() && Capture.Long.Exit.Remaining == 0 && Capture.Short.Exit.Remaining == 0)
        {
            if (availableLong != 0 || availableShort != 0)
            {
                rule.FlatSince = null;
                rule.Status = "Пауза · проверьте общую позицию";
                return;
            }
            if (rule.FlatSince == null) { rule.FlatSince = Now; return; }
            if (Now - rule.FlatSince < TimeSpan.FromSeconds(1)) return;
            rule.Log($"Закрытие подтверждено · вход {rule.Filled} контр.");
            rule.ResetCycle();
            baseline = false;
            mids.Clear();
            retryCancel.Clear();
            dirty = true;
            rule.Status = "Новый цикл";
            save();
            return;
        }
        if (!place || prepared == null) return;
        foreach (var side in Sides)
        {
            var leg = Capture.Leg(side);
            var state = leg.Exit;
            if (state.Live != null || state.Remaining <= 0 || !Safe() || dirty) continue;
            var market = UseMarket(leg);
            decimal? price = market ? 0m : Settings.AutoLimit ? Inside(side,prepared) : null;
            if (price == null) { rule.Status = "Ждём тик внутри спреда"; continue; }
            long size = Math.Min(state.Remaining,market ? prepared.MarketMaxSize : prepared.MaxSize);
            if (size <= 0 || size % prepared.Lot != 0) throw new Rejected("Недопустимый размер выхода.");
            var order = new Order(Guid.NewGuid().ToString("N"),price.Value,price.Value,size,prepared.Multiplier)
                { ExitSide = side, NetPosition = card.OneWay, EntryCount = state.Opened };
            state.Live = order;
            save();
            bool aborted = false;
            bool Allowed() => Safe() && !dirty && !order.Canceling && market == UseMarket(leg) &&
                (market || price == Inside(side,prepared));
            try
            {
                order.Id = await exchange.Submit(card,side,order,() => !(aborted = !Allowed()));
                ReplayNotice(order);
                rule.Log($"Выход · {size} контр. · " + (market ? "рынок" : $"{price:G29}"));
                nextPoll = Now;
                save();
            }
            catch (Rejected)
            {
                state.Live = null;
                requests.Remove(order.ClientId);
                save();
                if (!aborted) throw;
            }
        }
    }
}
