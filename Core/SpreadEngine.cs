namespace AlgoTrade.Core;

public sealed partial class Engine
{
    private async Task SpreadStep()
    {
        try
        {
            if (Running && Capture.Entered || Stopping)
                PullSpread(Stopping ? rule.ActiveOrders : rule.Entries,Now);

            bool reconcile = dirty || Running && resync || Now >= nextPoll;
            dirty = false;
            if (reconcile) nextPoll = Now.AddSeconds(Capture.Entered ? 1 : 8);
            foreach (var side in Sides)
            {
                var leg = Capture.Leg(side);
                if (leg.Entry is { } entry)
                    await SyncSpread(side,leg,entry,reconcile);
                if (leg.Exit.Live is { } close)
                    await SyncSpread(side,leg,close,reconcile);
            }
            if (!Running)
            {
                if (!rule.HasOrders) End("Остановлена");
                return;
            }
            if (rule.ActiveOrders.Any(o => o.Canceling || o.Id == null))
            {
                rule.Status = "Сверка заявок KuCoin";
                return;
            }
            if (!Connected || Now < retry) return;
            if (resync)
            {
                resync = false;
                baseline = false;
            }
            if (Capture.Entered)
            {
                if (!rule.HasEntries) await SpreadExit(reconcile);
                return;
            }
            if (!CanEnter) return;
            var c = prepared;
            if (c == null)
                c = await PrepareMove();
            if (!CanEnter) return;
            foreach (var side in Sides)
            {
                var leg = Capture.Leg(side);
                leg.Zone = FindZone(c,side);
                if (leg.Entry is { } live && live.Price != leg.Zone?.Price)
                {
                    PullSpread([live],Now,urgent:false);
                    rule.Log(leg.Zone == null ? "Зона исчезла" : "Граница сместилась");
                    save();
                }
            }
            if (!CanEnter) return;
            bool placing = Sides.Any(side => Capture.Leg(side) is { Zone:not null, Entry:null });
            if (!baseline || reconcile || placing)
            {
                var positions = await exchange.Positions(Symbol,card.OneWay);
                if (!CanEnter) return;
                if (card.OneWay && positions != (0L,0L) ||
                    rule.HasEntries && positions != (Capture.Long.Reserve,Capture.Short.Reserve))
                {
                    PullSpread(rule.Entries,Now);
                    var message = card.OneWay ? "Пауза · One-Way требует нулевой позиции" : "Пауза · изменилась позиция";
                    if (rule.Status != message)
                    {
                        rule.Log(message);
                        alert(message,false);
                    }
                    rule.Status = message;
                    baseline = false;
                    retry = Now.AddSeconds(1);
                    return;
                }
                (Capture.Long.Reserve,Capture.Short.Reserve) = positions;
                baseline = true;
            }
            if (placing)
            {
                c = await PrepareMove();
                foreach (var side in Sides)
                {
                    if (!CanEnter || dirty) return;
                    if (Capture.Leg(side).Entry == null) await SubmitSpreadEntry(c,side);
                }
            }
            if (CanEnter) rule.Status = rule.HasEntries ? "Работает" : "Поиск границ";
        }
        catch (Exception ex) when (ex is not StorageFailure)
        {
            if (Running) PullSpread(rule.Entries,Now);
            if (ex is Rejected && !Capture.Entered && !rule.HasOrders)
            {
                End(ex.Message,true);
                return;
            }
            retry = Now.AddSeconds(2);
            dirty = resync = true;
            rule.FlatSince = null;
            var reason = ex is Rejected ? ex.Message : "Сверка с KuCoin";
            if (rule.Status != reason)
            {
                rule.Log(reason);
                if (Capture.Entered || ex is Rejected) alert(reason,true);
            }
            rule.Status = reason;
            save();
        }
    }

    private LiquidityZone? FindZone(Contract c, Direction side, Order? unsent = null)
    {
        var own = card.Rules.Append(rule).Distinct().SelectMany(r => r.ActiveOrders.Where(o =>
            o != unsent && (o.ExitSide is { } exit ? exit != side :
                r.Capture != null ? r.Capture.Leg(side).Entry == o : r.Config.Side == side) && !o.MarketExit));
        return SpreadPricing.Find(c,depth!,side,P.Offset,own);
    }

    private async Task SubmitSpreadEntry(Contract c, Direction side)
    {
        var leg = Capture.Leg(side);
        leg.Zone = FindZone(c,side);
        if (leg.Zone == null) return;
        var order = Pricing.AtPrice(c,depth!.Top.Reference(side),leg.Zone.Price,P.Notional);
        leg.ReferenceMid = depth.Mid;
        leg.Entry = order;
        rule.Status = "Отправка входа";
        save();
        bool Allowed() => CanEnter && !dirty && !order.Canceling &&
            SpreadPricing.Allowed(side,order.Price,depth!.Top,P.Offset) && FindZone(c,side,order)?.Price == order.Price;
        bool aborted = false;
        try
        {
            order.Id = await exchange.Submit(card,side,order,() => !(aborted = !Allowed()));
            ReplayNotice(order);
            rule.Log($"Вход · {order.Size} контр. по {order.Price:G29}");
            save();
        }
        catch (Rejected) when (order.Id == null)
        {
            leg.Entry = null;
            requests.Remove(order.ClientId);
            save();
            if (!aborted) throw;
        }
    }

    private async Task SyncSpread(Direction side, SpreadLeg leg, Order order, bool reconcile)
    {
        var key = order.ClientId;
        if (Now < retryCancel.GetValueOrDefault(key)) return;
        if (order.Canceling && (Running || Stopping)) PullSpread([order],Now);
        requests.TryGetValue(key,out var request);
        if (!reconcile && request == null && order.Id != null) return;
        try
        {
            if (request != null) await request.Delivery;
            var snapshot = await exchange.Lookup(Symbol,order);
            var confirmed = Now;
            if (order.Id == null && !string.IsNullOrEmpty(snapshot.Id))
            {
                order.Id = snapshot.Id;
                ReplayNotice(order);
                save();
            }
            if (snapshot.Filled < order.Reported) throw new IOException("REST behind order push");
            if (order.ExitSide != null) ApplyClose(leg.Exit,order,snapshot);
            else ApplySpreadEntry(leg,side,order,snapshot);
            if (!snapshot.Active)
            {
                if (requests.Remove(key,out var sent) && sent.Sent is { } at)
                    rule.Log($"Сигнал → отправка {(at - sent.Signal).TotalMilliseconds:0} мс · отправка → подтверждение {(confirmed - at).TotalMilliseconds:0} мс");
                retryCancel.Remove(key);
                save();
                return;
            }
            if (request == null) return;
        }
        catch (Exception ex) when (ex is not StorageFailure)
        {
            if (Running) PullSpread(rule.Entries,Now);
            resync = true;
            if (request == null && (!order.Canceling || rule.Intent == Intent.Observe))
            {
                retryCancel[key] = Now.AddSeconds(1);
                throw;
            }
            if (request == null) return;
        }
        requests.Remove(key);
        retryCancel[key] = RetryCancel(++order.Attempts);
        if (order.Attempts == 3) alert("Три попытки отмены без подтверждения. Повторяю.",true);
        save();
    }

    private void ApplySpreadEntry(SpreadLeg leg, Direction side, Order order, Snapshot result)
    {
        if (string.IsNullOrEmpty(result.Id) || order.Id != null && order.Id != result.Id ||
            result.Filled < order.Seen ||
            result.Filled > order.Size || result.Value < order.SeenValue)
            throw new IOException("Inconsistent spread entry");
        var delta = result.Filled - order.Seen;
        bool changed = delta > 0 || !result.Active || order.Id == null;
        order.Id = result.Id;
        if (delta > 0)
        {
            SignalFill(leg,side,result.Filled);
            leg.Exit.Opened += delta;
            rule.Filled += delta;
            rule.FilledValue += result.Value - order.SeenValue;
            rule.Log($"Вход · +{delta} контр.");
        }
        order.Seen = result.Filled;
        order.SeenValue = result.Value;
        if (!result.Active)
        {
            leg.Entry = null;
            if (Running && !order.Canceling && result.Filled == 0 && !Capture.Entered)
            {
                Stop();
                alert("Входная заявка снята биржей",true);
            }
        }
        if (changed) save();
    }
}
