using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using VidBox.UI.Native;

namespace VidBox.UI.Presence;

/// <summary>
/// Discord presence options, kept by the UI in presence.json next to the engine's settings. The Microsoft refresh
/// token is kept separately in xbox-account.bin, encrypted for the current Windows user (DPAPI); on Linux and macOS
/// it's a file only the user can read.
/// </summary>
public sealed class PresenceSettings
{
    /// <summary>
    /// VidBox's own Discord application ("Xbox") and Microsoft app registration (personal accounts, public client
    /// flows). Both are public identifiers, not secrets. discordAppId / microsoftClientId in presence.json override
    /// them (for forks that register their own).
    /// </summary>
    public const string DefaultDiscordAppId = "1577766352679084175";
    public const string DefaultMicrosoftClientId = "bb400915-7189-423f-a45b-ffd895de001b";

    public bool Enabled { get; set; }
    public string DiscordAppId { get; set; } = "";
    public string MicrosoftClientId { get; set; } = "";
    public bool ShowAchievements { get; set; } = true;
    public bool ShowGamerscore { get; set; } = true;
    public bool ShowHome { get; set; } = true;
    public bool ShowStream { get; set; }
    public bool ShowButtons { get; set; } = true;

    public string EffectiveDiscordAppId => DiscordAppId.Trim() is { Length: > 0 } id ? id : DefaultDiscordAppId;
    public string EffectiveMicrosoftClientId => MicrosoftClientId.Trim() is { Length: > 0 } id ? id : DefaultMicrosoftClientId;

    private static string FilePath => Path.Combine(Paths.DataDir, "presence.json");
    private static string TokenPath => Path.Combine(Paths.DataDir, "xbox-account.bin");

    public PresenceSettings Clone() => (PresenceSettings)MemberwiseClone();

    public static PresenceSettings Load()
    {
        var s = new PresenceSettings();
        try
        {
            if (JsonNode.Parse(File.ReadAllText(FilePath)) is not JsonObject o) return s;
            bool B(string k, bool d) => o[k] is JsonValue v && v.TryGetValue(out bool b) ? b : d;
            string S(string k) => o[k] is JsonValue v && v.TryGetValue(out string? x) ? x : "";
            s.Enabled = B("enabled", false);
            s.DiscordAppId = S("discordAppId");
            s.MicrosoftClientId = S("microsoftClientId");
            s.ShowAchievements = B("showAchievements", true);
            s.ShowGamerscore = B("showGamerscore", true);
            s.ShowHome = B("showHome", true);
            s.ShowStream = B("showStream", false);
            s.ShowButtons = B("showButtons", true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return s;
    }

    public void Save()
    {
        var o = new JsonObject
        {
            ["enabled"] = Enabled,
            ["discordAppId"] = DiscordAppId.Trim(),
            ["microsoftClientId"] = MicrosoftClientId.Trim(),
            ["showAchievements"] = ShowAchievements,
            ["showGamerscore"] = ShowGamerscore,
            ["showHome"] = ShowHome,
            ["showStream"] = ShowStream,
            ["showButtons"] = ShowButtons,
        };
        try
        {
            Directory.CreateDirectory(Paths.DataDir);
            File.WriteAllText(FilePath, o.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ linked account

    /// <summary>The saved account: the client ID it was linked with and its refresh token, or null.</summary>
    public static (string clientId, string refreshToken)? LoadAccount()
    {
        try
        {
            if (!File.Exists(TokenPath)) return null;
            byte[] data = File.ReadAllBytes(TokenPath);
            if (OperatingSystem.IsWindows()) data = Dpapi(data, protect: false);
            string[] parts = Encoding.UTF8.GetString(data).Split('\n', 2);
            return parts.Length == 2 && parts[1].Length > 0 ? (parts[0], parts[1]) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            return null;
        }
    }

    public static void SaveAccount(string clientId, string refreshToken)
    {
        byte[] data = Encoding.UTF8.GetBytes(clientId + "\n" + refreshToken);
        if (OperatingSystem.IsWindows()) data = Dpapi(data, protect: true);
        Directory.CreateDirectory(Paths.DataDir);
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllBytes(TokenPath, data);
        }
        else
        {
            File.Delete(TokenPath);
            using var f = new FileStream(TokenPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            f.Write(data);
        }
    }

    public static void DeleteAccount()
    {
        try { File.Delete(TokenPath); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ------------------------------------------------------------------ DPAPI (crypt32), current user scope

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy, IntPtr reserved,
                                                IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy, IntPtr reserved,
                                                  IntPtr prompt, int flags, out DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    private static byte[] Dpapi(byte[] input, bool protect)
    {
        const int UiForbidden = 0x1;
        GCHandle pin = GCHandle.Alloc(input, GCHandleType.Pinned);
        try
        {
            var inBlob = new DataBlob { Size = input.Length, Data = pin.AddrOfPinnedObject() };
            bool ok = protect
                ? CryptProtectData(ref inBlob, "VidBox Xbox account", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out DataBlob outBlob)
                : CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out outBlob);
            if (!ok) throw new System.Security.Cryptography.CryptographicException(Marshal.GetLastWin32Error());
            try
            {
                byte[] result = new byte[outBlob.Size];
                Marshal.Copy(outBlob.Data, result, 0, outBlob.Size);
                return result;
            }
            finally
            {
                LocalFree(outBlob.Data);
            }
        }
        finally
        {
            pin.Free();
        }
    }
}
