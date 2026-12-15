using System.Text.Json.Serialization;

namespace AlgoTrade.Core;

public enum ExitMethod { Market, Follow }

// Zero means any fill, 100 means the terminal fill (including lot rounding).
public sealed record ExitOptions(ExitMethod Method, decimal Percent)
{
    public void Validate()
    {
        if (!Enum.IsDefined(Method) || Percent is < 0 or > 100)
            throw new Rejected("Проверьте условие и способ выхода.");
    }
}

public sealed class ExitProgress
{
    public long Opened { get; set; }
    public long Closed { get; set; }
    public long Netted { get; set; }
    public decimal Value { get; set; }
    public bool Triggered { get; set; }
    public bool EntriesDone { get; set; }
    public bool Interrupted { get; set; }
    public Order? Live { get; set; }
    public string? Problem { get; set; }
    [JsonIgnore] public long Remaining => Opened - Closed - Netted;
}

public sealed partial class Engine
{
    private DateTimeOffset exitPoll, exitRetry, exitBook;
    private bool exitDirty = true;
    private (long Amount, long Opened, DateTimeOffset Time)? netCheck;

    private void RecordEntry(long qty, decimal value)
    {
        if (rule.Exit is not { } config || rule.Closing is not { } state) return;
        state.Opened = checked(state.Opened + qty);
        state.Value += value;
        if (!state.Triggered && state.Opened > 0 && config.Percent < 100 &&
            state.Value * 100 >= P.Notional * config.Percent)
        {
            state.Triggered = true;
            rule.Log("Условие выхода выполнено");
        }
    }

    private void FinishEntries()
    {
        rule.FlatSince = null;
        if (rule.Closing is { } state)
        {
            state.EntriesDone = true;
            state.Triggered = true;
            rule.Status = "Вход исполнен";
            return;
        }
        rule.Waiting = Running && P.Repeat;
        if (!rule.Waiting) rule.Intent = Intent.Off;
        rule.Status = rule.Waiting ? "Ждём закрытия" : "Исполнена";
    }

    private void ExitProblem(ExitProgress state, string reason, int seconds = 3)
    {
        exitRetry = Now.AddSeconds(seconds);
        if (state.Problem == reason) return;
        state.Problem = reason;
        rule.Log("Выход · " + reason);
        save();
        alert("Выход · " + reason,true);
    }

    private void ApplyClose(ExitProgress state, Order order, Snapshot result)
    {
        if (string.IsNullOrWhiteSpace(result.Id) || order.Id != null && order.Id != result.Id ||
            result.Filled < order.Seen || result.Filled > order.Size || result.Value < order.SeenValue ||
            result.Filled - order.Seen > state.Remaining)
            throw new IOException("Inconsistent closing order");
        bool changed = order.Id == null || !result.Active || result.Filled != order.Seen || state.Problem != null;
        order.Id = result.Id;
        long delta = result.Filled - order.Seen;
        if (delta > 0) rule.Log($"Выход · закрыто +{delta} контр.");
        state.Closed += delta;
        order.Seen = result.Filled;
        order.SeenValue = result.Value;
        state.Problem = null;
        if (!result.Active)
        {
            state.Live = null;
            if (Running && !order.Canceling && result.Filled < order.Size)
            {
                if (order.MarketExit)
                    ExitProblem(state,"Рынок исполнил не весь объём. Сверяем остаток.");
                else
                    ExitProblem(state,"Лимитка снята. Повтор по свежей цене.");
            }
        }
        if (changed) save();
    }

    private async Task CancelClose(ExitProgress state, Order order)
    {
        if (!order.Canceling)
        {
            order.Canceling = true;
            exitStarted = Now;
            save();
        }
        try
        {
            if (order.Id == null) ApplyClose(state,order,await exchange.Lookup(Symbol,order));
            if (state.Live == null || !Stopping && !Running) return;
            try { await exchange.Cancel(Symbol,order); }
            catch (Exception e) when (e is not StorageFailure) { /* Only the terminal lookup releases this size. */ }
            ApplyClose(state,order,await exchange.Lookup(Symbol,order));
            if (state.Live == null) return;
        }
        catch (Exception e) when (e is not StorageFailure) { exitDirty = true; }
        order.Attempts++;
        exitRetry = RetryCancel(order.Attempts);
        state.Problem = $"Подтверждаем отмену выхода · {order.Attempts}";
        save();
        if (order.Attempts == 3) alert("Не подтверждена отмена выхода. Повторяю.",true);
    }

    private decimal ExitPrice(Book book) => book.Reference(P.Side == Direction.Long ? Direction.Short : Direction.Long);

    private async Task StepExit(ExitProgress state, Book? quote)
    {
        try
        {
            if (resync && Running && Connected && state.EntriesDone)
            {
                resync = false;
                exitDirty = true;
                dirty = true;
            }
            if (state.Live is { } live)
            {
                if (Stopping || Running && live.Canceling && Connected)
                {
                    await CancelClose(state,live);
                    if (state.Live != null) return;
                }
                else if (exitDirty || Now >= exitPoll || live.Id == null || resync)
                {
                    exitDirty = false;
                    ApplyClose(state,live,await exchange.Lookup(Symbol,live));
                    exitPoll = Now.AddSeconds(live.MarketExit ? 1 : 4);
                }
            }
            if (!Running)
            {
                if (!rule.HasOrders && rule.Locked) End("Остановлена");
                return;
            }
            if (!Connected || resync || exitRetry > Now || rule.Exit is not { } config) return;
            if (!state.Triggered && card.OneWay && state.Remaining > 0 && (netCheck != null || state.Opened != lastNetEntry))
            {
                var qty = await exchange.Position(Symbol,P.Side,true);
                if (!Running || !Connected || resync) return;
                CheckNet(state,qty);
            }
            if (!state.Triggered) return;
            if (state.Live is { } current)
            {
                if (current.MarketExit || current.Canceling) return;
                bool grow = state.Opened > current.EntryCount;
                if (!grow && quote == null && Now >= exitBook)
                {
                    quote = await exchange.Book(Symbol);
                    exitBook = Now.AddSeconds(1);
                }
                if (!Running || !Connected || resync) return;
                if (!grow && (quote == null || ExitPrice(quote) == current.Price)) return;
                await PrepareMove();
                if (!Running || !Connected || resync) return;
                await CancelClose(state,current);
                if (state.Live != null || !Running || !Connected || resync) return;
            }
            if (state.Remaining == 0)
            {
                if (!state.EntriesDone || rule.HasEntries) return;
                rule.Waiting = P.Repeat && !state.Interrupted;
                rule.FlatSince = null;
                if (!rule.Waiting) rule.Intent = Intent.Off;
                rule.Status = rule.Waiting ? "Ждём закрытия" : "Цепочка завершена";
                rule.Log($"Выход завершён · {state.Closed} контр. · взаимозачёт {state.Netted}");
                nextPoll = Now.AddSeconds(2);
                dirty = false;
                save();
                alert("Набранный объём закрыт",false);
                return;
            }
            await PlaceExit(state,config);
        }
        catch (Exception e) when (e is not StorageFailure)
        {
            exitDirty = true;
            ExitProblem(state,e is Rejected r ? r.Message : "Сверка выхода с KuCoin",e is Rejected ? 10 : 3);
        }
    }

    private long lastNetEntry;
    // In One-Way an opposing entry may have already reduced or reversed the shared position.
    // Wait for a second fresh snapshot before treating the shortfall as an offset.
    private bool CheckNet(ExitProgress state, long position)
    {
        lastNetEntry = state.Opened;
        if (position >= state.Remaining) { netCheck = null; return true; }
        if (netCheck is not { } prior || prior.Amount != position || prior.Opened != state.Opened)
        {
            netCheck = (position,state.Opened,Now);
            exitRetry = Now.AddSeconds(1);
            return false;
        }
        if (Now - prior.Time < TimeSpan.FromSeconds(1)) return false;
        long offset = state.Remaining - position;
        state.Netted += offset;
        netCheck = null;
        state.Problem = null;
        rule.Log($"One-Way · встречными сделками закрыто {offset} контр.");
        save();
        return position > 0;
    }

    private async Task PlaceExit(ExitProgress state, ExitOptions config)
    {
        bool Safe() => Running && Connected && !resync && state.Live == null;
        bool market = config.Method == ExitMethod.Market;
        var c = await PrepareMove();
        if (!Safe()) return;
        long position = await exchange.Position(Symbol,P.Side,card.OneWay);
        if (!Safe()) return;
        if (card.OneWay && !CheckNet(state,position)) return;
        if (position < state.Remaining)
        {
            ExitProblem(state,"Объём позиции меньше расчётного. Сверьте позицию на бирже.");
            return;
        }
        long size = Math.Min(state.Remaining, market ? c.MarketMaxSize : c.MaxSize);
        if (size <= 0 || size % c.Lot != 0) throw new Rejected("Недопустимый размер выхода.");
        decimal price = market ? 0 : ExitPrice(await exchange.FreshBook(Symbol));
        if (!Safe()) return;
        var observed = Now;
        var order = new Order(Guid.NewGuid().ToString("N"),price,price,size,c.Multiplier) { ExitSide = P.Side, EntryCount = state.Opened, NetPosition = card.OneWay };
        state.Live = order;
        state.Problem = null;
        exitDirty = true;
        save();
        try
        {
            order.Id = await exchange.Submit(card,P.Side,order,
                () => Running && Connected && !resync && Now - observed < TimeSpan.FromSeconds(4));
        }
        catch (Rejected)
        {
            state.Live = null;
            throw;
        }
        ReportDelay(ref exitStarted,"Выход");
        rule.Log($"Выход · {size} контр. · " + (market ? "рынок" : $"цена {price:G29}"));
        exitBook = Now.AddSeconds(1);
        save();
    }
}
