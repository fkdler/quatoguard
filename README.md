# Codex Quota Guard

Codex Quota Guard 面向 Windows 上的本地 Codex 会话。项目旨在把客户端可见的剩余额度和重置时间提供给模型，让模型结合原任务目标安排工作，并降低额度突然耗尽时丢失进度的风险。

当前为开发预览，需 Node.js 22 或更高版本，以及已用 ChatGPT 登录的 Codex。在 PowerShell 中运行 `node src/cli.mjs --help` 查看命令。Windows 安装入口见 [setup-windows.ps1](scripts/setup-windows.ps1)。
