# omp 监工与救援

查看会话、监工状态与裁判统计。无参只打开控制页；后台执行与 Windows 登录自启相互独立。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target omp
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\omp-monitor\bin\OmpMonitor.exe
```

## 使用前请确认

需要系统 Node.js（C:\Program Files\nodejs）、同级 claude-monitor 下的统计和读屏助手，以及实际安装的 OMP。可选的 Orca 集成需要对应 CLI 和扩展。示例配置为试运行，关闭自动救援与远端裁判。空白屏幕仅观察，不根据一条旧错误反复补发。保持 EXE 与同名 .config 一起部署。
