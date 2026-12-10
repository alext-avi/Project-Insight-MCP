using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using ProjectInsightMCP.Web.Auth;

namespace ProjectInsightMCP.Web.Hosting;

/// <summary>
/// One log line per request to /mcp, so a client's behaviour can be read back from the logs: what it asked for (the
/// JSON-RPC methods, with the tool name or resource URI), how the request ended (status, a tool's error result, a
/// JSON-RPC error, a client that hung up before its answer was sent), why authentication refused it, which token it
/// carried (a short fingerprint), whether the client says it can show MCP Apps, and which client sent it (User-Agent,
/// and the client name an initialize gives). Never arguments, results or the token itself.
/// <para>It runs ahead of the origin guard, rate limits and authentication so the requests they turn away are logged
/// too, but it reads no body there: a slow body must not hold a request back from those checks. The body is described
/// by <see cref="DescribeAdmitted"/>, which runs after them and only for a signed-in caller, so a refused request is
/// logged by its HTTP method. The answers are seen by <see cref="OutgoingFilter"/>, on the MCP server's way out.</para>
/// </summary>
public sealed class McpRequestLog(RequestDelegate next, ILogger<McpRequestLog> logger)
{
    /// <summary>The request's log line in the making; kept in HttpContext.Items under its type.</summary>
    public sealed class Record
    {
        /// <summary>What was asked: the HTTP method until <see cref="DescribeAdmitted"/> reads the body.</summary>
        public volatile string Call = "";
        /// <summary>JSON-RPC requests in the body, which each expect an answer.</summary>
        public volatile int Requests;
        /// <summary>Answers (results or errors) the MCP server has sent for this HTTP request.</summary>
        public int Answered;
        public volatile bool ToolError;
        public volatile string? RpcError;
        /// <summary>Whether the client says it can show MCP Apps (see <see cref="Apps"/>), once the body is read.</summary>
        public volatile string Apps = "not read";
    }

    private const int MaxBody = 64 * 1024;
    private const int MaxText = 120;

    public async Task InvokeAsync(HttpContext context)
    {
        if (!context.Request.Path.StartsWithSegments("/mcp"))
        {
            await next(context);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var record = new Record { Call = Clean(context.Request.Method) ?? "?" };
        context.Items[typeof(Record)] = record;
        string? threw = null;
        // A client may hang up as soon as it has its answer, before the endpoint has quite finished; that is normal.
        // It counts as going away only before every answer it asked for was sent. A request with nothing to answer
        // (a refusal, a notification) counts only before its response started.
        var wentAway = false;
        try
        {
            using (context.RequestAborted.Register(() => wentAway = record.Requests > 0
                       ? Volatile.Read(ref record.Answered) < record.Requests
                       : !context.Response.HasStarted))
                await next(context);
        }
        catch (Exception ex)
        {
            threw = ex.GetType().Name;
            throw;
        }
        finally
        {
            var ended = threw is not null ? "threw " + threw
                : context.Response.StatusCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (record.ToolError)
                ended += " (tool error)";
            if (record.RpcError is { } rpc)
                ended += " (rpc error " + rpc + ")";
            if (wentAway)
                ended += ", client went away first";
            var outcome = context.Items[PiBearerHandler.Outcome] as string;
            var auth = outcome ?? "not checked";
            if (context.Items[PiBearerHandler.Remembered] is true)
                auth += ", remembered";
            logger.LogInformation("MCP {Call} -> {Ended} in {Ms} ms; auth {Auth}; token {Token}; apps {Apps}; client {Client}",
                record.Call, ended, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, auth,
                Fingerprint(context.Request, outcome), record.Apps, Clean(context.Request.Headers.UserAgent.ToString()) ?? "none");
        }
    }

    /// <summary>
    /// Middleware for after the origin guard, rate limits, authentication and authorization: for a signed-in caller,
    /// replaces the call's description with the one in its JSON-RPC body.
    /// </summary>
    public static RequestDelegate DescribeAdmitted(RequestDelegate next) => async context =>
    {
        // Paths under /mcp with no endpoint aren't authorized or rate limited, so the sign-in itself is the check.
        if (context.Items[typeof(Record)] is Record record && context.Items[PiBearerHandler.Outcome] is "ok")
            (record.Call, record.Requests, record.Apps) = await DescribeAsync(context.Request);
        await next(context);
    };

    /// <summary>
    /// MCP outgoing-message filter: counts the answers sent for the current HTTP request, and notes a tool's error
    /// result or a JSON-RPC error. It sees every answer, including the ones the SDK makes from a tool's exception.
    /// </summary>
    public static readonly McpMessageFilter OutgoingFilter = next => async (context, ct) =>
    {
        await next(context, ct);
        if (context.Services?.GetService<IHttpContextAccessor>()?.HttpContext?.Items[typeof(Record)] is not Record record)
            return;
        switch (context.JsonRpcMessage)
        {
            case JsonRpcResponse response:
                if (response.Result is JsonObject result && result["isError"] is JsonValue isError
                    && isError.TryGetValue(out bool error) && error)
                    record.ToolError = true;
                Interlocked.Increment(ref record.Answered);
                break;
            case JsonRpcError rpcError:
                record.RpcError = rpcError.Error.Code.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Interlocked.Increment(ref record.Answered);
                break;
        }
    };

    /// <summary>
    /// The first 8 hex digits of the token's SHA-256: tells tokens apart, says nothing about them. Only for a header
    /// that was shaped like a token: a missing or malformed one may be anything, a password pasted by mistake included.
    /// </summary>
    private static string Fingerprint(HttpRequest request, string? outcome)
    {
        if (outcome is null or "missing" or "malformed")
            return "none";
        var header = request.Headers.Authorization.ToString();
        return header.Length > 7 && header[7..].Trim() is { Length: > 0 } token ? TokenHash.Of(token)[..8] : "none";
    }

    private static async Task<(string Call, int Requests, string Apps)> DescribeAsync(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method))
            return (request.Method, 0, "not read");
        if (request.ContentLength > MaxBody)
            return ("(body over 64 KB)", 0, "not read");

        // Buffered so the MCP endpoint reads the same body afterwards. No buffer limit: a body without a length that
        // runs past 64 KB is only described as such here, and the endpoint still reads all of it.
        request.EnableBuffering(MaxBody);
        var buffer = ArrayPool<byte>.Shared.Rent(MaxBody + 1);
        try
        {
            var read = 0;
            int n;
            while (read <= MaxBody && (n = await request.Body.ReadAsync(buffer.AsMemory(read, MaxBody + 1 - read), request.HttpContext.RequestAborted)) > 0)
                read += n;
            if (read > MaxBody)
                return ("(body over 64 KB)", 0, "not read");
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read));
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
                return (Describe(doc.RootElement), IsRequest(doc.RootElement) ? 1 : 0, Apps(doc.RootElement) ?? "not sent");
            var messages = doc.RootElement.EnumerateArray().ToList();
            return ("batch [" + string.Join(", ", messages.Take(10).Select(Describe)) + (messages.Count > 10 ? ", …" : "") + "]",
                messages.Count(IsRequest), messages.Select(Apps).FirstOrDefault(a => a is not null) ?? "not sent");
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException or BadHttpRequestException)
        {
            return ("(unreadable body)", 0, "not read");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            request.Body.Position = 0;
        }
    }

    /// <summary>
    /// Whether a message says its client can show MCP Apps: <c>yes</c> when its capabilities list the
    /// <c>io.modelcontextprotocol/ui</c> extension with the <c>text/html;profile=mcp-app</c> type, <c>no</c> when they
    /// don't, null when it sent no capabilities. The 2026-07-28 revision sends them with every request, in
    /// <c>_meta</c>; earlier ones send them once, in <c>initialize</c>. A host that won't show apps (a scheduled task,
    /// say) may say so here.
    /// </summary>
    private static string? Apps(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object || !message.TryGetProperty("params", out var p) || p.ValueKind != JsonValueKind.Object)
            return null;
        JsonElement caps = default;
        var sent = (p.TryGetProperty("_meta", out var meta) && meta.ValueKind == JsonValueKind.Object
                    && meta.TryGetProperty("io.modelcontextprotocol/clientCapabilities", out caps))
                   || (Text(message, "method") == "initialize" && p.TryGetProperty("capabilities", out caps));
        if (!sent || caps.ValueKind != JsonValueKind.Object)
            return null;
        if (!caps.TryGetProperty("extensions", out var extensions) || extensions.ValueKind != JsonValueKind.Object
            || !extensions.TryGetProperty("io.modelcontextprotocol/ui", out var ui))
            return "no";
        return ui.ValueKind == JsonValueKind.Object && ui.TryGetProperty("mimeTypes", out var types) && types.ValueKind == JsonValueKind.Array
               && types.EnumerateArray().Any(t => Str(t)?.Replace(" ", "", StringComparison.Ordinal)
                   .Equals("text/html;profile=mcp-app", StringComparison.OrdinalIgnoreCase) == true)
            ? "yes"
            : "ui extension without mcp-app html";
    }

    private static bool IsRequest(JsonElement message)
        => message.ValueKind == JsonValueKind.Object && message.TryGetProperty("method", out _) && message.TryGetProperty("id", out _);

    private static string Describe(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return "(not a message)";
        if (!message.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
            return message.TryGetProperty("error", out _) ? "error response" : "response";

        var name = Clean(Str(method)) ?? "?";
        message.TryGetProperty("params", out var p);
        return name switch
        {
            "tools/call" => name + " " + (Text(p, "name") ?? "?"),
            "resources/read" => name + " " + (Text(p, "uri") ?? "?"),
            "initialize" when p.ValueKind == JsonValueKind.Object && p.TryGetProperty("clientInfo", out var info)
                => $"{name} ({Text(info, "name") ?? "?"} {Text(info, "version") ?? "?"}, protocol {Text(p, "protocolVersion") ?? "?"})",
            _ => name
        };
    }

    private static string? Text(JsonElement parent, string property)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) ? Clean(Str(value)) : null;

    /// <summary>
    /// A JSON string's text, or null for anything else. An escape that isn't valid UTF-16 (a lone <c>\uD800</c>) parses
    /// but can't be read as a string; it must not cost the request its description.
    /// </summary>
    private static string? Str(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return value.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Client-supplied text, cut short and limited to plain characters so it can't forge a log line or, with no ';',
    /// the line's own "; auth …; token …" fields.
    /// </summary>
    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var sb = new StringBuilder(Math.Min(text.Length, MaxText));
        foreach (var c in text.Take(MaxText))
            sb.Append(char.IsAsciiLetterOrDigit(c) || " ./:-_()@+,=#".Contains(c) ? c : '?');
        if (text.Length > MaxText)
            sb.Append('…');
        return sb.ToString();
    }
}
