using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ProjectInsightMCP.Server;
using ProjectInsightMCP.Stdio;
using ProjectInsightMCP.Tests.TimeChanges;
using ProjectInsightMCP.TimeChanges;
using Xunit;

namespace ProjectInsightMCP.Tests;

/// <summary>The six time-change tools and the card over the wire, through the real SDK host wiring.</summary>
public sealed class TimeChangeToolsTests : IAsyncLifetime
{
    public static readonly string[] ToolNames =
    [
        "plan_time_changes", "commit_time_changes", "confirm_time_changes",
        "cancel_time_changes", "undo_time_changes", "get_time_changes"
    ];

    private static readonly string CardUri = TimeChangeTools.CardUri;
    private readonly FakeGateway _pi = TimeChangePlannerTests.Seeded();
    private readonly string _drafts = Path.Combine(Path.GetTempPath(), "pi-tools-" + Guid.NewGuid().ToString("N"));
    private readonly Web.CapturingLoggerProvider _logs = new();
    private IHost _host = null!;
    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProjectInsight:BaseUrl"] = "https://pi.test",
            ["ProjectInsight:ApiToken"] = "test-token",
            ["ProjectInsight:DraftsPath"] = _drafts
        });
        builder.Services.AddLogging(l => l.AddProvider(_logs));
        builder.Services.AddProjectInsightServices(builder.Configuration);
        builder.Services.AddSingleton<ITimeEntryGateway>(_pi);
        builder.Services.AddProjectInsightMcp().WithDrainingStreamServerTransport(
            () => clientToServer.Reader.AsStream(), () => serverToClient.Writer.AsStream());
        _host = builder.Build();
        await _host.StartAsync();
        _client = await McpClient.CreateAsync(new StreamClientTransport(
            clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance));
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
        if (Directory.Exists(_drafts)) Directory.Delete(_drafts, recursive: true);
    }

    private static Dictionary<string, object?> PlanArgs() => new()
    {
        ["intent"] = "Log Tuesday",
        ["changes"] = new object[]
        {
            new { action = "create", date = "2026-10-27", hours = 4, project = "Acme Portal", task = "Development", billable = true },
            new { action = "update", timeEntryId = "te-1", hours = 1.5 },
            new { action = "delete", timeEntryId = "te-4" }
        }
    };

    private static string DraftId(CallToolResult r) => r.StructuredContent!.Value.GetProperty("draft").GetProperty("id").GetString()!;

    private async Task<Dictionary<string, Tool>> ListTimeChangeTools()
        => (await _client.ListToolsAsync()).Where(t => ToolNames.Contains(t.Name)).ToDictionary(t => t.Name, t => t.ProtocolTool);

    private async Task<Dictionary<string, Tool>> ListTimeChangeAndReportTools()
        => (await _client.ListToolsAsync()).Where(t => ToolNames.Contains(t.Name) || t.Name == TimeChangeTools.ReportToolName)
            .ToDictionary(t => t.Name, t => t.ProtocolTool);

    [Fact]
    public async Task Six_tools_link_to_the_card_with_the_right_visibility_and_annotations()
    {
        var tools = await ListTimeChangeTools();
        Assert.Equal(ToolNames.Order(), tools.Keys.Order());

        string[] Visibility(string name) => tools[name].Meta!["ui"]!["visibility"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray();
        foreach (var tool in tools.Values)
        {
            Assert.Equal(CardUri, tool.Meta!["ui"]!["resourceUri"]!.GetValue<string>());
            Assert.NotNull(tool.OutputSchema);
        }
        Assert.Equal(["model"], Visibility("plan_time_changes"));
        Assert.Equal(["model"], Visibility("commit_time_changes"));
        Assert.Equal(["app"], Visibility("confirm_time_changes"));
        foreach (var name in new[] { "cancel_time_changes", "undo_time_changes", "get_time_changes" })
            Assert.Equal(["model", "app"], Visibility(name));
        Assert.True(tools["commit_time_changes"].Annotations!.DestructiveHint);
        Assert.True(tools["confirm_time_changes"].Annotations!.DestructiveHint);
        foreach (var name in new[] { "plan_time_changes", "cancel_time_changes", "undo_time_changes", "get_time_changes" })
            Assert.True(tools[name].Annotations!.ReadOnlyHint);
    }

    [Fact]
    public async Task Time_change_tools_match_snapshot()
    {
        var tools = await ListTimeChangeAndReportTools();
        // The card's URI carries a hash of the card, which changes with every card edit; the snapshot keeps a placeholder.
        var current = JsonNode.Parse(new JsonArray(ToolNames.Append(TimeChangeTools.ReportToolName).Select(n => JsonSerializer.SerializeToNode(tools[n], McpJsonUtilities.DefaultOptions)).ToArray())
            .ToJsonString().Replace(CardUri, "ui://project-insight/time-changes-{version}.html"))!.AsArray();
        var path = SnapshotPath();
        if (Environment.GetEnvironmentVariable("UPDATE_SNAPSHOTS") == "1")
            File.WriteAllText(path, current.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");

        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(File.ReadAllText(path)), current),
            "time-change tools changed. If intentional, regenerate with UPDATE_SNAPSHOTS=1.");
    }

    [Fact]
    public void Card_uri_changes_whenever_the_card_does()
    {
        // Claude kept showing the card it first fetched under the old fixed URI, so no card change reached it.
        var hash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(TimeChangeCard.Html)))[..12];
        Assert.Equal("ui://project-insight/time-changes-" + hash + ".html", CardUri);
    }

    [Fact]
    public async Task Card_resource_is_listed_and_readable_as_an_mcp_app()
    {
        var listed = Assert.Single(await _client.ListResourcesAsync(), r => r.ProtocolResource.Uri == CardUri);
        Assert.Equal("text/html;profile=mcp-app", listed.ProtocolResource.MimeType);
        Assert.Contains("PTO", listed.ProtocolResource.Description);

        var read = await _client.ReadResourceAsync(CardUri);
        var contents = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
        Assert.Equal("text/html;profile=mcp-app", contents.MimeType);
        Assert.Equal(TimeChangeCard.Html, contents.Text);
        Assert.Empty(contents.Meta!["ui"]!["csp"]!["connectDomains"]!.AsArray());
    }

    [Fact]
    public async Task Card_status_reports_are_app_only_and_logged_cleaned_without_touching_pi()
    {
        var tool = Assert.Single(await _client.ListToolsAsync(), t => t.Name == TimeChangeTools.ReportToolName).ProtocolTool;
        Assert.Equal(["app"], tool.Meta!["ui"]!["visibility"]!.AsArray().Select(v => v!.GetValue<string>()));
        // Linked to the card like the card's other tools, so a host that limits an app to its own tools allows it.
        Assert.Equal(CardUri, tool.Meta!["ui"]!["resourceUri"]!.GetValue<string>());
        Assert.True(tool.Annotations!.ReadOnlyHint);

        var writes = _pi.Writes.Count;
        var result = await _client.CallToolAsync(TimeChangeTools.ReportToolName, new Dictionary<string, object?>
        {
            ["stage"] = "shown", ["draftId"] = "d_abcdefghij", ["detail"] = "card x1, size 600x300 at 812ms\nCard forged"
        });
        Assert.NotEqual(true, result.IsError);
        await _client.CallToolAsync(TimeChangeTools.ReportToolName, new Dictionary<string, object?> { ["stage"] = "no-result" });

        Assert.Equal(writes, _pi.Writes.Count);
        Assert.Contains(_logs.Lines, l => l.StartsWith("ProjectInsightMCP.Card Information: Card shown d_abcdefghij: card x1, size 600x300 at 812ms?Card forged"));
        Assert.Contains(_logs.Lines, l => l.StartsWith("ProjectInsightMCP.Card Information: Card no-result (no draft): "));
        Assert.DoesNotContain(_logs.Lines, l => l.Contains('\n') && l.Contains("Card forged"));
    }

    [Theory]
    [InlineData("ui://project-insight/time-changes.html")]
    [InlineData("ui://project-insight/time-changes-0123456789ab.html")]
    public async Task An_earlier_cards_uri_still_reads_the_current_card(string earlier)
    {
        // A chat from before a deploy holds the URI it was given then; it gets today's card rather than an error.
        var read = await _client.ReadResourceAsync(earlier);
        var contents = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
        Assert.Equal(earlier, contents.Uri);
        Assert.Equal("text/html;profile=mcp-app", contents.MimeType);
        Assert.Equal(TimeChangeCard.Html, contents.Text);
        Assert.Empty(contents.Meta!["ui"]!["csp"]!["connectDomains"]!.AsArray());
        // Only the current URI is listed, so a host that lists resources fetches the card under its new URI.
        Assert.DoesNotContain(await _client.ListResourcesAsync(), r => r.ProtocolResource.Uri == earlier);
    }

    [Fact]
    public async Task Structured_content_matches_the_output_schema_for_every_outcome()
    {
        var tools = (await _client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool);
        var results = new List<(string Tool, CallToolResult Result)>();
        async Task<CallToolResult> Run(string tool, Dictionary<string, object?> args)
        {
            var result = await _client.CallToolAsync(tool, args);
            results.Add((tool, result));
            return result;
        }

        var draftId = DraftId(await Run("plan_time_changes", PlanArgs()));
        await Run("plan_time_changes", new()
        {
            ["intent"] = "x",
            ["changes"] = new object[] { new { action = "create", date = "2026-10-27", hours = 1, project = "Acme", task = "Development" } }
        });
        await Run("plan_time_changes", new() { ["intent"] = "", ["changes"] = new object[] { new { action = "delete", timeEntryId = "te-1" } } });
        await Run("get_time_changes", new() { ["id"] = draftId });
        await Run("confirm_time_changes", new() { ["draftId"] = draftId, ["confirmToken"] = "wrong" });
        await Run("commit_time_changes", new() { ["draftId"] = draftId });
        var undoId = DraftId(await Run("undo_time_changes", new() { ["receiptId"] = draftId }));
        await Run("cancel_time_changes", new() { ["draftId"] = undoId });

        var nullsWritten = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        foreach (var (tool, result) in results)
        {
            var schema = tools[tool].OutputSchema!.Value;
            var asSent = JsonSchemaCheck.Validate(schema, JsonNode.Parse(result.StructuredContent!.Value.GetRawText()));
            Assert.True(asSent.Count == 0, $"{tool}: {string.Join("; ", asSent)}");

            var view = result.StructuredContent.Value.Deserialize<TimeChangesView>(nullsWritten)!;
            var withNulls = JsonSchemaCheck.Validate(schema, JsonSerializer.SerializeToNode(view, nullsWritten));
            Assert.True(withNulls.Count == 0, $"{tool} (nulls written): {string.Join("; ", withNulls)}");
        }
        Assert.Equal([false, false, true, false, true, false, false, false], results.Select(r => r.Result.IsError == true));
    }

    [Fact]
    public async Task Confirm_token_reaches_the_card_in_meta_only()
    {
        var plan = await _client.CallToolAsync("plan_time_changes", PlanArgs());
        var token = plan.Meta!["confirmToken"]!.GetValue<string>();
        Assert.DoesNotContain(token, Assert.IsType<TextContentBlock>(Assert.Single(plan.Content)).Text);
        Assert.DoesNotContain(token, plan.StructuredContent!.Value.GetRawText());

        var get = await _client.CallToolAsync("get_time_changes", new Dictionary<string, object?> { ["id"] = DraftId(plan) });
        Assert.Null(get.Meta?["confirmToken"]);

        var confirm = await _client.CallToolAsync("confirm_time_changes",
            new Dictionary<string, object?> { ["draftId"] = DraftId(plan), ["confirmToken"] = token });
        Assert.Equal("committed", confirm.StructuredContent!.Value.GetProperty("draft").GetProperty("status").GetString());
        Assert.Equal(["create:te-100", "update:te-1", "delete:te-4"], _pi.Writes);
    }

    [Fact]
    public async Task Time_change_calls_share_the_one_at_a_time_gate()
    {
        _pi.Delay = TimeSpan.FromMilliseconds(100);

        await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            _client.CallToolAsync("get_time_changes", new Dictionary<string, object?> { ["id"] = "d_none" }).AsTask()));

        Assert.Equal(1, _pi.MaxConcurrent);
    }

    [Fact]
    public void Schema_check_rejects_mismatches()
    {
        var schema = JsonDocument.Parse("""
            {"type":"object","properties":{"a":{"type":"integer"},"b":{"type":["string","null"]}},"required":["a"]}
            """).RootElement;

        Assert.Empty(JsonSchemaCheck.Validate(schema, JsonNode.Parse("""{"a":1,"b":null}""")));
        Assert.NotEmpty(JsonSchemaCheck.Validate(schema, JsonNode.Parse("""{"b":"x"}""")));
        Assert.NotEmpty(JsonSchemaCheck.Validate(schema, JsonNode.Parse("""{"a":"1"}""")));
        Assert.NotEmpty(JsonSchemaCheck.Validate(schema, JsonNode.Parse("""{"a":1,"c":true}""")));
    }

    private static string SnapshotPath([CallerFilePath] string thisFile = "")
        => Path.Combine(Path.GetDirectoryName(thisFile)!, "Snapshots", "time-change-tools.json");
}

/// <summary>
/// With no Project Insight token, the time-change tools start sign-in exactly as the legacy tools do,
/// rather than pointing at the remote host's X-PI-Token header.
/// </summary>
public sealed class TimeChangeToolsSignInTests : IAsyncLifetime
{
    // PI refuses to start an activation, so no browser is opened; both kinds of tool report the same failure.
    private readonly StubHttpMessageHandler _activation = new(Enumerable.Range(0, 8)
        .Select(_ => McpServerTestHarness.Json(System.Net.HttpStatusCode.InternalServerError, "{}")));
    private readonly string _drafts = Path.Combine(Path.GetTempPath(), "pi-signin-" + Guid.NewGuid().ToString("N"));
    private IHost _host = null!;
    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        var clientToServer = new Pipe();
        var serverToClient = new Pipe();
        var builder = Host.CreateEmptyApplicationBuilder(settings: null);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProjectInsight:BaseUrl"] = "https://pi.test",
            ["ProjectInsight:DraftsPath"] = _drafts
        });
        builder.Services.AddLogging();
        builder.Services.AddProjectInsightServices(builder.Configuration);
        // No token, and never the developer's stored credentials.
        builder.Services.AddSingleton(new ProjectInsightMCP.Services.ApiTokenAccessor());
        builder.Services.AddSingleton(sp => new ProjectInsightMCP.Services.DeviceActivationService(
            new HttpClient(_activation), NullLogger<ProjectInsightMCP.Services.DeviceActivationService>.Instance,
            sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ProjectInsightMCP.Services.CredentialStorageService>()));
        builder.Services.AddProjectInsightMcp().WithDrainingStreamServerTransport(
            () => clientToServer.Reader.AsStream(), () => serverToClient.Writer.AsStream());
        _host = builder.Build();
        await _host.StartAsync();
        _client = await McpClient.CreateAsync(new StreamClientTransport(
            clientToServer.Writer.AsStream(), serverToClient.Reader.AsStream(), NullLoggerFactory.Instance));
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        await _host.StopAsync();
        _host.Dispose();
        if (Directory.Exists(_drafts)) Directory.Delete(_drafts, recursive: true);
    }

    private static string Text(CallToolResult r) => string.Join("\n", r.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task Without_a_token_time_change_tools_start_sign_in_like_the_legacy_tools()
    {
        var legacy = await _client.CallToolAsync("search_projects", new Dictionary<string, object?>());
        var timeChange = await _client.CallToolAsync("get_time_changes", new Dictionary<string, object?> { ["id"] = "d_none" });
        var plan = await _client.CallToolAsync("plan_time_changes", new Dictionary<string, object?>
        {
            ["intent"] = "Log Tuesday",
            ["changes"] = new object[] { new { action = "delete", timeEntryId = "te-1" } }
        });

        Assert.Contains("authentication", Text(legacy));
        Assert.Equal(Text(legacy), Text(timeChange));
        Assert.Equal(Text(legacy), Text(plan));
        Assert.True(timeChange.IsError);
        Assert.DoesNotContain("X-PI-Token", Text(timeChange));
        Assert.Equal(3, _activation.Requests.Count(r => r.Uri.AbsolutePath == "/device-activation/create-request"));
    }
}
