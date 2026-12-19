using AlgoTrade.Core;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;

namespace AlgoTrade.KuCoin;

// KuCoin OBU increment@10ms starts with a full top-500 snapshot.
// Sizes are absolute. O..C, not the individual level timestamps, establishes continuity.
public sealed class DepthStream(string symbol)
{
    private readonly SortedDictionary<decimal,long> bids = new(Comparer<decimal>.Create((a,b) => b.CompareTo(a)));
    private readonly SortedDictionary<decimal,long> asks = new();
    private long sequence;

    public MarketDepth? Read(JsonElement message, DateTimeOffset now)
    {
        if (message.Str("T") != "obu.FUTURES" || message.Str("dp") != "increment@10ms")
            throw new IOException("Unexpected L2 channel");
        var data = message.GetProperty("d");
        var first = data.Int("O");
        var last = data.Int("C");
        var at = DateTimeOffset.FromUnixTimeMilliseconds(message.Int("P") / 1_000_000);
        if (data.Str("s") != symbol || first <= 0 || last < first || (now - at).Duration() > TimeSpan.FromSeconds(2))
            throw new IOException("Invalid or delayed L2");
        if (message.Str("t") == "snapshot")
        {
            bids.Clear();
            asks.Clear();
        }
        else
        {
            if (message.Str("t") != "delta" || sequence == 0 || first > sequence + 1)
                throw new IOException("L2 gap");
            if (last <= sequence) return null;
        }
        Update(bids,data.GetProperty("b"));
        Update(asks,data.GetProperty("a"));
        if (bids.Count == 0 || asks.Count == 0 || bids.First().Key >= asks.First().Key)
            throw new IOException("Crossed L2");
        sequence = last;
        return new(last,Levels(bids),Levels(asks),at);
    }

    private static DepthLevel[] Levels(SortedDictionary<decimal,long> side) =>
        side.Take(500).Select(p => new DepthLevel(p.Key,p.Value)).ToArray();

    private static void Update(SortedDictionary<decimal,long> side, JsonElement changes)
    {
        foreach (var row in changes.EnumerateArray())
        {
            var price = decimal.Parse(row[0].ToString(),NumberStyles.Float,CultureInfo.InvariantCulture);
            var size = long.Parse(row[1].ToString(),CultureInfo.InvariantCulture);
            if (price <= 0 || size < 0) throw new IOException("Invalid L2 level");
            if (size == 0) side.Remove(price);
            else side[price] = size;
        }
    }
}

public sealed class BinanceStream(string pair)
{
    private long sequence;
    public decimal? Read(JsonElement message, DateTimeOffset now)
    {
        if (message.Str("s") != pair || message.Str("E") != "" &&
            Math.Abs(now.ToUnixTimeMilliseconds() - message.Int("E")) > 2000)
            throw new IOException("Stale Binance quote");
        long next = message.Int("u");
        if (next < sequence) throw new IOException("Binance order");
        if (next == sequence) return null;
        var bid = message.Num("b");
        var ask = message.Num("a");
        if (bid <= 0 || ask <= bid) throw new IOException("Binance BBO");
        sequence = next;
        return (bid + ask) / 2;
    }
}

public static class SpreadStreams
{
    public static Task Depth(string symbol, Action<MarketDepth?> publish, CancellationToken token, Action<string>? error = null) =>
        Run(new("wss://x-push-futures.kucoin.com"),symbol,() =>
        {
            var stream = new DepthStream(symbol);
            return msg =>
            {
                if (stream.Read(msg, DateTimeOffset.UtcNow) is { } depth) publish(depth);
            };
        }, () => publish(null),token,error);

    public static Task Binance(string pair, BinanceMarket market, Action<decimal?> publish, CancellationToken token)
    {
        string host = market == BinanceMarket.Spot ? "stream.binance.com:443" : "fstream.binance.com/public";
        return Run(new($"wss://{host}/ws/{pair.ToLowerInvariant()}@bookTicker"),null,() =>
        {
            var stream = new BinanceStream(pair);
            return msg =>
            {
                if (stream.Read(msg, DateTimeOffset.UtcNow) is { } price) publish(price);
            };
        }, () => publish(null),token);
    }

    private static async Task Run(Uri url, string? symbol, Func<Action<JsonElement>> reader,
        Action disconnected, CancellationToken token, Action<string>? error = null)
    {
        int delay = 2;
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var socket = new ClientWebSocket();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(10000);
                await socket.ConnectAsync(url,timeout.Token);
                var buffer = new byte[256 * 1024];
                async Task<JsonElement> Receive()
                {
                    int used = 0;
                    while (used < buffer.Length)
                    {
                        var frame = await socket.ReceiveAsync(buffer.AsMemory(used),timeout.Token);
                        // x-push-futures sends UTF-8 JSON in binary frames.
                        if (frame.MessageType == WebSocketMessageType.Close) throw new IOException("Closed");
                        used += frame.Count;
                        if (frame.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0,used));
                    }
                    throw new IOException("WS message too large");
                }
                ValueTask Send(object message) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(),
                    WebSocketMessageType.Text,true,timeout.Token);
                long ping = long.MaxValue, deadline = long.MaxValue;
                if (symbol != null)
                {
                    if ((await Receive()).Str("message") != "welcome") throw new IOException("No welcome");
                    await Send(new { id = "1", action = "SUBSCRIBE",
                        channel = "obu", tradeType = "FUTURES", symbol, depth = "increment@10ms" });
                    ping = Environment.TickCount64 + 8000;
                }
                var read = reader();
                while (true)
                {
                    timeout.CancelAfter(8000);
                    var msg = await Receive();
                    token.ThrowIfCancellationRequested();
                    if (symbol != null)
                    {
                        long now = Environment.TickCount64;
                        if (now > deadline) throw new IOException("No pong");
                        if (now >= ping)
                        {
                            await Send(new { id = Guid.NewGuid().ToString("N"), type = "ping" });
                            ping = now + 8000;
                            deadline = now + 3000;
                        }
                        if (msg.Str("type") == "pong") { deadline = long.MaxValue; continue; }
                        if (msg.Str("T") == "" && msg.Str("id") != "" && msg.Str("code") is "" or "200000" or "200") continue;
                    }
                    read(msg);
                    delay = 2;
                }
            }
            catch (Exception ex) when (ex is not StorageFailure)
            {
                if (token.IsCancellationRequested) return;
                error?.Invoke(ex.Message);
                disconnected();
                try { await Task.Delay(TimeSpan.FromSeconds(delay),token); }
                catch (OperationCanceledException) { return; }
                delay = Math.Min(30,delay * 2);
            }
        }
    }
}
