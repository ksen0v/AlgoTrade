namespace AlgoTrade.Core;

public sealed partial class Engine
{
    private readonly HashSet<string> changedOrders = [];
    private IGridExchange GridApi => (IGridExchange)exchange;

    public void ApproveGrid()
    {
        if (Busy || !Running || rule.HasEntries && rule.Basket?.Rolling != true || rule.Suggested is not { } plan) return;
        rule.ApprovedCount = plan.Levels.Length;
        rule.Suggested = null;
        rule.Status = "Пересчёт сетки";
        rule.Log($"Подтверждено уровней — {rule.ApprovedCount}");
        retry = default;
        save();
    }

    private async Task GridStep(GridOptions grid, Book? quote)
    {
        var basket = rule.Basket;
        // A crash can leave the final fill persisted just before the completion marker.
        if (basket != null && CompleteGrid(basket)) return;
        if (Stopping || Running && (basket?.Replacing == true && rule.HasEntries || basket?.Rolling == true && rule.Entries.Any(x => x.Canceling)))
        {
            if (basket != null) await CancelGrid(basket);
            if (Stopping && !rule.HasEntries) End("Остановлена");
            return;
        }
        if (rule.Intent == Intent.Observe)
        {
            if (basket != null) await ReadGrid(basket);
            if (!rule.HasEntries && rule.Locked) End("Остановлена");
            return;
        }
        if (!Running || rule.Suggested != null && !rule.HasEntries) return;
        if (!Connected) { Pause(); return; }

        if (basket == null || basket.Replacing)
        {
            await PlanGrid(grid, basket);
            return;
        }

        var readStarted = Now;
        bool recovering = resync;
        resync = false;
        if (!await ReadGrid(basket, recovering) || !Running || !Connected || resync) return;
        if (recovering)
        {
            await exchange.Position(Symbol, P.Side, card.OneWay);
            if (!Running || !Connected || resync) return;
        }

        if (rule.Suggested != null)
        {
            rule.Status = "Нужно подтверждение";
            return;
        }
        if (basket.Rolling)
        {
            await RollGrid(grid, basket);
            return;
        }
        var pending = basket.Levels.Where(s => s.Live == null && s.Remaining > 0 && s.NextAttempt <= Now).ToArray();
        // Refresh after a slow reconciliation or before retrying previously rejected levels.
        if (pending.Length != 0 || recovering || Now - readStarted > TimeSpan.FromSeconds(1) || quote == null && Now >= nextBook)
        {
            if (pending.Length != 0)
            {
                await exchange.Prepare(card, false);
                if (!Running || !Connected || resync) return;
            }
            quote = await exchange.Book(Symbol);
            Market = quote.Reference(P.Side);
            nextBook = Now.AddSeconds(5);
        }
        if (!Running || !Connected || resync) return;
        bool readyToRelay = basket.Relaying && (rule.Entries.Count() >= 2 ||
            basket.Levels.Count(s => s.Remaining > 0) == 1);
        if (readyToRelay && quote == null) quote = await exchange.FreshBook(Symbol);
        if (!Running || !Connected || resync) return;
        if (quote != null && (readyToRelay ||
            !basket.Relaying && Math.Abs(quote.Reference(P.Side) - basket.Reference) * 100 >= P.Threshold * basket.Reference))
        {
            if (basket.Levels.Any(s => s.Remaining > 0 && !GridPlan.InBand(s.Level.Price, quote, P, grid)))
            {
                await PrepareMove();
                if (!Running || !Connected || resync) return;
                quote = await exchange.FreshBook(Symbol);
                if (!Running || !Connected || resync) return;
                if (!basket.Relaying && Math.Abs(quote.Reference(P.Side)-basket.Reference) * 100 < P.Threshold*basket.Reference)
                    return;
                basket.Rolling = true;
                await RemoveEdges(basket, quote, grid);
                if (Running && Connected && !resync && !basket.Finished && !rule.Entries.Any(x => x.Canceling))
                    await RollGrid(grid,basket);
                return;
            }
            rule.Basket = basket = basket with { Reference = quote.Reference(P.Side), Relaying = false };
            save();
        }
        if (pending.Length > 0) await SendLevels(basket, pending);
        else ShowGridStatus(basket);
    }

    private async Task PlanGrid(GridOptions grid, GridState? prior)
    {
        if (rule.HasEntries) throw new IOException("Previous grid still open");
        resync = false;
        bool Safe() => Running && Connected && !resync;
        var c = await exchange.Instrument(Symbol);
        if (!Safe()) return;
        if (card.Leverage < 1 || card.Leverage > c.MaxLeverage || (!c.Cross && card.Margin == Margin.Cross))
            throw new Rejected("Проверьте плечо и режим маржи контракта.");
        if (prior != null && prior.Multiplier != c.Multiplier)
            throw new Rejected("Множитель контракта изменился. Проверьте позицию.");
        var free = await GridApi.FreeLevels(Symbol);
        if (!Safe()) return;
        var options = grid with { Count = rule.ApprovedCount ?? grid.Count };
        bool replenish = grid.Mode == GridPartial.Refill && rule.Filled > 0;
        var budget = replenish ? P.Notional : P.Notional - rule.FilledValue;
        GridPlan? MakePlan(Book book)
        {
            bool keep = grid.Mode == GridPartial.Keep && prior != null && rule.Filled > 0 && rule.ApprovedCount == null;
            if (keep)
            {
                try
                {
                    var kept = GridPlan.Keep(c, book, P, grid, prior!, budget);
                    if (kept.Levels.Length <= free) return kept;
                }
                catch (Rejected) { /* A change of layout always requires explicit approval. */ }
            }
            var plan = GridPlan.Suggest(c, book, P, options, budget, free);
            if (!keep && plan.Levels.Length == options.Count) return plan;
            rule.Suggested = plan;
            rule.Status = "Нужно подтверждение";
            var message = $"Доступно уровней — {plan.Levels.Length}, объём {plan.Actual:G10} USDT. Подтвердите новую сетку.";
            rule.Log(message);
            save();
            alert(message, false);
            return null;
        }

        var check = await exchange.Book(Symbol);
        if (!Safe() || MakePlan(check) == null) return;
        await exchange.Prepare(card, configure);
        configure = false;
        if (!Safe()) return;
        await exchange.Position(Symbol, P.Side, card.OneWay);
        if (!Safe()) return;
        Remember(c);
        var b = await exchange.FreshBook(Symbol);
        if (!Safe() || MakePlan(b) is not { } plan) return;

        if (replenish)
        {
            rule.PreviousValue += rule.FilledValue;
            rule.Filled = 0;
            rule.FilledValue = 0;
            rule.Log("Восстановлен полный номинал");
        }
        if (rule.ApprovedCount != null) rule.Grid = options;
        rule.ApprovedCount = null;
        Market = plan.Reference;
        var basket = new GridState(plan.Reference, c.Multiplier,
            plan.Levels.Select(l => new GridSlot { Level = l }).ToArray());
        rule.Basket = basket;
        rule.Target = checked(rule.Filled + plan.Levels.Sum(l => l.Size));
        rule.Log($"Сетка · {plan.Levels.Length} ур. · {plan.Actual:G10} USDT · опора {plan.Reference:G29}");
        changedOrders.Clear();
        dirty = false;
        nextPoll = Now.AddSeconds(8);
        nextBook = Now.AddSeconds(5);
        await SendLevels(basket, basket.Levels);
    }

    private void ShowGridStatus(GridState basket)
    {
        if (!Running || basket.Finished) return;
        int missing = basket.Levels.Count(s => s.Remaining > 0 && s.Live == null);
        rule.Status = basket.Levels.Any(s => s.Live is { Id: null }) ? "Сверка clientOid" :
            missing > 0 ? $"Повтор · {missing} ур." : "Работает";
    }

    private async Task SendLevels(GridState basket, GridSlot[] pending)
    {
        var observed = Now;
        bool Safe() => Running && Connected && !resync && !basket.Replacing && Now - observed < TimeSpan.FromSeconds(4);
        foreach (var chunk in pending.Chunk(20))
        {
            if (!Safe()) break;
            foreach (var s in chunk)
            {
                if (s.Live != null || s.Remaining <= 0) throw new IOException("Duplicate level");
                s.Live = new(Guid.NewGuid().ToString("N"), basket.Reference, s.Level.Price, s.Remaining, basket.Multiplier);
                s.Error = null;
            }
            rule.Status = "Отправка сетки";
            save(); // Persist the whole batch before the first byte can leave the process.
            var orders = chunk.Select(s => s.Live!).ToArray();
            Placement[] results;
            try { results = await GridApi.SubmitGrid(card, P.Side, orders, Safe); }
            catch (Rejected ex)
            {
                results = orders.Select(o => new Placement(o.ClientId, null, ex.Message)).ToArray();
            }
            bool unknown = false;
            foreach (var s in chunk)
            {
                var o = s.Live!;
                var rows = results.Where(x => x.ClientId == o.ClientId).ToArray();
                if (rows.Length == 1 && rows[0] is { Id: { Length: > 0 } id, Refusal: null } &&
                    results.Count(x => x.Id == id) == 1 && !rule.ActiveOrders.Any(x => x.Id == id))
                {
                    o.Id = id;
                    s.NextAttempt = default;
                    changedOrders.Add(id);
                }
                else if (rows.Length == 1 && rows[0] is { Id: null, Refusal: { } refusal })
                {
                    s.Live = null;
                    s.Error = refusal;
                    s.Failures++;
                    var seconds = Math.Min(60, 2 << Math.Min(s.Failures - 1, 5));
                    s.NextAttempt = Now.AddSeconds(seconds);
                    if (s.Failures is 1 or 3)
                        rule.Log($"Уровень {s.Level.Index+1} · {refusal} Повтор через {seconds} с.");
                }
                else unknown = true; // Keep original clientOid and never optimistically resubmit.
            }
            if (chunk.All(s => s.Live?.Id != null)) ReportDelay(ref moveStarted,"Сетка");
            ShowGridStatus(basket);
            save();
            if (unknown) { Pause("Сверка clientOid"); break; }
        }
        ShowGridStatus(basket);
    }

    private async Task<bool> ReadGrid(GridState basket, bool recovering = false)
    {
        bool all = dirty || recovering || Now >= nextPoll;
        dirty = false;
        bool uncertain = false;
        var read = basket.Levels.Where(s => s.Live is { } o &&
            (o.Id == null || changedOrders.Remove(o.Id) || all)).ToArray();
        // An order missing from the active list may have filled. Always look it up individually.
        Dictionary<string,Snapshot> open = [];
        if (read.Length >= 3)
        {
            try { open = await GridApi.OpenGrid(Symbol, read.Select(s => s.Live!).ToArray()); }
            catch (Rejected) { /* Fall back to the individual order endpoints. */ }
        }
        foreach (var slot in read)
        {
            if (Stopping) return false;
            var order = slot.Live!;
            try
            {
                var state = open.GetValueOrDefault(order.ClientId) ?? await exchange.Lookup(Symbol, order);
                ApplyLevel(basket, slot, state);
            }
            catch (Exception e) when (e is not StorageFailure)
            {
                uncertain = true;
                slot.Error = e is Rejected r ? r.Message : "Ожидаем подтверждения биржи";
            }
        }
        if (all) nextPoll = Now.AddSeconds(12);
        if (CompleteGrid(basket)) return false;
        if (uncertain && !Stopping)
        {
            Pause("Сверка заявок");
            return false;
        }
        return true;
    }

    private async Task CancelGrid(GridState basket)
    {
        bool CanCancel() => Stopping || Running && Connected;
        var due = basket.Levels.Where(s => s.Live != null && (Stopping || s.Live.Canceling) && Now >= s.NextAttempt).ToArray();
        var requested = new HashSet<string>();
        // Prioritize taking known orders off the book. A batch ACK alone is never terminal.
        foreach (var group in due.Select(s => s.Live!).Where(o => o.Id != null && o.Attempts == 0).Chunk(10))
        {
            if (!CanCancel()) return;
            if (group.Length < 2) continue;
            try { await GridApi.CancelGridBatch(Symbol, group); }
            catch (Exception e) when (e is not StorageFailure) { /* Check each order even on timeout. */ }
            foreach (var o in group) requested.Add(o.ClientId);
        }
        foreach (var s in due)
        {
            if (!CanCancel()) return;
            var order = s.Live!;
            try
            {
                if (order.Id == null)
                {
                    ApplyLevel(basket, s, await exchange.Lookup(Symbol, order));
                    if (s.Live == null) continue;
                }
                if (!CanCancel()) return;
                if (!requested.Contains(order.ClientId))
                {
                    try { await exchange.Cancel(Symbol, order); }
                    catch (Exception e) when (e is not StorageFailure) { /* Verify even when DELETE failed. */ }
                }
                ApplyLevel(basket, s, await exchange.Lookup(Symbol, order));
                if (s.Live == null) continue;
            }
            catch (Exception e) when (e is not StorageFailure) { resync = true; }
            order.Attempts++;
            s.Error = $"Снятие не подтверждено · {order.Attempts}";
            s.NextAttempt = RetryCancel(order.Attempts);
            save();
            if (order.Attempts == 3)
                alert($"Уровень {s.Level.Index+1} · три попытки снятия без подтверждения. Повторяю.", true);
        }
        if (CompleteGrid(basket)) return;
        if (rule.Entries.Any(o => o.Canceling))
            rule.Status = $"Снятие · осталось {rule.Entries.Count(o => o.Canceling)}";
        else if (Stopping) End("Остановлена");
        else if (Running) rule.Status = "Пересчёт сетки";
    }

    private void ApplyLevel(GridState basket, GridSlot slot, Snapshot state)
    {
        var o = slot.Live!;
        if (string.IsNullOrWhiteSpace(state.Id) || o.Id != null && o.Id != state.Id ||
            state.Filled < o.Seen || state.Filled > o.Size || state.Value < o.SeenValue ||
            state.Filled > 0 && state.Value <= 0)
            throw new IOException("Inconsistent level state");
        bool changed = o.Id == null || o.Seen != state.Filled || o.SeenValue != state.Value || !state.Active;
        o.Id = state.Id;
        slot.Error = null;
        var delta = state.Filled - o.Seen;
        if (delta > 0) rule.Log($"Уровень {slot.Level.Index+1} · исполнено +{delta} контр.");
        RecordEntry(delta,state.Value - o.SeenValue);
        slot.Executed += delta;
        rule.Filled += delta;
        rule.FilledValue += state.Value - o.SeenValue;
        o.Seen = state.Filled;
        o.SeenValue = state.Value;
        if (!state.Active)
        {
            slot.Live = null;
            if (slot.Remaining > 0 && !o.Canceling && !basket.Replacing && Running)
            {
                // Unexpected cancellation could be manual. Do not reverse a user's manual action.
                rule.Intent = Intent.Observe;
                rule.Status = "Снято вне программы";
                rule.Log($"Уровень {slot.Level.Index+1} снят извне. Только наблюдение.");
            }
        }
        bool early = !rule.EarlySent && P.Early is decimal pct &&
            (rule.FilledValue + rule.PreviousValue) * 100 >= P.Notional * pct;
        rule.EarlySent |= early;
        if (changed || early) save();
        if (early) alert($"Сетка достигла порога исполнения {P.Early}% номинала", false);
    }

    private bool CompleteGrid(GridState basket)
    {
        if (rule.HasEntries || basket.Finished || basket.Levels.Any(s => s.Remaining > 0)) return false;
        basket.Finished = true;
        rule.Suggested = null;
        FinishEntries();
        rule.Log("Все уровни сетки исполнены");
        nextPoll = Now.AddSeconds(2);
        dirty = false;
        save();
        alert("Сетка исполнена полностью", false);
        return true;
    }
}
