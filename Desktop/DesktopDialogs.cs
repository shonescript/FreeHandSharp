using System.Diagnostics;
using System.Text;
using Aprillz.MewUI;
using Aprillz.MewUI.Controls;

namespace FreeHandSharp;

internal sealed partial class DesktopClient
{
    private void ChooseDirectory()
    {
        var path = FileDialog.SelectFolder(new FolderDialogOptions
        {
            Owner = window, Title = "选择工作区", InitialDirectory = app.DirectoryPath
        });
        if (!string.IsNullOrEmpty(path)) SwitchSession(() => app.OpenDirectory(path));
    }

    private void Export()
    {
        var path = FileDialog.SaveFile(new SaveFileDialogOptions
        {
            Owner = window, Title = "导出对话（含工具输出）", FileName = $"FreeHand-{DateTime.Now:yyyyMMdd-HHmmss}.html",
            DefaultExtension = "html", OverwritePrompt = true
        });
        if (string.IsNullOrEmpty(path)) return;
        app.ExportHtml(path);
        SetStatus($"已导出到 {path}");
    }

    private void ShowSettings()
    {
        var dialog = new Window().Title("模型与权限设置").Resizable(510, 555, minWidth: 440, minHeight: 440).Background(Color.White);
        var modelName = new TextBox().Text(app.Model).Height(34);
        var endpoint = new TextBox().Text(app.Endpoint).Height(34);
        var key = new PasswordBox().Placeholder("留空以保留此地址的密钥").Height(34);
        var shell = new CheckBox().Content($"允许模型执行本机命令（{app.ShellName}）", false).IsChecked(app.AllowShell);
        var feedback = Paragraph("", Danger);
        var fields = new StackPanel().Vertical().Spacing(9).Padding(2).Children(
            Text(19).Bold().Text("模型服务").Margin(0, 0, 0, 6),
            Text(13, Hint).Text("模型名称"), modelName,
            Text(13, Hint).Text("API 基础地址（兼容 OpenAI）"), endpoint,
            Text(13, Hint).Text("API 密钥"), key,
            Paragraph("仅保存模型名称和服务地址。此处输入的密钥仅在本次运行中使用。", Hint),
            shell.Margin(0, 12, 0, 0),
            Paragraph("默认关闭。开启后，模型可直接读取、修改或删除文件，访问网络并将命令输出发给服务商。命令没有沙箱限制，撤回对话不能还原这些操作。", Danger), feedback);
        void Save()
        {
            try
            {
                if (string.IsNullOrWhiteSpace(modelName.Text)) { feedback.Text = "请输入模型名称。"; return; }
                app.Configure(modelName.Text.Trim(), endpoint.Text.Trim(), key.Password, shell.IsChecked == true);
            }
            catch (Exception ex) { feedback.Text = ex.Message; return; }
            dialog.Close();
            Refresh("已更新模型和权限");
        }
        var footer = new StackPanel().Horizontal().Spacing(10).HorizontalAlignment(HorizontalAlignment.Right)
            .Children(ActionButton("取消").OnClick(() => dialog.Close()), Primary("保存设置").OnClick(Save));
        dialog.Content = new Grid().Rows("*,Auto").Padding(22).Spacing(14).Children(
            new ScrollViewer().HorizontalScroll(ScrollMode.Disabled).Content(fields), footer.Row(1));
        dialog.ShowDialog(window);
        key.Password = "";
    }

    private void PreviewFile()
    {
        var path = FileDialog.OpenFile(new OpenFileDialogOptions
        {
            Owner = window, Title = "选择文本文件（仅本机预览）", InitialDirectory = app.DirectoryPath
        });
        if (string.IsNullOrEmpty(path)) return;
        ShowViewer("文本预览", path, async token =>
        {
            const int limit = 128 * 1024;
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(file, new UTF8Encoding(false, true), true);
            var chars = new char[limit + 1];
            int count;
            try { count = await reader.ReadBlockAsync(chars, token); }
            catch (DecoderFallbackException) { return "无法解码该文件，请选择 UTF-8 或带 BOM 的文本文件。"; }
            if (Array.IndexOf(chars, '\0', 0, count) >= 0) return "此文件不是可预览的文本。";
            return count > limit ? new string(chars, 0, limit) + "\n\n…仅显示前 128K 个字符。" : new string(chars, 0, count);
        });
    }

    private void ShowGit()
    {
        var directory = app.DirectoryPath;
        ShowViewer("Git 状态", directory, async token =>
        {
            // Do not let Windows resolve an executable supplied by the open workspace.
            var executable = OperatingSystem.IsWindows() ? "git.exe" : "git";
            var path = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(p => p.Trim('"')).Where(Path.IsPathFullyQualified)
                .Select(p => Path.Combine(p, executable)).FirstOrDefault(File.Exists);
            if (path is null) return "未找到 Git。请先安装 Git 并将其添加到 PATH，然后重启应用。";
            var start = new ProcessStartInfo(path)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = directory,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                ArgumentList = { "--no-optional-locks", "-c", "core.fsmonitor=false", "-c", "core.quotepath=false", "status", "--short", "--branch", "--ignore-submodules=all" }
            };
            using var git = Process.Start(start) ?? throw new InvalidOperationException("无法启动 Git。");
            using var cancel = token.Register(() =>
            {
                try { if (!git.HasExited) git.Kill(true); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            var output = git.StandardOutput.ReadToEndAsync(token);
            var error = git.StandardError.ReadToEndAsync(token);
            await git.WaitForExitAsync(token);
            await Task.WhenAll(output, error);
            return git.ExitCode == 0 ? output.Result : $"无法读取 Git 状态。\n{error.Result}";
        });
    }

    private void ShowViewer(string title, string path, Func<CancellationToken, Task<string>> load)
    {
        var viewer = new MultiLineTextBox().IsReadOnly(true).Text("正在读取…").Wrap(true).FontSize(14).Padding(12);
        var dialog = new Window().Title(title).Resizable(800, 550, minWidth: 400, minHeight: 300).Background(Color.White);
        dialog.Content = new Grid().Rows("Auto,*,Auto").Padding(16).Spacing(12).Children(
            Text(14).Bold().Text(path).ToolTip(path), viewer.Row(1),
            ActionButton("关闭").HorizontalAlignment(HorizontalAlignment.Right).OnClick(() => dialog.Close()).Row(2));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var task = Task.Run(() => load(timeout.Token));
        using var timer = new DispatcherTimer(TimeSpan.FromMilliseconds(80));
        timer.Tick += () =>
        {
            if (!task.IsCompleted && !timeout.IsCancellationRequested) return;
            timer.Stop();
            viewer.Text = task.IsCompletedSuccessfully ? task.Result : task.Exception?.GetBaseException().Message ?? "读取超时。";
        };
        timer.Start();
        try { dialog.ShowDialog(window); }
        finally { timeout.Cancel(); }
    }
}
