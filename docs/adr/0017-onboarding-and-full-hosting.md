# ADR-0017：初始化引导与 WSL 全盘托管

- 状态：Accepted

## 背景

WSLCC 此前只能被动检测 wslc：`HomeViewModel` 有一组静态指引文案，`WslcInstallService` 仅支持 `wsl --update` 升级。用户需要自己完成 WSL 的安装、系统组件启用、数据搬迁与备份，程序无法形成闭环。

本次引入两档托管模式，并把初始化引导**嵌入主程序**（不另开独立窗口）：

- **管理已安装程序**：只检测与展示状态，不接管安装/卸载。
- **全盘托管**：由程序负责安装、升级、卸载、系统组件启用、数据迁移与备份恢复。

## 决策

### 1. 引导嵌入主窗口

引导实现为 `Pages/OnboardingPage`，通过 `MainWindow.NavFrame` 导航呈现，与其它页面共用同一窗口、标题栏与导航。启动时由 `App.ShowOnboardingIfNeededAsync` 判断是否进入该页。

**完成判定**：只有「完整走完流程」才写入 `app.onboardingCompleted=1`。

- 「稍后再说」只记录托管模式，不标记完成，下次启动继续引导。
- 全盘托管下若环境未就绪，点「完成」会弹提示且不标记完成。
- 设置页提供「重新运行初始化引导」，重置标记并立即跳转。

### 2. 生命周期状态机

`WslcProvisioningService` 输出 `WslcLifecycleStage`：`NotInstalled / RebootRequired / Degraded / Installed / Running`。判定依据为包是否存在、系统组件是否启用、会话管理器是否可达、数据面命令是否可用。

### 3. 安装源：官方命令优先，MSI 兜底

按官方 `src/windows/inc/wsl.h` 的实参定义实现：

- 安装：`wsl --install --no-distribution --no-launch`，失败再试 `--web-download`，最后回退 GitHub Release 的 `wsl.<ver>.0.x64.msi` 静默安装。
- 升级：`wsl --update`，失败再试 `--update --web-download`，最后回退 MSI。
- 卸载：`wsl --uninstall`；MSI 安装的实例没有该路径，改为按注册表 `DisplayName = 'Windows Subsystem for Linux'` 找到 ProductCode 走 `msiexec /x`。
- 系统组件：`dism /online /enable-feature /featurename:<name> /all /norestart`。

### 4. 提权执行器

新增 `ElevatedRunner`：以 `Verb=runas` 启动隐藏窗口的 powershell，把目标命令的 stdout/stderr 与退出码重定向到临时文件后读回，避免依赖控制台窗口。用户取消 UAC（Win32 1223）单独识别为可读错误。

### 5. 数据管理

`WslcDataManagementService` 提供盘点、迁移、备份、恢复、孤儿清理。

存储根按官方语义解析：`storagePath` 缺省为 `%LOCALAPPDATA%`，会话 VHDX 位于 `<storagePath>\wslc\sessions\<session>\storage.vhdx`。原实现误把基目录当成「会话目录的父级」，导致默认配置下永远盘点不到数据，本次修正为直接读 `settings.yaml` 的 `storagePath` 作为基目录。

迁移按官方 `WSLCUserSettings.cpp` 的原文语义实现（原文明确：「修改 storagePath 不会移动已有存储，旧位置保留，新路径创建空会话」），因此本程序主动做复制：

1. 拒绝目标为重解析点（junction/符号链接），与 ADR-0014 的 RedirectionGuard 结论一致。
2. 逐会话复制 `storage.vhdx`，**复制后校验字节数**，不一致即中止且不改配置。
3. 校验通过才更新 `settings.yaml` 的 `storagePath` 与本地配置。
4. 原数据保留，由用户确认后自行删除。

备份把全部会话 VHDX 与 `settings.yaml` 复制到时间戳目录并校验大小；恢复反向写回。

### 6. 健康检查的判据来自官方实现

`SessionTasks.cpp` 中 `info --format json` 的注释明确：「JSON 文档不能部分输出，因此服务不可达时整条命令失败」。据此把「`info` 成功但 `list` 失败」作为会话虚拟机残留的可靠信号（对应 ADR-0015 记录的环境阻塞），比字符串匹配更可靠。

### 7. 修正重启误报

初版用 `PendingFileRenameOperations` 判断「需要重启」，实测该键被 EdgeUpdate 写入（`C:\Program Files (x86)\Microsoft\EdgeUpdate\...`），导致 WSL 已卸载时仍报 `RebootRequired=True`。改为只看 `WinSxS\pending.xml`、CBS `RebootPending`/`RebootInProgress`、WindowsUpdate `RebootRequired` 四类与组件更新相关的标记。

### 8. 修正 `--restart` 与 `--rm` 冲突

官方 `ContainerRunCommand.cpp` / `ContainerCreateCommand.cpp` 均校验：`--rm` 与 `--restart` 同时出现且值不为 `no` 时报冲突错误。`BuildRunArgs` 增加该判断，冲突时不注入 `--restart`。

### 9. 卸载删除数据的边界

「卸载并删除容器数据」初版直接删 `%LOCALAPPDATA%\wslc` 与默认存储路径。存储根改为官方默认 `%LOCALAPPDATA%` 后，后者等同于整个用户本地目录，会误删大量无关数据。现改为：只删 `%LOCALAPPDATA%\wslc`，以及自定义 `storagePath` 下的 `<storagePath>\wslc`，且必须通过「非盘符根、非 LocalAppData/AppData/用户目录/Windows」白名单校验。

### 10. 设置页子分类面板的绑定崩溃

设置子页初版用 `x:Load` 延迟加载各分类面板。面板卸载时生成的 `obj` 控件引用被置空，但 `SelectedIndex` / `SelectedValue` 的 TwoWay 属性回调仍在挂起状态，切回或切走时回调读空引用抛 `NullReferenceException`（本机 `app-crash.log` 实测两次，栈落在 `SettingsPage.UpdateTwoWay_*_SelectedValue`）。改用 `Visibility` + `BoolToVis` 控制显示，控件常驻、引用不再被回收。

## 后果

- 正面：从「装 WSL」到「备份恢复」可在程序内闭环；引导嵌入主窗口，交互一致；所有 CLI 契约来自官方源码而非记忆或本地帮助。
- 负面：安装/卸载/组件启用每次都要 UAC，无法静默；启用系统组件后必须重启，程序只能提示不能代办。
- 已知限制：会话虚拟机残留（WSL 侧缺陷）只能检测并提示重启，程序无法自愈。

## 官方依据（2026-12-14 核对 microsoft/WSL @ 3.0.5）

- `src/windows/inc/wsl.h`：`--install`、`--no-distribution`、`--no-launch`、`--web-download`、`--update`、`--uninstall` 宏定义。
- `src/windows/wslc/arguments/ArgumentDefinitions.h`：`cap-add`、`cap-drop`、`ipv6`、`network-alias`、`restart` 均 `NO_ALIAS`。
- `src/windows/wslc/arguments/SpecParsing.cpp`：`restart` 仅接受 `no`/`always`，`on-failure`/`unless-stopped` 抛「不支持」。
- `src/windows/wslc/tasks/SessionTasks.cpp`：`info --format json` 的字段结构与失败语义。
- `src/windows/common/wslc/settings/WSLCUserSettings.cpp`：`storagePath` 不迁移已有数据的官方说明。
