using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using VidBox.UI.Native;

namespace VidBox.UI.Presence;

/// <summary>What the Settings panel shows. Replaced as a whole, so it can be read from any thread.</summary>
public sealed record PresenceStatus
{
    public bool Linked { get; init; }
    public string Gamertag { get; init; } = "";
    public bool Linking { get; init; }
    public string LinkCode { get; init; } = "";
    public string LinkUrl { get; init; } = "";
    public string LinkError { get; init; } = "";
    public string Discord { get; init; } = "";
    public bool DiscordOk { get; init; }
    public string Xbox { get; init; } = "";
    public bool XboxOk { get; init; }
    public string Game { get; init; } = "";
    public string Detail { get; init; } = "";
    public byte[]? Art { get; init; }
}

/// <summary>
/// Mirrors the linked Xbox account's activity to Discord: polls Xbox Live presence (every 15 s) and the current game's
/// art and achievements (when the game changes, then every 3 minutes), and sets the Discord activity when it changes.
/// Runs on its own task for as long as the app is open.
/// </summary>
public sealed class PresenceService : IDisposable
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PresenceEvery = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan TitleEvery = TimeSpan.FromMinutes(3);
    private const int DiscordTextMax = 128, DiscordUrlMax = 256;

    private readonly HttpClient _http;
    private readonly object _lock = new();
    private readonly PresenceSettings _settings;
    private readonly DiscordIpc _discord = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Task _loop;
    private XboxLive? _xbox;
    private CancellationTokenSource? _linkCts;
    private bool _accountChanged;
    private volatile PresenceStatus _status = new();
    private string _linkError = "";
    private DeviceCode? _linkCode;
    private readonly StreamWriter? _log;

    /// <summary>The VidBox output to mention ("2160p · 120 fps"), set by the window; null when not streaming.</summary>
    public volatile string? StreamInfo;

    public PresenceStatus Status => _status;

    public PresenceService()
    {
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("VidBox", "1.0"));
        _settings = PresenceSettings.Load();
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            _log = new StreamWriter(Path.Combine(Paths.DataDir, "presence.log"), append: false) { AutoFlush = true };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        if (PresenceSettings.LoadAccount() is var (clientId, refresh)) _xbox = NewXbox(clientId, refresh);
        SetStatus(st => st with { Linked = _xbox is not null });
        _loop = Task.Run(LoopAsync);
    }

    public PresenceSettings Settings { get { lock (_lock) return _settings.Clone(); } }

    public void Change(Action<PresenceSettings> change)
    {
        lock (_lock)
        {
            change(_settings);
            _settings.Save();
        }
        Wake();
    }

    private readonly object _statusLock = new();

    private void SetStatus(Func<PresenceStatus, PresenceStatus> change)
    {
        lock (_statusLock) _status = change(_status);
    }

    private void Wake()
    {
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    private void Log(string line)
    {
        try { _log?.WriteLine($"[{DateTime.Now:HH:mm:ss}] {line}"); }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    private XboxLive NewXbox(string clientId, string refresh)
    {
        var x = new XboxLive(_http, clientId, refresh);
        x.RefreshTokenChanged += rt =>
        {
            try { PresenceSettings.SaveAccount(clientId, rt); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log("Couldn't save the refreshed sign-in: " + e.Message); }
        };
        return x;
    }

    // ------------------------------------------------------------------ linking

    public void StartLink()
    {
        string clientId = Settings.EffectiveMicrosoftClientId;
        if (clientId.Length == 0)
        {
            _linkError = "No Microsoft client ID is configured.";
            SetStatus(st => st with { LinkError = _linkError });
            return;
        }
        CancelLink();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        _linkCts = cts;
        _linkError = "";
        SetStatus(st => st with { Linking = true, LinkError = "", LinkCode = "" });
        _ = Task.Run(async () =>
        {
            try
            {
                DeviceCode code = await XboxLive.StartLinkAsync(_http, clientId, cts.Token);
                _linkCode = code;
                SetStatus(st => st with { LinkCode = code.UserCode, LinkUrl = code.Url });
                string refresh = await XboxLive.FinishLinkAsync(_http, clientId, code, cts.Token);
                XboxLive xbox = NewXbox(clientId, refresh);
                await xbox.GetProfileAsync(cts.Token);  // proves the whole chain works before saving
                PresenceSettings.SaveAccount(clientId, refresh);
                lock (_lock)
                {
                    _xbox = xbox;
                    _accountChanged = true;
                }
                Log($"Linked Xbox account {xbox.Gamertag}");
            }
            catch (OperationCanceledException) { }
            catch (XboxException e) { _linkError = e.Message; Log("Link failed: " + e.Message); }
            catch (HttpRequestException e) { _linkError = "Couldn't reach Microsoft: " + e.Message; Log(_linkError); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { _linkError = "Couldn't save the sign-in: " + e.Message; }
            finally
            {
                if (_linkCts == cts) _linkCts = null;
                _linkCode = null;
                SetStatus(st => st with { Linking = false, LinkCode = "", LinkError = _linkError, Linked = _xbox is not null });
                Wake();
            }
        });
    }

    public void CancelLink()
    {
        _linkCts?.Cancel();
        _linkCts = null;
    }

    /// <summary>The address to open in a browser, with the code filled in where Microsoft supports it.</summary>
    public string LinkPageUrl => _linkCode is { } c ? $"{c.Url}?otc={Uri.EscapeDataString(c.UserCode)}" : "https://www.microsoft.com/link";

    public void Unlink()
    {
        CancelLink();
        PresenceSettings.DeleteAccount();
        lock (_lock)
        {
            _xbox = null;
            _accountChanged = true;
        }
        Log("Unlinked the Xbox account");
        Wake();
    }

    // ------------------------------------------------------------------ the loop

    private async Task LoopAsync()
    {
        CancellationToken ct = _stop.Token;
        string? sentActivity = null;            // what Discord shows now (JSON), null = nothing
        bool displayTypeSupported = true;       // older Discord clients reject status_display_type
        DateTime nextPresence = DateTime.MinValue, nextTitle = DateTime.MinValue;
        XboxPresence? presence = null;
        XboxProfile? profile = null;
        XboxTitleInfo? info = null;
        string titleId = "", artUrl = "";
        byte[]? art = null;
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string xboxText = "", discordText = "";
        bool xboxOk = false, discordOk = false;

        while (!ct.IsCancellationRequested)
        {
            PresenceSettings s = Settings;
            XboxLive? xbox;
            lock (_lock)
            {
                xbox = _xbox;
                if (_accountChanged)
                {
                    _accountChanged = false;
                    presence = null; profile = null; info = null; titleId = ""; art = null; artUrl = "";
                    nextPresence = DateTime.MinValue;
                }
            }

            // ---- Xbox Live
            if (!s.Enabled)
            {
                xboxText = ""; xboxOk = false;
            }
            else if (xbox is null)
            {
                presence = null;
                xboxText = "No Microsoft account linked"; xboxOk = false;
            }
            else if (DateTime.UtcNow >= nextPresence)
            {
                nextPresence = DateTime.UtcNow + PresenceEvery;
                try
                {
                    profile ??= await xbox.GetProfileAsync(ct);
                    presence = await xbox.GetPresenceAsync(ct);
                    XboxTitle? t = presence.Title;
                    if (t is null)
                    {
                        titleId = ""; info = null; art = null; artUrl = "";
                    }
                    else if (t.Id != titleId || DateTime.UtcNow >= nextTitle)
                    {
                        if (t.Id != titleId)
                        {
                            titleId = t.Id;
                            DateTimeOffset now = DateTimeOffset.UtcNow;
                            startedAt = t.Since is { } since && since <= now && now - since < TimeSpan.FromHours(12) ? since : now;
                            Log($"Now: {t.Name} ({t.Id}) on {t.Device}");
                        }
                        nextTitle = DateTime.UtcNow + TitleEvery;
                        try { info = await xbox.GetTitleAsync(t.Id, ct); }
                        catch (XboxException e) { info = null; Log($"Title info for {t.Id}: {e.Message}"); }
                        if (info is { ImageUrl.Length: > 0 } && info.ImageUrl != artUrl)
                        {
                            artUrl = info.ImageUrl;
                            try { art = await _http.GetByteArrayAsync(artUrl, ct); }
                            catch (HttpRequestException) { art = null; }
                        }
                    }
                    xboxText = !presence.Online ? $"{xbox.Gamertag} is offline"
                             : t is null ? $"{xbox.Gamertag} is online, not in a game"
                             : $"{xbox.Gamertag} on {t.Device}";
                    xboxOk = true;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (OperationCanceledException) { xboxText = "Xbox Live didn't answer in time"; xboxOk = false; }
                catch (XboxException e)
                {
                    xboxText = e.Message; xboxOk = false;
                    Log("Xbox Live: " + e.Message);
                    if (e.Unlinked)
                    {
                        PresenceSettings.DeleteAccount();
                        lock (_lock) { if (_xbox == xbox) _xbox = null; }
                        presence = null;
                    }
                }
                catch (HttpRequestException e)
                {
                    xboxText = "Can't reach Xbox Live"; xboxOk = false;
                    Log("Xbox Live: " + e.Message);
                }
            }

            // ---- Discord
            JsonObject? activity = s.Enabled ? BuildActivity(s, presence, profile, info, startedAt, StreamInfo, displayTypeSupported) : null;
            string appId = s.EffectiveDiscordAppId;
            try
            {
                if (!s.Enabled || appId.Length == 0)
                {
                    if (_discord.Connected) _discord.Close();
                    sentActivity = null;
                    discordText = s.Enabled ? "No Discord application ID is configured" : "";
                    discordOk = false;
                }
                else
                {
                    if (!_discord.Connected || _discord.AppId != appId)
                    {
                        sentActivity = null;
                        string? err = await _discord.ConnectAsync(appId, ct);
                        discordText = err ?? (_discord.UserName.Length > 0 ? $"Connected as {_discord.UserName}" : "Connected");
                        discordOk = err is null;
                        if (err is null) Log("Discord: " + discordText);
                    }
                    string? json = activity?.ToJsonString();
                    if (_discord.Connected && json != sentActivity)
                    {
                        string? err = await _discord.SetActivityAsync(activity, ct);
                        if (err is not null && displayTypeSupported && activity is not null)
                        {
                            Log("Discord rejected the activity (" + err + "); retrying without status_display_type");
                            displayTypeSupported = false;
                            activity.Remove("status_display_type");
                            json = activity.ToJsonString();
                            err = await _discord.SetActivityAsync(activity, ct);
                        }
                        if (err is null) sentActivity = json;
                        else Log("Discord rejected the activity: " + err + "\n  " + json);
                        discordText = err is null ? (_discord.UserName.Length > 0 ? $"Connected as {_discord.UserName}" : "Connected")
                                                  : "Discord rejected the activity: " + err;
                        discordOk = err is null;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or System.Text.Json.JsonException)
            {
                _discord.Close();
                sentActivity = null;
                discordText = "Lost the connection to Discord"; discordOk = false;
            }

            XboxTitle? title = presence?.Title;
            bool linkedNow = xbox is not null && _xbox is not null;
            string gamertag = profile?.Gamertag ?? xbox?.Gamertag ?? "";
            string game = s.Enabled && title is not null ? (info?.Name is { Length: > 0 } n ? n : title.Name) : "";
            string detail = s.Enabled && activity is not null ? activity["state"]?.GetValue<string>() ?? "" : "";
            byte[]? shownArt = s.Enabled ? art : null;
            SetStatus(st => st with
            {
                Linked = linkedNow, Gamertag = gamertag,
                Discord = discordText, DiscordOk = discordOk,
                Xbox = xboxText, XboxOk = xboxOk,
                Game = game, Detail = detail, Art = shownArt,
            });

            try { await _wake.WaitAsync(s.Enabled ? Tick : Timeout.InfiniteTimeSpan, ct); }
            catch (OperationCanceledException) { break; }
        }
        try
        {
            if (_discord.Connected)
            {
                using var bye = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                await _discord.SetActivityAsync(null, bye.Token);
            }
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        _discord.Close();
    }

    // ------------------------------------------------------------------ the activity

    private static bool IsHome(XboxTitle t) =>
        t.Name is "Home" or "Xbox Home" or "Dashboard" || t.Id is "714681658" or "750323071";

    private static JsonObject? BuildActivity(PresenceSettings s, XboxPresence? presence, XboxProfile? profile,
                                             XboxTitleInfo? info, DateTimeOffset startedAt, string? stream, bool displayType)
    {
        if (presence is not { Online: true, Title: { } t }) return null;
        bool home = IsHome(t);
        if (home && !s.ShowHome) return null;

        string name = info?.Name is { Length: > 0 } n ? n : t.Name;
        string? achievements = null;
        if (!home && info is { TotalAchievements: > 0 } && s.ShowAchievements)
        {
            achievements = $"{info.Achievements}/{info.TotalAchievements} achievements";
            if (s.ShowGamerscore && info.TotalGamerscore > 0) achievements += $" · {info.Gamerscore:N0}/{info.TotalGamerscore:N0} G";
        }
        string rich = t.RichPresence.Trim();
        bool useRich = rich.Length > 0 && !string.Equals(rich, name, StringComparison.OrdinalIgnoreCase);
        string? streamText = s.ShowStream && stream is { Length: > 0 } ? $"Streaming with VidBox · {stream}" : null;

        string state = useRich ? rich : achievements ?? streamText ?? (home ? "Browsing" : $"Playing on {t.Device}");

        // Hover text on the game art: whatever didn't fit in the state line.
        var tooltip = new List<string>();
        if (useRich && achievements is not null) tooltip.Add(achievements);
        else if (!useRich && achievements is null) tooltip.Add(name);
        if (info is { ProgressPercent: > 0 } && s.ShowAchievements && !home) tooltip.Add($"{info.ProgressPercent:0}% complete");
        if (streamText is not null && state != streamText) tooltip.Add(streamText);
        if (tooltip.Count == 0) tooltip.Add(name);

        string gamertag = profile?.Gamertag ?? "";
        string small = gamertag.Length > 0 ? $"{gamertag} on {t.Device}" : t.Device;
        if (s.ShowGamerscore && profile is { Gamerscore: > 0 }) small += $" · {profile.Gamerscore:N0} G";

        var assets = new JsonObject();
        if (info?.ImageUrl is { Length: > 0 and <= DiscordUrlMax } img)
        {
            assets["large_image"] = img;
            assets["large_text"] = Text(string.Join(" · ", tooltip));
            if (profile?.PictureUrl is { Length: > 0 and <= DiscordUrlMax } pic)
            {
                assets["small_image"] = pic;
                assets["small_text"] = Text(small);
            }
        }

        var activity = new JsonObject
        {
            ["type"] = 0,   // Playing
            ["details"] = Text(home ? "Xbox Home" : name),
            ["state"] = Text(state),
            ["timestamps"] = new JsonObject { ["start"] = startedAt.ToUnixTimeMilliseconds() },
        };
        if (displayType) activity["status_display_type"] = 2;  // the member list shows "Playing <game>", not the app name
        if (assets.Count > 0) activity["assets"] = assets;
        if (s.ShowButtons && !home)
        {
            string url = info?.ProductId is { Length: > 0 } pid
                ? $"https://www.xbox.com/games/store/_/{Uri.EscapeDataString(pid)}"
                : $"https://www.xbox.com/search?q={Uri.EscapeDataString(name)}";
            activity["buttons"] = new JsonArray(new JsonObject { ["label"] = "View on Xbox", ["url"] = url });
        }
        return activity;
    }

    private static string Text(string s)
    {
        s = s.Trim();
        if (s.Length > DiscordTextMax) s = s[..(DiscordTextMax - 1)] + "…";
        return s.Length >= 2 ? s : s.PadRight(2);  // Discord wants 2 to 128 characters
    }

    public void Dispose()
    {
        CancelLink();
        _stop.Cancel();
        try { _loop.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
        _log?.Dispose();
        _http.Dispose();
    }
}
