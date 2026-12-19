namespace AlgoTrade.Core;

// Rolling extrema retain the actual high and low even for a move that reverses
// between two UI updates. Book ticker IDs increase but need not be consecutive.
public sealed class BinanceGuard
{
    private sealed class Window(int seconds)
    {
        private readonly LinkedList<(DateTimeOffset At,decimal Value)> lows = new(), highs = new();
        public decimal Range => (highs.First!.Value.Value / lows.First!.Value.Value - 1) * 100;
        public void Add(DateTimeOffset now, decimal price)
        {
            void Push(LinkedList<(DateTimeOffset At,decimal Value)> queue, bool low)
            {
                while (queue.First != null && queue.First.Value.At < now.AddSeconds(-seconds)) queue.RemoveFirst();
                while (queue.Last != null && (low ? queue.Last.Value.Value >= price : queue.Last.Value.Value <= price))
                    queue.RemoveLast();
                queue.AddLast((now,price));
            }
            Push(lows,true);
            Push(highs,false);
        }
    }

    private readonly Window fast = new(1), slow = new(5);
    private readonly Queue<decimal> samples = new();
    private DateTimeOffset? since, sampleAt;
    private bool recovering;
    public DateTimeOffset? Last { get; private set; }
    public decimal Threshold { get; private set; } = .30m;
    public bool Ready { get; private set; }
    public decimal Stable => Threshold / 3;

    public bool Add(DateTimeOffset now, decimal mid)
    {
        Last = now;
        since ??= now;
        sampleAt ??= now;
        fast.Add(now,mid);
        slow.Add(now,mid);
        if (fast.Range >= Threshold)
        {
            since = sampleAt = now;
            recovering = true;
            Ready = false;
            return true;
        }
        if (now - sampleAt >= TimeSpan.FromSeconds(1))
        {
            sampleAt = now;
            if (!recovering)
            {
                samples.Enqueue(fast.Range);
                if (samples.Count > 60) samples.Dequeue();
                if (samples.Count >= 5)
                    Threshold = Math.Clamp(4 * samples.Order().ElementAt(samples.Count / 2),.30m,.90m);
            }
        }
        if (!Ready && now - since >= TimeSpan.FromSeconds(5) && slow.Range <= Stable)
        {
            Ready = true;
            recovering = false;
        }
        return false;
    }
}
