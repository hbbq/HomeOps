using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;

namespace HomeOps.Api.Operations.Telemetry.Codex;

internal sealed class CodexDaemonReader : ICodexDaemonReader, IDisposable
{
    private const int PageSize = 100;
    private const int MaxLoaded = 192;
    private const int MaxExtra = 16;
    private const int MaxMessageBytes = 1024 * 1024;
    private static readonly Uri LocalWebSocket = new("ws://localhost/");
    private readonly Dictionary<string, Connection> connections = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public async Task<CodexDaemonBatch> ReadAsync(string home, IReadOnlySet<string> candidates, CancellationToken token)
    {
        var statuses = new Dictionary<string, CodexRuntime>(StringComparer.OrdinalIgnoreCase);
        var controlDirectory = Path.Combine(home, "app-server-control");
        if (!CodexLocalPath.IsDirectory(controlDirectory))
            return new(statuses, false, "socketUnavailable");

        var path = Path.GetFullPath(Path.Combine(controlDirectory, "app-server-control.sock"));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMilliseconds(1500));
        try
        {
            if (new FileInfo(path).LinkTarget is not null)
                return new(statuses, false, "socketUnavailable");
            if (!connections.TryGetValue(path, out var connection))
            {
                connection = await Connection.OpenAsync(path, deadline.Token);
                connections.Add(path, connection);
            }

            var loaded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var complete = true;
            string? cursor = null;
            do
            {
                var response = await connection.RequestAsync("thread/loaded/list", new { limit = PageSize, cursor }, deadline.Token);
                if (response is not { ValueKind: JsonValueKind.Object } result ||
                    !result.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException();

                foreach (var item in data.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String || item.GetString() is not { } id ||
                        !Guid.TryParseExact(id, "D", out _))
                    {
                        complete = false;
                        continue;
                    }
                    if (loaded.Count >= MaxLoaded)
                    {
                        complete = false;
                        break;
                    }
                    loaded.Add(id);
                }

                var next = PropertyString(result, "nextCursor");
                if (next is { Length: > 512 } || next is not null && (next == cursor || data.GetArrayLength() == 0))
                    throw new InvalidDataException();
                cursor = next;
            } while (cursor is not null && complete && loaded.Count < MaxLoaded);

            complete &= cursor is null;
            foreach (var id in loaded.Concat(candidates.Where(id => !loaded.Contains(id) && Guid.TryParseExact(id, "D", out _))
                         .Take(MaxExtra)))
            {
                var result = await connection.RequestAsync("thread/read", new { threadId = id, includeTurns = false }, deadline.Token);
                var runtime = TryReadRuntime(result, id);
                if (runtime is not null)
                    statuses[id] = runtime;
                if (loaded.Contains(id) && runtime?.Status is null or "unknown")
                    complete = false;
            }
            return new(statuses, complete);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            Disconnect(path);
            return new(statuses, false, "timeout");
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
            WebSocketException or HttpRequestException or SocketException or PlatformNotSupportedException or
            ArgumentException or JsonException)
        {
            Disconnect(path);
            return new(statuses, false, exception is InvalidDataException or JsonException ? "protocolError" : "socketUnavailable");
        }
    }

    internal static CodexRuntime? TryReadRuntime(JsonElement? result, string requestedId)
    {
        if (result is not { ValueKind: JsonValueKind.Object } response ||
            !response.TryGetProperty("thread", out var thread) ||
            !string.Equals(PropertyString(thread, "id"), requestedId, StringComparison.OrdinalIgnoreCase) ||
            !thread.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            return null;

        var type = PropertyString(status, "type") switch
        {
            "active" => "active",
            "idle" => "idle",
            "notLoaded" => "notLoaded",
            "systemError" => "systemError",
            _ => "unknown"
        };
        var flags = new List<string>(2);
        if (type == "active" && status.TryGetProperty("activeFlags", out var flagList) && flagList.ValueKind == JsonValueKind.Array)
        {
            foreach (var flag in flagList.EnumerateArray())
            {
                if (flag.ValueKind == JsonValueKind.String &&
                    flag.GetString() is ("waitingOnApproval" or "waitingOnUserInput") and { } name && !flags.Contains(name))
                    flags.Add(name);
            }
        }
        return new(type, [.. flags], BoundedString(thread, "name", 2048), BoundedString(thread, "cwd", 8192));
    }

    private static string? BoundedString(JsonElement element, string property, int limit) =>
        PropertyString(element, property) is { Length: > 0 } value && value.Length <= limit ? value : null;

    private static string? PropertyString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private void Disconnect(string path)
    {
        if (connections.Remove(path, out var connection))
            connection.Dispose();
    }

    public void Dispose()
    {
        foreach (var connection in connections.Values)
            connection.Dispose();
        connections.Clear();
    }

    private sealed class Connection(ClientWebSocket socket, HttpMessageInvoker transport) : IDisposable
    {
        private int requestId;
        private readonly byte[] buffer = new byte[16 * 1024];

        public static async Task<Connection> OpenAsync(string path, CancellationToken token)
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
                UseCookies = false,
                AllowAutoRedirect = false,
                ConnectCallback = (_, cancellationToken) => ConnectSocketAsync(path, cancellationToken)
            };
            var transport = new HttpMessageInvoker(handler);
            var socket = new ClientWebSocket();
            var connection = new Connection(socket, transport);
            try
            {
                await socket.ConnectAsync(LocalWebSocket, transport, token);
                var result = await connection.RequestAsync("initialize", new
                {
                    clientInfo = new { name = "homeops-codex-monitor", version = "1.0.0" }
                }, token);
                if (result is null)
                    throw new InvalidDataException();
                await connection.SendAsync(new { method = "initialized" }, token);
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static async ValueTask<Stream> ConnectSocketAsync(string path, CancellationToken token)
        {
            var handle = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await handle.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
                return new NetworkStream(handle, ownsSocket: true);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        public async Task<JsonElement?> RequestAsync(string method, object parameters, CancellationToken token)
        {
            var id = ++requestId;
            await SendAsync(new { id, method, @params = parameters }, token);

            // The daemon can send unsolicited notifications. No request from the daemon is answered.
            using var message = new MemoryStream();
            for (var received = 0; received < 128; received++)
            {
                message.SetLength(0);
                ValueWebSocketReceiveResult frame;
                do
                {
                    frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
                    if (frame.MessageType != WebSocketMessageType.Text || message.Length + frame.Count > MaxMessageBytes)
                        throw new InvalidDataException();
                    message.Write(buffer, 0, frame.Count);
                } while (!frame.EndOfMessage);

                using var document = JsonDocument.Parse(message.GetBuffer().AsMemory(0, (int)message.Length));
                var envelope = document.RootElement;
                if (envelope.ValueKind != JsonValueKind.Object || !envelope.TryGetProperty("id", out var responseId) ||
                    responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt32(out var responseNumber) ||
                    responseNumber != id || envelope.TryGetProperty("method", out _))
                    continue;
                return envelope.TryGetProperty("result", out var result) ? result.Clone() : null;
            }
            throw new InvalidDataException();
        }

        private ValueTask SendAsync(object message, CancellationToken token) =>
            socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message).AsMemory(), WebSocketMessageType.Text, true, token);

        public void Dispose()
        {
            socket.Dispose();
            transport.Dispose();
        }
    }
}

internal static class CodexLocalPath
{
    internal static bool IsDirectory(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            return false;
        try
        {
            var directory = new DirectoryInfo(Path.GetFullPath(path));
            if (OperatingSystem.IsWindows() && directory.Root.FullName.Length != 3)
                return false;
            for (DirectoryInfo? ancestor = directory; ancestor is not null; ancestor = ancestor.Parent)
            {
                if (!ancestor.Exists || (ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                    return false;
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
