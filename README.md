# Codex Quota Guard

Codex Quota Guard 面向 Windows 上的本地 Codex 会话。项目旨在把客户端可见的剩余额度和重置时间提供给模型，让模型结合原任务目标安排工作，并降低额度突然耗尽时丢失进度的风险。

当前为开发预览，需 Node.js 22 或更高版本，以及已用 ChatGPT 登录的 Codex。在 PowerShell 中运行 `node src/cli.mjs --help` 查看命令。Windows 安装入口见 [setup-windows.ps1](scripts/setup-windows.ps1)。

安装脚本使用 Windows 自带的 .NET Framework 编译托盘程序。打开本地 Codex 后，受信任的 Hook 会在提交消息或工具完成时唤起监控。没有对话活动时，Windows 计划任务每分钟检查一次。最后一个本地 Codex 进程退出后，托盘和监控会一起退出。

在通知区域（含隐藏图标）单击 Q 图标查看余额和采样时间。绿色表示数据正常，橙色表示余额偏低或数据待更新，红色表示采样失败或监控已退出。手动选择「退出监控」并确认后，现有客户端保持暂停。新启动 Codex 进程时自动恢复。

## 安装与更新

将项目解压到长期保留的目录，在该目录打开 PowerShell。安装和原地更新使用同一条命令。

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -File .\scripts\setup-windows.ps1
```

首次安装后，在新的 Codex CLI 会话里用 `/hooks` 检查并信任 Quota Guard 的 Hook。运行 `node src/cli.mjs status` 查看最近的采样。卸载时在安装命令末尾加上 `-Uninstall`。

## 额度提醒与免打扰

默认在剩余 20% 时同步余额、重置时间、采样时间和近期变化。工具完成后，剩余 10% 时提示模型评估剩余工作并考虑提前汇报进度，5% 及以下时强调保存进度，由模型结合原任务和重置时间决定是否继续。临界区跨过 3%、1%、0% 时可在同一回合再次提醒。用户提交消息时只提供额度信息。

临界区默认约每 22 秒采样一次，最短间隔为 15 秒。模型在采样后的适用 Hook 事件收到提醒。托盘卡片可静音本次额度窗口，也可从 Q 图标的「额度窗口免打扰」菜单分别静音或恢复 5 小时和每周窗口。静音同时关闭该窗口的弹窗和模型提醒，余额显示和恢复记录继续更新。窗口重置后自动恢复。缺少账号标识、窗口时长或重置时间时，静音选项不可用。
