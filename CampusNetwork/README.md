# 校园网重连

启动器打开 tkinter 页面，查看网络状态与守护进程，按需手动修复。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target campus
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\CampusNetwork\bin\CampusNet.exe
```

## 使用前请确认

需带 tkinter 的 Python 3.11+，默认解释器 D:\APP\Python\pythonw.exe。先在 data/config.json 写入获授权的门户地址、接入点编号、接口与无线配置名。示例使用文档地址和虚构 SSID，未包含账号。凭据仅在本机界面录入并使用 Windows DPAPI 保存；不要复制 secret.bin。登录、守护、自检可能访问真实网络，修复可能切换 Wi-Fi 或注销后重连。
