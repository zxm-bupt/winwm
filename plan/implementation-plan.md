# winwm (.NET / WPF) 实现计划

状态：草案，待确认 · 2026-11-30

## 1. 已确定的需求

| 项 | 决定 |
|---|---|
| 布局 | 1 个窗口全屏；2 个左右半屏；3 个时焦点窗口占左半屏，另外两个占右上和右下四分之一屏；4 个四分屏 |
| 满员 | 第 5 个窗口放到新建的虚拟桌面，切换过去并聚焦 |
| 关闭 / 最小化 | 两者视为同一种事件：从最后一个桌面拉回一个窗口补位，删除变空的末尾桌面 |
| 焦点交换 | 一个桌面有 3 个窗口时，焦点窗口自动换到半屏位，接受动画 |
| 布局方式 | **原生 Snap**，向窗口发送 `Win+方向键` 模拟按键。间距、圆角、动画全部由系统负责 |
| 后台桌面 | 延迟布局：标记为"待布局"，切换到该桌面时再贴靠 |
| 手动操作 | 当作命令：用户用 Win+方向键或拖动改变窗口位置时，按窗口的新位置调整槽位顺序 |
| Snap 辅助 | 由用户自己在系统设置里关闭；工具只检测并在托盘提醒，不修改系统设置 |
| 快捷键 | 不新增任何快捷键，全部沿用 Windows 原生快捷键；工具的功能放在托盘菜单 |
| UI | WPF，使用 .NET 内置的 Fluent 主题（跟随系统深浅色）；只有托盘菜单和设置窗口 |
| 系统版本 | Win11 23H2 及以上，单显示器，单进程 |
| 分发 | 不用 MSIX，发布为自包含的单个 exe（win-x64） |

## 2. 解决方案结构

```
winwm/
├── prototype-ahk/              AHK 原型（移到这里，只作参考）
├── WinWM.sln
├── src/
│   ├── WinWM.Core/             net10.0，不依赖 Windows，可在 Linux 上测试
│   │   ├── Model/              DesktopId, WindowId, Slot, LayoutKind
│   │   ├── TilingState.cs      桌面列表、补位、删除空桌面、焦点交换
│   │   ├── Commands.cs         状态机输出的指令：Snap(win, slot) / MoveToDesktop / CreateDesktop / RemoveDesktop / SwitchTo / Focus
│   │   └── SlotClassifier.cs   根据窗口矩形判断它处在哪个槽位（用于"手动操作当作命令"）
│   ├── WinWM.Platform/         net10.0-windows，Win32 互操作（CsWin32）
│   │   ├── WinEventSource.cs   SetWinEventHook，运行在专用消息线程
│   │   ├── WindowFilter.cs     可平铺窗口判定（沿用 AHK 版的规则）
│   │   ├── SnapDriver.cs       还原窗口 → 设为前台 → 发送 Win+方向键 → 等待并校验结果
│   │   ├── VirtualDesktops.cs  VirtualDesktopAccessor.dll 的封装，含桌面切换通知
│   │   └── SystemChecks.cs     只读检查 Snap 总开关和 Snap 辅助设置
│   └── WinWM.App/              net10.0-windows，WPF
│       ├── App.xaml            ThemeMode="System"
│       ├── TrayIcon            H.NotifyIcon.Wpf：暂停/继续、重新平铺、设置、退出
│       ├── SettingsWindow      排除列表、开机自启
│       └── Engine.cs           连接各层：事件通道 → 状态机 → 指令执行器
├── tools/SnapProbe/            第 0 阶段的验证用控制台程序
└── tests/WinWM.Core.Tests/     xUnit
```

线程模型：消息线程收到窗口事件后，写入 `Channel<Event>`，由一个单线程的引擎循环依次处理：交给 `TilingState` 计算出指令列表，再逐条执行。UI 线程只负责托盘和设置窗口。整个流程不需要加锁。

## 3. 原生 Snap 的关键技术点

| 问题 | 方案 | 风险 |
|---|---|---|
| 按键序列 | 先把窗口还原到普通状态。全屏：`Win+↑`。半屏：`Win+←/→`。四分之一屏：先 `Win+←/→`，再 `Win+↑/↓` | **对已贴靠的窗口，Win11 的行为与起始状态有关，需要第 0 阶段实测** |
| 取消贴靠状态 | 候选做法：`SW_RESTORE`、`SetWindowPlacement`，或先 `Win+↓` | 需要实测哪种做法能可靠地清掉贴靠状态 |
| 设前台 | 用 `SendInput` 发送按键后，本进程获得设前台的权限，再调用 `SetForegroundWindow` 并校验前台窗口 | 前台锁定 |
| 误开开始菜单 | 松开 Win 键之前先注入一个无用的虚拟键（0xE8） | 业界常用做法 |
| 区分自己的操作与用户的操作 | 执行器工作期间设置"抑制窗口"，忽略这段时间里窗口位置变化的事件 | 时序 |
| 识别用户的手动操作 | 监听 `EVENT_SYSTEM_MOVESIZEEND` 和位置变化事件，用 `SlotClassifier` 判断窗口落在哪个槽位，再交换槽位顺序 | |
| 后台桌面 | 状态机只更新模型，并把该桌面标记为"待布局"；切换到它时再执行贴靠 | |
| 管理员窗口 | 建议整个工具以管理员身份运行，通过任务计划程序设置开机自启 | UIPI |

**第 0 阶段是能否继续的关卡**：如果 SnapProbe 证明某些按键序列不可靠，比如四分之一屏无法稳定实现，就对这部分改用计算矩形，再回来和你讨论。

## 4. 分阶段计划

| 阶段 | 内容 | 在哪完成 | 验收标准 |
|---|---|---|---|
| 0 | 安装 .NET 10 SDK（`dotnet-install.sh`，装到用户目录，不需要 sudo）；编写 SnapProbe | 在 Linux 上编写，**在 Windows 上运行** | 你运行 SnapProbe 并把输出发给我；确认每种起始状态 → 每个槽位的按键序列都可靠 |
| 1 | Core 层：TilingState、指令、SlotClassifier，以及完整的单元测试 | Linux | `dotnet test` 全部通过，覆盖开 1→9 个窗口、关闭/最小化后补位、删除空桌面、焦点交换、手动操作 |
| 2 | Platform 层：事件源、窗口过滤、SnapDriver、虚拟桌面封装、系统设置检查 | 在 Linux 上编译，在 Windows 上验证 | 在 Windows 上把 AHK 版的测试场景全部过一遍 |
| 3 | App 层：托盘、设置窗口、Fluent 主题、单文件发布、任务计划程序自启 | 在 Linux 上编译，在 Windows 上验证 | 双击 exe 能运行，深浅色主题都正常显示 |
| 4（可选） | 用 GitHub Actions 在 Windows 上构建并上传产物 | CI | 每次推送都生成 exe |

## 5. 需要确认的细节

1. **用户按 Win+Ctrl+D 新建的空桌面**：我的提议是把它当作新的"最后一个桌面"，之后打开的新窗口放进去；如果它一直是空的，等你离开它时再删除。
2. **AHK 原型**：移到 `prototype-ahk/` 目录。
3. **git**：在 `winwm/` 下执行 `git init`，按阶段提交。
