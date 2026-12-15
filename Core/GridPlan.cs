namespace AlgoTrade.Core;

public enum GridPartial { Keep, Redistribute, Refill }
public sealed record GridOptions(decimal Far, int Count, GridPartial Mode)
{
    public void Validate(Parameters p)
    {
        if (Count < 2 || Count > 100) throw new Rejected("Задайте от 2 до 100 уровней.");
        if (Far <= p.Offset || Far >= 100 || !Enum.IsDefined(Mode))
            throw new Rejected("Конечный отступ должен быть больше начального и меньше 100%.");
    }
}

public sealed class GridSlot
{
    public required GridLevel Level { get; init; }
    public Order? Live { get; set; }
    public long Executed { get; set; }
    public string? Error { get; set; }
    public int Failures { get; set; }
    public DateTimeOffset NextAttempt { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public long Remaining => Level.Size - Executed;
}

public sealed record GridState(decimal Reference, decimal Multiplier, GridSlot[] Levels)
{
    public bool Replacing { get; set; }
    public bool Rolling { get; set; }
    public bool Relaying { get; set; }
    public bool Finished { get; set; }
}

public record Placement(string ClientId, string? Id, string? Refusal);
public interface IGridExchange : IExchange
{
    Task<int> FreeLevels(string symbol);
    Task<Dictionary<string,Snapshot>> OpenGrid(string symbol, Order[] orders);
    Task CancelGridBatch(string symbol, Order[] orders);
    Task<Placement[]> SubmitGrid(Card card, Direction direction, Order[] orders, Func<bool> allowed);
}

public sealed record GridLevel(int Index, decimal Price, long Size, decimal Value);

public sealed partial record GridPlan(decimal Reference, decimal Budget, GridLevel[] Levels)
{
    public decimal Actual => Levels.Sum(level => level.Value);
    public decimal Unallocated => Budget - Actual;

    // Try the requested count first, then suggest the closest smaller feasible count.
    // The caller must obtain consent for a reduction, including during a reprice.
    public static GridPlan Suggest(Contract c, Book book, Parameters p, GridOptions grid, decimal budget, int free = 100)
    {
        p.Validate();
        grid.Validate(p);
        if (free < 2) throw new Rejected("Для сетки нужны хотя бы два свободных места на контракте.");
        for (int n = Math.Min(grid.Count, free); n >= 2; --n)
        {
            try { return Calculate(c, book, p.Side, p.Offset, grid.Far, budget, n); }
            catch (Rejected) when (n > 2) { }
        }
        throw new Rejected("В диапазоне недостаточно уровней.");
    }

    // One snapshot for all levels. The outermost valid ticks must be inside
    // the requested interval, even if a boundary is between exchange ticks.
    private static decimal[] Prices(Contract contract, Book book, Direction side,
        decimal near, decimal far, int count)
    {
        if (count is < 2 or > 100) throw new Rejected("Задайте от 2 до 100 уровней.");
        if (near < 0 || near >= far || far >= 100)
            throw new Rejected("Начальный отступ должен быть меньше конечного. Оба отступа должны быть меньше 100%.");

        if (contract.Tick <= 0 || contract.Lot <= 0 || contract.Multiplier <= 0)
            throw new Rejected("Недоступны параметры контракта.");
        var reference = book.Reference(side);
        var sign = side == Direction.Long ? -1 : 1;
        decimal Boundary(decimal pct) => reference * (1 + sign * pct / 100) / contract.Tick;
        var first = sign < 0 ? decimal.Floor(Boundary(near)) : decimal.Ceiling(Boundary(near));
        var last = sign < 0 ? decimal.Ceiling(Boundary(far)) : decimal.Floor(Boundary(far));
        var steps = (last - first) * sign;
        if (steps < count - 1)
            throw new Rejected($"В диапазоне помещается {Math.Max(0, steps + 1)} уровней. Увеличьте диапазон или уменьшите число уровней.");

        return Enumerable.Range(0,count).Select(i =>
        {
            var tickIndex = first + sign * decimal.Round(steps * i / (count - 1), 0, MidpointRounding.AwayFromZero);
            return tickIndex * contract.Tick;
        }).ToArray();
    }

    public static GridPlan Calculate(Contract contract, Book book, Direction side,
        decimal near, decimal far, decimal budget, int count)
    {
        if (budget <= 0) throw new Rejected("Номинал сетки должен быть положительным.");
        var prices = Prices(contract, book, side, near, far, count);
        return Allocate(contract, book.Reference(side), prices, budget);
    }

    private static GridPlan Allocate(Contract contract, decimal reference, decimal[] prices, decimal budget)
    {
        int count = prices.Length;
        var costs = prices.Select(price => price * contract.Lot * contract.Multiplier).ToArray();
        var minimum = costs.Sum();
        if (budget < minimum)
            throw new Rejected($"Для {count} уровней нужно минимум {minimum:G29} USDT.");

        // One lot may cost slightly more than an equal share. Reserve those lots first
        // and divide what remains evenly, so a feasible grid never loses a level.
        decimal pool = budget, share = pool / count;
        int available = count;
        foreach (var cost in costs.OrderDescending())
        {
            if (cost <= share || available == 1) break;
            pool -= cost;
            share = pool / --available;
        }
        var levels = new GridLevel[count];
        for (int i = 0; i < count; ++i)
        {
            var price = prices[i];
            var lotCost = costs[i];
            var lots = Math.Max(1, decimal.Floor(share / lotCost));
            if (lots * contract.Lot > contract.MaxSize)
                throw new Rejected($"Уровень {i + 1} превышает лимит объёма KuCoin.");
            levels[i] = new(i, price, (long)lots * contract.Lot, lots * lotCost);
        }

        // Give leftover whole lots to the most underfunded levels first.
        // Never allow rounding to push the combined order value past budget.
        var left = budget - levels.Sum(level => level.Value);
        foreach (var level in levels.OrderByDescending(x => (share - x.Value) / costs[x.Index]))
        {
            var cost = costs[level.Index];
            if (cost > left || level.Size > contract.MaxSize - contract.Lot) continue;
            levels[level.Index] = level with { Size = level.Size + contract.Lot, Value = level.Value + cost };
            left -= cost;
        }
        return new(reference, budget, levels);
    }

    public static GridPlan Keep(Contract c, Book book, Parameters p, GridOptions grid, GridState prior, decimal budget)
    {
        if (prior.Multiplier != c.Multiplier) throw new Rejected("Множитель контракта изменился. Проверьте позицию.");
        var prices = Prices(c, book, p.Side, p.Offset, grid.Far, grid.Count);
        var open = prior.Levels.Where(s => s.Remaining > 0).ToArray();
        decimal Cost(GridSlot slot) => prices[slot.Level.Index] * c.Multiplier;
        var total = open.Sum(slot => Cost(slot) * slot.Remaining);
        if (total <= 0 || budget <= 0) throw new Rejected("Нет доступного остатка.");
        var factor = Math.Min(1, budget / total);
        var levels = open.Select(slot =>
        {
            int i = slot.Level.Index;
            var lots = Math.Max(1, decimal.Floor(slot.Remaining * factor / c.Lot));
            var size = Math.Min(slot.Remaining, checked((long)lots * c.Lot));
            if (size % c.Lot != 0 || size > c.MaxSize) throw new Rejected("Изменились ограничения количества.");
            return new GridLevel(i, prices[i], size, Cost(slot) * size);
        }).ToArray();
        var left = budget - levels.Sum(l => l.Value);
        if (left < 0) throw new Rejected("Остатка не хватает для сохранения уровней.");
        for (int i = 0; i < levels.Length; ++i)
        {
            var l = levels[i];
            var cost = Cost(open[i]) * c.Lot;
            if (l.Size > open[i].Remaining - c.Lot || l.Size > c.MaxSize - c.Lot || cost > left) continue;
            levels[i] = l with { Size = l.Size + c.Lot, Value = l.Value + cost };
            left -= cost;
        }
        return new(book.Reference(p.Side), budget, levels);
    }
}
