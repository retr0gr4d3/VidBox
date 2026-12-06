using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace VidBox.UI.Presence;

/// <summary>An error to show the user as is.</summary>
public sealed class XboxException(string message, bool badKey = false, TimeSpan? retryAfter = null) : Exception(message)
{
    /// <summary>The API key was refused: the user has to enter a new one.</summary>
    public bool BadKey { get; } = badKey;
    /// <summary>Rate limited: wait this long before the next request.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed record XboxTitle(string Id, string Name, string Device, string RichPresence, DateTimeOffset? Since);

public sealed record XboxPresence(bool Online, XboxTitle? Title);

public sealed record XboxTitleInfo(string Name, string ImageUrl, string ProductId, int Achievements, int TotalAchievements,
                                   int Gamerscore, int TotalGamerscore, double ProgressPercent);

public sealed record XboxProfile(string Xuid, string Gamertag, long Gamerscore, string PictureUrl);

/// <summary>
/// Xbox Live through OpenXBL (https://xbl.io), a third-party gateway: the user signs in there with their Microsoft
/// account and gives VidBox their personal API key. Every reply is {"content": (Xbox Live's own reply), "code"}.
/// The free plan allows 150 requests an hour, so <see cref="PollInterval"/> follows the plan's limit.
/// </summary>
public sealed class OpenXbl
{
    private const string Base = "https://api.xbl.io/v2/";

    private readonly HttpClient _http;
    private readonly string _key;
    private JsonArray? _titles;          // title history, for art and achievements
    private DateTime _titlesAt;
    private readonly Dictionary<string, string> _productIds = new();

    /// <summary>Requests allowed per hour on the key's plan, from the X-RateLimit-Limit header (0 = not seen yet).</summary>
    public int HourlyLimit { get; private set; }
    public int Remaining { get; private set; } = -1;

    public OpenXbl(HttpClient http, string apiKey)
    {
        _http = http;
        _key = apiKey;
    }

    /// <summary>
    /// How often to check presence so polling stays under the plan's hourly limit, leaving a fifth of it for the
    /// game details and for anything else the user runs with the same key. Free plan (150/h): every 30 s.
    /// </summary>
    public TimeSpan PollInterval
    {
        get
        {
            int limit = HourlyLimit > 0 ? HourlyLimit : 150;
            double seconds = Math.Clamp(3600.0 / (limit * 0.8), 15, 300);
            if (Remaining is >= 0 and < 10) seconds = Math.Max(seconds, 120);  // nearly out: slow right down
            return TimeSpan.FromSeconds(Math.Ceiling(seconds));
        }
    }

    // ------------------------------------------------------------------ requests

    private async Task<JsonNode?> GetAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Base + path);
        req.Headers.TryAddWithoutValidation("X-Authorization", _key);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(Language));
        using HttpResponseMessage resp = await _http.SendAsync(req, ct);

        if (Header(resp, "X-RateLimit-Limit") is int limit and > 0) HourlyLimit = limit;
        if (Header(resp, "X-RateLimit-Remaining") is int remaining) Remaining = remaining;

        string text = await resp.Content.ReadAsStringAsync(ct);
        JsonNode? body;
        try { body = JsonNode.Parse(text); }
        catch (System.Text.Json.JsonException) { body = null; }

        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new XboxException("OpenXBL refused the API key. Check it at xbl.io/dashboard and enter it again.", badKey: true);
        if ((int)resp.StatusCode == 429)
        {
            TimeSpan wait = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromMinutes(5);
            throw new XboxException(HourlyLimit > 0 && Remaining == 0
                ? $"Used this hour's {HourlyLimit} OpenXBL requests; waiting for the limit to reset."
                : "Xbox Live is rate limiting requests; waiting a moment.", retryAfter: wait);
        }
        if (!resp.IsSuccessStatusCode)
            throw new XboxException($"OpenXBL request failed ({(int)resp.StatusCode}{Message(body)}).");

        // The status of Xbox Live's own reply, which OpenXBL passes on.
        if (body?["code"] is JsonValue c && c.TryGetValue(out int upstream) && upstream >= 400)
        {
            if (upstream == 429) throw new XboxException("Xbox Live is rate limiting requests; waiting a moment.", retryAfter: TimeSpan.FromMinutes(1));
            if (upstream == 404) return null;
            throw new XboxException($"Xbox Live request failed ({upstream}).");
        }
        return body is JsonObject o && o.ContainsKey("content") ? o["content"] : body;
    }

    private static int? Header(HttpResponseMessage resp, string name) =>
        resp.Headers.TryGetValues(name, out var v) && int.TryParse(v.FirstOrDefault(), out int n) ? n : null;

    private static string Message(JsonNode? body) =>
        body?["message"] is JsonValue m && m.TryGetValue(out string? s) && s.Length > 0 ? ": " + s : "";

    private static string Language =>
        CultureInfo.CurrentUICulture.Name is { Length: > 0 } n && n.Contains('-') ? n : "en-US";

    // ------------------------------------------------------------------ data

    public async Task<XboxProfile> GetProfileAsync(CancellationToken ct)
    {
        JsonNode? r = await GetAsync("account", ct);
        JsonNode? user = r?["profileUsers"]?[0] ?? throw new XboxException("OpenXBL didn't return a profile for this key.");
        var settings = new Dictionary<string, string>();
        if (user["settings"] is JsonArray arr)
            foreach (JsonNode? s in arr)
                if (s?["id"]?.GetValue<string>() is { } id && s["value"] is JsonValue v)
                    settings[id] = v.ToString();
        string tag = settings.GetValueOrDefault("UniqueModernGamertag") is { Length: > 0 } m ? m
                   : settings.GetValueOrDefault("ModernGamertag") is { Length: > 0 } mg ? mg
                   : settings.GetValueOrDefault("Gamertag") ?? "";
        long.TryParse(settings.GetValueOrDefault("Gamerscore"), out long score);
        return new XboxProfile(Str(user, "id"), tag, score, settings.GetValueOrDefault("GameDisplayPicRaw") ?? "");
    }

    public async Task<XboxPresence> GetPresenceAsync(CancellationToken ct)
    {
        JsonNode? r = await GetAsync("presence", ct);
        if (r is JsonArray list) r = list.Count > 0 ? list[0] : null;  // some routes return a list of users
        if (r is null) return new XboxPresence(false, null);
        bool online = string.Equals(Str(r, "state"), "Online", StringComparison.OrdinalIgnoreCase);
        if (!online || r["devices"] is not JsonArray devices) return new XboxPresence(online, null);

        // The game in the foreground, preferring a console over the Xbox app on a PC or phone.
        XboxTitle? best = null;
        int bestRank = int.MaxValue;
        foreach (JsonNode? d in devices)
        {
            string type = Str(d, "type");
            if (d?["titles"] is not JsonArray titles) continue;
            foreach (JsonNode? t in titles)
            {
                if (t is not JsonObject title) continue;
                string state = Str(title, "state");
                if (state.Length > 0 && !string.Equals(state, "Active", StringComparison.OrdinalIgnoreCase)) continue;
                string placement = Str(title, "placement");
                int rank = DeviceRank(type) * 10 + (placement is "Full" or "Fill" or "" ? 0 : placement == "Snapped" ? 1 : 2);
                if (rank >= bestRank) continue;
                bestRank = rank;
                DateTimeOffset? since = DateTimeOffset.TryParse(Str(title, "lastModified"), CultureInfo.InvariantCulture,
                                                                DateTimeStyles.AssumeUniversal, out var lm) ? lm : null;
                best = new XboxTitle(Str(title, "id"), Str(title, "name"), DeviceName(type),
                                     Str(title["activity"], "richPresence"), since);
            }
        }
        return new XboxPresence(true, best);
    }

    /// <summary>
    /// The game's art and the user's achievement progress, from their title history (one request covers every game;
    /// fetched again when <paramref name="refresh"/> is set). The store product ID is looked up once per game.
    /// </summary>
    public async Task<XboxTitleInfo?> GetTitleAsync(string titleId, bool refresh, CancellationToken ct)
    {
        JsonObject? t = FindTitle(titleId);
        if (t is null || refresh || DateTime.UtcNow - _titlesAt > TimeSpan.FromMinutes(30))
        {
            _titles = (await GetAsync("titles", ct))?["titles"] as JsonArray;
            _titlesAt = DateTime.UtcNow;
            t = FindTitle(titleId);
        }
        if (t is null) return null;

        if (!_productIds.TryGetValue(titleId, out string? product))
        {
            product = "";
            try
            {
                JsonNode? m = await GetAsync($"marketplace/title/{Uri.EscapeDataString(titleId)}", ct);
                product = Str(m?["Products"]?[0], "ProductId");
            }
            catch (XboxException e) when (!e.BadKey && e.RetryAfter is null) { }  // just no store link
            _productIds[titleId] = product;
        }

        JsonNode? a = t["achievement"];
        string image = Str(t, "displayImage");
        if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) image = "https://" + image[7..];
        return new XboxTitleInfo(Str(t, "name"), image, product,
                                 Int(a, "currentAchievements"), Int(a, "totalAchievements"),
                                 Int(a, "currentGamerscore"), Int(a, "totalGamerscore"),
                                 a?["progressPercentage"] is JsonValue p && p.TryGetValue(out double pct) ? pct : 0);
    }

    private JsonObject? FindTitle(string titleId)
    {
        if (_titles is null) return null;
        foreach (JsonNode? n in _titles)
            if (n is JsonObject o && Str(o, "titleId") == titleId) return o;
        return null;
    }

    // ------------------------------------------------------------------ helpers

    private static int DeviceRank(string type) => type switch
    {
        "Scarlett" or "XboxSeriesX" or "XboxSeriesS" => 0,
        "XboxOne" or "Xbox360" => 1,
        "WindowsOneCore" or "Win32" or "PC" => 3,
        _ => 2,
    };

    private static string DeviceName(string type) => type switch
    {
        "Scarlett" or "XboxSeriesX" or "XboxSeriesS" => "Xbox Series X|S",
        "XboxOne" => "Xbox One",
        "Xbox360" => "Xbox 360",
        "WindowsOneCore" or "Win32" or "PC" => "PC",
        "Android" or "iOS" => "Mobile",
        "" => "Xbox",
        _ => type,
    };

    private static string Str(JsonNode? o, string key) =>
        o?[key] is JsonValue v ? (v.TryGetValue(out string? s) ? s : v.ToString()) : "";

    private static int Int(JsonNode? o, string key)
    {
        if (o?[key] is not JsonValue v) return 0;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out double d)) return (int)d;
        return int.TryParse(v.ToString(), out i) ? i : 0;
    }
}
