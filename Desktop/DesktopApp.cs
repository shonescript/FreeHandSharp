using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace FreeHandSharp;

internal static class DesktopApp
{
    public static void Run(Workspace app) => new DesktopClient(app).Run();
}

internal sealed partial class DesktopClient(Workspace app)
{
    private static readonly Color Ink = Color.FromHex("#192F32");
    private static readonly Color Hint = Color.FromHex("#597074");
    private static readonly Color Accent = Color.FromHex("#096C60");
    private static readonly Color Soft = Color.FromHex("#E1F4ED");
    private static readonly Color Paper = Color.FromHex("#F4F7F7");
    private static readonly Color Line = Color.FromHex("#D7E2E1");
    private static readonly Color Danger = Color.FromHex("#AB3C26");

    private readonly Window window = new Window()
        .Title("FreeHandSharp")
        .Resizable(1100, 760, minWidth: 850, minHeight: 570)
        .Background(Color.White);
    private readonly Label folder = Text(14).Bold();
    private readonly Label location = Text(12, Hint);
    private readonly Label model = Text(13, Accent).Bold();
    private readonly Label permission = Text(12, Hint);
    private readonly Label status = Text(12, Hint);
    private readonly StackPanel sessions = new StackPanel().Vertical().Spacing(5);
    private readonly TextBox filter = new TextBox().Placeholder("搜索历史会话").Height(32);
    private readonly StackPanel messages = new StackPanel().Vertical().Spacing(16).Padding(24, 12, 24, 22);
    private readonly ScrollViewer timeline = new ScrollViewer().HorizontalScroll(ScrollMode.Disabled);
    private readonly MultiLineTextBox input = new MultiLineTextBox().Wrap(true).Height(80)
        .Placeholder("输入消息…").BorderThickness(0).FontSize(15).Padding(6).Background(Color.White);
    private readonly Button send = Primary("发送").Width(86);
    private readonly Button undo = ActionButton("撤回").ToolTip("只撤回最近一轮对话，文件与命令的影响不会被还原");
    private readonly Button export = ActionButton("导出 HTML");
    private readonly Button settings = ActionButton("模型与权限设置");
    private readonly Button open = ActionButton("选择工作区");
    private readonly Button create = Primary("＋  新建会话").Height(38);
    private IReadOnlyList<SessionInfo> history = [];
    private CancellationTokenSource? active;
    private bool scrollPending;
    private bool closeAfterTurn;

    private static Label Text(double size, Color? ink = null) => new Label().FontSize(size)
        .Foreground(ink ?? Ink).TextTrimming(TextTrimming.CharacterEllipsis).Padding(0);

    private static Label Paragraph(string text, Color color) => Text(13, color).Text(text)
        .TextWrapping(TextWrapping.Wrap).TextTrimming(TextTrimming.None);

    private static Button ActionButton(string title) => new Button().Content(title, false).Height(33)
        .Padding(12, 4).CornerRadius(7).BorderBrush(Line).Background(Color.White).Foreground(Ink);

    private static Button Primary(string title) => ActionButton(title).Background(Accent)
        .Foreground(Color.White).BorderThickness(0).Bold();

    public void Run()
    {
        window.Content = new Grid().Columns("240,*").Children(Sidebar(), Conversation().Column(1));
        window.Loaded += () => { Refresh(); input.Focus(); };
        window.FrameRendered += () =>
        {
            if (!scrollPending) return;
            scrollPending = false;
            timeline.SetScrollOffsets(0, timeline.ExtentHeight);
        };
        window.PreviewKeyDown += e =>
        {
            if (input.IsFocused && e.PrimaryKey && e.Key == Key.Enter)
            {
                e.Handled = true;
                if (!e.IsRepeat && active is null) StartTurn();
            }
            else if (e.Key == Key.Escape && active is not null)
            {
                e.Handled = true;
                StopTurn();
            }
        };
        window.Closing += e =>
        {
            if (active is null) return;
            e.Cancel = true;
            closeAfterTurn = true;
            StopTurn();
        };
        var builder = Application.Create()
            .UseTheme(ThemeVariant.Light)
            .UseAccent(Accent);
        if (OperatingSystem.IsWindows()) UseWindows(builder);
        else if (OperatingSystem.IsMacOS()) UseMac(builder);
        else if (OperatingSystem.IsLinux()) UseLinux(builder);
        else throw new PlatformNotSupportedException("此系统不支持桌面界面，请使用 --cli。");
        builder.Run(window);
    }

    // RID-specific publishes omit the other hosts. Keep their assembly references out of Run's JIT scope.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseWindows(ApplicationBuilder builder) => builder.UseWin32().UseDirect2D();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseMac(ApplicationBuilder builder) => builder.UseMacOS().UseMewVGMetal();

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UseLinux(ApplicationBuilder builder) => builder.UseX11().UseMewVGX11();

    private Border Sidebar()
    {
        filter.TextChanged += _ => RenderSessions();
        create.Click += () => SwitchSession(app.NewSession);
        settings.Click += () => Guard(ShowSettings);
        var top = new StackPanel().Vertical().Spacing(12).Children(
            Text(21).Bold().Text("FreeHandSharp").Margin(3, 2, 0, 5), create,
            Text(13, Hint).Bold().Text("历史会话").Margin(2, 9, 0, 0), filter);
        var bottom = new StackPanel().Vertical().Spacing(7).Children(model, permission, settings);
        return new Border().Background(Paper).Child(new Grid().Rows("Auto,*,Auto").Padding(15, 18).Spacing(12)
            .Children(top, new ScrollViewer().HorizontalScroll(ScrollMode.Disabled).Content(sessions).Row(1), bottom.Row(2)));
    }

    private Grid Conversation()
    {
        export.Click += () => Guard(Export);
        undo.Click += () => Guard(() =>
        {
            if (!MessageBox.Confirm("仅撤回最近一轮对话，已执行的命令和文件修改不会被还原。继续吗？", default, "撤回对话", window)) return;
            app.Undo();
            Refresh("已撤回对话");
        });
        open.Click += () => Guard(ChooseDirectory);
        send.Click += () => { if (active is null) StartTurn(); else StopTurn(); };
        var tools = new StackPanel().Horizontal().Spacing(7).VerticalAlignment(VerticalAlignment.Center).Children(
            open, ActionButton("查看文件").OnClick(() => Guard(PreviewFile)),
            ActionButton("Git 状态").OnClick(() => Guard(ShowGit)), undo, export);
        var header = new Grid().Columns("*,Auto").Padding(22, 15).Spacing(10).Children(
            new StackPanel().Vertical().Spacing(3).Children(folder, location), tools.Column(1));
        var composer = new Border().BorderBrush(Line).BorderThickness(1).CornerRadius(12).Padding(10)
            .Child(new Grid().Rows("Auto,Auto").Spacing(6).Children(input,
                new Grid().Columns("*,Auto").Row(1).Children(
                    Text(12, Hint).Text((OperatingSystem.IsMacOS() ? "Command" : "Ctrl") + " + Enter 发送    ·    Enter 换行    ·    Esc 停止")
                        .Margin(6, 0).VerticalAlignment(VerticalAlignment.Center),
                    send.Column(1))));
        return new Grid().Rows("Auto,1,*,Auto").Children(header,
            new Border().Background(Line).Row(1), timeline.Content(messages).Row(2),
            new StackPanel().Vertical().Spacing(9).Margin(22, 0, 22, 12).Row(3).Children(composer, status));
    }

    private void SetStatus(string value, bool error = false)
    {
        status.Text = value.ReplaceLineEndings(" ");
        status.Foreground = error ? Danger : Hint;
        status.ToolTip(value);
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) { SetStatus(ex.Message, true); }
    }

    private void Refresh(string notice = "就绪")
    {
        folder.Text = new DirectoryInfo(app.DirectoryPath).Name;
        location.Text = app.DirectoryPath;
        location.ToolTip(app.DirectoryPath);
        model.Text = app.Model;
        model.ToolTip(app.Model);
        permission.Text = app.AllowShell ? $"允许执行命令  ·  {app.ShellName}" : "命令执行已关闭";
        permission.Foreground = app.AllowShell ? Danger : Hint;
        SetStatus(notice);
        RenderMessages();
        SetBusy(false);
        history = [];
        Guard(() => history = app.Sessions());
        RenderSessions();
    }

    private void SwitchSession(Action change) => Guard(() =>
    {
        if (active is not null) return;
        if (!string.IsNullOrWhiteSpace(input.Text) && !MessageBox.Confirm("切换会话会丢弃未发送的草稿。继续吗？", default, "切换会话", window)) return;
        change();
        filter.Text = "";
        input.Text = "";
        Refresh();
        input.Focus();
    });

    private void RenderSessions()
    {
        sessions.Clear();
        var query = filter.Text.Trim();
        foreach (var session in history)
        {
            var current = session.Id == app.SessionId;
            var title = string.IsNullOrWhiteSpace(session.Title) ? "新会话" : session.Title.ReplaceLineEndings(" ");
            if (!title.Contains(query, StringComparison.OrdinalIgnoreCase)) continue;
            var caption = new StackPanel().Vertical().Spacing(4).Children(
                Text(14, current ? Accent : Ink).Text(title),
                Text(12, Hint).Text($"{session.Updated.ToLocalTime():MM-dd HH:mm}{(current ? "   ·   当前" : "")}"));
            sessions.Add(new Button().Content(caption).Padding(10, 9).CornerRadius(8).BorderThickness(0)
                .Background(current ? Soft : Paper).ToolTip(title)
                .OnClick(() => { if (!current) SwitchSession(() => app.Resume(session.Id)); }));
        }
        if (sessions.Count == 0) sessions.Add(Text(13, Hint).Text(query.Length > 0 ? "没有匹配的会话" : "暂无历史会话").Margin(3, 8));
    }

    private void RenderMessages()
    {
        messages.Clear();
        if (app.History.Count == 0)
        {
            messages.Add(new StackPanel().Vertical().Spacing(12).Margin(10, 54, 10, 0).Children(
                Text(26).Bold().Text("想从哪里开始？"),
                Paragraph("在下方描述任务，或粘贴代码和错误信息。", Hint),
                Paragraph(app.AllowShell ? "已允许助手执行本机命令。请确认你信任当前工作区和模型服务。" : "助手不会自动执行命令。可在左下角配置模型、密钥与权限。", app.AllowShell ? Danger : Accent)));
        }
        foreach (var entry in app.History) AddMessage(entry.Role, entry.Text);
        scrollPending = true;
    }

    private MultiLineTextBox AddMessage(string role, string value)
    {
        var (name, color, background) = role switch
        {
            "user" => ("你", Accent, Soft),
            "assistant" => ("FreeHand", Accent, Color.White),
            "tool" => ("工具输出", Hint, Paper),
            "error" => ("请求失败", Danger, Paper),
            _ => ("系统", Hint, Paper)
        };
        var body = new MultiLineTextBox().IsReadOnly(true).Wrap(true).SizeToDocument(true)
            .FontSize(role == "tool" ? 13 : 15).Foreground(Ink).Padding(0).BorderThickness(0).Background(background).Text(value);
        messages.Add(
           new Border()
            .CornerRadius(10)
            .Background(background)
            .Padding(14, 11)
            .Child(
               new StackPanel()
                .Vertical()
                .Spacing(7)
                .Children(
                    Text(13, color)
                      .Bold()
                      .Text(name), body)));
        return body;
    }

    private void SetBusy(bool busy)
    {
        create.IsEnabled = open.IsEnabled = settings.IsEnabled = sessions.IsEnabled = filter.IsEnabled = !busy;
        undo.IsEnabled = !busy && app.History.Any(e => e.Role == "user");
        export.IsEnabled = !busy && app.History.Count > 0;
        send.Content(busy ? "停止" : "发送");
        send.Background = busy ? Danger : Accent;
        send.IsEnabled = true;
    }

    private void StopTurn()
    {
        if (active is null || active.IsCancellationRequested) return;
        send.IsEnabled = false;
        SetStatus("正在停止…");
        active.Cancel();
    }

    private void StartTurn()
    {
        string prompt = input.Text.Trim();
        if (active is not null || prompt.Length == 0) return;
        if (app.History.Count == 0) messages.Clear();
        AddMessage("user", prompt);
        var reply = AddMessage("assistant", "");
        scrollPending = true;
        input.Text = "";
        input.Focus();
        SetBusy(true);
        SetStatus("正在等待回复…");

        // Keep all Workspace mutations on one worker and batch token updates on the UI thread.
        var source = active = new CancellationTokenSource();
        var tokens = new ConcurrentQueue<string>();
        var job = Task.Run(() => app.SendAsync(prompt, tokens.Enqueue, source.Token));
        var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(45));
        timer.Tick += () =>
        {
            if (!job.IsCompleted)
            {
                if (tokens.IsEmpty) return;
                scrollPending |= timeline.ExtentHeight - timeline.ViewportHeight - timeline.VerticalOffset < 50;
                var chunk = new StringBuilder();
                while (chunk.Length < 32768 && tokens.TryDequeue(out string? token)) chunk.Append(token);
                reply.AppendText(chunk.ToString(), false);
                if (!source.IsCancellationRequested && status.Text != "正在生成…") SetStatus("正在生成…");
                return;
            }
            timer.Dispose();
            active = null;
            string? error = job.Exception?.GetBaseException().Message;
            bool stopped = source.IsCancellationRequested || job.IsCanceled;
            source.Dispose();
            Refresh(stopped ? "已停止" : "已完成");
            if (!stopped && error is not null)
            {
                SetStatus(error, true);
                AddMessage("error", error);
                if (input.Text.Length == 0) input.Text = prompt;
            }
            if (closeAfterTurn) window.Close();
        };
        timer.Start();
    }
}
