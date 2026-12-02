using System.Buffers.Binary;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace VidBox.UI.Presence;

/// <summary>
/// Discord's local RPC connection, used only to set this app's Rich Presence activity. Windows: the named pipe
/// \\.\pipe\discord-ipc-N. Linux and macOS: the Unix socket discord-ipc-N in the runtime or temp folder (also
/// Flatpak and Snap installs). Each message is an opcode and a length (little endian int32s) and then JSON.
/// </summary>
public sealed class DiscordIpc : IDisposable
{
    private const int OpHandshake = 0, OpFrame = 1, OpClose = 2, OpPing = 3, OpPong = 4;

    private Stream? _stream;

    public bool Connected => _stream is not null;
    public string AppId { get; private set; } = "";
    /// <summary>The Discord user on the other end, from the READY event.</summary>
    public string UserName { get; private set; } = "";

    /// <summary>Connects and sends the handshake. Returns null on success, or why it failed.</summary>
    public async Task<string?> ConnectAsync(string appId, CancellationToken ct)
    {
        Close();
        Stream? s = await OpenAsync(ct);
        if (s is null) return "Discord isn't running";
        _stream = s;
        AppId = appId;
        try
        {
            await WriteAsync(OpHandshake, new JsonObject { ["v"] = 1, ["client_id"] = appId }, ct);
            (int op, JsonObject? msg) = await ReadAsync(ct);
            if (op == OpFrame && msg?["evt"]?.GetValue<string>() == "READY")
            {
                JsonNode? user = msg["data"]?["user"];
                UserName = user?["global_name"]?.GetValue<string>() is { Length: > 0 } gn ? gn
                         : user?["username"]?.GetValue<string>() ?? "";
                return null;
            }
            Close();
            string reason = msg?["message"]?.GetValue<string>() ?? "";
            return reason.Contains("client id", StringComparison.OrdinalIgnoreCase) || reason.Contains("client_id", StringComparison.OrdinalIgnoreCase)
                ? "Discord doesn't know this application ID" : $"Discord refused the connection{(reason.Length > 0 ? ": " + reason : "")}";
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException or System.Text.Json.JsonException)
        {
            Close();
            return ct.IsCancellationRequested ? "Cancelled" : "Lost the connection to Discord";
        }
    }

    /// <summary>Sets (or with null clears) the activity. Returns null on success, or Discord's error message.</summary>
    public async Task<string?> SetActivityAsync(JsonObject? activity, CancellationToken ct)
    {
        string nonce = Guid.NewGuid().ToString();
        await WriteAsync(OpFrame, new JsonObject
        {
            ["cmd"] = "SET_ACTIVITY",
            ["args"] = new JsonObject { ["pid"] = Environment.ProcessId, ["activity"] = activity?.DeepClone() },
            ["nonce"] = nonce,
        }, ct);
        while (true)
        {
            (int op, JsonObject? msg) = await ReadAsync(ct);
            if (op == OpPing) { await WriteAsync(OpPong, msg ?? new JsonObject(), ct); continue; }
            if (op == OpClose) { Close(); throw new IOException("Discord closed the connection"); }
            if (msg?["nonce"]?.GetValue<string>() != nonce) continue;
            return msg["evt"]?.GetValue<string>() == "ERROR"
                ? msg["data"]?["message"]?.GetValue<string>() ?? "Discord rejected the activity"
                : null;
        }
    }

    public void Close()
    {
        try { _stream?.Dispose(); } catch (IOException) { }
        _stream = null;
        UserName = "";
    }

    public void Dispose() => Close();

    // ------------------------------------------------------------------ transport

    private static async Task<Stream?> OpenAsync(CancellationToken ct)
    {
        for (int i = 0; i < 10; i++)
        {
            if (OperatingSystem.IsWindows())
            {
                if (!File.Exists($@"\\.\pipe\discord-ipc-{i}")) continue;
                var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                try
                {
                    await pipe.ConnectAsync(1000, ct);
                    return pipe;
                }
                catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
                {
                    await pipe.DisposeAsync();
                }
            }
            else
            {
                foreach (string dir in UnixDirs())
                {
                    string path = Path.Combine(dir, $"discord-ipc-{i}");
                    if (!File.Exists(path)) continue;
                    var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    try
                    {
                        await sock.ConnectAsync(new UnixDomainSocketEndPoint(path), ct);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch (SocketException)
                    {
                        sock.Dispose();
                    }
                }
            }
        }
        return null;
    }

    private static IEnumerable<string> UnixDirs()
    {
        var roots = new List<string>();
        foreach (string v in new[] { "XDG_RUNTIME_DIR", "TMPDIR", "TMP", "TEMP" })
            if (Environment.GetEnvironmentVariable(v) is { Length: > 0 } d && !roots.Contains(d)) roots.Add(d);
        if (!roots.Contains("/tmp")) roots.Add("/tmp");
        foreach (string root in roots)
        {
            yield return root;
            yield return Path.Combine(root, "app", "com.discordapp.Discord");   // Flatpak
            yield return Path.Combine(root, "snap.discord");                   // Snap
            yield return Path.Combine(root, ".flatpak", "dev.vencord.Vesktop", "xdg-run");
        }
    }

    private async Task WriteAsync(int op, JsonObject body, CancellationToken ct)
    {
        Stream s = _stream ?? throw new IOException("Not connected to Discord");
        byte[] json = Encoding.UTF8.GetBytes(body.ToJsonString());
        byte[] buf = new byte[8 + json.Length];
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0), op);
        BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), json.Length);
        json.CopyTo(buf, 8);
        await s.WriteAsync(buf, ct);
        await s.FlushAsync(ct);
    }

    private async Task<(int op, JsonObject? msg)> ReadAsync(CancellationToken ct)
    {
        Stream s = _stream ?? throw new IOException("Not connected to Discord");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        byte[] header = new byte[8];
        await s.ReadExactlyAsync(header, timeout.Token);
        int op = BinaryPrimitives.ReadInt32LittleEndian(header);
        int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        if (len < 0 || len > 1 << 20) throw new IOException("Bad message from Discord");
        byte[] body = new byte[len];
        await s.ReadExactlyAsync(body, timeout.Token);
        return (op, len == 0 ? null : JsonNode.Parse(body) as JsonObject);
    }
}
