namespace AlgoTrade.Core;

public sealed partial class Engine
{
    private static readonly Direction[] Sides = [Direction.Long, Direction.Short];
    private SpreadState Capture => rule.Capture!;
    private SpreadOptions Settings => rule.Spread!;
    private MarketDepth? depth;
    private DateTimeOffset depthAt;
    private readonly Queue<(DateTimeOffset At,decimal Mid)> mids = new();
    public BinanceGuard Guard { get; private set; } = new();
    public string? SpreadPause { get; private set; }
    private bool baseline, armed;
    private bool spreadWake;
    private readonly Dictionary<string,OrderNotice> earlyNotices = [];
    private readonly Dictionary<string,CancelRequest> requests = [];
    private readonly Dictionary<string,DateTimeOffset> retryCancel = [];

    private void ResetSpread()
    {
        depth = null;
        mids.Clear();
        earlyNotices.Clear();
        shortfall = null;
        positionPoll = default;
        requests.Clear();
        retryCancel.Clear();
        Guard = new();
        armed = baseline = false;
        SpreadPause = null;
        nextPoll = default;
    }

    private bool DepthFresh => depth != null && Now - depthAt < TimeSpan.FromSeconds(3);
    private bool BinanceFresh => Guard.Last is { } time && Now - time < TimeSpan.FromSeconds(3);
    private bool CanEnter => Running && Connected && DepthFresh && BinanceFresh && Guard.Ready &&
        SpreadPause == null && !Capture.Entered && !resync && !rule.ActiveOrders.Any(o => o.Canceling);

    public void OnBinance(decimal? mid)
    {
        if (!Running || rule.Spread == null) return;
        var now = Now;
        if (mid is not > 0 || Guard.Last != null && !BinanceFresh)
        {
            Guard = new();
            SuspendSpread("Нет котировки Binance",now);
            if (mid is not > 0) return;
        }
        if (Guard.Add(now,mid.Value))
            SuspendSpread("Импульс Binance",now);
    }

    public void OnDepth(MarketDepth? book)
    {
        if (!Running || rule.Spread == null) return;
        var now = Now;
        if (book == null || depth != null && (!DepthFresh || book.Sequence <= depth.Sequence))
        {
            depth = null;
            mids.Clear();
            Guard = new();
            SuspendSpread("Разрыв стакана KuCoin",now);
            if (book == null) return;
        }
        depth = book;
        depthAt = book.At is { } time && time < now ? time : now;
        if (Capture.Entered)
        {
            ObserveReturn(depthAt,ExternalBook());
            return;
        }

        // Retain a short pre-trade sample. Do not follow a sweep into the forbidden band.
        mids.Enqueue((depthAt,book.Mid));
        while (mids.Count > 1 && depthAt - mids.Peek().At > TimeSpan.FromMilliseconds(250)) mids.Dequeue();
        foreach (var side in Sides)
        {
            var leg = Capture.Leg(side);
            if (leg.Entry is not { Canceling:false } order) continue;
            if (!SpreadPricing.Allowed(side,order.Price,book.Top,P.Offset))
            {
                PullSpread([order],now);
                rule.Log("Снятие · нарушен минимальный отступ");
                save();
            }
            else leg.ReferenceMid = mids.Peek().Mid;
        }
    }

    // Private pushes can arrive while a REST call is in flight. They fence new
    // entries immediately. Only cumulative reconciled snapshots change quantities.
    public void OnOrder(OrderNotice notice)
    {
        if (rule.Capture == null || !rule.Locked || notice.Symbol != Symbol || notice.Filled <= 0) return;
        var order = rule.ActiveOrders.FirstOrDefault(o =>
            (o.Id == notice.Id || o.ClientId == notice.ClientId) &&
            (o.Id == null || o.Id == notice.Id) && (notice.ClientId.Length == 0 || o.ClientId == notice.ClientId));
        if (order == null)
        {
            // Some tradeOrders messages omit clientOid and precede the POST response.
            if (notice.ClientId.Length == 0 && rule.ActiveOrders.Any(o => o.Id == null))
            {
                if (earlyNotices.Count >= 128) earlyNotices.Remove(earlyNotices.Keys.First());
                earlyNotices[notice.Id] = notice;
            }
            return;
        }
        if (notice.Filled <= Math.Max(order.Reported,order.Seen)) return;
        order.Id ??= notice.Id;
        order.Reported = notice.Filled;
        dirty = spreadWake = true;
        if (order.ExitSide == null)
        {
            var side = Capture.Long.Entry == order ? Direction.Long : Direction.Short;
            SignalFill(Capture.Leg(side),side,notice.Filled,notice.MatchedAt);
        }
        save();
    }

    private void ReplayNotice(Order order)
    {
        if (earlyNotices.Remove(order.Id!,out var notice)) OnOrder(notice);
    }

    private void SignalFill(SpreadLeg leg, Direction side, long amount, DateTimeOffset? matched = null)
    {
        if (leg.FirstFill != null) return;
        var now = Now;
        leg.FirstFill = matched is { } at && at < now ? at : now;
        if (Running || Stopping) PullSpread(rule.Entries,now);
        rule.Status = "Исполнение · сверка входов";
        string text = $"{(side == Direction.Long ? "Лонг" : "Шорт")} · исполнено {amount} контр.";
        rule.Log(text);
        alert(text,false);
        if (matched != null && DepthFresh && depthAt >= matched)
            ObserveReturn(depthAt,ExternalBook());
        save();
    }

    private void SuspendSpread(string reason, DateTimeOffset now)
    {
        if (!Running) return;
        PullSpread(rule.Entries,now);
        if (SpreadPause == reason) return;
        SpreadPause = reason;
        if (!Capture.Entered) rule.Status = "Пауза · " + reason;
        if (!armed && !rule.HasEntries) return;
        armed = false;
        rule.Log("Пауза · " + reason);
        alert("Пауза · " + reason,false);
        save();
    }

    private void CheckSpread()
    {
        var now = Now;
        if (!Connected || !DepthFresh || !BinanceFresh)
        {
            if (!Connected || !DepthFresh) { depth = null; mids.Clear(); }
            if (Guard.Last != null && (!BinanceFresh || armed)) Guard = new();
            SuspendSpread(!Connected ? "Нет связи с KuCoin" : !DepthFresh ? "Нет свежего стакана KuCoin" :
                "Нет котировки Binance",now);
        }
        else if (!Guard.Ready)
        {
            SpreadPause ??= "Стабилизация Binance";
            if (!Capture.Entered) rule.Status = "Пауза · " + SpreadPause;
            PullSpread(rule.Entries,now);
        }
        else
        {
            if (SpreadPause != null && !Capture.Entered) rule.Log("Котировки стабильны");
            SpreadPause = null;
            armed = true;
        }
        if (Capture.Entered) ObserveReturn(now,null);
    }

    private void ObserveReturn(DateTimeOffset now, Book? book)
    {
        foreach (var side in Sides)
        {
            var leg = Capture.Leg(side);
            if (leg.FirstFill is not { } start || leg.Returned || leg.TimedOut ||
                leg.Exit.Opened > 0 && leg.Exit.Remaining == 0 && leg.Entry == null) continue;
            decimal sign = side == Direction.Long ? 1 : -1;
            var deadline = start.AddSeconds((double)Settings.ReturnSeconds);
            if (now >= start && now <= deadline && book != null && leg.ReferenceMid > 0 &&
                sign * ((book.Bid + book.Ask) / 2 - leg.ReferenceMid) >= -leg.ReferenceMid * Settings.Tolerance / 100)
            {
                leg.Returned = true;
                rule.Log("Возврат к середине спреда");
                save();
            }
            else if (now >= deadline)
            {
                leg.TimedOut = true;
                if (Settings.MarketOnTimeout && leg.Exit.Live is { MarketExit:false } order)
                    PullSpread([order],now);
                string msg = (side == Direction.Long ? "Лонг" : "Шорт") + " · нет подтверждения возврата цены!";
                alert(msg,true);
                rule.Log(msg);
                save();
            }
        }
    }

    private sealed class CancelRequest(DateTimeOffset signal)
    {
        public DateTimeOffset Signal { get; } = signal;
        public DateTimeOffset? Sent;
        public Task Delivery = Task.CompletedTask;
    }

    // Start both DELETEs before awaiting any REST work, even during Submit/Prepare.
    // The response to DELETE is never a terminal order confirmation.
    private void PullSpread(IEnumerable<Order> orders, DateTimeOffset signal, bool urgent = true)
    {
        foreach (var order in orders)
        {
            order.Canceling = true;
            if (requests.ContainsKey(order.ClientId) || Now < retryCancel.GetValueOrDefault(order.ClientId)) continue;
            var request = new CancelRequest(signal);
            requests.Add(order.ClientId,request);
            request.Delivery = Deliver(order,request,urgent);
        }
    }

    private async Task Deliver(Order order, CancelRequest request, bool urgent)
    {
        try { await exchange.CancelPriority(Symbol,order,() => request.Sent = Now,urgent); }
        catch (Exception ex) when (ex is not StorageFailure) { /* lookup resolves ambiguous DELETE */ }
    }
}
