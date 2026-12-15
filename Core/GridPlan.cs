namespace AlgoTrade.Core;

public sealed record GridLevel(int Index, decimal Price, long Size, decimal Value);

public sealed record GridPlan(decimal Reference, decimal Budget, GridLevel[] Levels)
{
    public decimal Actual => Levels.Sum(level => level.Value);
    public decimal Unallocated => Budget - Actual;

    // One snapshot for all levels. The outermost valid ticks must be inside
    // the requested interval, even if a boundary is between exchange ticks.
    public static GridPlan Calculate(Contract contract, Book book, Direction side,
        decimal near, decimal far, decimal budget, int count)
    {
        if (count is < 2 or > 100) throw new Rejected("Задайте от 2 до 100 уровней.");
        if (near < 0 || near >= far || far >= 100)
            throw new Rejected("Укажите возрастающий диапазон отступов от 0 до 100% без верхней границы 100%.");
        if (budget <= 0) throw new Rejected("Номинал сетки должен быть положительным.");
        if (contract.Tick <= 0 || contract.Lot <= 0 || contract.Multiplier <= 0)
            throw new Rejected("Недоступны параметры контракта.");
        var reference = book.Reference(side);
        var sign = side == Direction.Long ? -1 : 1;
        decimal Boundary(decimal pct) => reference * (1 + sign * pct / 100) / contract.Tick;
        var first = sign < 0 ? decimal.Floor(Boundary(near)) : decimal.Ceiling(Boundary(near));
        var last = sign < 0 ? decimal.Ceiling(Boundary(far)) : decimal.Floor(Boundary(far));
        var steps = (last - first) * sign;
        if (steps < count - 1)
            throw new Rejected($"В диапазоне доступно цен по шагу KuCoin: {Math.Max(0, steps + 1)}. Увеличьте диапазон или уменьшите число уровней.");

        var share = budget / count;
        var levels = new GridLevel[count];
        var costs = new decimal[count];
        for (int i = 0; i < count; ++i)
        {
            var tickIndex = first + sign * decimal.Round(steps * i / (count - 1), 0, MidpointRounding.AwayFromZero);
            var price = tickIndex * contract.Tick;
            var lotCost = costs[i] = price * contract.Lot * contract.Multiplier;
            var lots = decimal.Floor(share / lotCost);
            if (lots * contract.Lot > contract.MaxSize)
                throw new Rejected($"Уровень {i + 1} превышает лимит объёма KuCoin.");
            levels[i] = new(i, price, (long)lots * contract.Lot, lots * lotCost);
        }
        if (levels.Any(level => level.Size == 0))
            throw new Rejected($"Для {count} равных долей нужно минимум {costs.Max() * count:G29} USDT.");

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
}
