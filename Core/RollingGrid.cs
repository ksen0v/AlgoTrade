namespace AlgoTrade.Core;

public sealed partial record GridPlan
{
    internal static decimal Distance(decimal price, Book book, Parameters p) =>
        (p.Side == Direction.Long ? book.Bid - price : price - book.Ask) * 100 / book.Reference(p.Side);

    public static bool InBand(decimal price, Book book, Parameters p, GridOptions g) =>
        Distance(price, book, p) >= p.Offset && Distance(price, book, p) <= g.Far;

    // Work in integer ticks increasing from the near to the far edge, for either direction.
    private static decimal[] Vacancies(Contract c, Book book, Parameters p, GridOptions grid,
        GridSlot[] kept, GridSlot[] moved, int count)
    {
        var sign = p.Side == Direction.Long ? -1 : 1;
        decimal Ticks(decimal price) => sign * price / c.Tick;
        var bounds = Prices(c, book, p.Side, p.Offset, grid.Far, 2);
        var min = Ticks(bounds[0]);
        var max = Ticks(bounds[1]);
        if (max - min + 1 < count + kept.Length) throw new Rejected("Недостаточно разных цен.");
        var ticks = kept.Select(s => Ticks(s.Level.Price)).ToHashSet();
        if (ticks.Count != kept.Length || ticks.Any(t => t != decimal.Truncate(t)))
            throw new Rejected("Изменился шаг цены. Проверьте заявки на KuCoin.");
        // On a gap through the entire grid one old order remains as cover.
        // Leave the opposite edge vacant until its replacement group is confirmed.
        if (ticks.All(t => t < min || t > max))
        {
            var target = Prices(c,book,p.Side,p.Offset,grid.Far,count + kept.Length);
            return ticks.Min() < min ? target.TakeLast(count).ToArray() : target.Take(count).ToArray();
        }
        ticks.RemoveWhere(t => t < min || t > max);
        var added = new List<decimal>();
        void Add(decimal t)
        {
            if (t < min || t > max || !ticks.Add(t)) throw new Rejected("Цена уже занята.");
            added.Add(t);
        }
        // A level too close to the book moves to the far end, and vice versa.
        void Extend(bool toFar, int wanted)
        {
            decimal end = toFar ? max : min;
            decimal start = toFar ? ticks.Max() : ticks.Min();
            int n = (int)Math.Min(Math.Min(wanted, count - added.Count), Math.Abs(end - start));
            for (int i = 1; i <= n; i++)
                Add(start + decimal.Round((end - start) * i / n, 0, MidpointRounding.AwayFromZero));
        }
        Extend(true, moved.Count(s => Distance(s.Level.Price, book, p) < p.Offset));
        Extend(false, moved.Count(s => Distance(s.Level.Price, book, p) > grid.Far));
        // Reopened filled levels and reversals during cancellation can leave interior gaps.
        while (added.Count < count)
        {
            var ordered = ticks.Order().ToArray();
            var candidates = new List<(decimal Price,decimal Gap)> { (min, ordered[0]-min), (max,max-ordered[^1]) };
            for (int i = 1; i < ordered.Length; i++)
            {
                var half = decimal.Floor((ordered[i]-ordered[i-1])/2);
                candidates.Add((ordered[i-1] + half, half));
            }
            Add(candidates.MaxBy(x => x.Gap).Price);
        }
        return added.Select(t => t * sign * c.Tick).ToArray();
    }

    internal static GridPlan Rotate(Contract c, Book book, Parameters p, GridOptions grid, GridSlot[] kept,
        GridSlot[] moved, int count, decimal budget)
    {
        var preserved = kept.Select(s => s.Level with { Size = s.Remaining,
            Value = s.Level.Price * c.Multiplier * s.Remaining }).ToArray();
        var available = budget - preserved.Sum(l => l.Value);
        int missing = count - kept.Length;
        var prices = Vacancies(c, book, p, grid, kept, moved, missing);
        var reference = book.Reference(p.Side);
        GridLevel[] replacements = [];
        if (missing > 0)
        {
            if (grid.Mode == GridPartial.Keep && moved.Length == missing)
            {
                var desired = moved.Select((s,i) => s.Remaining * prices[i] * c.Multiplier).ToArray();
                var total = desired.Sum();
                if (total <= available)
                    replacements = moved.Select((s,i) => new GridLevel(i, prices[i], s.Remaining, desired[i])).ToArray();
                else
                {
                    var minimum = prices.Sum(x => x * c.Multiplier * c.Lot);
                    if (minimum > available) throw new Rejected("Недостаточно остатка для переноса.");
                    var factor = (available - minimum) / (total - minimum);
                    replacements = moved.Select((s,i) =>
                    {
                        var lots = 1 + (long)decimal.Floor((s.Remaining / c.Lot - 1) * factor);
                        var size = checked(lots * c.Lot);
                        return new GridLevel(i,prices[i],size,size * prices[i] * c.Multiplier);
                    }).ToArray();
                }
            }
            else replacements = Allocate(c, reference, prices, available).Levels;
        }
        if (replacements.Any(l => l.Size < c.Lot || l.Size % c.Lot != 0 || l.Size > c.MaxSize))
            throw new Rejected("Изменились ограничения количества.");
        var levels = preserved.Concat(replacements).OrderBy(l => p.Side == Direction.Long ? -l.Price : l.Price)
            .Select((l,i) => l with { Index = i }).ToArray();
        return new(reference,budget,levels);
    }
}

public sealed partial class Engine
{
    private async Task<bool> RemoveEdges(GridState basket, Book quote, GridOptions grid)
    {
        var outside = basket.Levels.Where(s => s.Live != null && !GridPlan.InBand(s.Level.Price, quote, P, grid)).ToArray();
        if (outside.Length == 0) return false;
        if (outside.Length == rule.Entries.Count() && basket.Levels.Count(s => s.Remaining > 0) > 1)
        {
            // Keep the closest old level until at least one new order is known to be live.
            decimal midpoint = (P.Offset + grid.Far) / 2;
            outside = outside.OrderByDescending(s => Math.Abs(GridPlan.Distance(s.Level.Price,quote,P) - midpoint))
                .Take(outside.Length - 1).ToArray();
            basket.Relaying = true;
        }
        if (outside.Length == 0) return false;
        moveStarted = Now;
        foreach (var s in outside) s.Live!.Canceling = true;
        rule.Status = "Перенос уровней";
        rule.Log($"Вне диапазона · {outside.Length} из {rule.Entries.Count()}");
        save();
        await CancelGrid(basket);
        return true;
    }

    private async Task RollGrid(GridOptions grid, GridState prior)
    {
        bool Safe() => Running && Connected && !resync && !rule.Entries.Any(o => o.Canceling);
        var c = await PrepareMove();
        if (!Safe()) return;
        if (c.Multiplier != prior.Multiplier) throw new Rejected("Множитель контракта изменился.");
        var free = grid.Mode == GridPartial.Keep || rule.Filled == 0
            ? 100 - rule.Entries.Count() : await GridApi.FreeLevels(Symbol);
        if (!Safe()) return;
        var book = await exchange.FreshBook(Symbol);
        if (!Safe()) return;
        var open = prior.Levels.Where(s => s.Remaining > 0).ToArray();
        // Keep rejected orders on their original level too, unless the level is out of band.
        var kept = open.Where(s => s.Live != null || s.Error != null && GridPlan.InBand(s.Level.Price,book,P,grid)).ToArray();
        if (kept.Length == 0)
        {
            prior.Rolling = false;
            prior.Replacing = true;
            save();
            await PlanGrid(grid, prior);
            return;
        }

        bool refill = grid.Mode == GridPartial.Refill && rule.Filled > 0;
        var budget = refill ? P.Notional : P.Notional - rule.FilledValue;
        var moved = open.Except(kept).ToArray();
        int desired = rule.ApprovedCount ?? (grid.Mode == GridPartial.Keep ? open.Length : grid.Count);
        if (grid.Mode == GridPartial.Keep && rule.ApprovedCount == null && rule.Filled == 0)
            grid = grid with { Mode = GridPartial.Redistribute };
        int capacity = free + kept.Count(s => s.Live != null);
        GridPlan? plan = null;
        for (int n = Math.Min(desired,capacity); n >= Math.Max(kept.Length,2); --n)
        {
            try { plan = GridPlan.Rotate(c,book,P,grid,kept,moved,n,budget); break; }
            catch (Rejected) when (n > Math.Max(kept.Length,2)) { }
        }
        if (plan == null) throw new Rejected("Недостаточно мест для переноса. Сохраняем заявки в диапазоне.");
        if (plan.Levels.Length < desired)
        {
            rule.Suggested = plan;
            rule.Status = "Нужно подтверждение";
            var reason = $"Доступно {plan.Levels.Length} ур. · {plan.Actual:G10} USDT. Заявки в диапазоне остаются.";
            rule.Log(reason);
            save();
            alert(reason,false);
            return;
        }
        if (rule.ApprovedCount != null) rule.Grid = rule.Grid! with { Count = desired };
        rule.ApprovedCount = null;
        if (refill)
        {
            rule.PreviousValue += rule.FilledValue;
            rule.Filled = 0;
            rule.FilledValue = 0;
        }
        var same = kept.ToDictionary(s => s.Level.Price);
        var slots = plan.Levels.Select(l =>
        {
            if (!same.TryGetValue(l.Price, out var s)) return new GridSlot { Level = l };
            return new GridSlot { Level = s.Level with { Index = l.Index }, Live = s.Live,
                Executed = s.Executed, Error = s.Error, Failures = s.Failures, NextAttempt = s.NextAttempt };
        }).ToArray();
        Market = plan.Reference;
        rule.Basket = new(plan.Reference,c.Multiplier,slots)
        {
            Relaying = kept.Any(s => !GridPlan.InBand(s.Level.Price,book,P,grid))
        };
        rule.Target = checked(rule.Filled + slots.Sum(s => s.Remaining));
        rule.Log($"Сохранено {kept.Length} ур. · добавлено {slots.Length-kept.Length} · опора {plan.Reference:G29}");
        save();
        var add = slots.Where(s => !same.ContainsKey(s.Level.Price)).ToArray();
        if (add.Length != 0) await SendLevels(rule.Basket,add);
        else ShowGridStatus(rule.Basket);
    }
}
