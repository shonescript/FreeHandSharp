using System.Text.Json;

namespace FreeHandSharp;

internal sealed partial class Workspace : IDisposable
{
    private const string OpenAIEndpoint = "https://api.openai.com/v1";
    private static string? Env(string name) => Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } s ? s : null;
    private sealed record Preferences(string Model, string Endpoint, string Key);
    private readonly string home = Path.GetFullPath(Env("FREEHANDSHARP_HOME") ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".freehandsharp"));
    private string ConfigPath => Path.Combine(home, "config.json");
    private string SessionsDir => Path.Combine(home, "sessions");
    private string SessionDir => Path.Combine(SessionsDir, SessionId);
    public string TranscriptPath => Path.Combine(SessionDir, "transcript.json");
    public string DirectoryPath { get; private set; } = "";
    public string SessionId { get; private set; } = "";
    public string Model { get; private set; } = "";
    public string Endpoint { get; private set; } = "";
    public string Key { get; private set; } = "";
    public bool AllowShell { get; private set; }
    public string ShellName => shell.Name;
    public string LastReply { get; private set; } = "";
    public IReadOnlyList<Entry> History => conversation.Items;
    private ShellRunner shell = null!;
    private Conversation conversation = new([]);
    private string? key;
    private string? loadedTranscript;
    private readonly Dictionary<string, string> keys = new(StringComparer.Ordinal);

    public Workspace(string workingDirectory)
    {
        var preferences = File.Exists(ConfigPath) ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(ConfigPath), Store.Json) : null;
        Configure(
            Env("FREEHAND_MODEL") ?? preferences?.Model ?? "gpt-6.2-sol",
            Env("FREEHAND_BASE_URL") ?? preferences?.Endpoint ?? OpenAIEndpoint,
            Env("FREEHAND_API_KEY") ?? preferences?.Key ?? "",
            false, 
            false);
        OpenDirectory(workingDirectory);
    }

    private static string Normalize(string endpoint)
    {
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var url) ||
            !(url.Scheme == "https" || (url.Scheme == "http" && url.IsLoopback)) ||
            url.Query != "" || url.Fragment != "" || url.UserInfo != "")
            throw new ArgumentException("API 地址必须为 HTTPS 或本机 HTTP 地址，不能包含凭据、查询参数或片段。");
        return url.AbsoluteUri.TrimEnd('/');
    }

    public void Configure(string model, string endpoint, string apiKey, bool allowShell, bool persist = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(model);
        endpoint = Normalize(endpoint);
        if (persist) Store.Save(ConfigPath, new Preferences(model.Trim(), endpoint, apiKey));
        if (!string.IsNullOrWhiteSpace(apiKey)) keys[endpoint] = apiKey.Trim();
        // Do not forward the OpenAI token to arbitrary endpoints selected in the UI.
        if (!keys.TryGetValue(endpoint, out key))
        {
            bool configured = endpoint == Normalize(Env("OPENAI_BASE_URL") ?? OpenAIEndpoint);
            key = Env("FREEHAND_API_KEY") ?? (configured ? Env("OPENAI_API_KEY") : null);
        }
        Model = model.Trim();
        Endpoint = endpoint;
        Key = apiKey;
        AllowShell = allowShell;
    }

    public void OpenDirectory(string path)
    {
        path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!Directory.Exists(path)) throw new DirectoryNotFoundException(path);
        var runner = new ShellRunner(path);
        shell?.Dispose();
        shell = runner;
        DirectoryPath = path;
        NewSession();
    }

    public void NewSession()
    {
        SessionId = Guid.NewGuid().ToString("N");
        LastReply = "";
        loadedTranscript = null;
        conversation = new([]);
    }

    public IReadOnlyList<SessionInfo> Sessions()
    {
        var result = new List<SessionInfo>();
        if (!Directory.Exists(SessionsDir)) return result;
        foreach (string dir in Directory.EnumerateDirectories(SessionsDir))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) continue;
            try
            {
                var info = JsonSerializer.Deserialize<SessionInfo>(File.ReadAllText(Path.Combine(dir, "session.json")), Store.Json);
                if (info?.Id == Path.GetFileName(dir) && string.Equals(DirectoryPath, info!.Cwd,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) result.Add(info);
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return result.OrderByDescending(x => x.Updated).ToList();
    }

    public void Resume(string id)
    {
        var matches = Sessions().Where(s => s.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        if (matches.Count != 1) throw new ArgumentException("当前目录中未找到唯一匹配的会话。");
        string raw = File.ReadAllText(Path.Combine(SessionsDir, matches[0].Id, "transcript.json"));
        conversation = Conversation.Parse(raw);
        loadedTranscript = raw;
        SessionId = matches[0].Id;
        LastReply = "";
    }

    public void Import(string sessionDirectory)
    {
        var imported = Conversation.Import(sessionDirectory);
        NewSession();
        conversation = imported;
        Save();
    }

    public void ExportHtml(string path) => conversation.ExportHtml(path);

    public void Undo()
    {
        using var lease = LockSession();
        int index = conversation.Items.FindLastIndex(e => e.Role == "user");
        if (index < 0) throw new InvalidOperationException("没有可撤回的对话。");
        conversation.Items.RemoveRange(index, conversation.Items.Count - index);
        LastReply = "";
        Save();
    }

    private FileStream LockSession()
    {
        Directory.CreateDirectory(SessionDir);
        var stream = File.Open(Path.Combine(SessionDir, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (File.Exists(TranscriptPath)) Reload();
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private void Reload()
    {
        string raw = File.ReadAllText(TranscriptPath);
        if (raw == loadedTranscript) return;
        conversation = Conversation.Parse(raw);
        loadedTranscript = raw;
    }

    private void Save()
    {
        Store.Save(TranscriptPath, conversation);
        loadedTranscript = File.ReadAllText(TranscriptPath);
        string title = History.FirstOrDefault(e => e.Role == "user")?.Content.Trim().Split('\n')[0].Trim() ?? "新会话";
        Store.Save(Path.Combine(SessionDir, "session.json"), new SessionInfo(SessionId,
            title.Length > 64 ? title[..64] + "…" : title, DateTime.Now, DirectoryPath));
    }

    public void Dispose() => shell.Dispose();
}
