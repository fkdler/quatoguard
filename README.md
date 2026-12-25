# Codex Quota Guard

Codex Quota Guard 面向 Windows 上的本地 Codex 会话。项目旨在把客户端可见的剩余额度和重置时间提供给模型，让模型结合原任务目标安排工作，并降低额度突然耗尽时丢失进度的风险。

当前为开发预览，需 Node.js 22 或更高版本，以及已用 ChatGPT 登录的 Codex。在 PowerShell 中运行 `node src/cli.mjs --help` 查看命令。Windows 安装入口见 [setup-windows.ps1](scripts/setup-windows.ps1)。

安装脚本使用 Windows 自带的 .NET Framework 编译托盘程序。打开本地 Codex 后，受信任的 Hook 会在提交消息或工具完成时唤起监控。没有对话活动时，Windows 计划任务每分钟检查一次。最后一个本地 Codex 进程退出后，托盘和监控会一起退出。

在通知区域（含隐藏图标）单击 Q 图标查看余额和采样时间。绿色表示数据正常，橙色表示余额偏低或数据待更新，红色表示采样失败或监控已退出。手动选择「退出监控」并确认后，现有客户端保持暂停。新启动 Codex 进程时自动恢复。
