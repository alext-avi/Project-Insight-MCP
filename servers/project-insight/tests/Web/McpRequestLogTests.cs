using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Client;
using ModelContextProtocol.Server;
using ProjectInsightMCP.Server;
using ProjectInsightMCP.Web;
using Xunit;

namespace ProjectInsightMCP.Tests.Web;

public class McpRequestLogTests
{
    private const string Category = "ProjectInsightMCP.Web.Hosting.McpRequestLog";

    private static (WebFactory, CapturingLoggerProvider) Host()
    {
        var logs = new CapturingLoggerProvider();
        return (new WebFactory { ExtraServices = s => s.AddSingleton<ILoggerProvider>(logs) }, logs);
    }

    // The line is written once the response is sent, so a test can get its answer a moment before the line exists.
    private static async Task<List<string>> LinesAsync(CapturingLoggerProvider logs, int expected, params string[] mentioning)
    {
        for (var i = 0; ; i++)
        {
            var lines = logs.Lines.Where(l => l.StartsWith(Category + " Information: MCP ")).ToList();
            var relevant = mentioning.Length == 0 ? lines : lines.Where(l => mentioning.Any(m => l.Contains("MCP " + m))).ToList();
            if (relevant.Count >= expected || i == 500) // up to 10 s: a loaded CI runner is slow
                return lines;
            await Task.Delay(20);
        }
    }

    private static HttpRequestMessage Post(string body, string? token, string? userAgent = null, string? protocol = null, string path = "/mcp")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (protocol is not null)
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocol);
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null)
            request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        if (userAgent is not null)
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
        return request;
    }

    [Fact]
    public async Task Each_mcp_request_logs_what_was_called_how_it_ended_and_who_sent_it_without_arguments_or_token()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        await using (var mcp = await factory.ConnectAsync(PiStub.TokenA))
        {
            await mcp.CallToolAsync("get_project", new Dictionary<string, object?> { ["projectId"] = "proj-arg-5521" });
            await mcp.ReadResourceAsync(TimeChangeTools.CardUri);
        }

        var lines = await LinesAsync(logs, 2, "tools/call", "resources/read");
        var fingerprint = TokenHash.Of(PiStub.TokenA)[..8];
        Assert.True(lines.Any(l => l.Contains("MCP tools/call get_project -> 200 in ") && l.Contains($"; auth ok") && l.Contains($"; token {fingerprint}; apps ")),
            string.Join("\n", lines));
        Assert.Contains(lines, l => l.Contains("MCP resources/read " + TimeChangeTools.CardUri + " -> 200"));
        Assert.DoesNotContain(logs.Lines, l => l.Contains("proj-arg-5521") || l.Contains(PiStub.TokenA));
        // The SDK's client sends its capabilities, without the MCP Apps extension, with every request.
        Assert.All(lines, l => Assert.Contains("; apps no; client ", l));
    }

    [Fact]
    public async Task A_tool_that_returns_an_error_result_is_marked()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        await using (var mcp = await factory.ConnectAsync(PiStub.TokenA))
        {
            var result = await mcp.CallToolAsync("get_project", new Dictionary<string, object?> { ["projectId"] = "boom" });
            Assert.True(result.IsError);
        }

        var lines = await LinesAsync(logs, 1, "tools/call");
        Assert.True(lines.Any(l => l.Contains("MCP tools/call get_project -> 200 (tool error)")), string.Join("\n", lines));
    }

    [Fact]
    public async Task A_client_that_hangs_up_before_its_tool_finishes_is_marked_and_one_that_waits_is_not()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        await using (var mcp = await factory.ConnectAsync(PiStub.TokenA))
        {
            await mcp.CallToolAsync("get_project", new Dictionary<string, object?> { ["projectId"] = "p1" });
            factory.Pi.ToolCallDelay = TimeSpan.FromSeconds(2);
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                mcp.CallToolAsync("get_project", new Dictionary<string, object?> { ["projectId"] = "p2" }, cancellationToken: cts.Token).AsTask());
        }

        var lines = await LinesAsync(logs, 2, "tools/call");
        var calls = lines.Where(l => l.Contains("MCP tools/call get_project")).ToList();
        Assert.True(calls.Count == 2, string.Join("\n", lines));
        Assert.Single(calls, l => l.Contains("client went away first"));
    }

    [Fact]
    public async Task A_tool_that_throws_and_a_failed_resource_read_are_marked_as_errors()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        var client = factory.Client();

        // The SDK turns a tool's exception into an error result outside the call-tool filters.
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_time_changes","arguments":{}}}""", PiStub.TokenA));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":2,"method":"resources/read","params":{"uri":"ui://nope/x"}}""", PiStub.TokenA));

        var lines = await LinesAsync(logs, 2, "tools/call", "resources/read");
        Assert.True(lines.Any(l => l.Contains("MCP tools/call get_time_changes -> 200 (tool error)")), string.Join("\n", lines));
        Assert.True(lines.Any(l => l.Contains("MCP resources/read ui://nope/x -> 200 (rpc error ")), string.Join("\n", lines));
    }

    [Theory]
    [InlineData("2025-06-18", "tools/call")]
    [InlineData("2025-11-25", "tools/call")]
    [InlineData("2025-06-18", "resources/read")]
    [InlineData("2025-11-25", "resources/read")]
    public async Task On_a_protocol_that_sends_headers_first_a_hang_up_before_the_answer_is_still_marked(string protocol, string method)
    {
        // These versions flush the response headers before the request is handled, so "the response started" says
        // nothing about whether the answer was sent.
        var logs = new CapturingLoggerProvider();
        var slow = false;
        using var factory = new WebFactory
        {
            ExtraServices = s =>
            {
                s.AddSingleton<ILoggerProvider>(logs);
                s.Configure<McpServerOptions>(o => o.Filters.Request.ReadResourceFilters.Add(next => async (context, ct) =>
                {
                    if (slow)
                        await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
                    return await next(context, ct);
                }));
            }
        };
        var client = factory.Client();
        var call = method == "tools/call"
            ? """{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_project","arguments":{"projectId":"p1"}}}"""
            : $$$"""{"jsonrpc":"2.0","id":1,"method":"resources/read","params":{"uri":"{{{TimeChangeTools.CardUri}}}"}}""";

        var answered = await client.SendAsync(Post(call, PiStub.TokenA, protocol: protocol));
        await answered.Content.ReadAsStringAsync();
        factory.Pi.ToolCallDelay = TimeSpan.FromSeconds(2);
        slow = true;
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            using var response = await client.SendAsync(Post(call, PiStub.TokenA, protocol: protocol), HttpCompletionOption.ResponseHeadersRead, cts.Token);
            await response.Content.ReadAsStringAsync(cts.Token);
        });

        var lines = await LinesAsync(logs, 2, method);
        var calls = lines.Where(l => l.Contains("MCP " + method)).ToList();
        Assert.True(calls.Count == 2, string.Join("\n", lines));
        Assert.Single(calls, l => l.Contains("client went away first"));
    }

    [Fact]
    public async Task An_unauthenticated_body_under_an_unmapped_mcp_path_is_never_read()
    {
        // No endpoint there means no authorization or rate limit: the sign-in itself is what gates the body read.
        var (factory, logs) = Host();
        using var _ = factory;
        var stalled = new TaskCompletionSource();
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp/nope") { Content = new StreamContent(new StallingStream(stalled.Task)) };
        request.Content.Headers.ContentType = new("application/json");
        request.Content.Headers.ContentLength = 1000;

        var response = await factory.Client().SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        stalled.TrySetResult();

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains(await LinesAsync(logs, 1, "POST"), l => l.Contains("MCP POST -> 404") && l.Contains("; auth missing; token none; "));
    }

    [Fact]
    public async Task Refusals_say_why_and_a_remembered_rejection_says_so_without_reading_the_body()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        var client = factory.Client();
        const string list = """{"jsonrpc":"2.0","id":1,"method":"tools/list"}""";

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Post(list, token: null))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Post(list, PiStub.RejectedToken))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(Post(list, PiStub.RejectedToken))).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.SendAsync(Post(list, PiStub.BrokenToken))).StatusCode);

        var lines = await LinesAsync(logs, 4, "POST");
        var rejected = TokenHash.Of(PiStub.RejectedToken)[..8];
        Assert.Contains(lines, l => l.Contains("MCP POST -> 401") && l.Contains("; auth missing; token none; "));
        Assert.Contains(lines, l => l.Contains("MCP POST -> 401") && l.Contains($"; auth rejected; token {rejected}; "));
        Assert.Contains(lines, l => l.Contains("MCP POST -> 401") && l.Contains($"; auth rejected, remembered; token {rejected}; "));
        Assert.Contains(lines, l => l.Contains("MCP POST -> 503") && l.Contains("; auth unavailable; "));
    }

    [Fact]
    public async Task A_refused_request_is_answered_without_waiting_for_its_body()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        var stalled = new TaskCompletionSource();
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StreamContent(new StallingStream(stalled.Task)) };
        request.Content.Headers.ContentType = new("application/json");
        request.Content.Headers.ContentLength = 1000;

        var response = await factory.Client().SendAsync(request).WaitAsync(TimeSpan.FromSeconds(10));
        stalled.TrySetResult();

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(await LinesAsync(logs, 1, "POST"), l => l.Contains("MCP POST -> 401") && l.Contains("; auth missing"));
    }

    /// <summary>A body that sends its first bytes, then nothing until released.</summary>
    private sealed class StallingStream(Task release) : Stream
    {
        private bool _sent;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (!_sent)
            {
                _sent = true;
                buffer.Span[0] = (byte)'{';
                return 1;
            }
            await release.WaitAsync(ct);
            return 0;
        }
    }

    [Fact]
    public async Task Each_line_says_whether_the_client_can_show_mcp_apps()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        var client = factory.Client();
        const string ui = "\"extensions\":{\"io.modelcontextprotocol/ui\":{\"mimeTypes\":[\"text/html;profile=mcp-app\"]}}";

        // 2026-07-28 sends the client's capabilities with each request, in _meta.
        await client.SendAsync(Post("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"ping\",\"params\":{\"_meta\":{\"io.modelcontextprotocol/clientCapabilities\":{" + ui + "}}}}", PiStub.TokenA));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":2,"method":"ping","params":{"_meta":{"io.modelcontextprotocol/clientCapabilities":{"extensions":{}}}}}""", PiStub.TokenA));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":3,"method":"ping","params":{"_meta":{"io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/ui":{"mimeTypes":["text/plain"]}}}}}}""", PiStub.TokenA));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":4,"method":"ping"}""", PiStub.TokenA));
        // Earlier revisions send them once, in initialize.
        await client.SendAsync(Post("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"initialize\",\"params\":{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{" + ui + "},\"clientInfo\":{\"name\":\"claude-ai\",\"version\":\"0.1.0\"}}}", PiStub.TokenA));
        // A request not signed in isn't read.
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":6,"method":"ping"}""", token: null));
        // An escape that isn't valid UTF-16 doesn't cost the request its description.
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":7,"method":"tools/call","params":{"name":"get_project","_meta":{"io.modelcontextprotocol/clientCapabilities":{"extensions":{"io.modelcontextprotocol/ui":{"mimeTypes":["\uD800"]}}}}}}""", PiStub.TokenA));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"\uD800"}}""", PiStub.TokenA));

        var lines = await LinesAsync(logs, 8, "ping", "initialize", "POST", "tools/call");
        Assert.True(lines.Count(l => l.Contains("MCP ping -> ") && l.Contains("; apps yes; client ")) == 1, string.Join("\n", lines));
        Assert.Single(lines, l => l.Contains("MCP ping -> ") && l.Contains("; apps no; client "));
        Assert.Single(lines, l => l.Contains("MCP ping -> ") && l.Contains("; apps ui extension without mcp-app html; client "));
        Assert.Single(lines, l => l.Contains("MCP ping -> ") && l.Contains("; apps not sent; client "));
        Assert.Single(lines, l => l.Contains("MCP initialize (claude-ai 0.1.0") && l.Contains("; apps yes; client "));
        Assert.Single(lines, l => l.Contains("MCP POST -> 401") && l.Contains("; apps not read; client "));
        Assert.Single(lines, l => l.Contains("MCP tools/call get_project -> ") && l.Contains("; apps ui extension without mcp-app html; client "));
        Assert.Single(lines, l => l.Contains("MCP tools/call ? -> ") && l.Contains("; apps not sent; client "));
    }

    [Fact]
    public async Task Client_supplied_text_cannot_forge_log_lines_and_initialize_names_the_client()
    {
        var (factory, logs) = Host();
        using var _ = factory;
        var client = factory.Client();

        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"x\nMCP forged -> 200","arguments":{}}}""",
            PiStub.TokenA, userAgent: "Claude-User (test)"));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":2,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"claude-ai","version":"0.1.0"}}}""",
            PiStub.TokenA));
        await client.SendAsync(Post("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"y; auth ok; token deadbeef","arguments":{}}}""",
            PiStub.TokenA));
        await client.SendAsync(Post("not json", PiStub.TokenA));
        await client.GetAsync("/mcp");

        var lines = await LinesAsync(logs, 5, "tools/call", "initialize", "(unreadable", "GET");
        Assert.Contains(lines, l => l.Contains("MCP tools/call x?MCP forged -? 200 -> ") && l.EndsWith("client Claude-User (test) "));
        Assert.DoesNotContain(lines, l => l.Contains("\nMCP forged"));
        Assert.Contains(lines, l => l.Contains("MCP initialize (claude-ai 0.1.0, protocol 2025-06-18) -> "));
        Assert.Contains(lines, l => l.Contains("MCP tools/call y? auth ok? token deadbeef -> "));
        Assert.Contains(lines, l => l.Contains("MCP (unreadable body) -> "));
        Assert.Contains(lines, l => l.Contains("MCP GET -> "));
    }
}
