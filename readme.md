# FreeHandSharp

FreeHandSharp 是 FreeHand 的 C# 桌面与命令行版本。桌面端使用 **Aprillz.MewUI**，Agent 使用 **Microsoft Agent Framework**。两个入口共用工作区、模型设置和本地会话，不需要 Python 或 Electron。

## 快速开始

从源码运行需要 **.NET 11 SDK**。在项目根目录执行：

```powershell
dotnet run --project FreeHandSharp.csproj
```

1. 单击「选择工作区」，选择项目目录。不同工作区的历史会话分开显示。
2. 在左下角打开「模型与权限设置」，填写服务商提供的模型名称、API 基础地址和密钥，保存设置。
3. 在输入框中输入任务，按 `Ctrl + Enter` 发送（macOS 使用 `Command + Enter`）。`Enter` 换行，`Esc` 停止生成。

界面跟随系统的浅色或暗色主题。工具栏支持查看文本文件、查看 Git 状态、撤回对话和导出 HTML。查看 Git 状态需要将 Git 加入 `PATH`。

> **命令执行默认关闭。** 普通对话不允许模型主动读取项目文件。需要模型运行命令时，在设置中显式开启，或启动时传入 `--allow-shell`。命令以当前用户权限执行，**没有沙箱**，工作目录不是访问边界。命令输出会发送给模型服务。只对可信项目和服务开启此选项；撤回对话不会恢复文件。

## 模型与密钥

默认 OpenAI 官方地址使用 Responses API，其他地址使用兼容 OpenAI 的 Chat Completions API。填写基础地址（通常以 `/v1` 结尾），不要附加 `/chat/completions`。远程地址必须使用 HTTPS，本机回环地址也可使用 HTTP。启用工具时，模型服务还需要支持流式工具调用。

设置窗口会保存模型名称与服务地址，不保存命令执行权限。窗口中输入的密钥只在本次运行中使用，按服务地址区分。也可以在启动前配置环境变量：

| 环境变量 | 用途 |
| --- | --- |
| `FREEHAND_MODEL` | 启动时覆盖已保存的模型名称 |
| `OPENAI_BASE_URL` | 启动时覆盖 API 基础地址 |
| `OPENAI_API_KEY` | 用于官方默认地址，或 `OPENAI_BASE_URL` 指定的地址 |
| `FREEHAND_API_KEY` | 优先于 `OPENAI_API_KEY` 的通用密钥；切换服务地址前请确认目标可信 |
| `FREEHANDSHARP_HOME` | 自定义数据目录，默认为用户主目录下的 `.freehandsharp` |

不要把密钥提交到仓库。若服务商没有返回用量，界面将提示「未返回用量」；部分官方模型显示的费用只是估算，以服务商账单为准。

## 命令行

以下示例在项目根目录执行。运行发布版时，将 `dotnet run --` 替换为 `FreeHandSharp.exe` 的路径。

```powershell
# 列出参数，或进入交互模式
dotnet run -- --help
dotnet run -- --cli

# 对指定工作区执行一次任务（显式允许模型执行本机命令）
dotnet run -- --cwd 'D:\Projects\Demo' --allow-shell -p '运行测试并总结结果'

# 列出同一工作区的会话，继续最近的会话
dotnet run -- --cwd 'D:\Projects\Demo' --list
dotnet run -- --cwd 'D:\Projects\Demo' -c --cli

# 导入 Python 版会话的文本内容，或导出当前工作区最近的会话
dotnet run -- --import 'D:\Backups\FreeHand\session-01'
dotnet run -- --export '.\conversation.html'
```

`-p` 将最终回答写入标准输出，过程信息写入标准错误。`-p -` 从标准输入读取任务。`-r <ID>` 可用唯一的会话 ID 前缀恢复指定会话。交互模式输入 `/help` 查看命令，`Ctrl + C` 取消当前请求，`/exit` 退出。

## 会话与隐私

- `config.json` 保存模型名称和 API 地址；`sessions/<id>/` 保存会话信息和可编辑的 `transcript.json`。
- 导入可指向 Python 版会话目录或 `transcript.json` 文件。程序创建新会话，不改写原会话，不重新执行历史命令，也不复制附件。
- 会话和导出的 HTML 可能包含提示词、源代码和命令输出。分享前请检查内容，导出时请选择新文件名。

## 构建、测试与发布

```powershell
dotnet build FreeHandSharp.csproj -c Release
dotnet test tests/FreeHandSharp.Tests.csproj -c Release
dotnet publish FreeHandSharp.csproj -c Release -r win-x64 --self-contained false -o bin/publish/win-x64
```

Windows x64 发布入口为 `bin\publish\win-x64\FreeHandSharp.exe`。分发时请保留整个发布目录；目标机器需要安装 .NET 11 运行时。自动化测试使用本地模拟模型服务，不需要真实 API 密钥。

## 许可证

[MIT](LICENSE)
