using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AlgoTrade.Core;

namespace AlgoTrade.KuCoin;

public sealed class Credentials
{
    public required string Key { get; set; }
    public required string Secret { get; set; }
    public required string Passphrase { get; set; }
    public int Version { get; set; } = 3;
}

internal static class Fields
{
    public static string Str(this JsonElement json, string key) =>
        json.TryGetProperty(key, out var value) ? value.ToString() : "";
    public static decimal Num(this JsonElement json, string key) =>
        decimal.Parse(json.Str(key), NumberStyles.Float, CultureInfo.InvariantCulture);
    public static long Int(this JsonElement json, string key) =>
        long.Parse(json.Str(key), CultureInfo.InvariantCulture);
    public static string Number(this decimal n) => n.ToString("0.############################", CultureInfo.InvariantCulture);
    public static string Value(this Direction d) => d == Direction.Long ? "LONG" : "SHORT";
}

// All clients share the public IP quota. Pace starts and honour server resets even
// across profiles. Never include request headers, payloads or raw errors in logs.
internal sealed class Rest(Credentials? keys, HttpClient? client)
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All
    }) { Timeout = TimeSpan.FromSeconds(12) };
    private static readonly SemaphoreSlim Gate = new(1);
    private static readonly SemaphoreSlim Ordinary = new(1);
    private static long resume;

    private static async Task Pace(int interval, bool priority)
    {
        // At most one ordinary request can be ahead of urgent cancellations.
        if (!priority) await Ordinary.WaitAsync();
        await Gate.WaitAsync();
        try
        {
            long ms;
            while ((ms = Interlocked.Read(ref resume) - Environment.TickCount64) > 0)
                await Task.Delay((int)Math.Min(ms, 30000));
            Interlocked.Exchange(ref resume, Environment.TickCount64 + interval);
        }
        finally
        {
            Gate.Release();
            if (!priority) Ordinary.Release();
        }
    }

    private static void Backoff(int ms)
    {
        long target = Environment.TickCount64 + Math.Clamp(ms, 1000, 60000);
        long old;
        do
        {
            old = Interlocked.Read(ref resume);
            if (old >= target) return;
        } while (Interlocked.CompareExchange(ref resume, target, old) != old);
    }

    public async Task<JsonElement> Call(string path, string method = "GET", object? data = null,
        bool auth = true, bool general = false, Func<bool>? allowed = null, Action? sending = null, bool priority = false)
    {
        // Classic VIP0 futures pool: 2000 weight per 30s. Space trading requests
        // by their weight, leaving room for other clients and respecting reset headers.
        int interval = (method,path) switch
        {
            ("DELETE","/api/v1/orders/multi-cancel") => 400,
            ("DELETE",_) when path.StartsWith("/api/v1/orders/") => 25,
            ("POST","/api/v1/orders") => 40,
            ("POST","/api/v1/orders/multi") => 100,
            ("GET",_) when path.StartsWith("/api/v1/orders/") => 80,
            _ => 125
        };
        await Pace(interval,priority);
        if (allowed?.Invoke() == false) throw new Rejected("Отправка прервана до передачи на биржу.");
        var host = general ? "https://api.kucoin.com" : "https://api-futures.kucoin.com";
        using var request = new HttpRequestMessage(new HttpMethod(method), host + path);
        var body = data == null ? "" : JsonSerializer.Serialize(data);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        if (auth)
        {
            if (keys == null) throw new Rejected("Добавьте подключение в настройках.");
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            string Sign(string text) => Convert.ToBase64String(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(keys.Secret), Encoding.UTF8.GetBytes(text)));
            request.Headers.Add("KC-API-KEY", keys.Key);
            request.Headers.Add("KC-API-KEY-VERSION", keys.Version.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("KC-API-TIMESTAMP", timestamp);
            request.Headers.Add("KC-API-PASSPHRASE", Sign(keys.Passphrase));
            request.Headers.Add("KC-API-SIGN", Sign(timestamp + method + Uri.UnescapeDataString(path) + body));
        }
        sending?.Invoke();
        using var response = await (client ?? Http).SendAsync(request);
        string? Header(string key) => response.Headers.TryGetValues(key, out var v) ? v.FirstOrDefault() : null;
        if (int.TryParse(Header("gw-ratelimit-remaining"), out int left) && left < 40 &&
            int.TryParse(Header("gw-ratelimit-reset"), out int reset)) Backoff(reset + 100);
        if ((int)response.StatusCode == 429) Backoff(30000);
        if ((int)response.StatusCode >= 500) throw new IOException("KuCoin");
        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        var root = doc.RootElement;
        string code = root.Str("code");
        if (code == "200000" && response.IsSuccessStatusCode) return root.GetProperty("data").Clone();
        if (code == "200000" || Uncertain(code, root)) throw new IOException("Unknown response");
        var reason = Refusal(code, root);
        if (method != "POST" && code is ("429000" or "200002" or "1015")) throw new IOException("Rate limit");
        throw new Rejected(reason);
    }

    internal static bool Uncertain(string code, JsonElement root) =>
        code.Length is < 4 or > 7 || !code.All(char.IsAsciiDigit) ||
        code.StartsWith('5') || code == "300018" || root.Str("msg").Contains("duplicate", StringComparison.OrdinalIgnoreCase);

    internal static string Refusal(string code, JsonElement root)
    {
        if (code is "429000" or "200002" or "1015") Backoff(code == "200002" ? 10000 : 30000);
        string reason = code switch
        {
            "429000" or "200002" or "1015" => "Слишком много запросов. Пауза по лимиту KuCoin.",
            "400002" => "Синхронизируйте часы Windows.",
            "400003" => "API Key не найден.",
            "400004" => "Проверьте API Passphrase.",
            "400005" => "Проверьте API Secret и версию ключа.",
            "400006" => "IP не разрешён для этого ключа.",
            "400007" => "Нужны разрешения General и Futures.",
            "300003" or "200005" => "Недостаточно доступной маржи.",
            "300001" => "Лимит активных заявок исчерпан.",
            "300005" => "Превышен лимит риска.",
            "300011" or "300012" => "Цена вне диапазона KuCoin.",
            "300016" => "Слишком большое плечо.",
            "330005" => "Требуется режим Cross.",
            "330011" => Exchange.HedgeAdvice,
            "300002" or "300015" => "Торги временно приостановлены.",
            "400100" when root.Str("msg").Contains("amount") => "Недостаточно средств.",
            "100001" or "300000" or "400100" => "Проверьте параметры запроса.",
            _ => "Запрос отклонён. Проверьте контракт и права аккаунта."
        };
        return $"KuCoin {code} · {reason}";
    }
}
