using System.ClientModel;
using System.Text;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using OpenAI;
using OpenAI.Chat;
using OpenAI.Responses;

namespace FreeHandSharp;

internal sealed partial class Workspace
{
    private string Instructions()
    {
        var tool = AllowShell ? $"Your only tool is {ShellName}. Commands run with the current user's permissions, without a sandbox."
            : "Shell access is off. You cannot run commands or inspect local files. Do not claim to have done so.";
        var prompt = new StringBuilder($"""
            You are a coding agent in a minimal framework. Decide how to solve the task and manage your context.
            Working directory: {DirectoryPath}. OS: {Environment.OSVersion}. {tool}
            The editable context is stored in {TranscriptPath} as a JSON object with an items array.
            You can shorten or reorganize it. Preserve role/content strings and keep tool_calls paired with their tool results.
            After each tool round the framework adopts valid edits, appends the latest messages and reports usage.
            To finish, reply without a tool call and say what was produced and where.
            """);
        if (AllowShell)
        {
            foreach (string name in new[] { "AGENTS.md", "CLAUDE.md" })
            {
                var path = Path.Combine(DirectoryPath, name);
                if (!File.Exists(path)) continue;
                using var file = File.OpenText(path);
                char[] buffer = new char[32768];
                prompt.AppendLine().AppendLine($"Project guidance ({name}):").Append(buffer, 0, file.ReadBlock(buffer));
                break;
            }
        }
        return prompt.ToString();
    }

    private AIAgent CreateAgent(AIFunction tool)
    {
        var url = new Uri(Endpoint);
        if (key is null && !url.IsLoopback)
            throw new InvalidOperationException("请在设置中输入 API Key，或设置 FREEHAND_API_KEY（OpenAI 可用 OPENAI_API_KEY）。");
        var client = new OpenAIClient(new ApiKeyCredential(key ?? "local"), new OpenAIClientOptions { Endpoint = url });
        var options = new ChatClientAgentOptions
        {
            Name = "FreeHandSharp",
            // The transcript is the source of truth. Reload it between calls, before appending tool results.
            UseProvidedChatClientAsIs = true,
            ChatOptions = new() { Instructions = Instructions(), Tools = AllowShell ? [tool] : null }
        };
        if (Endpoint != OpenAIEndpoint) return client.GetChatClient(Model).AsAIAgent(options);
#pragma warning disable OPENAI001 // The OpenAI SDK still marks its Responses client as experimental.
        return client.GetResponsesClient().AsAIAgent(options, Model);
#pragma warning restore OPENAI001
    }

    public async Task SendAsync(string prompt, Action<string> append, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prompt);
        token.ThrowIfCancellationRequested();
        using var lease = LockSession();
        LastReply = "";
        var usageMeter = new UsageMeter(Endpoint == OpenAIEndpoint ? Model : null);
        async Task<string> Execute(string command, string description = "", int timeout_s = 120,
            bool background = false, CancellationToken cancellationToken = default)
        {
            if (!AllowShell) throw new InvalidOperationException("命令执行未启用。");
            ArgumentException.ThrowIfNullOrWhiteSpace(command);
            append($"\n{description}\n{ShellName} › {command}\n");
            var result = await shell.RunAsync(command, timeout_s, background, cancellationToken);
            append(result + "\n");
            return result;
        }
        var tool = AIFunctionFactory.Create(Execute, ShellName,
            $"Execute a {ShellName} command in the working directory. Provide a brief description in the user's language. timeout_s is in seconds; background starts a logged job.");
        var agent = CreateAgent(tool);
        conversation.Items.Add(new("user", prompt));
        Save();
        for (int turn = 1; ; turn++)
        {
            var text = new StringBuilder();
            var calls = new List<FunctionCallContent>();
            var messages = History.Where(e => e.Role != "system").Select(e => e.AsMessage()).ToArray();
            await foreach (var update in agent.RunStreamingAsync(messages, cancellationToken: token))
            {
                foreach (var part in update.Contents)
                {
                    switch (part)
                    {
                        case TextContent chunk:
                            text.Append(chunk.Text);
                            append(chunk.Text);
                            break;
                        case FunctionCallContent call:
                            calls.Add(call);
                            break;
                        case UsageContent usage:
                            usageMeter.Add(usage.Details);
                            break;
                        case ErrorContent error:
                            throw new InvalidOperationException(error.Message);
                    }
                }
            }
            token.ThrowIfCancellationRequested();
            string meter = usageMeter.Report(turn);
            if (calls.Count == 0)
            {
                if (text.Length == 0) throw new InvalidDataException("模型未返回文本或工具调用，请检查模型和接口类型。");
                LastReply = text.ToString();
                conversation.Items.Add(new("assistant", LastReply));
                conversation.Items.Add(new("system", meter));
                Save();
                append("\n" + meter + "\n");
                return;
            }
            if (!AllowShell || calls.Any(c => c.Name != tool.Name || string.IsNullOrEmpty(c.CallId)) ||
                calls.Select(c => c.CallId).Distinct().Count() != calls.Count)
                throw new InvalidDataException("模型请求了未授权的工具或返回了无效的调用编号。");
            var results = new List<Entry>();
            foreach (var call in calls)
            {
                token.ThrowIfCancellationRequested();
                string result;
                try
                {
                    if (call.Exception is not null) throw new InvalidDataException("参数格式错误。", call.Exception);
                    var value = await tool.InvokeAsync(new AIFunctionArguments(call.Arguments), token);
                    result = value?.ToString() ?? "";
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    result = $"Tool error: {ex.Message}";
                    append(result + "\n");
                }
                results.Add(new("tool", result, ToolCallId: call.CallId));
            }
            try { Reload(); }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException)
            {
                meter += " · 忽略无效的上下文编辑：" + ex.Message;
            }
            append(meter + "\n");
            var recorded = calls.Select(c => new ToolCall(c.CallId, new(c.Name, JsonSerializer.Serialize(c.Arguments ?? new Dictionary<string, object?>())))).ToArray();
            conversation.Items.Add(new("assistant", text.ToString(), recorded));
            results[^1] = results[^1] with { Content = results[^1].Content + "\n[harness] " + meter };
            conversation.Items.AddRange(results);
            Save();
        }
    }
}
