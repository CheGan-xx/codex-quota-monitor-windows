# Codex Quota Monitor for Windows

一个紧凑的 Windows 桌面组件，用于查看 Codex 剩余额度、本机 token 处理量和当前任务状态。它直接连接本机 `codex app-server`，不抓取网页，也不读取或复制登录凭据。

![Codex Quota Monitor 界面](docs/screenshot.png)

> 这是社区项目，并非 OpenAI 官方产品。

## 功能

- 显示 5 小时额度和周额度的剩余百分比、完整重置时间与秒级倒计时
- 当账户未返回 5 小时窗口时自动隐藏该栏，以周额度作为主仪表
- 统计本机今日 token 处理量与本机保留会话累计处理量
- 红灯等待处理、黄灯工作中、绿灯已完成、暗灯空闲四态提示
- 30 秒、1 分钟、2 分钟或 5 分钟自动刷新，并支持手动刷新
- 500×224 像素暗色悬浮界面、置顶、拖动、最小化和单实例运行
- 当前用户开机自启动开关，无需管理员权限
- 专属窗口、任务栏、可执行文件和快捷方式图标

## 工作原理与隐私

额度数据来自本机 `codex app-server --stdio` 的 `account/rateLimits/read`。程序复用当前已登录的 Codex 会话，但不会读取、上传或复制 `auth.json`。

token 统计来自本机 `.codex/sessions` 与 `.codex/archived_sessions` 中 Codex 写入的累计计数。它会随本机任务日志更新；只有本机会话不可用时才回退到可能延迟的 `account/usage/read`。

- “本机今日”按 Windows 本地自然日计算各会话累计计数的增量
- “本机累计”只包括当前电脑仍保留的 Codex 会话，不含其他设备、云端任务或已删除会话
- 数值使用日志中的 `total_tokens`，包含输入、缓存输入和输出，用于反映模型处理量，不等同于账单计费 token

除 Codex CLI 自身与本机文件外，本工具不向第三方服务发送数据。

## 安装与运行

### 使用发布包（推荐）

1. 从 GitHub Releases 下载 `CodexQuotaMonitor-*-win-x64.zip` 并完整解压。
2. 确保已安装并登录 Codex CLI，且桌面进程能在 `PATH` 中找到 `codex`：

   ```powershell
   npm install --global @openai/codex
   codex login
   ```

3. 双击 `启动Codex额度.cmd` 或 `CodexQuotaMonitor.exe`。
4. 在固定的解压目录中安装任务状态 Hook：

   ```powershell
   powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-CodexHooks.ps1
   ```

5. 重启 Codex，在 CLI 中运行 `/hooks`，逐条检查并信任 `CodexQuotaMonitor.exe status ...` 命令。未完成信任时，Codex 会按安全策略跳过命令，交通灯将保持暗灯。
6. 需要开机运行时，勾选组件设置中的“开机启动”。

发布包为 Windows x64 自包含版本，不要求另行安装 .NET Runtime。如果 `codex` 不在 `PATH`，可在启动前设置 `CODEX_EXECUTABLE` 为 `codex.exe` 的完整路径。

### 从源码运行

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)：

```powershell
dotnet run --project .\CodexQuotaMonitor\CodexQuotaMonitor.csproj
```

构建与发布：

```powershell
dotnet build .\CodexQuotaMonitor\CodexQuotaMonitor.csproj -c Release -warnaserror
dotnet publish .\CodexQuotaMonitor\CodexQuotaMonitor.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o .\publish
```

## 启用四态交通灯

`Install-CodexHooks.ps1` 会把九个事件合并到 `%USERPROFILE%\.codex\hooks.json`，不会覆盖其他 Hook；已有文件会先备份。每个 Hook 会通过隐藏的 Windows PowerShell 进程调用组件的无窗口 `status` 命令。显式指定 PowerShell 可以避免 Codex 当前 Windows shell 不同导致的引号和可执行文件路径解析问题。若要移除：

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\Install-CodexHooks.ps1 -Uninstall
```

需要手工配置时可参考 `hooks.windows.example.toml`。无论用哪种方式，首次安装或命令发生变化后都必须重启 Codex，并在 `/hooks` 中重新检查和信任。

默认映射如下：

| Codex 事件 | 状态 | 显示 |
| --- | --- | --- |
| `PermissionRequest` | Waiting | 红灯 · 等待处理 |
| `UserPromptSubmit`、`PreToolUse`、`PostToolUse` | Working | 黄灯 · 工作中 |
| `SubagentStart`、`SubagentStop` | Working | 黄灯 · 主任务仍在继续 |
| `Stop` | Done | 绿灯 · 可以验收 |
| `SessionStart`、`SessionEnd`、手动清除 | Idle | 暗灯 · 空闲待命 |

也可以直接调用无窗口状态命令：

```powershell
.\CodexQuotaMonitor.exe status waiting
.\CodexQuotaMonitor.exe status working
.\CodexQuotaMonitor.exe status done
.\CodexQuotaMonitor.exe status idle
```

Codex Hook 先把实时灯态写入 `%TEMP%\CodexQuotaMonitor\activity-state.json`；运行中的窗口每秒轮询，并把更新后的状态提升到 `%LOCALAPPDATA%\CodexQuotaMonitor\activity-state.json`。这样既兼容 Hook 的工作区沙箱，也让正常桌面进程使用稳定的用户数据目录。事件审计保存在临时目录的 `hook-events.log`，只包含时间、事件名和状态，便于区分“Codex 没有触发 Hook”和“组件显示异常”。Done 保留 10 分钟、Working 最长保留 2 小时，过期后自动回到 Idle，避免异常退出后一直亮灯。

## 测试

编译后可运行处理器四态与九事件映射回归：

```powershell
.\scripts\Test-TrafficLight.ps1
.\scripts\Test-HookMapping.ps1
.\scripts\Test-HookInstaller.ps1
```

这些脚本验证 `CodexQuotaMonitor.exe status ...` 的状态写入，不代替 Codex Hook 引擎验收。安装或修改 Hook 后，还应重启 Codex、在 `/hooks` 中完成信任，并运行一次真实任务；`%TEMP%\CodexQuotaMonitor\hook-events.log` 应出现类似以下顺序：

```text
SessionStart       Idle
UserPromptSubmit   Working
PermissionRequest  Waiting   # 仅在需要授权时
Stop               Done
SessionEnd          Idle
```

诊断额度和 token 数据源：

```powershell
dotnet run --project .\CodexQuotaMonitor.Probe\CodexQuotaMonitor.Probe.csproj
dotnet run --project .\CodexQuotaMonitor.Probe\CodexQuotaMonitor.Probe.csproj -- --local-only
```

GitHub Actions 会在每次 push 和 pull request 时以警告即错误模式构建，并验证自包含 Windows 发布过程。

## 兼容性与限制

- 当前发布目标为 Windows x64、.NET 8/WPF。
- Codex app-server 是随 Codex 提供的本机接口，字段可能随版本变化。客户端兼容已知百分比字段、秒/毫秒 Unix 时间戳及 ISO 时间，并按 `windowDurationMins` 识别 5 小时和周窗口。
- 读取失败时界面保留上一次成功数据并显示错误；不会把过期数据伪装成新数据。
- 交通灯依赖 Codex Hooks。未安装、未重启 Codex 或未在 `/hooks` 中信任时，额度和 token 仍可正常显示，但任务灯会保持暗灯。

## 致谢

四态交通灯和紧凑仪表布局受 macOS 项目 [langkonzil/codex-traffic-light-mxp](https://github.com/langkonzil/codex-traffic-light-mxp) 的产品思路启发；本项目针对 Windows 使用 WPF 独立实现。

## 许可证

[MIT](LICENSE)
