# Codex Quota Guard

Codex Quota Guard 面向 Windows 上的本地 Codex 会话。项目旨在把客户端可见的剩余额度和重置时间提供给模型，让模型结合原任务目标安排工作，并降低额度突然耗尽时丢失进度的风险。

当前为开发预览，需 Node.js 22 或更高版本，以及已用 ChatGPT 登录的 Codex。在 PowerShell 中运行 `node src/cli.mjs --help` 查看命令。Windows 安装入口见 [setup-windows.ps1](scripts/setup-windows.ps1)。

安装脚本使用 Windows 自带的 .NET Framework 编译托盘程序。打开本地 Codex 后，受信任的 Hook 会在提交消息或工具完成时唤起监控。没有对话活动时，Windows 计划任务每分钟检查一次。最后一个本地 Codex 进程退出后，托盘和监控会一起退出。

在通知区域（含隐藏图标）单击 Q 图标查看余额和采样时间。绿色表示数据正常，橙色表示余额偏低或数据待更新，红色表示采样失败或监控已退出。手动选择「退出监控」并确认后，现有客户端保持暂停。新启动 Codex 进程时自动恢复。

## 安装与更新

解压项目，在解压目录打开 PowerShell。首次安装和更新使用同一条命令。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
```

安装成功后，运行文件和卸载快捷方式位于 `%LOCALAPPDATA%\Codex Quota Guard\<实例编号>\`，可以删除解压目录。首次安装或从旧版迁移后，在所用 Codex 客户端中检查并信任 Quota Guard 的 Hook（CLI 可用 `/hooks`）。保留源码时，可在项目根目录运行 `node src/cli.mjs probe` 测试额度读取，或用 `node src/cli.mjs status` 查看最近的后台采样。

## 卸载

双击项目根目录的 **Uninstall.cmd**。如果已删除解压目录，在资源管理器地址栏输入 `%LOCALAPPDATA%\Codex Quota Guard`，打开对应实例目录，双击 **Uninstall Quota Guard** 快捷方式。快捷方式会使用安装时记录的 Codex 主目录，适合安装了多个实例的用户。卸载时需保留 Node.js。

卸载会移除该实例的 Hook、计划任务、托盘和运行文件，保留其他 Hook、提醒设置和恢复记录。使用自定义主目录时，也可运行安装命令并追加 `-Uninstall -CodexHome "你的 Codex 主目录"`。

**旧版已删源码**的用户可以重新解压新版，直接双击 `Uninstall.cmd`。只要原计划任务仍在，卸载程序就能从中找回旧的 Hook 路径。也可以直接运行新版安装命令，迁移到独立的运行目录。

## 自动选择 Codex

Windows 用户可以只安装 Codex CLI、VS Code 的 OpenAI Codex 扩展或自带本地 Codex 的 ChatGPT 桌面版中的任意一种。使用默认设置时，QG 按以下顺序查找程序，找到可用版本后就停止搜索。

1. 按 `PATH` 顺序查找 `codex.exe` 或 npm 的 Codex 入口，再检查 `%APPDATA%\npm`。
2. 检查当前用户的 VS Code、VS Code Insiders 默认扩展目录，优先尝试较新的 OpenAI 扩展。
3. 通过 Windows 查询当前用户安装的 `OpenAI.Codex` 应用包，使用其中的 `app\resources\codex.exe`。

程序无法启动、初始化失败或接口参数不兼容时，QG 会尝试下一个候选项。登录、网络或工作区路由出错时，本次采样会停止。所有候选项使用同一个 `CODEX_HOME`。桌面版需包含可独立启动的 App Server。

`probe` 和 `status` 输出的 `codexSource` 标明这次使用的来源（`path`、`npm`、`vscode`、`desktop` 或 `configured`）。若要固定程序，在 `CODEX_HOME\quota-guard\settings.json`（默认位于 `%USERPROFILE%\.codex\quota-guard`）把 `codexExecutable` 设为 `codex.exe` 或 npm 的 `codex.js` 绝对路径。设回 `null` 即可恢复自动选择，下一次采样生效。

## 额度提醒与免打扰

默认在剩余 20% 时同步余额、重置时间、采样时间和近期变化。通过托盘「模型干预模式」菜单可随时热切换三种档位（立即生效，无需重启）：**提醒模式**（仅同步数据、不干预节奏）、**默认模式**（低额度避免新开大阶段，临界 ≤5% 优先安全收尾，收尾或暂停时向用户说明收尾计划）、**尝试阻止**（低额度仅完成当前最小步骤，临界 ≤5% 强约束停止新工作并立即交接）。临界区跨过 3%、1%、0% 时可在同一回合再次提醒。用户提交消息时只提供额度信息。

临界区默认约每 22 秒采样一次，最短间隔为 15 秒。模型在采样后的适用 Hook 事件收到提醒。托盘卡片可静音本次额度窗口，也可从 Q 图标的「额度窗口免打扰」菜单分别静音或恢复 5 小时和每周窗口。静音同时关闭该窗口的弹窗和模型提醒，余额显示和恢复记录继续更新。窗口重置后自动恢复。缺少账号标识、窗口时长或重置时间时，静音选项不可用。
