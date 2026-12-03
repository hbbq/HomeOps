using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;

namespace HomeOps.Api.Operations;

internal sealed class BqMcpReadiness
{
    private const int MaxRequestBytes = 4096;
    private const int MaxResponseBytes = 32 * 1024;
    private const string JsonType = "application/json";
    private const string EventStreamType = "text/event-stream";
    private static readonly JsonDocumentOptions JsonOptions = new() { AllowDuplicateProperties = false };

    private readonly string body;
    private readonly long id;

    private BqMcpReadiness(string body, long id)
    {
        this.body = body;
        this.id = id;
    }

    internal static BqMcpReadiness? FromRegistration(JsonElement service)
    {
        if (!service.TryGetProperty("readyJsonRpc", out var rpc) || rpc.ValueKind != JsonValueKind.True ||
            !service.TryGetProperty("readyBody", out var configuredBody) || configuredBody.ValueKind != JsonValueKind.String ||
            service.TryGetProperty("readyHeaders", out var headers) && !SupportsHeaders(headers))
        {
            return null;
        }

        var body = configuredBody.GetString()!;
        if (Encoding.UTF8.GetByteCount(body) > MaxRequestBytes) return null;

        try
        {
            using var document = JsonDocument.Parse(body, JsonOptions);
            var root = document.RootElement;
            if (OperationsJson.RequiredText(root, "jsonrpc", 3) != "2.0" ||
                OperationsJson.RequiredText(root, "method", 10) != "initialize" ||
                !OperationsJson.Required(root, "id", JsonValueKind.Number).TryGetInt64(out var id))
            {
                return null;
            }

            var parameters = OperationsJson.Required(root, "params", JsonValueKind.Object);
            OperationsJson.RequiredText(parameters, "protocolVersion", 64);
            OperationsJson.Required(parameters, "capabilities", JsonValueKind.Object);
            ValidateImplementation(OperationsJson.Required(parameters, "clientInfo", JsonValueKind.Object));
            return new BqMcpReadiness(body, id);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException)
        {
            return null;
        }
    }

    internal void SetRequest(HttpRequestMessage request)
    {
        request.Headers.Accept.ParseAdd(JsonType);
        request.Headers.Accept.ParseAdd(EventStreamType);
        request.Content = new StringContent(body, Encoding.UTF8, JsonType);
    }

    internal async Task<bool> CheckResponseAsync(HttpContent content, CancellationToken cancellationToken)
    {
        var mediaType = content.Headers.ContentType?.MediaType;
        if (string.Equals(mediaType, JsonType, StringComparison.OrdinalIgnoreCase))
        {
            await content.LoadIntoBufferAsync(MaxResponseBytes, cancellationToken);
            using var document = JsonDocument.Parse(await content.ReadAsByteArrayAsync(cancellationToken), JsonOptions);
            return CheckMessage(document.RootElement) == true;
        }

        if (!string.Equals(mediaType, EventStreamType, StringComparison.OrdinalIgnoreCase)) return false;

        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var bounded = new BoundedReadStream(stream);
        await foreach (var item in SseParser.Create(bounded).EnumerateAsync(cancellationToken))
        {
            if (string.IsNullOrEmpty(item.Data)) continue;

            using var document = JsonDocument.Parse(item.Data, JsonOptions);
            if (CheckMessage(document.RootElement) is { } ready) return ready;
        }
        return false;
    }

    private bool? CheckMessage(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("id", out var responseId) ||
            responseId.ValueKind != JsonValueKind.Number || !responseId.TryGetInt64(out var parsedId) || parsedId != id)
        {
            return null;
        }

        if (OperationsJson.RequiredText(message, "jsonrpc", 3) != "2.0" || message.TryGetProperty("error", out _))
        {
            return false;
        }

        var result = OperationsJson.Required(message, "result", JsonValueKind.Object);
        OperationsJson.RequiredText(result, "protocolVersion", 64);
        OperationsJson.Required(result, "capabilities", JsonValueKind.Object);
        ValidateImplementation(OperationsJson.Required(result, "serverInfo", JsonValueKind.Object));
        return true;
    }

    private static void ValidateImplementation(JsonElement implementation)
    {
        OperationsJson.RequiredText(implementation, "name", 256);
        OperationsJson.RequiredText(implementation, "version", 256);
    }

    private static bool SupportsHeaders(JsonElement headers)
    {
        if (headers.ValueKind == JsonValueKind.Null) return true;
        if (headers.ValueKind != JsonValueKind.Object) return false;

        var sawAccept = false;
        foreach (var header in headers.EnumerateObject())
        {
            if (sawAccept || !header.Name.Equals("Accept", StringComparison.OrdinalIgnoreCase) ||
                header.Value.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var types = header.Value.GetString()!.Split(',', StringSplitOptions.TrimEntries);
            if (types.Length != 2 || !types.Contains(JsonType, StringComparer.OrdinalIgnoreCase) ||
                !types.Contains(EventStreamType, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
            sawAccept = true;
        }
        return true;
    }

    // The SSE parser can stop as soon as the initialize response arrives, even if the server keeps the stream open.
    private sealed class BoundedReadStream(Stream source) : Stream
    {
        private int remaining = MaxResponseBytes;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var count = await source.ReadAsync(buffer[..Math.Min(buffer.Length, remaining + 1)], cancellationToken);
            remaining -= count;
            if (remaining < 0) throw new InvalidDataException("MCP readiness response exceeds the size limit.");
            return count;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
