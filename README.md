# Windows 桌面工具集（历史合并快照）

> **维护说明：八个项目现在分别发布在独立仓库中。**本仓库保留旧合并快照作历史参考，不再作为八个项目的共同发布入口；新版本、问题反馈和单项目构建请转到对应仓库：
> - [omp 监工与救援](https://github.com/zengps/omp-monitor)
> - [Claude 监工与救援](https://github.com/zengps/claude-monitor)
> - [omp 桥接](https://github.com/zengps/omp-bridge)
> - [升级中心](https://github.com/zengps/upgrade-center)
> - [平板 USB 联网](https://github.com/zengps/tablet-usb)
> - [校园网重连](https://github.com/zengps/campus-network)
> - [旧版出口台面](https://github.com/zengps/exitboard-legacy)
> - [新版出口台面](https://github.com/zengps/exitboard-new)

本仓库记录拆分前的可审阅源码，不是本机环境备份；运行配置、凭据、服务数据和会话日志不随旧版清单自动纳入新项目。

| 入口 | 构建参数 | 从仓库根目录启动 |
| --- | --- | --- |
| [omp 监工与救援](omp-monitor/README.md) | `omp` | `omp-monitor/bin/OmpMonitor.exe` |
| [Claude 监工与救援](claude-monitor/README.md) | `claude` | `claude-monitor/bin/ClaudeMonitor.exe` |
| [omp 桥接](omp-bridge/README.md) | `bridge` | `omp-bridge/bin/OmpBridge.exe` |
| [升级中心](upgrade-center/README.md) | `upgrade` | `upgrade-center/bin/UpgradeCenter.exe --startup` |
| [平板 USB 联网](tablet-usb/README.md) | `tablet` | `tablet-usb/bin/TabletUsb.exe` |
| [校园网重连](CampusNetwork/README.md) | `campus` | `CampusNetwork/bin/CampusNet.exe` |
| [出口台面](exitboard/legacy.md) | `legacy` | `exitboard/bin/ExitBoard.exe` |
| [新出口台面](exitboard/new.md) | `new` | `exitboard/bin/ExitBoard-New.exe --instance new` |

## 在 Windows 构建

使用 Windows 10/11、.NET Framework 4.8 自带的 C# 编译器及 PowerShell 7.2 或更高版本。请在**单独的源码目录**构建，不要覆盖已部署的程序。

```powershell
pwsh -NoProfile -File .\build.ps1
pwsh -NoProfile -File .\init-local.ps1
```

第一条编译八个入口，不运行程序。只编译一项可追加 `-Target omp` 等表中参数。第二条只复制缺失的示例配置，不改系统、不修改已有配置。启动前务必核对路径及依赖；部分原有脚本默认使用 D:\APP 或 E:\npm-global，请按实际安装位置调整。构建成功不意味着已接入网关、校园网络或 USB 设备。

## 运行与隐私

- 两个监工默认试运行。先核对状态和作用对象，再自行决定是否启用自动操作。配置外部裁判后，部分会话文本可能被发送给配置的服务。
- 两套出口台面共享 `exitboard/src` 和 Python 后端，入口、参数、数据与发布目标不同。请勿直接双击不带参数的新版 EXE。
- 实际账号、密钥、订阅、设备序列号、会话、屏幕记录、日志、运行库和第三方客户端均不随仓库发布。测试终端文本为合成样例。软件与网关卡片使用独立绘制的字母图标。
- `DesktopStartup/` 为共享源码；`any/scripts/` 仅含出口构建与校验依赖；Claude 会话查看器来源和许可见 [第三方说明](claude-rescue/NOTICE.md)。
