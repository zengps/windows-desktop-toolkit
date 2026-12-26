# 新出口台面

独立出口编排、订阅与运行状态，使用单独的配置目录。启动必须保留 --instance new。

## 构建与启动

从仓库根目录执行：

```powershell
pwsh -NoProfile -File .\build.ps1 -Target new
```

核对依赖、按[首页说明](../README.md)准备本机配置后再使用：

```powershell
.\exitboard\bin\ExitBoard-New.exe --instance new
```

## 使用前请确认

需要单独准备受信任的 mihomo 核心，按实际部署初始化独立后台并设置与其他实例不冲突的端口（例如从 38081 开始）。新实例使用 %LOCALAPPDATA%\ExitBoard-New。发布到新出口只处理独立实例。

## 发布失败保护

核心明确拒绝新配置时，台面恢复文件并只读核对旧出口，不重复重载。若请求结果不明，会尝试回载旧配置；无法确认时保留 `work/apply-*` 备份。旧备份不要删除，也不要连续重试。

## 共用依赖

需要 D:\APP\Python\python.exe。先安装 `python -m pip install -r exitboard/requirements.txt` 中列出的依赖。请保留同级 `any/scripts`。旧版配置校验另需 Bun。订阅导入、延迟和 IP 检测可能联网；首次运行不要把真实配置作为测试夹具。

[旧出口](legacy.md) · [新出口](new.md)
