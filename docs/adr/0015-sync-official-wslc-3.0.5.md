# ADR-0015：跟进官方 WSL / wslc 3.0.5

- 状态：Accepted

## 背景

官方于 2026-11-03 发布稳定版 **WSL 3.0.5**（本机 `wslc 3.0.5.0`，内核 `6.18.58.1-1`）。项目此前同步到 3.0.1（ADR-0012）。3.0.5 相对 3.0.1 补齐了一批 wslc CLI 与 SDK 能力：

1. **容器能力集**：`wslc run` / `create` 新增 `--cap-add`、`--cap-drop`（CLI 与 SDK 同时支持）。
2. **重启策略**：`wslc run` / `create` 新增 WSLC 托管的 `--restart`，仅支持 `always` 与 `no`。
3. **网络 IPv6**：`wslc network create` 新增 `--ipv6`。
4. **SDK 网络支持**：`Microsoft.WSL.Containers` 新增 `ContainerNetwork` / `NetworkInfo` / `NetworkSettings` / `NetworkFlags` 与 `CreateNetwork` / `DeleteNetwork` / `GetNetworks`。
5. **其他**：`wslc exec` 事件、镜像事件；网络可按 名称/ID/ID 前缀 引用；`wslc image import` 未给 tag 时默认 `latest`。

另注：**3.1.0** 已于 2026-12-11 发布，但标记为 `prerelease`，`wsl --update` 稳定通道不会安装它，故本次以 3.0.5 为对齐目标（本机 `wsl --update` 亦报告已是最新）。

## 决策

- **SDK 包**：`Microsoft.WSL.Containers` 从 3.0.1 升级到 3.0.5，`scripts/fetch-wslc-sdk.ps1` 默认版本同步为 3.0.5（build/publish/CI 均无参调用该脚本，随之统一）。
- **API 兼容性核对**：对 3.0.1 与 3.0.5 的 `wslcsdkcs.dll` 公共元数据做差异比对，结论为**纯新增、无删除**；`WslcApiHost` 现有调用（`WslcService`、`Session`、`SessionSettings`、`PullImageOptions`、`GetImages`、`DeleteImage`、`Terminate`）在 3.0.5 上不变。SDK 升级后整库构建 0 警告 0 错误。
- **能力门控**：`WslcCapabilities` 新增 `ContainerCapabilities`、`ContainerRestartPolicy`、`NetworkIpv6`，最低版本均为 3.0.5；低于该版本时按现有策略静默降级（不注入无效参数）。
- **容器创建/运行**：`ContainerCreateOptions` 增加 `CapAdd` / `CapDrop` / `Restart`；`BuildRunArgs` 在门控通过时追加 `--cap-add` / `--cap-drop` / `--restart`。容器创建表单高级区新增「Linux 能力授予 / 移除」文本框与「重启策略」下拉（默认 / always / no）。
- **Compose**：`restart` 字段不再一律标注「不支持」。`always` / `no` 直接透传 `--restart`；`on-failure` / `unless-stopped`（3.0.5 不支持，3.1.0 才加入）在部署结果里给出「仅支持 always/no，未应用」的说明。
- **网络**：`network create` 接入 `--ipv6`（门控 3.0.5），创建网络对话框新增 IPv6 复选框；`network connect` 的别名参数由 `--alias` 更正为 `--network-alias`（CLI 实际选项名，此前该分支因别名列表恒为空而未暴露）。
- **版本检测**：`WslcInstallService.GetStatusAsync` 改为仅统计**非 prerelease** 的 release tag。原因：3.1.0 为 prerelease，若纳入统计会提示「有 3.1.0 更新」，但一键升级走的是稳定通道 `wsl --update`，装不上 3.1.0，形成「永远提示有更新却升不上去」的死循环。此改动与 ADR-0012「升级通道改为稳定版」保持一致。

## 后果

- 正面：GUI 可用 3.0.5 新增的容器能力集与重启策略、IPv6 网络；SDK 与运行时同版本；版本检测与升级通道一致，不再误报 prerelease 更新。
- 负面：重启策略仅透传 `always`/`no`，Compose 中更细的策略（`on-failure`/`unless-stopped`）需等运行时 ≥ 3.1.0 后再评估。
- 遗留：SDK 的网络命名对象（`ContainerNetwork` 等）尚未接入 `WslcApiHost`；管理器当前网络操作统一走 CLI，备通道暂不扩展。

## 实测记录（2026-12-14）

- 本机 `wslc --version` = `3.0.5.0`；`wslc --help` 与各子命令帮助确认 `--cap-add`/`--cap-drop`/`--restart`（run/create）、`--ipv6`（network create）均存在。
- 对 `wslc.exe` 二进制提取字符串，`container list` / `images` / `stats` 的 JSON 字段名（`Names ID Image State Status Ports Command CreatedAt CreatedSince Digest Repository Size`、`CPUPerc MemPerc MemUsage PIDs Name`）在 3.0.5 中全部存在，现有解析无需调整。
- SDK 3.0.1 → 3.0.5 升级后整库构建 0 警告 0 错误。

### 环境阻塞（与本 ADR 无关，但影响端到端验证）

排查期间本机 wslc 会话 VM 进入已知僵尸状态：`wslc info` 秒回、会话管理器在，但 `wslc list` / `images` / `stats` / `run` 报 `ERROR_NOT_SUPPORTED`。这对应 microsoft/WSL#42104、#41966：wslc 会话 VM 停容器不停 VM，宿主进程退出后 VM 与会话记录脱节，只能重启 Windows 恢复；`wsl --shutdown`、`Restart-Service WslService`、`wsl --update` 均无效（已逐一实测）。容器数据面命令的端到端验证需重启后补做。
