# ADR-0016：吸收 Momomi / MechCtrl / BetterScene 的前端样式与优化

- 状态：Accepted

## 背景

WSLCC、Momomi、MechCtrl、BetterScene 为同一作者、同源技术栈的 WinUI 3 应用（`net10.0-windows10.0.26100.0`，Windows App SDK，CommunityToolkit，H.NotifyIcon）。WSLCC 已从 MechCtrl 借入 `Mini/WindowSlider.cs`、`WindowChrome.cs`、`DpiLayout.cs`、`AlwaysActiveAcrylicBackdrop.cs`，但三者在后续提交里又沉淀了一批可直接复用的前端样式与优化，WSLCC 尚未跟进。本次把这些成果吸收进来，覆盖迷你面板与主程序面板。

核对的来源（只读）与关键提交：

- MechCtrl：`Styles/ThemeResources.xaml`（语义色板 + 矢量 Slider 模板）、`App.xaml` 应用级样式；提交 `1cc6c5e`（迷你面板滑入动画 + 矢量 Slider）、`96b0e67`（内存/流畅度优化）。
- Momomi：`App.xaml` 全局样式、`CardStyle` 用 Grid 规避圆角接缝（microsoft-ui-xaml#9454）、材质延迟应用防崩；提交 `7b32ed2`、`d458d39`、`5556076`。
- BetterScene：`App.xaml` + `Styles/ThemeResources.xaml`、`Flyout/WindowSlider.cs`（VSync 同频、按行程比例、可打断）、`Services/AnimationSettings.cs`、`Services/GhostHover.cs`、`Controls/SpacedStackPanel.cs`；提交 `4088269`、`e6b6faf`、`3bdfab4`。

## 决策

### 已吸收

1. **全局样式层（新增 `Styles/ThemeResources.xaml`，并入 `App.xaml`）**
   - 半透明磁贴色板 `PanelTileBackgroundBrush` / `PanelTileStrokeBrush` / `PanelDividerBrush` / `PanelTileHoverBrush` / `PanelTilePressedBrush`，含 Default / Light / HighContrast 三套（迷你面板挂在亚克力/ Mica 上，半透明磁贴才能透出材质）。
   - `PanelCardStyle`（TargetType=Grid，圆角 8，半透明磁贴），迷你面板容器卡改用之。
   - `App.xaml` 增加：`CardStyle`（Grid，圆角 8，不透明卡片色），导航透明覆盖（`NavigationViewContentBackground` 等 6 个键置透明，让窗口材质透出内容区与导航区），`SettingsCardSpacing`，`SecondaryForegroundTextStyle` / `SecondaryForegroundIconStyle`。

2. **Grid 卡片替代 Border 卡片**：容器页卡片与迷你面板容器卡改为 `Grid` 承载背景/描边/圆角。原因：`Border` 同时设置 `CornerRadius + BorderThickness + Background` 时，框架把背景与描边拆成两个 visual，圆角处出现接缝（microsoft-ui-xaml#9454）；`Grid` 为单一 visual，圆角平滑。圆角统一为 8。

3. **迷你面板滑入动画升级（`Mini/WindowSlider.cs`）**：换用 BetterScene 的成熟实现，补齐 WSLCC 旧版缺失的能力：
   - 每帧 `DwmFlush()` 与显示器刷新率 1:1 同频，自动匹配 60/120/144/240Hz；
   - 起点取窗口**真实**位置（不再由调用方传入），可被反向操作打断并折返；
   - 时长按**主轴行程**比例缩短，并设 `MinDurationMs=140` 下限，避免短位移像瞬移；
   - 中间帧带 `SWP_ASYNCWINDOWPOS | SWP_NOSENDCHANGING`，纯位移再带 `SWP_NOSIZE`，减少每帧消息开销；
   - `timeBeginPeriod(1)` 收进动画区间。
   - 新增 `Mini/AnimationSettings.cs`：读系统「动画效果」与「动画速度」设置，关闭动画时时长归零（直接落位），尊重无障碍设置。

4. **材质延迟应用防崩**：`MainWindow.ApplyBackdropStyle` 与 `MiniWindow.ApplyBackdropStyle` 增加守卫，窗口内容 `FrameworkElement` 未加载时先挂起，`Loaded` 后按当前样式重放。原因：内容未就绪时给 `Window.SystemBackdrop` 赋值会触发框架 `RoFailFast`（`0xc000027b`，托管侧接不到），Momomi 与 BetterScene 均踩过。

5. **主窗口导航透底与页面过渡**：`NavigationView Background=Transparent`，`Frame.ContentTransitions` 加 `NavigationThemeTransition` + `EntranceNavigationTransitionInfo`，页面切换有标准入场过渡。

### 评估后未采纳（附理由）

- **矢量 Slider 模板**（MechCtrl/BetterScene 的 `ThemeResources.xaml`）：WSLCC 当前**没有任何 `Slider`**（已核实全仓无 `<Slider>`），模板属无使用者的死代码，暂不引入；将来加入滑块时再取。
- **`GhostHover` 附加属性**：WSLCC 的迷你面板图标按钮基于 `DefaultButtonStyle`，自带 hover/pressed 视觉；`GhostHover` 用于「透明底、无自带反馈」的自定义按钮，WSLCC 无此类控件，引入会成为死代码。
- **`SpacedStackPanel`**：用于「折叠但仍占位」的 `ContentPresenter`。WSLCC 中同类位置是 `InfoBar`，其关闭时会自行折叠并移除占位，未观察到间距残留，暂不引入。
- **`MemoryTrimmer`**：WSLCC 已有 `MainWindow.TrimWorkingSet`（`EmptyWorkingSet`）+ 隐藏托盘时释放页面树，已覆盖该需求。
- **统一 `PageHeader` 控件**：三个项目都有，但 WSLCC 现有页面头部已是相同的「标题 + 副标题 + 右侧动作」结构，替换属纯代码去重、无视觉变化，且需改动 10+ 页，本次不动，列为后续可选项。

## 后果

- 正面：迷你面板与主窗口统一到同一套卡片/圆角/透底视觉；迷你面板滑入滑出在高刷屏更顺、可打断、尊重系统动画设置；消除了材质设置的潜在硬崩溃路径。
- 负面：`Grid` 承载卡片后，个别卡片若依赖 `Border` 专属能力（如 `Border.Child` 单子约束）需注意；当前两处均为单一子元素，无影响。
- 遗留：矢量 Slider、`PageHeader` 统一、`GhostHover`、`SpacedStackPanel` 待有对应场景再引入。

## 实测记录（2026-12-14）

- 三项目均由子智能体只读调查（技术栈、样式文件、迷你/主面板实现、UI 相关提交）。
- 全量改造后整库构建 0 警告 0 错误；应用启动无崩溃日志。
- 视觉与交互效果由用户在 VS 中自行确认（按《GUI 视觉验证约定》，不做截图式「验证」）。
