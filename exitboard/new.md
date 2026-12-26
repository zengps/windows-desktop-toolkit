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

## 双核心切换（独立演练，不接管桌面发布）

Python 3.11+，先安装下方依赖。可先在 PowerShell 将 `$env:EXITBOARD_REAL_CORE_SMOKE` 设为 `1`、`$env:EXITBOARD_TEST_CORE` 指向可信的 mihomo，执行 `python -m unittest discover -s exitboard -p test_exit_switch.py -v`。测试使用两份临时程序和本机回环流量，不连接真实订阅。

`python exitboard/switch_console.py --plan 方案.json --initial blue` 在前台开新的回环入口；**不启动、重载或停止核心，不改客户端设置**。两个实例须另行准备独立目录、控制端口、DNS 和出口端口。启动、切换、检查、回切及解除保护会逐出口 GET 指定的 HTTPS 地址；请先确认探测授权和容量。仅本机演练允许 HTTP 127.0.0.1。

本地 JSON 方案：`first_port` 是入口起始端口，可另设 `alternate_port`；`probe_url` 为无参数、无凭据的探测地址；`blue` 和 `green` 各含 `home`（独立实例绝对目录）、`first_port`（该核心的首个出口端口）、`expect`（按出口顺序排列的完整响应短文本数组，如各自预期的出口 IP）。全部端口段互斥，数组长度需覆盖各自全部监听。只返回通用成功标识不能证明出口正确；多条线路共用 IP 时需另核对路由。不要上传方案或运行数据。

- 保留旧端口，确认新入口可用后逐个迁移客户端。`status` 显示活动核心、回切目标和经入口的连接数，不包括直连。`promote green` 复核两侧进程、监听和实测响应，一组不符即不切换。仅新 TCP 连接改道，HTTP/2、CONNECT、SSE 旧连接继续使用原通道。连接池长期复用时，可在客户端更换到同序号的另一组入口，促使旧池退役。
- `check` 主动实测并在故障时尝试回切；`rollback` 手动回切。后端拨号失败且尚未转发时会自动尝试已验证的回切目标，不重放已发送的数据。不会自动定时联网，不能救回已断开的流。
- 确认不再有客户端直连旧端口，再执行 `detach blue`。仅当旧连接归零、当前端复验通过且旧进程未见直连时解除回切。**瞬时检查不防止新直连，也不会停机。** 维护前还要核实所有消费者完成迁移。维护完成后可用 `promote blue` 反向切换。
- 退出前先迁离入口；`quit` 或标准输入结束会停止接收并等已有连接结束。此工具不随桌面自动恢复，未托管的前台进程不宜用作常驻生产入口。

## 共用依赖

需要 D:\APP\Python\python.exe。先安装 `python -m pip install -r exitboard/requirements.txt` 中列出的依赖。请保留同级 `any/scripts`。旧版配置校验另需 Bun。订阅导入、延迟和 IP 检测可能联网；首次运行不要把真实配置作为测试夹具。

[旧出口](legacy.md) · [新出口](new.md)
