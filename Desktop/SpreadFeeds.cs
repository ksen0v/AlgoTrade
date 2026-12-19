using System.Threading;

namespace AlgoTrade;

public partial class MainWindow
{
    // One public subscription per unique instrument, shared by all profiles.
    // Continuations run on the same dispatcher as Engine.Tick and the vault.
    private sealed class PublicFeed
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly List<Engine> Listeners = [];
    }
    private readonly Dictionary<string,PublicFeed> spreadFeeds = [];

    private void StopSpreadFeeds()
    {
        foreach (var feed in spreadFeeds.Values) feed.Stop.Cancel();
        spreadFeeds.Clear();
    }

    private void WatchSpreadFeeds()
    {
        foreach (var feed in spreadFeeds.Values) feed.Listeners.Clear();
        foreach (var profile in data.Profiles.Where(p => p.Enabled && p.Verified && p.Keys != null))
        foreach (var card in profile.Cards)
        foreach (var rule in card.Rules)
        {
            if (rule.Intent != Intent.Run || rule.Spread is not { } settings) continue;
            var engine = GetEngine(profile,card,rule);
            if (!spreadFeeds.TryGetValue(card.Symbol,out var book))
            {
                book = spreadFeeds[card.Symbol] = new();
                RunFeed(SpreadStreams.Depth(card.Symbol, depth =>
                {
                    foreach (var listener in book.Listeners) listener.OnDepth(depth);
                },book.Stop.Token));
            }
            book.Listeners.Add(engine);
            string key = $"{settings.Market}/{settings.Pair}";
            if (!spreadFeeds.TryGetValue(key,out var reference))
            {
                reference = spreadFeeds[key] = new();
                RunFeed(SpreadStreams.Binance(settings.Pair,settings.Market, mid =>
                {
                    foreach (var listener in reference.Listeners) listener.OnBinance(mid);
                },reference.Stop.Token));
            }
            reference.Listeners.Add(engine);
        }
        foreach (var key in spreadFeeds.Where(f => f.Value.Listeners.Count == 0).Select(f => f.Key).ToArray())
        {
            spreadFeeds[key].Stop.Cancel();
            spreadFeeds.Remove(key);
        }
    }

    // Route storage failures to the application's dispatcher exception handler.
    private static async void RunFeed(Task pump) => await pump;
}
