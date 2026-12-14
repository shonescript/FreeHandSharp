using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace FreeHandSharp;

internal sealed record ToolFunction(string Name, string Arguments);
internal sealed record ToolCall(string Id, ToolFunction Function, string Type = "function");
internal sealed record Entry(string Role, string Content, ToolCall[]? ToolCalls = null, string? ToolCallId = null)
{
    [JsonIgnore]
    public string Text => ToolCalls is null ? Content : string.Join('\n', new[] { Content }
        .Concat(ToolCalls.Select(c => $"{c.Function.Name} › {c.Function.Arguments}"))).Trim();

    public ChatMessage AsMessage()
    {
        if (Role == "tool") return new(ChatRole.Tool, [new FunctionResultContent(ToolCallId!, Content)]);
        var message = new ChatMessage(new ChatRole(Role), Content);
        if (ToolCalls is not null)
            foreach (var call in ToolCalls)
                message.Contents.Add(new FunctionCallContent(call.Id, call.Function.Name,
                    JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Function.Arguments)));
        return message;
    }
}

internal sealed record SessionInfo(string Id, string Title, DateTime Updated, string Cwd);
internal sealed record Conversation(List<Entry> Items)
{
    public static Conversation Parse(string json)
    {
        var conversation = JsonSerializer.Deserialize<Conversation>(json, Store.Json);
        if (conversation?.Items is null) throw new InvalidDataException("会话缺少 items。");
        var pending = new HashSet<string>();
        foreach (var item in conversation.Items)
        {
            if (item?.Content is null || item.Role is not ("assistant" or "user" or "tool" or "system"))
                throw new InvalidDataException("会话消息无效。");
            if (item.Role == "tool" ? !pending.Remove(item.ToolCallId ?? "") : pending.Count != 0)
                throw new InvalidDataException("工具调用与结果不匹配。");
            foreach (var call in item.ToolCalls ?? [])
            {
                if (item.Role != "assistant" || string.IsNullOrWhiteSpace(call?.Id) || !pending.Add(call.Id) ||
                    string.IsNullOrWhiteSpace(call.Function?.Name) || string.IsNullOrWhiteSpace(call.Function.Arguments) ||
                    JsonSerializer.Deserialize<Dictionary<string, object?>>(call.Function.Arguments) is null)
                    throw new InvalidDataException("工具参数无效。");
            }
        }
        if (pending.Count != 0) throw new InvalidDataException("缺少工具调用结果。");
        return conversation;
    }

    // Import the readable text from Python's Responses, Chat and Anthropic transcripts.
    // Never replay imported commands or resolve attachments on the local filesystem.
    public static Conversation Import(string path)
    {
        if (Directory.Exists(path)) path = Path.Combine(path, "transcript.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var items = doc.RootElement;
        if (items.ValueKind == JsonValueKind.Object) items = items.GetProperty("items");
        static string Field(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object &&
            obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        static string Text(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.Array => string.Join('\n', value.EnumerateArray().Select(Text).Where(t => t.Length > 0)),
            JsonValueKind.Object when Field(value, "type") == "tool_result" && value.TryGetProperty("content", out var result)
                => "[tool] " + Text(result),
            JsonValueKind.Object when Field(value, "type") == "tool_use" => value.GetRawText(),
            _ => Field(value, "text")
        };
        var messages = new List<Entry>();
        foreach (var item in items.EnumerateArray())
        {
            var role = Field(item, "role");
            var text = item.TryGetProperty("content", out var content) ? Text(content) : "";
            if (item.TryGetProperty("tool_calls", out var calls)) text += "\n" + calls.GetRawText();
            if (Field(item, "type") == "function_call") (role, text) = ("assistant", Field(item, "name") + ": " + Field(item, "arguments"));
            if (Field(item, "type") == "function_call_output" && item.TryGetProperty("output", out var output))
                (role, text) = ("tool", Text(output));
            if (role == "tool") (role, text) = ("assistant", "[tool] " + text);
            if (role is "assistant" or "user" && !string.IsNullOrWhiteSpace(text)) messages.Add(new(role, text));
        }
        if (messages.Count == 0) throw new InvalidDataException("没有可导入的文本消息。");
        return new(messages);
    }

    public void ExportHtml(string path)
    {
        var html = new StringBuilder("""
            <!doctype html><html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width">
            <title>FreeHandSharp</title><style>body{max-width:56rem;margin:auto;padding:2rem;font:16px/1.6 system-ui;color:#203441}
            article{border-top:1px solid #ddd;padding:1rem 0}strong{color:#126450}pre{white-space:pre-wrap;overflow-wrap:anywhere}</style>
            <h1>FreeHandSharp</h1>
            """);
        foreach (var entry in Items)
            html.Append($"<article><strong>{WebUtility.HtmlEncode(entry.Role)}</strong><pre>{WebUtility.HtmlEncode(entry.Text)}</pre></article>");
        using var file = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write));
        file.Write(html.Append("</html>").ToString());
    }
}

internal static class Store
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    public static void Save<T>(string path, T data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(data, Json));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
