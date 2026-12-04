using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ProjectInsightMCP.Web.Auth;

namespace ProjectInsightMCP.Web.Hosting;

/// <summary>
/// One log line per request to /mcp, so a client's behaviour can be read back from the logs: what it asked for (the
/// JSON-RPC methods, with the tool name or resource URI), how the request ended (status, a tool's error result), why
/// authentication refused it, which token it carried (a short fingerprint) and which client sent it (User-Agent, and
/// the client name an initialize gives). Never arguments, results or the token itself.
/// <para>It runs ahead of the origin guard, rate limits and authentication so the requests they turn away are logged
/// too, but it reads no body there: a slow body must not hold a request back from those checks. The body is described
/// by <see cref="DescribeAdmitted"/>, which runs after them, so a refused request is logged by its HTTP method.</para>
/// </summary>
public sealed class McpRequestLog(RequestDelegate next, ILogger<McpRequestLog> logger)
{
    /// <summary>The request's log line in the making; kept in HttpContext.Items under its type.</summary>
    public sealed class Record
    {
        /// <summary>What was asked: the HTTP method until <see cref="DescribeAdmitted"/> reads the body.</summary>
        public volatile string Call = "";
        /// <summary>Set by the tool-call filter once the tool has returned.</summary>
        public volatile bool ToolFinished;
        public volatile bool ToolError;
    }

    /// <summary>
    /// Middleware that runs after the origin guard, rate limits and authentication have admitted the request, and
    /// replaces the call's description with the one in its JSON-RPC body.
    /// </summary>
    public static RequestDelegate DescribeAdmitted(RequestDelegate next) => async context =>
    {
        if (context.Items[typeof(Record)] is Record record)
            record.Call = await DescribeAsync(context.Request);
        await next(context);
    };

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
        // It counts as going away only before a tool call's tool finished, or before any other answer started.
        var wentAway = false;
        try
        {
            using (context.RequestAborted.Register(() => wentAway = record.Call.StartsWith("tools/call", StringComparison.Ordinal)
                       ? !record.ToolFinished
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
            if (wentAway)
                ended += ", client went away first";
            var auth = context.Items[PiBearerHandler.Outcome] as string ?? "not checked";
            if (context.Items[PiBearerHandler.Remembered] is true)
                auth += ", remembered";
            logger.LogInformation("MCP {Call} -> {Ended} in {Ms} ms; auth {Auth}; token {Token}; client {Client}",
                record.Call, ended, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, auth,
                Fingerprint(context.Request), Clean(context.Request.Headers.UserAgent.ToString()) ?? "none");
        }
    }

    /// <summary>The first 8 hex digits of the token's SHA-256: tells tokens apart, says nothing about them.</summary>
    private static string Fingerprint(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) || header[7..].Trim() is not { Length: > 0 } token)
            return "none";
        return TokenHash.Of(token)[..8];
    }

    private static async Task<string> DescribeAsync(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method))
            return request.Method;
        if (request.ContentLength > MaxBody)
            return "(body over 64 KB)";

        // Buffered so the MCP endpoint reads the same body afterwards. No buffer limit: a body without a length that
        // runs past 64 KB is only described as such here, and the endpoint still reads all of it.
        request.EnableBuffering(MaxBody);
        try
        {
            var buffer = new byte[MaxBody + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await request.Body.ReadAsync(buffer.AsMemory(read), request.HttpContext.RequestAborted)) > 0)
                read += n;
            if (read > MaxBody)
                return "(body over 64 KB)";
            using var doc = JsonDocument.Parse(buffer.AsMemory(0, read));
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? "batch [" + string.Join(", ", doc.RootElement.EnumerateArray().Take(10).Select(Describe)) + "]"
                : Describe(doc.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or IOException or OperationCanceledException or BadHttpRequestException)
        {
            return "(unreadable body)";
        }
        finally
        {
            request.Body.Position = 0;
        }
    }

    private static string Describe(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return "(not a message)";
        if (!message.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String)
            return message.TryGetProperty("error", out _) ? "error response" : "response";

        var name = Clean(method.GetString()) ?? "?";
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
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? Clean(value.GetString())
            : null;

    /// <summary>Client-supplied text, cut short and limited to plain characters so it can't forge log lines.</summary>
    private static string? Clean(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var sb = new StringBuilder(Math.Min(text.Length, MaxText));
        foreach (var c in text.Take(MaxText))
            sb.Append(char.IsAsciiLetterOrDigit(c) || " ./:-_()@+;,=#".Contains(c) ? c : '?');
        if (text.Length > MaxText)
            sb.Append('…');
        return sb.ToString();
    }
}
