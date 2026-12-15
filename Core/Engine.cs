namespace AlgoTrade.Core;

// A rule runs on one synchronization context. Stop records intent synchronously,
// including while a network call is pending. No continuation can start a second step.
public sealed partial class Engine(Card card, Rule rule, IExchange exchange, Action save,
    Action<string, bool> alert, TimeProvider? clock = null)
{
    private DateTimeOffset Now => (clock ?? TimeProvider.System).GetUtcNow();
    private DateTimeOffset nextPoll, nextCancel, retry;
    private bool configure, dirty = true, resync = true;
    public bool Busy { get; private set; }
    public decimal? Market { get; private set; }
    private string Symbol => card.Symbol;
    private Parameters P => rule.Config;
    private bool Running => rule.Intent == Intent.Run;
    private bool Connected => exchange.Ready(Symbol);
    private bool Stopping => rule.Intent == Intent.Stop;

    public void Start()
    {
        if (Busy || rule.Locked) return;
        P.Validate();
        rule.Grid?.Validate(P);
        rule.ResetCycle();
        rule.PreviousValue = 0;
        rule.Intent = Intent.Run;
        rule.Status = "Подключение";
        rule.Log("Запуск");
        configure = resync = dirty = true;
        retry = nextCancel = default;
        save();
    }

    public void Stop()
    {
        if (!rule.Locked) return;
        rule.Intent = Intent.Stop;
        rule.Status = "Остановка";
        foreach (var order in rule.ActiveOrders) order.Canceling = true;
        rule.Suggested = null;
        if (rule.Basket != null)
            foreach (var level in rule.Basket.Levels) level.NextAttempt = default;
        rule.Log("Запрошена остановка");
        retry = nextCancel = default;
        dirty = true;
        save();
    }

    public void Detach()
    {
        if (!rule.Locked || Stopping) return;
        rule.Intent = rule.HasOrders ? Intent.Observe : Intent.Off;
        rule.Status = rule.HasOrders ? "Без перестановок" : "Остановлена";
        save();
    }

    public void Invalidate(bool reconnect = false, string? orderId = null)
    {
        if (rule.Grid != null && !string.IsNullOrEmpty(orderId) && !reconnect)
        {
            if (rule.Basket?.Levels.Any(l => l.Live?.Id == orderId) == true) changedOrders.Add(orderId);
            return;
        }
        dirty = true;
        resync |= reconnect;
    }

    private void End(string reason, bool error = false)
    {
        rule.Intent = Intent.Off;
        rule.Waiting = false;
        rule.Status = reason;
        rule.Log(reason);
        save();
        if (error) alert(reason, false);
    }

    public async Task Tick(Book? quote = null)
    {
        if (Busy || !rule.Locked || Now < retry) return;
        Busy = true;
        try
        {
            if (quote != null && !Stopping) Market = quote.Reference(P.Side);
            if (rule.Grid is { } grid && !rule.Waiting)
            {
                await GridStep(grid, quote);
                return;
            }
            if (rule.Order is { } o)
            {
                if (Stopping || o.Canceling)
                {
                    if (Now >= nextCancel) await CancelConfirmed(o);
                    return;
                }
                if (dirty || resync || Now >= nextPoll)
                {
                    dirty = false;
                    var state = await exchange.Lookup(Symbol, o);
                    nextPoll = Now.AddSeconds(12);
                    if (Apply(o, state)) return;
                }
                if (Stopping) return;
                if (!Running) { rule.Status = "Без перестановок"; return; }
                if (!Connected) { Pause(); return; }
                if (resync)
                {
                    resync = false;
                    await exchange.Position(Symbol, P.Side);
                    if (!Connected || resync || Stopping) return;
                }
                rule.Status = "Работает";
                if (quote == null && Now >= nextBook)
                {
                    quote = await exchange.Book(Symbol);
                    nextBook = Now.AddSeconds(5);
                    Market = quote.Reference(P.Side);
                }
                if (Stopping || !Running || !Connected || resync) return;
                if ((o.Seen > 0 && P.Partial == Partial.NewOrder) ||
                    (quote != null && Pricing.Moved(o, quote, P)))
                {
                    o.Canceling = true;
                    rule.Log("Снятие перед заменой");
                    save();
                    await CancelConfirmed(o);
                }
                return;
            }

            if (!Running) { End("Остановлена"); return; }
            if (!Connected) { Pause(); return; }
            if (rule.Waiting)
            {
                rule.Status = "Ждём закрытия";
                if (!dirty && Now < nextPoll) return;
                dirty = false;
                var qty = await exchange.Position(Symbol, P.Side);
                nextPoll = Now.AddSeconds(3);
                if (!Running || !Connected) return;
                if (qty != 0) { rule.FlatSince = null; return; }
                // Require a second fresh REST confirmation after settlement.
                if (rule.FlatSince == null) { rule.FlatSince = Now; return; }
                if (Now - rule.FlatSince < TimeSpan.FromSeconds(2)) return;
                rule.ResetCycle();
                rule.PreviousValue = 0;
                rule.Log("Закрытие подтверждено");
                save();
                if (rule.Grid != null) return;
            }

            resync = false;
            await Place();
        }
        catch (Rejected e) when (!rule.HasOrders)
        {
            if (Stopping) End("Остановлена");
            else End(e.Message, true);
        }
        catch (Exception e) when (e is not StorageFailure)
        {
            Pause(e is Rejected r ? r.Message : null);
            if (Stopping && !rule.HasOrders) End("Остановлена");
        }
        finally { Busy = false; }
    }

    private DateTimeOffset nextBook;
    private void Pause(string? reason = null)
    {
        resync = dirty = true;
        rule.FlatSince = null;
        retry = Now.AddSeconds(3);
        rule.Status = reason ?? (rule.Order is { Id: null } ? "Сверка clientOid" : "Пауза · проверка связи");
    }

    private async Task Place()
    {
        var c = await exchange.Instrument(Symbol);
        if (!Running || !Connected || resync) return;
        if (card.Leverage < 1 || card.Leverage > c.MaxLeverage || (!c.Cross && card.Margin == Margin.Cross))
            throw new Rejected("Проверьте плечо и режим маржи контракта.");
        await exchange.Prepare(card, configure);
        configure = false;
        if (!Running || !Connected || resync) return;
        await exchange.Position(Symbol, P.Side);
        var b = await exchange.Book(Symbol);
        var observed = Now;
        if (!Running || !Connected || resync) return;
        var o = Pricing.Calculate(c, b, P, rule.Target - rule.Filled);
        Market = o.Reference;
        if (rule.Target == 0) rule.Target = o.Size;
        rule.Order = o;
        rule.Status = "Отправка";
        save(); // durable write-ahead, even if the HTTP response never arrives
        try
        {
            o.Id = await exchange.Submit(card, P.Side, o, () => Running && Connected && !resync && Now - observed < TimeSpan.FromSeconds(4));
        }
        catch (Rejected)
        {
            // Only a definitive rejection can forget this clientOid.
            rule.Order = null;
            throw;
        }
        rule.Log($"Выставлено {o.Size} контр. по {o.Price:G29}");
        rule.Status = Stopping ? "Остановка" : "Работает";
        nextBook = Now.AddSeconds(5);
        dirty = true;
        save();
    }

    private async Task CancelConfirmed(Order o)
    {
        rule.Status = Stopping ? "Снятие заявки" : "Перестановка";
        try
        {
            if (o.Id == null && Apply(o, await exchange.Lookup(Symbol, o))) return;
            try { await exchange.Cancel(Symbol, o); }
            catch (Exception e) when (e is not StorageFailure) { /* DELETE may have succeeded. */ }
            if (Apply(o, await exchange.Lookup(Symbol, o))) return;
        }
        catch (Exception e) when (e is not StorageFailure) { resync = true; }
        o.Attempts++;
        nextCancel = Now.AddSeconds(Math.Min(15, o.Attempts * 2));
        rule.Status = $"Снятие не подтверждено · {o.Attempts}";
        if (o.Attempts == 3) rule.Log("Три попытки снятия без подтверждения");
        save();
        if (o.Attempts == 3) alert("Не удалось подтвердить отмену трижды. Повторяю.", true);
    }

    private bool Apply(Order o, Snapshot state)
    {
        if (state.Id.Length == 0 || o.Id != null && o.Id != state.Id ||
            state.Filled < o.Seen || state.Filled > o.Size || state.Value < o.SeenValue)
            throw new IOException("Order state");
        bool changed = o.Id == null || state.Filled != o.Seen || o.SeenValue != state.Value;
        o.Id = state.Id;
        if (state.Filled != o.Seen) rule.Log($"Исполнено +{state.Filled - o.Seen} контр.");
        rule.Filled += state.Filled - o.Seen;
        rule.FilledValue += state.Value - o.SeenValue;
        o.Seen = state.Filled;
        o.SeenValue = state.Value;
        bool early = !rule.EarlySent && P.Early is decimal pct && rule.Filled * 100m >= rule.Target * pct;
        rule.EarlySent |= early;
        bool full = !state.Active && rule.Filled == rule.Target;
        if (!state.Active)
        {
            rule.Order = null;
            nextCancel = default;
            if (full)
            {
                rule.Waiting = Running && P.Repeat;
                rule.FlatSince = null;
                if (!rule.Waiting) rule.Intent = Intent.Off;
                rule.Status = rule.Waiting ? "Ждём закрытия" : "Исполнена";
                rule.Log("Лимитка исполнена полностью");
                nextPoll = Now.AddSeconds(2);
                dirty = false;
            }
            else if (!Running) End("Остановлена");
            else if (!o.Canceling) End("Заявка снята биржей", true);
            else
            {
                if (P.Partial == Partial.NewOrder && o.Seen > 0)
                {
                    rule.PreviousValue += rule.FilledValue;
                    rule.ResetCycle();
                    rule.Log("Новый номинал после частичного исполнения");
                }
                rule.Status = "Замена";
            }
        }
        if (!state.Active || changed || early) save();
        if (early) alert($"Достигнут порог исполнения {P.Early}%", false);
        if (full) alert("Заявка исполнена полностью", false);
        return !state.Active;
    }
}

public sealed class StorageFailure(Exception cause) : Exception("Не удалось сохранить состояние.", cause);
