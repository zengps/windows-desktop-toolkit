# 出口台面

管理旧出口，默认端口 18081–18090。编辑和生成候选不等于应用到 Clash。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target legacy
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\exitboard\bin\ExitBoard.exe
```

## 使用前请确认

旧版使用现有 Clash Verge 环境。确认应用会改写配置并重载，可能中断活动连接。不要把新实例的后台、订阅或草稿复制到旧实例。

## 共用依赖

需要 D:\APP\Python\python.exe。先安装 `python -m pip install -r exitboard/requirements.txt` 中列出的依赖。请保留同级 `any/scripts`。旧版配置校验另需 Bun。订阅导入、延迟和 IP 检测可能联网；首次运行不要把真实配置作为测试夹具。

[旧出口](legacy.md) · [新出口](new.md)
