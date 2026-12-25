# Claude 监工与救援

查看 Claude Code 会话、筛选与详情，选择统计范围。接管前应确认原窗口身份与目录。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target claude
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\claude-monitor\bin\ClaudeMonitor.exe
```

## 使用前请确认

需要同级 claude-rescue、D:\APP\ClaudeCode 下的 Node 与启动器。控制台与登录自启依赖本机已有的 Windows 任务；缺少任务时可先看会话。安装停止任务的脚本仅供管理员人工核对后使用。示例不含服务密钥，默认试运行，不授权执行接管。
