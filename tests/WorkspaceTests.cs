using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace FreeHandSharp.Tests;

public sealed class WorkspaceTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("freehand-test-").FullName;
    private readonly string? previous = Environment.GetEnvironmentVariable("FREEHANDSHARP_HOME");

    public WorkspaceTests() => Environment.SetEnvironmentVariable("FREEHANDSHARP_HOME", root);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("FREEHANDSHARP_HOME", previous);
        Directory.Delete(root, recursive: true);
    }

    [Fact]
    public void ImportResumeExportUndoAndIsolateByDirectory()
    {
        var original = Path.Combine(root, "transcript.json");
        const string json = """
            {"items":[{"role":"user","content":[{"type":"input_text","text":"你好<script>"}]},
            {"type":"function_call","name":"bash","arguments":"{}"},
            {"type":"function_call_output","output":"ok"},
            {"role":"assistant","content":[{"type":"output_text","text":"done"}]}]}
            """;
        File.WriteAllText(original, json);
        using var app = new Workspace(root);
        app.Import(root);
        string id = app.SessionId;
        app.NewSession();
        app.Resume(id[..10]);
        Assert.Equal(4, app.History.Count);
        Assert.Equal("done", app.History[^1].Text);
        string html = Path.Combine(root, "out.html");
        app.ExportHtml(html);
        Assert.Contains("&lt;script&gt;", File.ReadAllText(html));
        app.Undo();
        app.Resume(id);
        Assert.Empty(app.History);
        app.OpenDirectory(Path.Combine(root, "sessions"));
        Assert.Empty(app.Sessions());
        Assert.Throws<ArgumentException>(() => app.Resume(id));
        Assert.Equal(json, File.ReadAllText(original));
    }

    [Fact]
    public void KeyAndShellPermissionAreNotPersisted()
    {
        using var app = new Workspace(root);
        Assert.False(app.AllowShell);
        app.Configure("test", "https://example.invalid/v1", "fake-credential", true);
        Assert.DoesNotContain("fake-credential", File.ReadAllText(Path.Combine(root, "config.json")));
        using var reopened = new Workspace(root);
        Assert.False(reopened.AllowShell);
        Assert.Throws<ArgumentException>(() => app.Configure("test", "http://example.invalid", "", false));
    }

    [Fact]
    public void RejectOrphanedToolResults()
    {
        Assert.Throws<InvalidDataException>(() => Conversation.Parse(
            """{"items":[{"role":"tool","content":"orphan","tool_call_id":"bad"}]}"""));
    }

    [Fact]
    public void MeterSeparatesCachedInputAndDoesNotInventUnknownRates()
    {
        var known = new UsageMeter("gpt-6.1-sol");
        known.Add(new() { InputTokenCount = 100_000, CachedInputTokenCount = 50_000, OutputTokenCount = 2000 });
        Assert.Contains($"${0.125m:F5}", known.Report(1));
        var unknown = new UsageMeter(null);
        unknown.Add(new() { InputTokenCount = 100, OutputTokenCount = 10 });
        Assert.DoesNotContain("$", unknown.Report(1));
    }

    [Fact]
    public async Task ShellTimeoutAndCancellation()
    {
        using var runner = new ShellRunner(root);
        var command = runner.Name == "bash" ? "sleep 10" : "Start-Sleep 10";
        Assert.Contains("timeout", await runner.RunAsync(command, 1, false, default));
        using var cancel = new CancellationTokenSource(250);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(command, 30, false, cancel.Token));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task StreamThroughAgentFrameworkAndHonorToolPermission(bool enabled, bool requestTool)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var server = builder.Build();
        var requests = new List<JsonElement>();
        using var app = new Workspace(root);
        server.MapPost("/v1/chat/completions", async context =>
        {
            var request = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
            requests.Add(request);
            context.Response.ContentType = "text/event-stream";
            async Task Chunk(object delta, string? finish = null)
            {
                var data = JsonSerializer.Serialize(new { id = "chatcmpl-test", @object = "chat.completion.chunk", created = 1234567890, model = "test",
                    choices = new[] { new { index = 0, delta, finish_reason = finish } } });
                await context.Response.WriteAsync("data: " + data + "\n\n");
            }
            if (requestTool && requests.Count == 1)
            {
                var arguments = JsonSerializer.Serialize(new { command = "echo tool-success", description = "echo", timeout_s = 10, background = false });
                await Chunk(new { role = "assistant", tool_calls = new[] { new { index = 0, id = "call_1", type = "function", function = new { name = app.ShellName, arguments } } } });
                await Chunk(new { }, "tool_calls");
            }
            else
            {
                await Chunk(new { role = "assistant", content = "测试" });
                await Chunk(new { content = "成功" }, "stop");
            }
            await context.Response.WriteAsync("data: [DONE]\n\n");
        });
        await server.StartAsync();
        app.Configure("test", server.Urls.Single() + "/v1", "test-key", enabled);
        var chunks = new List<string>();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var turn = app.SendAsync("hello", chunk =>
        {
            chunks.Add(chunk);
            if (chunk.Contains("[exit 0"))
                File.WriteAllText(app.TranscriptPath, """{"items":[{"role":"user","content":"edited"}]}""");
        }, timeout.Token);
        if (requestTool && !enabled)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => turn);
            Assert.DoesNotContain(app.History, e => e.Role == "tool");
            Assert.Empty(chunks);
            return;
        }
        await turn;
        Assert.Equal("测试成功", app.LastReply);
        Assert.Contains("测试成功", string.Concat(chunks));
        Assert.Equal(enabled ? 2 : 1, requests.Count);
        Assert.Equal(enabled, requests[0].TryGetProperty("tools", out _));
        app.Resume(app.SessionId);
        if (enabled)
        {
            var messages = requests[1].GetProperty("messages");
            Assert.Contains("edited", messages.ToString());
            Assert.Equal("tool", messages[messages.GetArrayLength() - 1].GetProperty("role").GetString());
            Assert.Contains("tool-success", Assert.Single(app.History, e => e.Role == "tool").Content);
        }
        else Assert.DoesNotContain(app.History, e => e.Role == "tool");
    }
}
