using Google.Protobuf.WellKnownTypes;
using System.Text;

namespace FreeHandSharp;

internal static class Program
{
    private const string Help = """
        FreeHandSharp · 默认打开桌面窗口

          FreeHandSharp [--cwd <目录>] [-c | -r <ID>]
          FreeHandSharp --cli                    在终端对话，输入 /help 查看命令
          FreeHandSharp -p "任务"                执行一次，过程写入 stderr，最终回答写入 stdout
          FreeHandSharp -c -p -                  读取标准输入，继续最近的会话
          FreeHandSharp -r <ID> --export <文件>   导出 HTML 网页

          -p, --print <任务>      无头模式，使用 - 从标准输入读取任务
          -c, --continue          继续当前目录最近的会话
          -r, --resume <ID>       恢复指定会话，可用唯一的 ID 前缀
          --list                  列出当前目录的会话并退出
          --import <旧会话目录>   导入 Freehand 会话，可配合 --cli、-p 或 --export
          --export <文件>         导出所选会话，未指定时使用最近的会话
          --cwd <目录>            设置工作目录，默认为启动目录
          --model <名称>          临时指定模型
          --api-base <地址>       临时指定 OpenAI 兼容 API 地址
          --allow-shell           允许模型以你的权限执行命令（默认关闭，无沙箱）
          -h, --help              显示帮助

        可用环境变量：FREEHAND_MODEL、OPENAI_BASE_URL、FREEHANDSHARP_HOME。
        使用 FREEHAND_API_KEY 或 OPENAI_API_KEY 设置密钥，勿将密钥写进命令行。
        OPENAI_API_KEY 仅用于官方或 OPENAI_BASE_URL 指定的地址。
        Ctrl+C 取消当前请求。退出码：0 成功，1 执行失败，2 启动失败，130 已取消。
        """;

    private const string Commands = """
        /help                显示命令；直接输入消息并回车即可发送
        /status              查看目录、模型、会话和命令执行权限
        /model [名称]        查看或临时切换模型
        /cd <目录>           切换工作目录
        /new 或 /clear       新建会话，不删除历史记录
        /list 或 /resume     列出本目录的会话
        /resume <ID>         用 ID 或唯一前缀恢复会话
        /continue            继续最近的会话
        /import <目录>       导入旧会话
        /history             显示当前对话
        /undo                撤回一轮对话，不还原文件
        /export [文件]       导出 HTML，默认保存在工作目录
        /init 或 /review     请模型编写项目说明或审查未提交的更改
        /quit 或 /exit       退出；Ctrl+C 取消正在进行的请求
        """;

    [STAThread]
    public static int Main(string[] args)
    {
        var cwd = Environment.CurrentDirectory;
        using var app = new Workspace(cwd);
        if (args.Length > 0)
        {
            var failure = 2;
            try
            {
                Console.OutputEncoding = new UTF8Encoding(false);
                if (args.Any(arg => arg is "-h" or "--help"))
                {
                    Console.WriteLine(Help);
                    return 0;
                }

                string? prompt = null, model = null, endpoint = null, resume = null, import = null, export = null;
                bool cli = false, list = false, latest = false, allowShell = false;
                for (var i = 0; i < args.Length; i++)
                {
                    var option = args[i];
                    string Value()
                    {
                        if (++i >= args.Length || string.IsNullOrWhiteSpace(args[i]) ||
                            (args[i].StartsWith('-') && args[i] != "-"))
                            throw new ArgumentException($"{option} 缺少参数。请用 --help 查看用法。");
                        return args[i];
                    }

                    switch (option)
                    {
                        case "--cli": cli = true; break;
                        case "-p" or "--print": prompt = Value(); break;
                        case "-c" or "--continue": latest = true; break;
                        case "-r" or "--resume": resume = Value(); break;
                        case "--list": list = true; break;
                        case "--cwd": cwd = Value(); break;
                        case "--model": model = Value(); break;
                        case "--api-base": endpoint = Value(); break;
                        case "--allow-shell": allowShell = true; break;
                        case "--import": import = Value(); break;
                        case "--export": export = Value(); break;
                        default: throw new ArgumentException($"未知参数：{option}。请用 --help 查看用法。");
                    }
                }

                if (new[] { cli, list, prompt != null, export != null }.Count(x => x) > 1)
                    throw new ArgumentException("--cli、--list、-p 和 --export 只能选择一种模式。");
                if (new[] { list, import != null, latest, resume != null }.Count(x => x) > 1)
                    throw new ArgumentException("--list、--import、-c 和 -r 不能组合使用。");
                if (!Directory.Exists(cwd))
                    throw new DirectoryNotFoundException($"无法访问工作目录：{cwd}");
                if (cli || prompt == "-") Console.InputEncoding = new UTF8Encoding(false);
                if (prompt == "-")
                {
                    prompt = Console.In.ReadToEnd().Trim();
                    if (prompt.Length == 0) throw new ArgumentException("标准输入为空，请提供任务内容。");
                }

                if (list)
                {
                    ListSessions(app);
                    return 0;
                }
                if (import != null)
                {
                    app.Import(Path.GetFullPath(import));
                    (prompt == null ? Console.Out : Console.Error).WriteLine($"已导入会话：{app.SessionId}");
                }
                else if (latest || resume != null || export != null)
                {
                    Resume(app, resume ?? "");
                }

                if (export != null)
                {
                    Export(app, export);
                    return 0;
                }
                if (import != null && !cli && prompt == null) return 0;

                if (model != null || endpoint != null || allowShell != app.AllowShell)
                    app.Configure(model ?? app.Model, endpoint ?? app.Endpoint, "", allowShell, persist: false);
                if (app.AllowShell)
                    Console.Error.WriteLine("警告：已允许模型执行命令。命令不受沙箱限制，能以你的权限读写文件和访问网络，请仅处理可信任务。");

                failure = 1;
                if (prompt != null)
                {
                    // 没有凭据等启动错误发生在本轮用户消息写入之前。
                    int before = app.History.Count;
                    try { Send(app, prompt, Console.Error); }
                    catch (InvalidOperationException) when (app.History.Count == before)
                    {
                        failure = 2;
                        throw;
                    }
                    Console.WriteLine(app.LastReply);
                }
                else if (cli)
                    Interactive(app);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("已取消。");
                return 130;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"错误：{ex.Message}");
                return failure;
            }
        }
        else
        {
            DesktopApp.Run(app);
        }
        return 0;
    }

    private static void Send(Workspace app, string prompt, TextWriter stream)
    {
        prompt = prompt.Trim() switch
        {
            "/init" => "请检查当前项目，为这个仓库编写 AGENTS.md，包含构建、测试和开发约定。",
            "/review" => "请审查当前项目尚未提交的更改，列出具体问题、位置和建议，不要修改文件。",
            _ => prompt
        };
        using var turn = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            try { turn.Cancel(); }
            catch (ObjectDisposedException) { } // 请求恰好结束时，事件可能已在另一个线程触发。
        }

        Console.CancelKeyPress += Cancel;
        try
        {
            app.SendAsync(prompt, stream.Write, turn.Token).GetAwaiter().GetResult();
            turn.Token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException ex) when (!turn.IsCancellationRequested)
        {
            throw new TimeoutException("请求超时或服务中断，请重试。", ex);
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
            stream.WriteLine();
        }
    }

    private static void Interactive(Workspace app)
    {
        Console.WriteLine("FreeHandSharp · 输入 /help 查看命令，/exit 退出。");
        Status(app);
        while (true)
        {
            if (!Console.IsInputRedirected) Console.Write("你 > ");
            var input = Console.ReadLine()?.Trim();
            if (input == null) return;
            if (input.Length == 0) continue;
            try
            {
                if (!input.StartsWith('/'))
                {
                    Send(app, input, Console.Out);
                    continue;
                }

                var parts = input.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                var arg = parts.Length == 1 ? "" : parts[1].Trim().Trim('"');
                switch (parts[0].ToLowerInvariant())
                {
                    case "/quit" or "/exit": return;
                    case "/" or "/help": Console.WriteLine(Commands); break;
                    case "/status": Status(app); break;
                    case "/new" or "/clear": app.NewSession(); Status(app); break;
                    case "/cd":
                        if (arg.Length == 0) throw new ArgumentException("用法：/cd <目录>");
                        app.OpenDirectory(Path.GetFullPath(arg, app.DirectoryPath));
                        Status(app);
                        break;
                    case "/list" or "/sessions":
                    case "/resume" when arg.Length == 0:
                        ListSessions(app);
                        break;
                    case "/resume" or "/continue":
                        Resume(app, arg);
                        Status(app);
                        break;
                    case "/import":
                        if (arg.Length == 0) throw new ArgumentException("用法：/import <旧会话目录>");
                        app.Import(Path.GetFullPath(arg, app.DirectoryPath));
                        Status(app);
                        break;
                    case "/model":
                        if (arg.Length > 0) app.Configure(arg, app.Endpoint, "", app.AllowShell, persist: false);
                        Console.WriteLine($"当前模型：{app.Model}");
                        break;
                    case "/history":
                        if (app.History.Count == 0) Console.WriteLine("当前会话暂无消息。");
                        foreach (var entry in app.History) Console.WriteLine($"[{entry.Role}] {entry.Text}");
                        break;
                    case "/undo":
                        app.Undo();
                        Console.WriteLine("已撤回对话，文件未还原。");
                        break;
                    case "/export": Export(app, arg); break;
                    case "/init" or "/review": Send(app, parts[0].ToLowerInvariant(), Console.Out); break;
                    default: Console.Error.WriteLine($"未知命令：{parts[0]}。输入 /help 查看可用命令。"); break;
                }
            }
            catch (OperationCanceledException) { Console.Error.WriteLine("已取消本轮，可以继续输入。"); }
            catch (Exception ex) { Console.Error.WriteLine($"错误：{ex.Message}"); }
        }
    }

    private static void Status(Workspace app)
    {
        Console.WriteLine($"工作目录：{app.DirectoryPath}\n模型：{app.Model} · 命令执行：{(app.AllowShell ? app.ShellName : "关闭")}");
        Console.WriteLine($"API 地址：{app.Endpoint}\n会话：{app.SessionId}\n记录：{app.TranscriptPath}");
    }

    private static void ListSessions(Workspace app)
    {
        var sessions = app.Sessions();
        if (sessions.Count == 0) Console.WriteLine("当前目录暂无会话。");
        foreach (var session in sessions)
            Console.WriteLine($"{session.Id}\t{session.Updated.ToLocalTime():yyyy-MM-dd HH:mm}\t{session.Title}");
    }

    private static void Resume(Workspace app, string id)
    {
        if (id.Length == 0)
            id = app.Sessions().FirstOrDefault()?.Id ?? throw new InvalidOperationException("当前目录暂无可继续的会话。");
        app.Resume(id);
    }

    private static void Export(Workspace app, string file)
    {
        if (file.Length == 0) file = $"freehand-{app.SessionId}.html";
        var path = Path.GetFullPath(file, app.DirectoryPath);
        app.ExportHtml(path);
        Console.WriteLine($"已导出：{path}");
    }
}
