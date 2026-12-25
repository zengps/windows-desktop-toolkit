# omp 桥接

查看会话工作台、候选网关与诊断。选择卡片只预览；切换和重启可能中断在途请求。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target bridge
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\omp-bridge\bin\OmpBridge.exe
```

## 使用前请确认

运行依赖 Windows WMI、配置中的 Python、已有网关和本地服务配置。公开版以 gateway.example.invalid 代替私人服务域名，配置前不得切换到此目标。AXO 本地适配脚本在 payload 下；AxonHub 和 Octopus 外部服务适配器、个人前台扩展及服务数据库不在包中。请只接入自己有权使用的网关。
