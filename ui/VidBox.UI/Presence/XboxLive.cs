using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace VidBox.UI.Presence;

/// <summary>An error to show the user as is.</summary>
public sealed class XboxException(string message, bool unlinked = false) : Exception(message)
{
    /// <summary>The saved sign-in no longer works: the account has to be linked again.</summary>
    public bool Unlinked { get; } = unlinked;
}

/// <summary>Microsoft's device code sign-in: the user enters <see cref="UserCode"/> at <see cref="Url"/>.</summary>
public sealed record DeviceCode(string Code, string UserCode, string Url, int IntervalSeconds, DateTimeOffset Expires);

public sealed record XboxTitle(string Id, string Name, string Device, string RichPresence, DateTimeOffset? Since);

public sealed record XboxPresence(bool Online, XboxTitle? Title);

public sealed record XboxTitleInfo(string Name, string ImageUrl, string ProductId, int Achievements, int TotalAchievements,
                                   int Gamerscore, int TotalGamerscore, double ProgressPercent);

public sealed record XboxProfile(string Gamertag, long Gamerscore, string PictureUrl);

/// <summary>
/// Xbox Live for one Microsoft account, signed in through the Microsoft identity platform with an app's own client
/// ID (scope XboxLive.signin), then exchanged for an Xbox user token and an XSTS token for the Xbox Live services.
/// Holds the refresh token; everything else is fetched again when it expires.
/// </summary>
public sealed class XboxLive
{
    private const string Authority = "https://login.microsoftonline.com/consumers/oauth2/v2.0";
    private const string Scope = "XboxLive.signin offline_access";

    private readonly HttpClient _http;
    private readonly string _clientId;
    private string _refreshToken;
    private string? _xsts, _uhs;
    private DateTimeOffset _xstsExpires;

    public string Xuid { get; private set; } = "";
    public string Gamertag { get; private set; } = "";
    public string RefreshToken => _refreshToken;

    /// <summary>Raised when Microsoft hands out a new refresh token (they rotate), so it can be saved.</summary>
    public event Action<string>? RefreshTokenChanged;

    public XboxLive(HttpClient http, string clientId, string refreshToken)
    {
        _http = http;
        _clientId = clientId;
        _refreshToken = refreshToken;
    }

    // ------------------------------------------------------------------ linking (device code flow)

    public static async Task<DeviceCode> StartLinkAsync(HttpClient http, string clientId, CancellationToken ct)
    {
        JsonObject r = await PostFormAsync(http, $"{Authority}/devicecode",
            new() { ["client_id"] = clientId, ["scope"] = Scope }, ct);
        if (Str(r, "error") is { Length: > 0 } err) throw new XboxException(MsError(err, Str(r, "error_description")));
        return new DeviceCode(Str(r, "device_code"), Str(r, "user_code"),
                              Str(r, "verification_uri") is { Length: > 0 } u ? u : "https://www.microsoft.com/link",
                              Math.Max(1, Int(r, "interval", 5)),
                              DateTimeOffset.UtcNow.AddSeconds(Int(r, "expires_in", 900)));
    }

    /// <summary>Waits for the user to finish signing in. Returns the refresh token.</summary>
    public static async Task<string> FinishLinkAsync(HttpClient http, string clientId, DeviceCode code, CancellationToken ct)
    {
        int interval = code.IntervalSeconds;
        while (DateTimeOffset.UtcNow < code.Expires)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            JsonObject r = await PostFormAsync(http, $"{Authority}/token", new()
            {
                ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                ["client_id"] = clientId,
                ["device_code"] = code.Code,
            }, ct);
            switch (Str(r, "error"))
            {
                case "": return Str(r, "refresh_token") is { Length: > 0 } rt ? rt : throw new XboxException("Microsoft didn't return a refresh token.");
                case "authorization_pending": continue;
                case "slow_down": interval += 5; continue;
                case "authorization_declined": throw new XboxException("Sign-in was declined.");
                case "expired_token": throw new XboxException("The code expired. Try again.");
                default: throw new XboxException(MsError(Str(r, "error"), Str(r, "error_description")));
            }
        }
        throw new XboxException("The code expired. Try again.");
    }

    // ------------------------------------------------------------------ tokens

    private async Task EnsureXstsAsync(CancellationToken ct)
    {
        if (_xsts is not null && DateTimeOffset.UtcNow < _xstsExpires - TimeSpan.FromMinutes(5)) return;

        JsonObject ms = await PostFormAsync(_http, $"{Authority}/token", new()
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _clientId,
            ["refresh_token"] = _refreshToken,
            ["scope"] = Scope,
        }, ct);
        if (Str(ms, "error") is { Length: > 0 } err)
            throw new XboxException(err == "invalid_grant" ? "The Microsoft sign-in expired. Link the account again."
                                                           : MsError(err, Str(ms, "error_description")),
                                    unlinked: err is "invalid_grant" or "invalid_client" or "unauthorized_client");
        if (Str(ms, "refresh_token") is { Length: > 0 } newRefresh && newRefresh != _refreshToken)
        {
            _refreshToken = newRefresh;
            RefreshTokenChanged?.Invoke(newRefresh);
        }

        JsonObject user = await PostJsonAsync("https://user.auth.xboxlive.com/user/authenticate", new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["AuthMethod"] = "RPS",
                ["SiteName"] = "user.auth.xboxlive.com",
                ["RpsTicket"] = "d=" + Str(ms, "access_token"),
            },
            ["RelyingParty"] = "http://auth.xboxlive.com",
            ["TokenType"] = "JWT",
        }, ct);

        JsonObject xsts = await PostJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize", new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["SandboxId"] = "RETAIL",
                ["UserTokens"] = new JsonArray(Str(user, "Token")),
            },
            ["RelyingParty"] = "http://xboxlive.com",
            ["TokenType"] = "JWT",
        }, ct);

        JsonNode? xui = xsts["DisplayClaims"]?["xui"]?[0];
        _xsts = Str(xsts, "Token");
        _uhs = xui?["uhs"]?.GetValue<string>() ?? "";
        Xuid = xui?["xid"]?.GetValue<string>() ?? Xuid;
        Gamertag = xui?["gtg"]?.GetValue<string>() ?? Gamertag;
        _xstsExpires = DateTimeOffset.TryParse(Str(xsts, "NotAfter"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var na)
            ? na : DateTimeOffset.UtcNow.AddHours(1);
        if (Xuid.Length == 0) throw new XboxException("Xbox Live didn't return an Xbox user ID for this account.");
    }

    private async Task<JsonObject> PostJsonAsync(string url, JsonObject body, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-xbl-contract-version", "1");
        using HttpResponseMessage resp = await _http.SendAsync(req, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        if (resp.StatusCode == HttpStatusCode.Unauthorized && Parse(text) is { } e && e["XErr"] is JsonValue xerr)
            throw new XboxException(XErr(xerr.ToString()));
        if (!resp.IsSuccessStatusCode)
            throw new XboxException($"Xbox Live sign-in failed ({(int)resp.StatusCode}).");
        return Parse(text) ?? throw new XboxException("Xbox Live sent an unreadable reply.");
    }

    private async Task<JsonObject> GetAsync(string url, string contract, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            await EnsureXstsAsync(ct);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Authorization", $"XBL3.0 x={_uhs};{_xsts}");
            req.Headers.Add("x-xbl-contract-version", contract);
            req.Headers.AcceptLanguage.Add(new StringWithQualityHeaderValue(Language));
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using HttpResponseMessage resp = await _http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.Unauthorized && attempt == 0)
            {
                _xsts = null;  // expired early or revoked: sign in again once
                continue;
            }
            if ((int)resp.StatusCode == 429)
                throw new XboxException("Xbox Live is rate limiting requests; trying again shortly.");
            if (!resp.IsSuccessStatusCode)
                throw new XboxException($"Xbox Live request failed ({(int)resp.StatusCode}).");
            return Parse(await resp.Content.ReadAsStringAsync(ct)) ?? new JsonObject();
        }
    }

    private static string Language =>
        CultureInfo.CurrentUICulture.Name is { Length: > 0 } n && n.Contains('-') ? n : "en-US";

    // ------------------------------------------------------------------ services

    public async Task<XboxProfile> GetProfileAsync(CancellationToken ct)
    {
        JsonObject r = await GetAsync($"https://profile.xboxlive.com/users/xuid({Xuid})/profile/settings" +
                                      "?settings=Gamertag,UniqueModernGamertag,Gamerscore,GameDisplayPicRaw", "2", ct);
        var settings = new Dictionary<string, string>();
        if (r["profileUsers"]?[0]?["settings"] is JsonArray arr)
            foreach (JsonNode? s in arr)
                if (s?["id"]?.GetValue<string>() is { } id && s["value"] is JsonValue v)
                    settings[id] = v.ToString();
        string tag = settings.GetValueOrDefault("UniqueModernGamertag") is { Length: > 0 } m ? m
                   : settings.GetValueOrDefault("Gamertag") is { Length: > 0 } g ? g : Gamertag;
        long.TryParse(settings.GetValueOrDefault("Gamerscore"), out long score);
        if (tag.Length > 0) Gamertag = tag;
        return new XboxProfile(tag, score, settings.GetValueOrDefault("GameDisplayPicRaw") ?? "");
    }

    public async Task<XboxPresence> GetPresenceAsync(CancellationToken ct)
    {
        JsonObject r = await GetAsync($"https://userpresence.xboxlive.com/users/xuid({Xuid})?level=all", "3", ct);
        bool online = string.Equals(Str(r, "state"), "Online", StringComparison.OrdinalIgnoreCase);
        if (!online || r["devices"] is not JsonArray devices) return new XboxPresence(online, null);

        // The game in the foreground, preferring a console over the Xbox app on a PC or phone.
        XboxTitle? best = null;
        int bestRank = int.MaxValue;
        foreach (JsonNode? d in devices)
        {
            string type = d?["type"]?.GetValue<string>() ?? "";
            if (d?["titles"] is not JsonArray titles) continue;
            foreach (JsonNode? t in titles)
            {
                if (t is not JsonObject title) continue;
                if (!string.Equals(Str(title, "state"), "Active", StringComparison.OrdinalIgnoreCase)) continue;
                string placement = Str(title, "placement");
                int rank = DeviceRank(type) * 10 + (placement is "Full" or "Fill" or "" ? 0 : placement == "Snapped" ? 1 : 2);
                if (rank >= bestRank) continue;
                bestRank = rank;
                DateTimeOffset? since = DateTimeOffset.TryParse(Str(title, "lastModified"), CultureInfo.InvariantCulture,
                                                                DateTimeStyles.AssumeUniversal, out var lm) ? lm : null;
                best = new XboxTitle(Str(title, "id"), Str(title, "name"), DeviceName(type),
                                     title["activity"]?["richPresence"]?.GetValue<string>() ?? "", since);
            }
        }
        return new XboxPresence(true, best);
    }

    public async Task<XboxTitleInfo?> GetTitleAsync(string titleId, CancellationToken ct)
    {
        JsonObject r = await GetAsync($"https://titlehub.xboxlive.com/users/xuid({Xuid})/titles/titleid({titleId})" +
                                      "/decoration/achievement,image,detail,productId", "2", ct);
        if (r["titles"]?[0] is not JsonObject t) return null;
        JsonNode? a = t["achievement"];
        string image = Str(t, "displayImage");
        if (image.Length == 0 && t["images"] is JsonArray imgs)
            foreach (JsonNode? img in imgs)
                if (img?["url"]?.GetValue<string>() is { Length: > 0 } u) { image = u; break; }
        if (image.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) image = "https://" + image[7..];
        string product = Str(t, "productId");
        if (product.Length == 0 && t["productIds"] is JsonArray pids && pids.Count > 0) product = pids[0]?.ToString() ?? "";
        return new XboxTitleInfo(Str(t, "name"), image, product,
                                 Int(a, "currentAchievements"), Int(a, "totalAchievements"),
                                 Int(a, "currentGamerscore"), Int(a, "totalGamerscore"),
                                 a?["progressPercentage"] is JsonValue p && p.TryGetValue(out double pct) ? pct : 0);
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

    private static async Task<JsonObject> PostFormAsync(HttpClient http, string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var content = new FormUrlEncodedContent(form);
        using HttpResponseMessage resp = await http.PostAsync(url, content, ct);
        string text = await resp.Content.ReadAsStringAsync(ct);
        return Parse(text) ?? throw new XboxException($"Microsoft sign-in failed ({(int)resp.StatusCode}).");
    }

    private static JsonObject? Parse(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static string Str(JsonNode? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue(out string? s) ? s : o?[key] is JsonValue n ? n.ToString() : "";

    private static int Int(JsonNode? o, string key, int fallback = 0)
    {
        if (o?[key] is not JsonValue v) return fallback;
        if (v.TryGetValue(out int i)) return i;
        if (v.TryGetValue(out double d)) return (int)d;
        return int.TryParse(v.ToString(), out i) ? i : fallback;
    }

    private static string MsError(string code, string description)
    {
        string first = description.Split('\n', 2)[0].Trim();
        if (description.Contains("AADSTS70002"))
            return "VidBox's Microsoft app registration doesn't allow sign-in by code yet (\"Allow public client flows\" is off).";
        if (description.Contains("AADSTS700016"))
            return "Microsoft doesn't know VidBox's client ID, or it isn't enabled for personal accounts.";
        return code switch
        {
            "unauthorized_client" or "invalid_client" =>
                "Microsoft rejected the client ID. It must be an app registration for personal Microsoft accounts with public client flows allowed.",
            "invalid_scope" => "Microsoft refused the Xbox Live scope for this client ID.",
            _ => first.Length > 0 ? first : $"Microsoft sign-in failed ({code}).",
        };
    }

    private static string XErr(string code) => code switch
    {
        "2148916233" => "This Microsoft account has no Xbox profile. Sign in on an Xbox or at xbox.com once to create one.",
        "2148916235" => "Xbox Live isn't available in this account's country or region.",
        "2148916236" or "2148916237" => "This account needs adult verification on xbox.com first.",
        "2148916238" => "This is a child account: an adult has to add it to a Microsoft family first.",
        _ => $"Xbox Live refused the sign-in (XErr {code}).",
    };
}
