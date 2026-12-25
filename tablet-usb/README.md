# 平板 USB 联网

查看连接、运行日志和故障提示。暂停仅影响本次插线；登录联网登记与当前连接分开。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target tablet
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\tablet-usb\bin\TabletUsb.exe
```

## 使用前请确认

默认部署到 D:\APP\Android\tablet-usb，配套 platform-tools、PowerShell 7.2+。模块面向兼容的已授权 Android 设备，需要 Magisk、USB 调试与 Windows ICS。不要在不支持的机型安装模块。--startup 是真实联网操作，不是离线测试。
