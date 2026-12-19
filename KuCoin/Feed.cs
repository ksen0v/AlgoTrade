using System.Net.WebSockets;
using System.Text.Json;
using AlgoTrade.Core;

namespace AlgoTrade.KuCoin;

// The owning dispatcher serializes feed changes with rule ticks. Private messages
// invalidate REST snapshots. Never add a websocket match to a cumulative REST fill.
internal sealed class Feed(Rest api, Action<string?, string?> changed, bool authenticated, Action<OrderNotice>? notice) : IDisposable
{
    private CancellationTokenSource? prices, account;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (Book Book, long Seq, long At)> books = new();
    private readonly Dictionary<string,JsonElement> cancelled = [];
    // Only the terminal cancellation with no new fills can supply a complete snapshot.
    // A changed quantity also requires the cumulative dealValue returned by REST.
    public Snapshot? Terminal(string symbol, Order order)
    {
        if (order.Id == null || !cancelled.Remove(order.Id, out var row)) return null;
        return Exchange.ConfirmedCancel(row,symbol,order);
    }

    private string[] watched = [];
    private volatile bool publicReady, privateReady;
    public string? Error { get; private set; }
    public void ForgetBook(string symbol) => books.TryRemove(symbol, out _);

    public bool Ready(string symbol) => privateReady && publicReady && watched.Contains(symbol);
    public Book? Latest(string symbol, int maxAge = 3500) => Ready(symbol) && books.TryGetValue(symbol, out var item) &&
        Environment.TickCount64 - item.At < maxAge ? item.Book : null;

    public void Watch(IEnumerable<string> symbols)
    {
        var next = symbols.Distinct().Order().ToArray();
        if (next.SequenceEqual(watched)) return;
        watched = next;
        prices?.Cancel();
        publicReady = false;
        books.Clear();
        if (next.Length == 0) { Dispose(); return; }
        if (!authenticated) privateReady = true;
        else if (account == null)
        {
            account = new();
            Run(["/contractMarket/tradeOrders", "/contract/positionAll"], true, account.Token);
        }
        prices = new();
        Run(next.Select(x => "/contractMarket/tickerV2:" + x).ToArray(), false, prices.Token);
    }

    // Let the owning dispatcher handle a durable-write failure in an order callback.
    private async void Run(string[] topics, bool auth, CancellationToken token)
    {
        int delay = 2;
        while (!token.IsCancellationRequested)
        {
            try
            {
                var bullet = await api.Call(auth ? "/api/v1/bullet-private" : "/api/v1/bullet-public", "POST", auth: auth);
                token.ThrowIfCancellationRequested();
                var server = bullet.GetProperty("instanceServers")[0];
                var url = new Uri(server.Str("endpoint"));
                if (url.Scheme != "wss" || !url.Host.EndsWith(".kucoin.com", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("WS host");
                using var socket = new ClientWebSocket();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(12000);
                await socket.ConnectAsync(new Uri(url, "?token=" + Uri.EscapeDataString(bullet.Str("token")) +
                    "&connectId=" + Guid.NewGuid().ToString("N")), timeout.Token);
                if ((await Receive(socket, timeout.Token)).Str("type") != "welcome") throw new IOException("Welcome");
                timeout.CancelAfter(Timeout.Infinite);
                long interval = Math.Clamp(server.Int("pingInterval") / 2, 1500, 10000);
                long pingTimeout = server.Int("pingTimeout");
                var pending = new Dictionary<string, long>();
                long pingAt = Environment.TickCount64 + interval, deadline = long.MaxValue;
                int count = 0;
                var incoming = Receive(socket, token);
                while (!token.IsCancellationRequested)
                {
                    long now = Environment.TickCount64;
                    if (now > deadline || pending.Values.Any(end => now > end))
                        throw new IOException("WS timeout");
                    if (now >= pingAt && deadline == long.MaxValue)
                    {
                        await Send(socket, new { id = Guid.NewGuid().ToString("N"), type = "ping" }, token);
                        deadline = now + pingTimeout;
                    }
                    if (count < topics.Length)
                    {
                        string id = Guid.NewGuid().ToString("N");
                        pending[id] = now + 15000;
                        await Send(socket, new { id, type = "subscribe", topic = topics[count++],
                            privateChannel = auth, response = true }, token);
                        await Task.Delay(150, token);
                    }
                    if (!incoming.IsCompleted)
                    {
                        if (count < topics.Length) continue;
                        if (await Task.WhenAny(incoming, Task.Delay(500, token)) != incoming) continue;
                    }
                    var msg = await incoming;
                    token.ThrowIfCancellationRequested();
                    switch (msg.Str("type"))
                    {
                        case "error": throw new IOException("WS error");
                        case "pong":
                            pingAt = Environment.TickCount64 + interval;
                            deadline = long.MaxValue;
                            break;
                        case "ack":
                            if (pending.Remove(msg.Str("id")) && pending.Count == 0 && count == topics.Length)
                            {
                                if (auth) privateReady = true; else publicReady = true;
                                if (publicReady && privateReady) Error = null;
                                delay = 2;
                                changed(null, null);
                            }
                            break;
                        case "message":
                            var data = msg.GetProperty("data");
                            string symbol = data.Str("symbol");
                            if (auth)
                            {
                                string id = data.Str("orderId");
                                if (id.Length > 0 && long.TryParse(data.Str("filledSize"), out var filled) && filled > 0)
                                    notice?.Invoke(new(symbol,id,data.Str("clientOid"),filled,
                                        data.Str("type") == "match" && long.TryParse(data.Str("ts"),out long ts)
                                            ? DateTimeOffset.FromUnixTimeMilliseconds(ts / 1_000_000) : null));
                                if (id.Length > 0 && data.Str("type") == "canceled" && data.Str("status") == "done")
                                {
                                    if (cancelled.Count >= 512) cancelled.Remove(cancelled.Keys.First());
                                    cancelled[id] = data.Clone();
                                }
                                changed(symbol,id);
                            }
                            else
                            {
                                long seq = data.Int("sequence");
                                if (Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - data.Int("ts") / 1_000_000) > 8000)
                                    break;
                                if (!books.TryGetValue(symbol, out var prev) || prev.Seq < seq)
                                    books[symbol] = (new(data.Num("bestBidPrice"), data.Num("bestAskPrice")),
                                        seq, Environment.TickCount64);
                            }
                            break;
                    }
                    incoming = Receive(socket, token);
                }
            }
            catch (Exception ex) when (ex is not StorageFailure)
            {
                if (token.IsCancellationRequested) return;
                if (auth) privateReady = false;
                else { publicReady = false; books.Clear(); }
                Error = ex is Rejected r ? r.Message : "Нет связи с WebSocket. Переподключение…";
                changed(null, null);
                try { await Task.Delay(TimeSpan.FromSeconds(delay), token); }
                catch (OperationCanceledException) { return; }
                delay = Math.Min(30, delay * 2);
            }
        }
    }

    private static async Task Send(ClientWebSocket ws, object value, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(8000);
        await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(value).AsMemory(), WebSocketMessageType.Text, true, limit.Token);
    }

    private static async Task<JsonElement> Receive(ClientWebSocket ws, CancellationToken token)
    {
        var buffer = new byte[16384];
        int used = 0;
        while (used < buffer.Length)
        {
            var frame = await ws.ReceiveAsync(buffer.AsMemory(used), token);
            if (frame.MessageType != WebSocketMessageType.Text) throw new IOException("Closed");
            used += frame.Count;
            if (frame.EndOfMessage) return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, used));
        }
        throw new IOException("WS frame");
    }

    public void Dispose()
    {
        prices?.Cancel();
        account?.Cancel();
        prices = account = null;
        watched = [];
        privateReady = publicReady = false;
        books.Clear();
    }
}
