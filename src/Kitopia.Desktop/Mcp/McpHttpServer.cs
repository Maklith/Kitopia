using System;
using System.Buffers;
using System.Collections.Specialized;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Glyph11;
using Glyph11.Parser;
using Glyph11.Parser.UltraHardened;
using Glyph11.Protocol;
using Glyph11.Validation;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Kitopia.Desktop.Features.Mcp;

namespace Kitopia.Desktop.Mcp;

internal sealed class McpHttpServer : IAsyncDisposable
{
    private const int MaxConnections = 8;
    private const int MaxBodyBytes = 256 * 1024;
    private static readonly ParserLimits Limits = ParserLimits.Default with { MaxTotalHeaderBytes = 32 * 1024 };
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _workers;
    private readonly byte[] _tokenHash;
    private readonly McpServerPrimitiveCollection<McpServerTool> _tools = new();

    internal IPEndPoint EndPoint { get; }

    public McpHttpServer(ScenarioTools tools, int port, string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        _tokenHash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        foreach (var method in typeof(ScenarioTools).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            if (method.IsDefined(typeof(McpServerToolAttribute)))
                _tools.Add(McpServerTool.Create(method, tools));

        _listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
        _listener.Start(MaxConnections);
        EndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _workers = Task.WhenAll(Enumerable.Range(0, MaxConnections).Select(_ => ServeAsync(_stopping.Token)));
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _workers.ConfigureAwait(false);
        _stopping.Dispose();
    }

    private async Task ServeAsync(CancellationToken stopping)
    {
        while (!stopping.IsCancellationRequested)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(stopping).ConfigureAwait(false);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                var stream = client.GetStream();
                JsonRpcMessage message;
                try
                {
                    message = await ReadRequestAsync(stream, request);
                }
                catch (Exception ex) when (ex is HttpParseException or JsonException)
                {
                    await ReplyAsync(stream, ex is HttpParseException parse ? parse.StatusCode : 400, stopping);
                    // Closing with unread upload data can reset the socket before the client sees the error.
                    client.Client.Shutdown(SocketShutdown.Send);
                    request.CancelAfter(TimeSpan.FromSeconds(1));
                    var discard = new byte[4096];
                    var remaining = MaxBodyBytes + discard.Length;
                    while (remaining > 0)
                    {
                        var count = await stream.ReadAsync(discard, request.Token);
                        if (count == 0) break;
                        remaining -= count;
                    }
                    continue;
                }

                request.CancelAfter(Timeout.InfiniteTimeSpan);
                await DispatchAsync(stream, message, request);
            }
            catch (Exception) when (stopping.IsCancellationRequested) { return; }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
            catch (Exception ex)
            {
                // Do not include request data, headers or tool arguments in logs.
                Serilog.Log.Warning("MCP request failed: {ErrorType}", ex.GetType().Name);
            }
        }
    }

    private async Task<JsonRpcMessage> ReadRequestAsync(NetworkStream stream, CancellationTokenSource request)
    {
        var input = PipeReader.Create(stream, new StreamPipeReaderOptions(leaveOpen: true));
        try
        {
            request.CancelAfter(TimeSpan.FromSeconds(10));
            using var header = new BinaryRequest();
            while (true)
            {
                var read = await input.ReadAsync(request.Token);
                var buffer = read.Buffer;
                if (UltraHardenedParser.TryParseRequestHeader(ref buffer, header, in Limits, out var consumed))
                {
                    var expectContinue = ValidateHeaders(header);
                    var framing = BodyFramingDetector.DetectBodyFraming(header);
                    if (framing.ContentLength > MaxBodyBytes) throw new HttpParseException("Body too large", 413);
                    input.AdvanceTo(buffer.GetPosition(consumed));
                    request.CancelAfter(TimeSpan.FromSeconds(30));
                    if (expectContinue) await stream.WriteAsync("HTTP/1.1 100 Continue\r\n\r\n"u8.ToArray(), request.Token);
                    if (framing.Framing == BodyFraming.Chunked)
                        return await ReadChunkedAsync(input, request.Token);
                    if (framing.ContentLength == 0) throw new HttpParseException("Missing body");
                    var body = await input.ReadAtLeastAsync((int)framing.ContentLength, request.Token);
                    if (body.Buffer.Length < framing.ContentLength) throw new HttpParseException("Incomplete body");
                    return ParseMessage(body.Buffer.Slice(0, framing.ContentLength));
                }
                if (read.IsCompleted) throw new HttpParseException("Incomplete headers");
                input.AdvanceTo(buffer.Start, buffer.End);
            }
        }
        finally
        {
            await input.CompleteAsync();
        }
    }

    private bool ValidateHeaders(BinaryRequest request)
    {
        var headers = new NameValueCollection(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < request.Headers.Count; i++)
        {
            var (name, value) = request.Headers[i];
            headers.Add(Encoding.ASCII.GetString(name.Span), Encoding.Latin1.GetString(value.Span));
        }

        var host = headers["Host"];
        var suffix = EndPoint.Port == 80 && host?.Contains(':') == false ? "" : $":{EndPoint.Port}";
        if ((host != $"127.0.0.1{suffix}" && !string.Equals(host, $"localhost{suffix}", StringComparison.OrdinalIgnoreCase)) ||
            (headers["Origin"] is { } origin && !string.Equals(origin, $"http://{host}", StringComparison.OrdinalIgnoreCase)))
            throw new HttpParseException("Forbidden", 403);
        if (headers.GetValues("Authorization") is not [string authorization] ||
            !authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !CryptographicOperations.FixedTimeEquals(_tokenHash, SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..]))))
            throw new HttpParseException("Unauthorized", 401);

        if (!request.Path.Span.SequenceEqual("/mcp"u8)) throw new HttpParseException("Not found", 404);
        if (!request.Method.Span.SequenceEqual("POST"u8)) throw new HttpParseException("Method not allowed", 405);
        if (headers["MCP-Protocol-Version"] is not (null or "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25"))
            throw new HttpParseException("Unsupported protocol version");
        var accept = (headers["Accept"] ?? "").Split(',').Select(value =>
            MediaTypeWithQualityHeaderValue.TryParse(value, out var type) ? type.MediaType : null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!accept.Contains("application/json") || !accept.Contains("text/event-stream"))
            throw new HttpParseException("Not acceptable", 406);
        if (!MediaTypeHeaderValue.TryParse(headers["Content-Type"], out var contentType) ||
            !string.Equals(contentType.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new HttpParseException("Unsupported media type", 415);
        return string.Equals(headers["Expect"], "100-continue", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<JsonRpcMessage> ReadChunkedAsync(PipeReader input, CancellationToken token)
    {
        var decoder = new ChunkedBodyStream(Limits);
        var body = new ArrayBufferWriter<byte>();
        while (true)
        {
            var read = await input.ReadAsync(token);
            var buffer = read.Buffer;
            while (true)
            {
                var result = decoder.TryReadChunk(buffer, out var consumed, out var data);
                if (result == ChunkResult.Completed) return ParseMessage(new ReadOnlySequence<byte>(body.WrittenMemory));
                if (result == ChunkResult.NeedMoreData) break;
                if (data.Length > MaxBodyBytes - body.WrittenCount) throw new HttpParseException("Body too large", 413);
                foreach (var segment in data) body.Write(segment.Span);
                buffer = buffer.Slice(consumed);
            }
            if (read.IsCompleted) throw new HttpParseException("Incomplete chunks");
            input.AdvanceTo(buffer.Start, buffer.End);
        }
    }

    private static JsonRpcMessage ParseMessage(ReadOnlySequence<byte> body)
    {
        var reader = new Utf8JsonReader(body);
        var message = JsonSerializer.Deserialize<JsonRpcMessage>(ref reader, McpJsonUtilities.DefaultOptions);
        if (message is null || reader.Read()) throw new JsonException();
        return message;
    }

    private static ValueTask ReplyAsync(NetworkStream stream, int status, CancellationToken token)
    {
        var headers = status switch
        {
            200 => "Content-Type: text/event-stream\r\nCache-Control: no-cache\r\n",
            401 => "WWW-Authenticate: Bearer\r\n",
            405 => "Allow: POST\r\n",
            _ => ""
        };
        if (status != 200) headers += "Content-Length: 0\r\n";
        return stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {(HttpStatusCode)status}\r\n{headers}Connection: close\r\n\r\n"), token);
    }

    private async Task DispatchAsync(NetworkStream stream, JsonRpcMessage message, CancellationTokenSource request)
    {
        // One stateless POST per connection. EOF delimits the SSE response and a peer disconnect cancels pending approvals.
        await using var transport = new StreamableHttpServerTransport { Stateless = true };
        await using var server = McpServer.Create(transport, new McpServerOptions { ToolCollection = _tools, ScopeRequests = false });
        var running = server.RunAsync(request.Token);
        var disconnected = stream.ReadAsync(new byte[1], request.Token).AsTask();
        try
        {
            if (message is JsonRpcRequest { Id.Id: not null }) await ReplyAsync(stream, 200, request.Token);
            var post = transport.HandlePostRequestAsync(message, stream, request.Token);
            if (await Task.WhenAny(post, disconnected, running) != post) await request.CancelAsync();
            if (!await post) await ReplyAsync(stream, 202, request.Token);
        }
        finally
        {
            await request.CancelAsync();
            // The outstanding disconnect read is normally cancelled when a POST completes.
            await Task.WhenAll(running, disconnected).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
