# 升级中心

统一查看五个组件的更新与日志。--startup 仅开面板，普通无参启动会申请管理员权限并检查版本。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target upgrade
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\upgrade-center\bin\UpgradeCenter.exe --startup
```

## 使用前请确认

需要 PowerShell、npm、WinGet 以及相应软件。部署目录默认 D:\APP\upgrade-center。核对各 worker 的安装路径和可选代理，确认版本与备份后再执行升级。自动计划与登录打开窗口是独立操作。
