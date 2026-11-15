# TouchSuite × InkCanvasForClass 重构规划（Phase 0）

- 状态：规划稿 v2（按“Windows 7 SP1 及以上”硬约束修订）
- 硬约束：Windows 7 SP1 及以上必须可运行；每个阶段都要给出该平台上的可用路径或明确降级
- 范围：`TouchSuite/src/TouchSuite.Ink`、`TouchSuite/src/TouchSuite.Ink.Core` 承接
  `InkCanvasForClass/community/Ink Canvas` 的课堂白板能力
- 原则：先定契约与边界，再分阶段替换；每个阶段结束时项目都必须可运行、可回归
- **降级原则：功能不因 Win7 而砍。** 单一功能集，运行时按能力探测自动回退
  （渲染合成、DPI、相机、特效等），高平台完整能力、Win7 自动降级，不做编译期裁剪

---

## 0. 结论摘要

1. **保留 WPF 作为外壳，画布渲染全平台同一套，仅“呈现通道”按 OS 分档。**
   community 的 20 万行代码里，绝大多数是 WPF 界面、设置页、工具栏、PPT/插件业务；
   真正决定“写得跟手不跟手”的只有墨迹管线。Win7 SP1 缺的只是 DirectComposition 这个**合成层**，
   D2D/D3D 的 GPU 渲染不受影响；Win8.1+ 经 DComp 呈现，Win7 自动回退到交换链/D3DImage/GDI 呈现，
   切换对功能透明。UI 前端的横向评估与排序见 D1。
2. **当前最大的缺口不是 UI，而是“文档模型”。**
   TouchSuite 的笔画只存在于渲染线程内部，对外没有读取、枚举、序列化、命中测试接口
   （见 `NativeApi.cs` 的导出列表与 `IInkLayer`），因此无法支撑多页白板、保存/打开、选择、PPT 逐页墨迹。
   这是所有后续能力的根依赖，必须先解决。
3. **先搬 UInk 与“渲染器可回放”，不要先搬 PPT 或插件。**
   UInk 是纯托管的数据格式，最容易做黄金文件回归；渲染器回放是风险最高的一环，
   两者应在 Phase 0/1 并行验证，形成最小可信闭环。
4. **community 的 `Ink\Native` 目录（21 个文件）直接砍掉。**
   它在 1.7.19.9 已被整体回退并从编译中排除（`InkCanvasForClass.csproj` 第 485-495 行），
   说明“WM_POINTER + DirectComposition 湿墨”这条路在旧壳里没走通；TouchSuite 是这条路的继任实现。
5. **PPT、插件、自动化都应保持“外围适配器”定位，不得反向侵入画布。**
   主进程不要直接持有 Office COM/VSTO 生命周期；插件不得直接拿到渲染线程对象。

### 0.1 硬约束带来的四个前提

1. **`net10.0-windows` 不能作为唯一运行时。** .NET 8/9/10 均不支持 Windows 7；
   最后一个支持 Win7/8.1 的版本是 .NET 6，且已于 2024-11-12 结束支持。
   Win7 腿只能选 `.NET 6`（EOL，自包含分发）或 `.NET Framework 4.8`；两者必须提前定，不能到 Phase 3 再改。
2. **DirectComposition 在 Win7 上不可用——但 DComp 只是合成层，不是渲染层。**
   `DCompositionCreateDevice` 最低要求 Windows 8，`DCompositionCreateDevice2` 最低要求 Windows 8.1，
   而 TouchSuite 当前用的正是 device2。DComp 的职责是把独立 HWND 的交换链交给 DWM 做逐像素透明合成；
   **D2D/D3D 的 GPU 绘制本身在 Win7 上完全可用**（D3D11 内置，D2D 1.1/DXGI 1.2 需 KB2670838）。
   因此 Win7 要回退的只是“渲染结果如何呈现到屏幕”，不是渲染器：
   同一套 D2D/D3D GPU 渲染，Win8.1+ 走 DComp 呈现，Win7 自动切到另一条呈现通道（见 D9）。
3. **Win7 上“纯 D2D/D3D 自绘 UI”可行，但透明覆盖层没有 DComp 兜底。**
   若不使用 WPF 的透明窗口/D3DImage 或分层窗口，就需要自己解决“桌面之上、逐像素透明、GPU 加速”的合成问题，
   这会把 UI 重构变成图形基建重构。对本次迁移，W1 是最优解：WPF 只承担不透明窗体与小面积浮窗，
   全屏透明覆盖仍由原生画布窗承担（横向评估见 D1）；ImGui 只适合做调试 HUD。
4. **输入管线无平台缺口。** TouchSuite 当前就是纯 RawInput（`RawHidTouch` + `ContactTracker`），
   RawInput 自 XP 起可用，Win7 原生支持；触摸与笔/压感都走 HID 报文，不依赖 WM_POINTER（Win8+）。
   输入层不需要为 Win7 做任何分支。

---

## 1. 现状对比

### 1.1 技术栈对照

| 维度 | TouchSuite.Ink | community/Ink Canvas |
|---|---|---|
| 目标框架 | `net6.0-windows;net10.0-windows`（net6=Win7 腿，net10=Win10+ 腿） | `net6.0-windows10.0.19041.0`（Win7 上需运行时 API 降级） |
| 最低 OS | 设计目标 Win7 SP1+；当前 DComp 主路径实际要求 Win8.1+ | 代码与 FAQ 实际覆盖 Win7 SP1+ |
| UI | WPF，仅工具栏/设置窗/输入面 | WPF + WinForms 互操作，iNKORE UI 深度定制 |
| 语言/工程 | nullable 开启、隐式 using、LangVersion latest | C# 10、nullable 关闭、ImplicitUsings 关闭 |
| 画布 | 同一套 D2D/D3D GPU 渲染；Win8.1+ 经 DComp 呈现，Win7 自动回退呈现通道（见 D9） | WPF `InkCanvas` + `StrokeCollection` 为唯一数据源 |
| 原生加速 | NativeAOT 核心仅 net10 腿可用；net6/net48 腿只能跑同源托管实现 | 曾尝试原生湿墨（`Ink\Native`），已回退并排除编译 |
| 输入 | RawInput HID 全量触点解析 + 自有 ContactTracker + RawMouse | WPF Touch/Stylus 事件 + Manipulation + 自有 PalmEraser 跟踪 |
| 墨迹模型 | 渲染线程独占的 `InkStroke`/`InkSample`，无导出 | 每页一个 `InkCanvas`/`StrokeCollection`，TimeMachine 历史栈 |
| 撤销 | 渲染器内部 `UndoEntry` 栈 | TimeMachine（页级历史 + 墨迹集合重建） |
| 持久化 | `settings.json`（手写解析，AOT 安全） | `Configs/Settings.json`（强类型 Settings）+ UInk 文件 |
| 规模 | `TouchSuite.Ink` 约 9.7k 行（含渲染/输入/壳） | 主工程约 207k 行（.cs/.xaml），8 个解决方案项目 |
| 依赖风格 | 零第三方 UI 依赖，P/Invoke 为主 | iNKORE UI、CommunityToolkit.Mvvm、DI、Vortice、CsWin32、MessagePack、Office Interop、PDFsharp、DirectShow 等 |

### 1.2 TouchSuite.Ink 的分层与管线

```
WPF 壳（MainWindow.xaml / SettingsWindow）
  ├─ 工具栏、模式切换、设置、状态浮层
  ├─ 输入面（alpha=1 的近乎透明 Border，承载点击）
  └─ WM_INPUT 钩子 + RawMouse + 提手定时器
        │
        ▼
输入层：RawHidTouch → ContactTracker → MainWindow.FeedEvents
        │（StableId, Kind, X/Y, W/H, Pressure）
        ▼
墨迹命令队列：InkLayerBase → BlockingCollection<InkCommand>
        │（Begin/Extend/End/Erase/Undo/Transform…，不可变记录）
        ▼
渲染线程：DCompInkLayer（D3D11 + D2D + DComp）或 GdiInkLayer（ULW + GDI+）
        │
        ▼
独立纯 Win32 全屏窗口 InkSurfaceWindow / NativeSurface
```

关键事实（带位置）：

- **A 档（Win8.1+）是两个窗口，而不是一个窗口叠两层。** WPF 透明窗口走 `UpdateLayeredWindow`，
  与 DComp 依赖的 DWM 合成不兼容，因此画布放在独立普通 HWND，WPF 壳靠 HWND 顺序盖在上面
  （`InkSurfaceWindow.cs` 第 5-13 行）。**该拓扑在 Win7 不可用（没有 DComp），见 D8/D9。**
- **输入是全量 HID 解析，不是 WM_POINTER。** 一份 `WM_INPUT` 可含多份子报文，逐份回放并回推时间戳
  （`MainWindow.xaml.cs` 第 470-520 行；`RawHidTouch.cs` 第 5-23 行）。
- **手指身份由 ContactTracker 合成。** 优先用设备上报的 Contact Identifier，不可用时按位置最近邻；
  位置绝不滤波，宽高中值滤波；抬手有 150ms 确认窗口（`ContactTracker.cs` 第 5-14、38-61 行）。
- **手掌擦是输入层策略，不是画布工具。** 接触宽高均 ≥24px 即按手掌处理，直接调 `Erase`
  （`MainWindow.xaml.cs` 第 586、680-703 行）。
- **渲染是“持久位图 + 脏矩形重绘”。** 每帧只把受影响区域换出临时渲染目标，清透明后重画相交笔画；
  纯 GPU，无 CPU 像素循环；呈现节流约 144Hz（`DCompInkLayer.cs` 第 7-26、32-35 行）。
  A 档为 DComp；B 档把同一套渲染结果交给 WPF `D3DImage`，节流与预测需按 Win7 实测降级。
- **热路径全在渲染线程。** UI 线程只投递不可变命令，渲染线程独占笔画模型与 D2D/DComp 资源（`InkTypes.cs` 第 105-160、161-203 行）。
- **撤销在渲染器内部。** `DCompInkLayer` 持有 `_undo/_redo` 栈（第 93-94 行），`UndoEntry` 记录新增/删除的笔画。
- **原生核心只是同一份源码的 AOT 版本。** 画布源码（渲染器/几何/输入解析/互操作/设置）归 `TouchSuite.Ink.Core` 所有；
  `TouchSuite.Ink.csproj` 反过来用 `<Compile Include="..\TouchSuite.Ink.Core\Ink\*.cs">` 等链接编托管回退实现，
  并把 Core 的源码纳入 AOT 增量判断；加载失败自动回退托管实现（`NativeCanvas.cs` 第 32-59 行）。
  **但 AOT 仅 net10 腿可用；Win7 的 net6/net48 腿只能跑同源托管渲染器，见 D10。**

### 1.3 community 的模块构成

主工程目录规模（仅 `.cs/.xaml/.ps/.csproj`，排除 bin/obj）：

| 区域 | 文件数 | 行数 | 说明 |
|---|---:|---:|---|
| `MainWindow_cs/` | 47 | 51,371 | 主窗口 partial：工具栏、白板、PPT、触摸、保存、截图、计时等 |
| `Helpers/` | 120 | 48,089 | PPT 三套联动、插件服务、相机、上传、更新、遥测、快捷键、主题等 |
| `Windows/` | 172 | 50,379 | 设置页 + 对话框 + 计时/点名/公告/开箱引导/崩溃窗 |
| `Controls/` | 102 | 10,129 | 画布内控件：媒体、PDF、PPT 导航、选色、侧栏 |
| `Plugins/` | 48 | 9,303 | 插件宿主：加载、依赖、安全、IPC、市场、恢复 |
| `Ink/` | 27 | 8,338 | 手掌擦跟踪、触控校准；含已回退的 `Ink/Native/` |
| `UInk/` | 10 | 2,704 | UInk 1.0（MessagePack 对象流 + `.uink.extra` 资源包） |
| `Automation/` | 59 | 4,884 | 规则/触发器/动作工作流引擎（DI 注册） |
| 根目录其它 | 49 | 15,876 | App 启动、单实例、全局异常、主窗口其余 partial |

核心边界：

- **画布真相在 WPF。** 每页一个 `Canvas`，页内一个 `InkCanvas`；`whiteboardPages` 持页集合，
  `currentCanvas` 指向当前页（`MainWindow.xaml.cs` 第 47-49、2555-2561 行）。页缩略图通过 TimeMachine
  历史重放回 `StrokeCollection`（`MW_PageListView.cs` 第 45-60 行）。
- **PPT 有三套联动架构。** `Helpers/PPTManager.cs`（COM 直连）、`ROTPPTManager.cs`（ROT）、
  `PPTAgentLinkManager.cs` + `IPC/PPTAgentPipeClient.cs` + `InkCanvas.PowerPointAddIn`（VSTO 进程外命名管道）。
  README 的 FAQ 也明确让用户在三者间切换。
- **插件宿主在进程内。** `IPluginHost` 暴露 DI 容器、工具栏注册、IPC 总线、安全评估；
  画布相关能力通过 `ICanvasInkService` 等接口转成 `StrokeCollection`（`MW_CanvasInk.cs` 第 20-42 行）。
- **识别依赖旧墨迹栈。** 嵌入 `IAWinFX.dll`/`IACore.dll`，并有 `InkCanvas.IACoreHelper`（net472 x86）辅助进程；
  另有 WinRT 手写识别封装。
- **设置是强类型 JSON。** `SettingsManager` 读写 `Configs/Settings.json`；注释指出有 419 个保存调用点，
  并为此加了全局串行化锁。
- **发布/运营能力很重。** Costura 单文件、自动更新、遥测、WebDAV 上传、公告、插件市场。

### 1.4 能力矩阵

| 能力 | TouchSuite.Ink | community | 结论 |
|---|---|---|---|
| 低延迟湿墨渲染 | 有（D2D/D3D GPU 渲染全平台；Win8.1+ DComp 呈现，Win7 自动回退呈现通道） | 部分（WPF InkCanvas，另有已回退的原生管线） | TouchSuite 领先；Win7 仅呈现路径不同，需实测延迟 |
| 笔/橡皮（线、圆、矩） | 有 | 有（含笔画擦、选择擦） | TouchSuite 补笔画擦/选择擦 |
| 手掌擦 | 有（面积阈值） | 有（专用跟踪器 + 分组） | 保留 TouchSuite，校准参数后置 |
| 多指书写 | 有 | 有 | 保留 TouchSuite |
| 双指平移/缩放/旋转 | 有（自动/手势/多指三模式） | 有（Manipulation） | 保留 TouchSuite |
| 形状识别 | 有（保守识别 9 类） | 有（更多形状 + WinRT） | 以 TouchSuite 为主，补形状库 |
| 几何教具（坐标系/圆锥曲线等） | 有（`GeometryShapes` 大类） | 部分 | TouchSuite 领先 |
| 白板多页 | 无 | 有 | 必须新增文档模型 |
| 选择/套索/移动/复制 | 无 | 有 | 重写 |
| 墨迹保存/打开 | 无 | 有（UInk） | 移植 UInk + 新文档模型 |
| 撤销/重做 | 渲染器内部，单层语义 | TimeMachine（页级历史） | 上移到文档层 |
| 高亮笔 | 无 | 有 | 新增 |
| 文本/图片/PDF/视频 | 无 | 有 | 新增（媒体尽量留在 WPF 层） |
| PPT 联动 | 无 | 有（COM/ROT/VSTO 三套） | 移植 Agent 管道，收敛架构 |
| 插件体系 | 无 | 有（SDK 已发布） | 移植宿主，SDK 兼容 |
| 自动化 | 无 | 有 | 后置移植 |
| 设置页 | 极小（两页） | 很大（完整目录树） | 先迁移模型，页面分阶段 |
| 快捷键/托盘/单实例 | 无 | 有 | 壳层直搬 |
| 多显示器 | 仅主屏 | 有（多屏辅助） | Win7 仅系统 DPI；范围待决策（见 D3） |
| 手写识别 | 无 | 有（IAWinFX/WinRT） | 评估后置或砍掉 |
| 截图/相机/展台/放大镜 | 无 | 有 | 后置，独立模块 |
| 计时/点名/公告/更新/遥测 | 无 | 有 | 不进画布核心 |

### 1.5 Windows 7 SP1 约束下的运行时与图形能力

#### 运行时

| 运行时 | Win7 SP1 | Win10/11 | 支持状态 | 对本项目的影响 |
|---|---|---|---|---|
| .NET Framework 4.8 | 是 | 是 | 随 OS 生命周期（Win7 本身已停止支持） | WPF/Office/VSTO 最顺；无 NativeAOT；现代 C# 语法与部分 NuGet 需兼容处理 |
| .NET 6 | 是 | 是 | 已于 2024-11-12 EOL | 现有工程与 community 的主力；可自包含分发；无 NativeAOT；无安全补丁 |
| .NET 8/9/10 | 否 | 是 | 受支持 | 只能作为 Win10+ 分支，不能作为 Win7 分发目标 |

结论：Win7 腿只能在 **net6** 与 **net48** 之间选；把 net10 当唯一目标等于放弃 Win7。

#### 图形

| 能力 | Win7 SP1 自带 | + KB2670838 平台更新 | Win8.0 | Win8.1 | Win10+ |
|---|---|---|---|---|---|
| D3D11.0 | 有 | 有 | 有 | 有 | 有 |
| D3D11.1 | 无 | 有 | 有 | 有 | 有 |
| DXGI 1.1 | 有 | 有 | 有 | 有 | 有 |
| DXGI 1.2 | 无 | 有 | 有 | 有 | 有 |
| D2D 1.0 | 有 | 有 | 有 | 有 | 有 |
| D2D 1.1 | 无 | 有 | 有 | 有 | 有 |
| DirectComposition | 无 | 无 | 仅 `DCompositionCreateDevice` | `CreateDevice2` 起可用 | 有 |
| WPF / D3D9Ex / D3DImage | 有 | 有 | 有 | 有 | 有 |
| 分层窗口 ULW | 有（依赖 Aero/DWM） | 有 | 有 | 有 | 有 |
| WM_POINTER | 无 | 无 | 有 | 有 | 有 |
| 每显示器 DPI v2 | 无 | 无 | 无 | 无（仅 v1） | 有 |

必须记住四条：

1. `DCompositionCreateDevice2` 最低 Windows 8.1；Win8.0 也跑不了 TouchSuite 当前路径。
2. **Win7 缺的只是 DComp 合成，不是 GPU 渲染。** D2D/D3D 绘制照常走 GPU；
   透明覆盖层的呈现通道改为 WPF 透明窗 + D3DImage/D3D9Ex，或 GDI ULW；
   白板（不透明背景）模式更可以直接用 DXGI 交换链呈现，连 D3DImage 都不需要。
3. Win7 关闭 Aero/DWM（Basic/Classic 主题）或走 RDP 时，WPF 透明窗口会退化甚至黑底；
   必须运行时检测 `DwmIsCompositionEnabled`，并提供不透明模式或 GDI 降级。
4. **KB2670838 不是运行前提**：B 档用 D3D9Ex、C 档用 GDI，都不依赖平台更新；
   它只用于 D2D 1.1/D3D11.1 的性能优化。安装包可以做“可选建议”，不要写成硬性要求。

#### Win7 功能可用性（规划口径）

| 能力 | Win7 SP1 | 自动回退方式 |
|---|---|---|
| 批注 / 白板 / 多页 / 选择 / 撤销 | 全功能 | 与 Win10+ 同一文档模型，仅呈现档位不同 |
| 保存/打开 UInk | 全功能 | 纯托管格式，无平台差异 |
| PPT 联动 | 全功能 | Office 2010/2013/2016 + 进程外加载项；版本矩阵 Phase 3 验证 |
| 插件 | 全功能 | SDK TFM 覆盖 Win7 腿；Phase 4 验证 |
| 设置 / 工具栏 / 截图 / 计时 | 全功能 | WPF 界面；Aero 关闭时自动退不透明主题 |
| 相机 / 视频展台 | 全功能 | Win10+ 走 WinRT/Media Foundation；Win7 自动切 DirectShow/Media Foundation |
| 手写识别 | 自动回退 | Win10+ 用 WinRT 识别器；Win7 自动切 IAWinFX，无可用引擎时自动隐藏入口 |
| 液态玻璃 / 模糊特效 | 自动回退 | 无 DComp 时自动退普通透明/纯色，功能入口保留 |
| 多显示器 | 自动回退 | Win10+ 用 Per-Monitor V2；Win7 自动按系统 DPI 处理 |
| 输入（触摸/笔/压感） | 全功能 | 纯 RawInput HID，全平台同一代码路径，无回退 |
| 32 位 | 待定 | 需单独构建与测试；见 Q5 |
| 低延迟湿墨 | 全功能 | GPU 渲染不变；B/C 档可自动关闭预测/降帧率；笔迹结果与 A 档一致 |

---

## 2. 目标架构

### 2.1 分层

```
┌────────────────────────────────────────────────────────────┐
│ 壳层：TouchSuite.Ink（WPF，Win7 SP1+ 与 Win10+ 共用）        │
│ 窗口与 Z 序管理 / 工具栏 / 设置页 / 热键 / 托盘 / PPT UI     │
├────────────────────────────────────────────────────────────┤
│ 文档层：TouchSuite.Ink.Model（纯托管，禁止引用 WPF）         │
│ 页面 / 笔画 / 样式 / 选择 / 工具状态机 / 撤销 / UInk 读写     │
├────────────────────────────────────────────────────────────┤
│ 渲染契约：IInkSurface / IInkLayer / 命令队列                  │
│ 湿墨实时绘制；提交后由文档层接管数据                          │
├────────────────────────────────────────────────────────────┤
│ 呈现后端（同一套 D2D/D3D GPU 渲染，仅上屏方式分档）           │
│ A. DComp 合成（Win8.1+，独立 HWND，最低延迟）                 │
│ B. 交换链直呈 / D3DImage+D3D9Ex（Win7 SP1+，GPU）            │
│ C. GDI+ ULW（无 Aero/RDP/无 GPU 时的最终回退，全 OS 可用）    │
├────────────────────────────────────────────────────────────┤
│ 原生层：TouchSuite.Ink.Core（NativeAOT，仅 net10 腿）        │
│ 笔迹几何 / 页面回放（Win7 腿跑同源托管实现）                  │
└────────────────────────────────────────────────────────────┘
        ▲ 输入：纯 RawInput（RawHidTouch + ContactTracker），全平台单一路径
        ▲ 笔/压感：RawInput HID 数字化仪报文（Usage Page 0x0D）
        ▲ 外围：Ppt（进程外）/ Plugins / Automation / Presenter
```

### 2.2 项目调整（按需新增，不一次性全建）

| 项目 | 定位 | 引入阶段 |
|---|---|---|
| `TouchSuite.Ink.Core` | NativeAOT 核心，仅 net10 腿；net6/net48 腿不使用 | Phase 0/1 |
| `TouchSuite.Ink.Model`（新增） | 纯托管文档模型 + 工具状态机 + UInk IO + 撤销 | Phase 1 |
| `TouchSuite.Ink` | WPF 壳；新增 Win7 渲染后端与后端选择 | Phase 0/1 |
| `TouchSuite.Controls`（新增） | 从 `InkCanvas.Controls` 移植工具栏控件/弹层 | Phase 2 |
| `TouchSuite.Ppt.Contracts`（新增） | 移植 `InkCanvas.PPTAgent.Contracts`（netstandard2.0） | Phase 3 |
| `TouchSuite.PptAgent`（新增） | 管道客户端 + 状态机 + 逐页墨迹映射 | Phase 3 |
| `ppt-agent`（保留 net472） | 原 VSTO 加载项，进程外，不改契约 | Phase 3 |
| `TouchSuite.Plugins`（新增） | 移植插件宿主；`InkCanvas.PluginSdk` 保留程序集名/命名空间 | Phase 4 |
| `TouchSuite.Automation`（新增） | 移植自动化引擎 | Phase 5 |
| `TouchSuite.Presenter`（可选） | 相机/展台/截图/放大镜/液态玻璃 | Phase 5 |

### 2.3 边界规则（代码评审必须守住）

1. `TouchSuite.Ink.Model` 不引用 `System.Windows` / WPF；只允许 `System.Drawing` 级别的数据结构或自定义结构。
2. 壳层不得直接操作渲染线程对象；只能通过 `IInkLayer`/文档层 API。
3. 插件、PPT、自动化不得引用 `DCompInkLayer`/`NativeLayer`；只允许宿主服务接口。
4. 原生核心不得反向依赖任何托管程序集；C ABI 只传值类型、数组和句柄。
5. 热路径（落笔到上屏）不得经过文档层的锁、LINQ、分配；文档层只在“抬笔提交”时介入。
6. **共享代码不得使用 Win8+/Win10+ 独占 API 而不做能力探测**（DComp、WM_POINTER、WinRT、Per-Monitor V2 等）；
   Win7 腿的构建必须通过“无 Win10-only API 直接调用”的静态检查。

---

## 3. 重构路线（每阶段都可运行）

### Phase 0：契约冻结与三个验证尖刺

目标：不动现有行为，把“能不能接”和“Win7 能不能跑”一起验证清楚。

产出：

- 本规划 + 决策记录（D1-D10）
- 渲染器回放 C ABI 草案：`add_stroke` / `replace_all` / `snapshot`（或 `enum_strokes`）/ `hit_test`
- UInk 纯托管部分（模型、Reader、Writer、ExtraArchive）移植到 `TouchSuite.Ink.Model`
- 自检工具：`--selftest` 扩展为“写入 1000 笔 → 清空 → 回放 → 比对包围盒/样式”
- **Win7 图形尖刺**：同一台 Win7 SP1 机器上，按序验证三条 B 档呈现路径的延迟与 CPU 占用——
  ① 白板模式 DXGI 交换链直呈；② 批注模式 `D3D11 共享纹理 → D3D9Ex → D3DImage`；③ 兜底 WPF `InkCanvas`；
  并与 GDI+ ULW（C 档）对比，据此选定 Win7 呈现实现

可运行状态：

- `TouchSuite.Ink` 现有批注模式完全不变，net6 与 net10 两个 TFM 都能构建
- Win7 SP1 虚拟机上能启动并书写（允许先走 GDI 回退）
- community 原项目不动，继续作为行为参考

退出条件（G0）：

- UInk 读 → 写 → 读，笔画数、样式、包围盒、页面数一致（允许浮点误差）
- 1000 笔回放后，屏幕结果与直接书写一致；回放耗时不超过一帧（以现有 144Hz 节流为基线）
- `--selftest` 在 DComp 与 GDI 两种后端都通过
- **Win7 SP1 上三种路径各有实测结论，且已选定 Win7 后端；Aero 关闭/RDP 场景有明确降级行为**

### Phase 1：单页文档模型（walking skeleton）

目标：让画布第一次拥有“可保存的文档”，但只做单页。

内容：

- `Ink.Model`：`InkDocument` / `InkPage` / `InkStrokeData` / `InkStyle` / `UndoStack`
- 渲染器新增“已提交笔画集合”的装载/替换接口；湿墨仍走现有 Begin/Extend/End
- 撤销语义上移：文档层记录操作，渲染器只执行回放；渲染器内部 undo 保留为回退路径
- 保存/打开：UInk 为规范格式；先支持笔迹与页面，不含媒体
- 壳层新增 `--whiteboard` 启动参数：单页白板窗口，复用现有工具栏与输入

可运行状态：

- `TouchSuite.Ink`（默认）仍是全屏批注
- `TouchSuite.Ink --whiteboard` 是单页白板：写、擦、撤销/重做、清空、保存、打开
- **Win7 SP1 与 Win10+ 都能进入同一白板模式，差异只在渲染后端**

退出条件（G1）：

- 打开 1000 笔文件后，继续书写不卡顿；翻页/重载无可见闪烁
- 连续书写 30 分钟，内存无单调增长（渲染线程与文档层分别采样）
- 撤销/重做 100 步后，文档与渲染器状态一致（提供一致性自检）
- 保存的文件可被 community 的 UInk 读取器打开（反向兼容验证）
- **Win7 后端在同一份文件上渲染结果与 DComp 后端一致（允许抗锯齿差异）**

### Phase 2：多页白板与编辑工具

目标：达到“可以当课堂白板日常用”的最小闭环（不含 PPT、插件）。

内容：

- 多页：新增/删除/复制/排序/缩略图；页级 TimeMachine
- 选择：套索/矩形选择、移动、缩放、旋转、复制/粘贴、删除
- 工具补齐：高亮笔、笔画擦、选择擦、墨迹冻结
- 媒体：图片插入（先 WPF 层承载，文档只存引用与变换）
- 工具栏：移植 community 的浮动工具栏最小集（笔/橡皮/颜色/粗细/形状/页/撤销）
- 坐标与视图：页面坐标系固定；画布变换与文档变换分离

可运行状态：

- 白板模式可 20 页连续上课；批注模式仍可覆盖桌面
- 浮动工具栏可折叠/展开，触屏可点

退出条件（G2）：

- 20 页 × 500 笔，页切换与缩略图刷新无明显卡顿
- 选择/移动/缩放后撤销链正确；跨页复制粘贴正确
- 两小时连续操作无崩溃；分辨率切换/显示器热插拔不崩（若 D3 决定支持多屏）
- **Win7 B/C 档同样满足最低流畅度；不达标时限制缩略图刷新频率或页缓存策略，而不是改回 W2**

### Phase 3：PPT 联动

目标：把课堂最高频的 PPT 批注接上，但不把 Office 拖进主进程。

内容：

- 移植 `PPTAgent.Contracts` + `PPTAgentPipeClient` + 状态机（连接、放映开始/结束、翻页、当前页）
- `IPPTLinkManager` 抽象保留；先只实现 Agent/VSTO 管道，COM/ROT 作为可选适配器后置
- 逐页墨迹：PPT 页码 ↔ 文档页（或独立墨迹层）映射；退出放映后的落盘策略
- PPT 模式下的窗口层级：放映窗口、画布层、工具栏、浮动栏的 Z 序统一管理

可运行状态：

- PowerPoint 放映时自动进入 PPT 批注；翻页切墨迹；退出恢复桌面批注
- 不安装加载项时，功能降级为普通批注，不报错

退出条件（G3）：

- **Win7：PowerPoint 2010/2013/2016 至少两种跑通；Win10+：2016/2019/365 各跑通一轮**
- 拔掉/重启 PowerPoint、加载项崩溃时主程序不受影响
- 与 community 的“放映中翻页闪退/不切换”FAQ 场景逐项回归

### Phase 4：设置框架与插件宿主

目标：恢复生态能力，但先保证旧配置和旧插件能活。

内容：

- 设置：迁移 `Settings` 强类型模型到新壳；旧 `Configs/Settings.json` 导入（未知字段保留）
- 设置页：先做“墨迹/白板/PPT/插件”四组，其余按使用频率补齐
- 插件宿主：移植 `PluginManager`、依赖解析、安全校验、IPC、错误恢复
- SDK：保留 `InkCanvas.PluginSdk` 程序集名与命名空间；`ICanvasInkService` 用 `StrokeCollection` 适配器
- **SDK 的 TFM 必须覆盖 Win7 腿（net6 或 net48），不能只发 net10 包**
- 插件画布 API 的线程规则：所有画布调用切 UI 线程，内部转文档层

可运行状态：

- 现有插件二进制可加载（尽力而为）；至少 2 个真实插件完成回归
- **Win7 腿能加载同一批插件（SDK TFM 覆盖 net6/net48）**
- 设置可从旧版本导入，导入失败可回退

退出条件（G4）：

- 插件加载失败不影响主程序启动；插件异常可恢复
- 旧设置迁移后关键项（笔/橡皮/手势/PPT/工具栏）行为一致
- SDK 兼容清单逐项打勾（见 `rules/plugin_sdk.md`）

### Phase 5：外围能力（按需移植，不作为核心门槛）

内容（按优先级）：

1. 快捷键、托盘、单实例、文件关联、自动备份
2. 截图/导出（含“背景 + 墨迹”导出 PDF）
3. 计时器、点名、公告、通知中心
4. 相机/视频展台/放大镜/液态玻璃
5. 自动更新、遥测、WebDAV（建议独立可选包）

可运行状态：功能对齐清单逐项可开关；不做的能力明确标注“不支持”。

退出条件（G5）：必选功能清单覆盖率达标（建议 ≥90%），每项有回归步骤。

### Phase 6：切换与退役

内容：

- 双运行期：新旧程序共用同一份 UInk 文件做互通验证
- 灰度：按功能开关逐步切默认入口
- 退役：旧工程归档；移除临时兼容层（StrokeCollection 适配、旧设置导入）

退出条件（G6）：连续多个发布周期无 P0/P1；旧工程不再被构建。

---

## 4. 模块映射

标记：**直搬** = 代码基本不改，只改命名空间/依赖；**适配** = 保留主体，改接口/数据；**重写** = 只保留行为规格；**砍掉** = 不进入新基底。

> Win7 兼容前提：新增/移植项目优先 net6；若最终选 net48，必须逐包确认
> （尤其是 iNKORE UI、Vortice、CsWin32、WebView2；不支持就替换或改用 WPF 原生控件）。

| community 模块 | 目标位置 | 策略 | 阶段 | 说明 |
|---|---|---|---|---|
| `Ink/Native/`（21 文件） | — | 砍掉 | 0 | 已回退实验；TouchSuite 渲染器是其继任 |
| `MainWindow_cs/MW_TouchEvents.cs`、`Helpers/MultiTouchInput.cs` | `TouchSuite.Ink/Input` | 重写 | 1 | 输入改为 RawInput + ContactTracker；WPF Touch 只留给工具栏 |
| `Ink/PalmEraserContactTracker.cs`、`PalmContactGroupTracker.cs` | `TouchSuite.Ink/Input` | 适配 | 1 | 用 TouchSuite 的接触尺寸阈值；移植分组统计用于调参 |
| `Ink/TouchCalibration*.cs`、`Calibration.Tests` | `TouchSuite.App` 校准 / Model | 直搬 | 1 | 校准记录与测试可复用；与现有 `CalibrationResult` 合并 |
| `Helpers/AdvancedBezierSmoothing.cs`、`InkSmoothingManager.cs`、`InkSmoothingConfig.cs` | `Ink/StrokeModeler` | 砍掉/替换 | 1 | TouchSuite 已有弹簧 + wobble + 重采样模型 |
| `Helpers/InkShapeRecognition.cs`、`WinRtInkShapeRecognizer.cs` | `Ink/ShapeRecognizer` | 适配 | 2 | 保留 TouchSuite 保守识别；按需补形状库 |
| WPF `InkCanvas` 页模型（`MainWindow.xaml.cs` 的 `whiteboardPages`） | `TouchSuite.Ink.Model` | 重写 | 1 | 页/笔画/样式成为纯托管文档 |
| `MW_PageListView.cs`、`MW_BoardControls.cs` | Model + 壳 | 重写 | 2 | 缩略图与页操作改为文档快照，不再重放 StrokeCollection |
| `MW_CanvasInk.cs`、`MW_Eraser.cs`、`MW_SelectionGestures.cs`、`MW_InkFreeze.cs` | Model + 壳 | 重写 | 2 | 选择/移动/擦除语义要基于新文档 |
| `MW_TimeMachine.cs`（`Helpers/TimeMachine.cs`） | Model `UndoStack` | 适配 | 1 | 页级历史语义保留；数据源换成新文档 |
| `MW_Save&OpenStrokes.cs`、`Helpers/AutoBackupManager.cs` | Model IO + 壳 | 适配 | 1 | 改为 UInk 读写与自动备份 |
| `UInk/*`（10 文件） | `TouchSuite.Ink.Model/IO` | 直搬 | 0/1 | 模型/Reader/Writer 纯托管；`UInkIccMapper` 改为新文档 ↔ UInk |
| 浮动工具栏：`MW_Toolbar.cs`、`MW_FloatingBarIcons.cs`、`MW_LiquidGlassBar.cs`、`Windows/LiquidGlassBarWindow.*` | `TouchSuite.Controls` + 壳 | 适配 | 2 | 保留 XAML 与交互；去掉 iNKORE 依赖或做薄封装 |
| `InkCanvas.Controls/*`（102 文件） | `TouchSuite.Controls` | 直搬 | 2 | 按钮、弹层、选色、设置卡片 |
| `Helpers/FloatingWindowInterceptor*.cs`、`MW_WindowChromeHitTest.cs` | 壳窗口管理 | 直搬 | 3 | 与 Z 序管理合并 |
| `MW_PPT.cs`、`PPTManager/ROTPPTManager/PPTAgentLinkManager/PPTInkManager/PPTUIManager` | `TouchSuite.PptAgent` | 适配 | 3 | 统一到 `IPPTLinkManager`；优先 Agent 管道 |
| `IPC/PPTAgentPipeClient.cs`、`PPTAgent.Contracts/*` | `TouchSuite.Ppt.Contracts` + 客户端 | 直搬 | 3 | 契约保持 netstandard2.0 |
| `InkCanvas.PowerPointAddIn`（VSTO net472） | `ppt-agent/` | 直搬 | 3 | 不改加载项；只保证管道与目录约定；位数随 Office（Win7 常见 x86） |
| `Windows/PPTQuickPanel.xaml`、`PPTTimeCapsule.xaml` | 壳 UI | 适配 | 3 | 依赖新 PPT 状态机 |
| `Plugins/*`（48 文件） | `TouchSuite.Plugins` | 直搬 | 4 | 加载、依赖、安全、IPC、市场、恢复；宿主与 SDK 都要有 Win7 腿 TFM |
| `InkCanvas.PluginSdk/*` | 保留项目 | 直搬 | 4 | 程序集名/命名空间不变；画布服务用适配器；插件 UI 继续 WPF |
| `Automation/*`（59 文件） | `TouchSuite.Automation` | 直搬 | 5 | 动作处理器需对接新壳 API |
| `Helpers/GlobalHotkeyManager.cs`、`NHotkey` 封装、`MW_Hotkeys.cs` | 壳 | 直搬 | 5 | 快捷键注册与冲突检测 |
| `MW_TrayIcon.cs`、`Helpers/AppRestartHelper.cs`、单实例互斥 | 壳 | 直搬 | 5 | 启动/退出链路 |
| `MW_Screenshot.cs`、`ScreenshotSelectorWindow`、`Helpers/ScreenshotImageSaveHelper.cs` | `TouchSuite.Presenter` | 适配 | 5 | 截图选择器依赖画布快照 |
| `Helpers/CameraServiceFactory.cs`、`DirectShowCameraService.cs`、`CapturableVideoCaptureElement`、`MW_VideoPresenter.cs` | `TouchSuite.Presenter` | 重写 | 5 | 按用户偏好移除 AForge/WinRT 相机依赖；Win7 无 WinRT，只能走 DirectShow/Media Foundation |
| `LiquidGlassMagnifier`、`InkCanvas.LiquidGlassMagHost` | `TouchSuite.Presenter` | 直搬 | 5 | 独立辅助进程；Win7 无 DComp 时玻璃/模糊效果自动降级为普通透明，功能保留 |
| `Helpers/InkRecognitionManager.cs`、`InkRecognizeHelper.cs`、`IACore*`、嵌入 `IAWinFX.dll` | 可选识别服务 | 适配 | 5 | 识别引擎按 OS 自动选择：Win10+ 用 WinRT 识别器，Win7 自动切 IAWinFX；统一收敛为独立服务，不进画布核心 |
| `Windows/SettingsViews/*`（设置页） | 壳设置 | 适配 | 4 | 先四组核心，再按目录补齐 |
| `Windows/SettingsViews/Helpers/SettingsManager.cs` | 壳设置 | 适配 | 4 | 合并到新配置；旧 JSON 导入 |
| `Helpers/TelemetryUploader.cs`、`DlassApiClient.cs`、`WebDav*`、`AutoUpdateHelper.cs`、`AnnouncementService.cs` | 独立可选包 | 砍掉/后置 | 5 | 不进画布核心；产品若需要再单独接 |
| 计时/点名/公告/OOBE/隐私/崩溃窗 | 壳或独立包 | 直搬/后置 | 5 | 与画布无耦合 |
| 白板图标、主题、本地化、字体资源 | 壳资源 | 直搬 | 2/4 | 逐步替换为统一资源体系 |

---

## 5. 关键技术决策

### D1. UI 前端方案横向评估：Win7 下“性能 × 开发轻便”的最优解

> 本节取代原先的“WPF / 自绘 / ImGui 三选一”。评估口径固定为五条约束：
> Win7 SP1+ 硬约束、低延迟透明覆盖层（压在桌面/PPT 之上）、中文 IME 正常、
> 能承载设置页/插件界面这类表单型 UI、尽量复用 community 现有业务代码。
> 编号沿用：**W1** = 推荐组合（WPF 壳 + 独立原生画布窗 + 同一渲染器三档呈现）；
> **W2** = WPF `InkCanvas` 兜底（放弃低延迟，仅作最终回退）。

**两个必须先说清的前提**

1. **UI 框架不决定笔迹延迟。** 延迟由三件事决定：输入到渲染的事件路径（RawInput → 命令队列 → 渲染线程）、
   呈现通道（DComp / 交换链 / D3DImage / ULW）、以及文档模型与脏矩形策略。
   这三项都是自研的；换 UI 框架不会让笔变快，只会改变“覆盖层怎么合成”和“表单多难写”。
   因此本轮的主轴是**覆盖层合成成本 + 表单开发成本 + 复用率**，不是框架的渲染吞吐。
2. **Win7 的“透明覆盖税”是平台级的，对所有框架一样。** Win7 没有 DComp，逐像素透明的置顶窗口实际只有两条路：
   `WS_EX_LAYERED + UpdateLayeredWindow`（每帧把 RGBA 提交到 DIB，有 CPU 参与）或 WPF 的 `AllowsTransparency`
   （内部同样走 ULW）。区别只在**谁来承担这份税**：WPF 替你承担（代价是整窗合成）、
   Qt/Avalonia/ImGui 要你自己写（好处是可以按脏矩形只提交变化区域）。这条税无法靠换框架消除。

**硬门槛（不满足即排除，不进入打分）**

1. 运行时必须能跑 Win7：只有 .NET Framework 4.8 与 .NET 6（EOL）两条路，要求 .NET 8+ 的直接出局。
2. 不得依赖 WinRT / Windows App SDK / DComp，Win7 均不可用。
3. 必须能承载“桌面之上逐像素透明”的窗口；只能做不透明窗体的方案仅能承担设置页，不能承担批注层。

| 方案 | ① Win7 SP1 可行性（运行时 / 图形 API / 拿不到的东西） | ② 低延迟透明覆盖 + 与现有 D2D/D3D 画布协作 | ③ IME / 主题 / 高 DPI / 无障碍 | ④ 开发轻便度（改设置项、加面板） | ⑤ community UI 与插件复用 | 结论 |
|---|---|---|---|---|---|---|
| **WPF（W1）** | net48 或 net6；WPF + D3D9Ex/D3DImage；不依赖 DComp/WinRT/AOT；Win7 SP1 一等支持 | WPF 不承担全屏透明画布：画布为独立原生窗（B 档 ULW/D3D9Ex 脏矩形，C 档 GDI，A 档 DComp）；协作成本低 | IME/UIA 最成熟；主题需自建；Win7 仅系统 DPI；Aero 关闭时透明退化需探测 | 高：设置项 = XAML + 绑定 + 配置字段；面板 = UserControl；无跨语言 | 设置页 80-90%、Controls 85-95%、插件宿主 90%、插件 UI 原样、PPT UI 80%、UInk/自动化 100% | **1（推荐）** |
| **Qt 5.15（Widgets/QML）** | Qt 5.15 是最后支持 Win7 的 LTS（Qt 6 要求 Win10 1809+）；OpenGL/ANGLE→D3D11；不依赖 DComp/WinRT；开源版停更、商业 LTS 2025 结束 | frameless + `WA_TranslucentBackground`，Win7 落 ULW；Widgets 用原生子窗托管画布（空域受限），QML 需 `QSGTexture` + WGL_NV_DX_interop/EGL 导入共享纹理，需自研 | Widgets 的 IME 与 MSAA/UIA 成熟；QML 无障碍弱；主题与高 DPI 需配置 | 高（C++）：Widgets + Designer 表单效率高；新增 C++ 构建与技能成本 | UI 0%；C# 业务逻辑需 .NET 常驻进程 + IPC 才能复用（40-60%，且新增一套 IPC） | 2（若接受 C++） |
| **Avalonia** | net6；Skia 渲染（Win32 后端 ANGLE/EGL→D3D11 或软件）；无 DComp/WinRT 依赖；官方矩阵含 Win7 SP1，但主测 Win10/11，Win7 属低优先级路径，须 POC | Win7 透明窗仍落分层窗/ULW；与原生 D3D 画布协作差：`NativeControlHost` 有空域/Z 序问题，D3D 纹理进 Skia 需自研互操作 | IME 可用但有历史坑（候选窗/组字）；主题与高 DPI 优于 WPF；UIA 覆盖弱 | 中高：XAML 近似但不兼容；热重载好；第三方控件生态小 | 低：XAML 需人工改写（0-30% 直接可用）；业务逻辑 60-80%；WPF 插件 UI 0% | 3（同语言备选） |
| **WebView2 / Electron** | Win7 只能用冻结的 Chromium 109（Electron 22 / WebView2 109），2023 起停止安全更新，运行时不再演进 | 透明窗在 Win7 仍落 ULW；低延迟原生画布无法嵌入页面：只能画布独立窗盖在网页上（两窗 Z 序/输入竞争），或把帧送进页面（延迟不可接受）——协作成本最高 | Chromium 的 IME 与 UIA 最好；主题/高 DPI 最易；内存/启动/包体最差 | 最高：HTML/CSS/框架 + 热更新 | 0% | 4（表单最快，画布最差） |
| **Uno Platform（Win32/Skia）** | WinUI3 形态最低 Win10 1809（Windows App SDK + WinRT + DComp）→ 排除；Uno 的 Win32/Skia 理论可跑 Win7，但 Uno 5/6 主线要求 .NET 8+，Win7 只能停在 EOL 组合，非一等支持 | 同 Avalonia（Skia + 自研 D3D 互操作），未验证 | WinUI 方言的 IME/UIA 依赖平台实现；Win7 路径无官方背书 | 中：语法顺手但排错与文档成本高 | 0% | 5 / 排除 |
| **Flutter** | 无：Windows desktop 官方最低 Win10；引擎依赖 ANGLE/D3D11 与较新 CRT，Win7 不在支持矩阵 | — | — | 表单开发中上，但 Win7 不可用 | 0% | 排除 |
| **ImGui / Dear ImGui** | D3D11.0 + cimgui 可跑；官方 win32 + D3D11 后端；不依赖 DComp | 可与画布共用同一 D3D11 设备与交换链，协作成本最低；独立透明浮窗在 Win7 仍要 ULW | 中文 IME 需接 `WM_IME`/`ImmSetCompositionWindow` 并自绘候选窗；无 UIA；主题/DPI 全自建 | 低（除 HUD）：加调试面板几行代码；设置树/表格/富文本/文件选择成本数倍于 WPF | 0%：插件返回 WPF 控件无法嵌入 | 6（只做 HUD/画布内浮层） |
| **自绘 + 轻量控件库** | D2D 1.0 / D3D11.0（1.1 需 KB2670838）；透明覆盖仍要 ULW；不依赖 DComp | 最好：同一设备同一交换链，UI 与画布零拷贝 | 最重：文本排版/IME/UIA/焦点/命中/DPI/文件对话框全部自建（可基于 DirectWrite + UIAutomationProvider，但工作量大） | 最低：每个控件都要写 | UI 0%；业务逻辑 30-50%，且需先脱壳 | 7（只做 HUD/画布内浮层） |

> W2（WPF `InkCanvas` 统一）：复用率最高、实现最省，但放弃现有低延迟渲染；
> 只在 B/C 档实测不达标、且短期内无法修好呈现路径时启用，不进入常规选型。

几条容易误判的事实：

- **WPF 的 `AllowsTransparency=true` 不是免费的。** 整窗最终走 ULW 的 CPU 提交，GPU 内容仍可画，
  但每帧要过一遍 DIB。所以 W1 明确不让**全屏画布**走 WPF 透明窗，只在工具栏/通知这类小面积浮窗使用。
  这是 W1 与“WPF 透明窗口承载一切”的关键区别。
- **空域问题是硬伤，不是调参能解决的。** `NativeControlHost` / `createWindowContainer` 里的原生画布
  永远盖在同框架内容之上，菜单、弹层、提示都会被压住。W1 因此采用“独立顶层窗 + 统一 Z 序协调器”（见 Q11），
  而不是把画布塞进任何 UI 视觉树。
- **复用率要分两层看。** WPF 复用的是**界面代码**（XAML、控件、设置页、PPT 面板、插件 UI）；
  其它方案复用的是**业务逻辑**（设置模型、PPT 状态机、插件宿主、UInk、自动化），
  而且要先从 WPF 控件里剥出来，实际收益远低于表面数字。
- **插件生态是 WPF 方案的护城河。** community 插件 SDK 返回 WPF `FrameworkElement`；
  换任何非 WPF 框架，都等于让插件生态重写。这不是 UI 细节，是生态存续问题。
- **Qt 的 Win7 可信度高于 Avalonia，但代价是换语言 + IPC**，所以它排第 2 而不是第 1。
  Avalonia 保住了 C#，但 Win7 非一等支持 + D3D 互操作自研，风险高于收益。

**结论：没有“性能 + 开发轻便”的通用银弹。**

在 Win7 前提下，这个组合最优的是 **W1：WPF 壳（只做不透明窗体与小面积透明浮窗）+ 独立原生画布窗 + 同一套 D2D/D3D 渲染器三档呈现**。
关键不是“WPF 性能好”，而是**让 WPF 只做它擅长且不欠债的那部分**：
把全屏透明合成交给原生画布窗（可控脏矩形、可控帧率），把表单/设置/插件交给 WPF（IME/UIA 成熟、界面代码可复用 80-95%）。
反过来，如果让 WPF 用 `AllowsTransparency` 承载全屏画布，就会吃整窗 ULW 的税——这正是 W1 明确不做的。

排序与理由：

1. **W1（WPF 壳 + 独立原生画布窗）**：唯一同时满足 Win7 一等支持、低延迟覆盖、表单型 UI、插件 UI 原样复用的组合。
2. **Qt 5.15 Widgets（+ .NET 业务进程）**：Win7 兼容最扎实、Widgets 表单/IME/UIA 能力强；
   但要换语言、UI 复用 0%、C# 业务需跨进程桥接。属于“团队本来就会 Qt”时的最优替代。
3. **Avalonia**：同语言、现代 XAML，但 Win7 非一等支持、与 D3D 画布互操作要自研、插件 UI 0%；
   风险高于收益，只能作为“坚决不用 WPF”时的同语言折中。
4. **WebView2 / Electron**：表单开发最快，但冻结运行时 + 无法低延迟嵌入原生画布，画布只能走两窗叠加。
5. **Uno Platform**：定位与 Avalonia 重叠且更冷门，Win7 路径无官方背书。
6. **ImGui / 自绘 + 轻量控件库**：与画布协作最好，但表单、IME、无障碍、主题的债最重；
   只适合调试 HUD、画布内小浮层，不适合 172 个设置页 + 插件界面。

排除：**WinUI3**（Win10 1809+ / Windows App SDK / WinRT / DComp）、**Flutter**（Windows desktop 最低 Win10）。

**最接近的折中（若 W1 被否决）**

- 不接受 WPF → **Qt 5.15 Widgets** 做 UI，保留 .NET 业务进程，用 IPC/共享内存传笔画与状态。
- 不接受换语言 → **Avalonia**，但必须先做 Win7 POC（透明窗 + 输入法 + D3D 纹理接入三件事）。
- 只做 Win10+ → Avalonia / WinUI3 才可能反超 WPF；但这不是当前约束。

**这条结论与 Q1 的关系**

- Q1 原来的问法是“UI 框架是否保留 WPF”，属于二选一；本轮评估后，Q1 升级为
  **“是否确认 W1：WPF 壳只做不透明窗体与小面积浮窗，全屏透明覆盖交给独立原生画布窗，渲染器保持同一套”**。
- 推荐答案仍是“是”。理由不是 WPF 性能更好，而是它同时满足：Win7 一等支持、表单/插件 UI 可复用 80-95%、
  IME/UIA 成熟，且**不把全屏透明合成放进 WPF**（避开整窗 ULW 税）。
- 影响面：Q1 只决定表现层——Phase 2 的 UI/控件、Phase 4 的插件 UI 宿主、Phase 3 的 PPT 面板；
  **不改变** D2 文档模型、D4 输入、D9 呈现档位、D10 运行时。否决 W1 不会让画布变快或变慢，
  只会让 UI 与插件生态的重写量大幅上升。
- 若 Q1 否决 W1，必须同步重做 Phase 2 与 Phase 4，并按 Q1a 的备选顺序重估复用率与工期。
- **若把“插件必须可用”作为硬前提，结论进一步收敛：见 D1.1，W1 是唯一可行项，
  Qt/Avalonia/WebView2 都意味着插件生态重启。** 本节的排序只在“不考虑插件”时成立。

### D1.1 插件体系视角复核：结论仍是 W1，但 W1 的含义要收窄

> 本节不是复用 D1 的通用结论，而是从“插件是编译好的二进制生态”这个前提出发重新评估。
> 结论先行：**要插件化，前端只能选 W1；但 WPF 的角色从“设置页壳”升级为“插件 UI 的 ABI 宿主”**。

#### （1）community 插件机制的实际形态（已核实）

| 维度 | 实际实现 | 证据 |
|---|---|---|
| 加载方式 | 扫描 `Plugins/<id>/manifest.json`，兼容根目录裸 DLL；`.icpx` 包解压安装；每个插件一个**可回收 `AssemblyLoadContext`**，反射查找 `[PluginEntrance]` | `PluginManager.cs` 第 2291-2411 行、第 663-720 行 |
| 共享程序集 | `iNKORE.UI.WPF*`、`InkCanvas.Controls`、`InkCanvas.PluginSdk` 走**默认 ALC（不可回收）**；插件自带同名 DLL 也会被默认 ALC 抢加载 | `PluginManager.cs` 第 114-174 行 |
| SDK 形态 | NuGet `InkCanvas.PluginSdk`，`TargetFramework=net6.0-windows10.0.19041.0`、`UseWPF=true`；README 明写“最低 .NET 6 + Windows 10 1903+” | `InkCanvas.PluginSdk.csproj` 第 4-5 行、`README.md` 第 19 行 |
| 版本契约 | `ApiVersion`（当前 1.10.0）+ `MinHostVersion` + `VersionRange`；API 主版本变化会让所有旧插件停止加载 | `HostApiRequirement.cs` 第 18 行、`PluginCompatibility.cs` 第 29-67 行 |
| UI 注入 | ① 工具栏：`PluginToolbarItemInfo.ViewFactory: Func<FrameworkElement>`（可带 `PopupContentFactory`）；② 设置页：`GetSettingsView()` 返回 `object`，宿主强转 `UIElement` 塞进 `ContentControl`；③ 画布元素：`ICanvasElementService.InsertElement(FrameworkElement)`；④ 插件自建 WPF `Window` | `IPluginHost.cs` 第 37-42、90-106 行；`PluginSettingsPage.xaml.cs` 第 46-66 行；`ICanvasElementService.cs` 第 32-50 行 |
| 未被使用的钩子 | `IPlugin.GetMainView()` 在全仓库没有调用点，只有 `GetSettingsView()` 被两处设置页使用 | `IPlugin.cs` 第 14-15 行；`SettingsWindow.xaml.cs` 第 930 行 |
| 进程隔离 | **没有**。全部在宿主进程内；ALC 只做“可卸载”，不是“隔离”。`PluginIpcService` 是宿主里的命名管道服务端（4 字节长度前缀 + UTF-8 JSON，单帧 1 MB），给外部进程用，不是插件沙箱 | `PluginRegistrationScope.cs` 第 1-15 行；`PluginIpcService.cs` 第 13-23 行 |
| 稳定性兜底 | 只有“加载失败”自动禁用（30 分钟内 3 次）；运行期 UI 异常靠 `DispatcherUnhandledException` 兜底，**插件卡死会冻结整个宿主** | `PluginErrorRecoveryService.cs` 第 21-24 行；`App.xaml.cs` 第 1015 行起 |
| 热重载 | 已实现：`ReloadPlugin` + ALC 卸载 + 注册逆序撤销 + 委托清理 + GC 校验；但共享 UI 程序集不可回收，**只有插件自身代码能热重载** | `PluginManager.cs` 第 1405、1513、1629、1706 行；`PluginDelegateCleaner.cs` |

两个直接推论：

1. 插件 UI 不是“调几个接口”，而是**直接链接 WPF、宿主控件库和主题库的编译产物**。
   `InkCanvas.Controls`/iNKORE 的 ABI 一变，插件设置页会直接 `XamlParseException`（`PluginManager.cs` 第 114-118 行注释已写明这个坑）。
2. 换前端对插件体系不是“重写页面”，而是**让所有已发布插件同时失效**：CLR 运行时、控件库、主题库三重不兼容。

#### （2）六个问题的逐项回答

| 方案 | ① 插件作者怎么写 UI | ② 版本绑定强度 | ③ 隔离 / 稳定性 | ④ Win7 | ⑤ 二进制兼容与 TFM | ⑥ 热重载 / 资源 / 多语言 | 结论 |
|---|---|---|---|---|---|---|---|
| **WPF（W1）** | 直接 `new` WPF 控件或写 XAML，引用 `InkCanvas.Controls`/iNKORE，返回 `FrameworkElement`；宿主负责挂载、主题、DPI | **中**：.NET/WPF/Win32 ABI 长期稳定；脆弱点是宿主控件库与主题库版本 | 无进程隔离；可另加“进程外插件宿主”获得崩溃隔离 | 可用（net6） | 现有插件是 net6 程序集；**宿主必须保留 net6 腿**，net48 会让插件全部无法加载 | 热重载可用（仅插件自身 ALC）；资源走 pack URI；SDK 无统一 i18n 契约 | **保留（唯一可行）** |
| Qt 5.15 | C++/QML（或 Python 绑定）写界面，引用宿主 Qt 控件库或自建窗口 | **中高**：Qt 5 大版本内二进制兼容，但 MSVC/STL/Qt 6 断代仍是雷 | 无；可用 `QProcess` 做进程外 | 可用 | 与 .NET 插件 0 兼容，需要整包重写 | C++ DLL 被锁，热重载实际靠重启；QML 部分可热载 | 生态重启，不可行 |
| Avalonia | C#/XAML，语法接近 WPF 但控件 API 与样式模型不同 | **高**：版本演进快，官方不承诺跨次版本二进制兼容（以官方策略为准） | 无 | 需 POC，非一等支持 | 现有 WPF 插件 0 兼容 | 运行期插件热重载未验证 | 不可行 |
| WebView2 / Electron | HTML/CSS/JS + 宿主桥；或每插件一个网页 | **低**：Web 契约可独立版本化 | **高**：Chromium 多进程，天然隔离 | 冻结在 109 | 与 .NET 插件 0 兼容 | 热重载、资源、多语言最好 | 只适合设置页/独立插件窗，不能做画布内 UI |
| Uno Platform | 同 Avalonia（WinUI 方言） | 高 | 无 | 无官方背书 | 0 兼容 | 未验证 | 排除 |
| ImGui / Dear ImGui | 插件写绘制代码，编译成 DLL 进宿主 | **极高**：结构体布局/绘制 API/C++ ABI | **无**：插件崩一次宿主全挂 | 可用 | 0 兼容 | 无资源系统，全部自建 | 不适合插件 UI |
| 自绘 + 轻量控件库 | 同上，且要自带控件 | 极高 | 无 | 可用 | 0 兼容 | 全部自建 | 不适合插件 UI |
| WinUI3 / Flutter | — | — | — | **出局**（Win10+） | 0 兼容 | — | 排除 |

补充说明（对应六个问题里最容易被低估的点）：

- **最省事的是 WPF 的 T2 控件工厂**：插件作者拿到的就是熟悉的 WPF，宿主还替他处理工具栏布局、设置页导航、主题与 DPI。这也是现有 48 个插件宿主文件、插件市场和 SDK 文档共同建立的路径依赖。换成声明式契约对**新**作者更简单，但对现有作者是重写。
- **版本绑定最脆弱的地方不是 WPF，而是宿主控件库**：WPF 本身十年 ABI 稳定，真正的断点是 `InkCanvas.Controls` 与 iNKORE 的版本，而它们又被默认 ALC 钉死在进程里（不可回收）。这决定了“升级控件库”必须按破坏性变更管理。
- **隔离不能靠换前端解决**：Qt/Avalonia/ImGui 同样是进程内；WebView2 隔离最好但 Win7 冻结且画布无法嵌入。正确做法是在 W1 上加“可选进程外插件宿主”，而不是换 UI 栈。
- **TFM 是硬约束**：现有插件全部是 `net6.0-windows10.0.19041.0` 程序集。宿主选 net48 → 全部无法加载；宿主选 net6 → 可加载（Win7 上仅限不依赖 WinRT 的插件）。所以 Q2（net6/net48）现在同时是插件生态决策，见 D1.1（5）。
- **热重载是现有资产**：ALC 卸载 + 注册撤销 + 委托清理 + GC 校验这一整套，在 Qt（DLL 锁定）和 ImGui（C++ DLL）上基本要重做或放弃；换前端会直接丢掉这项能力。
- **多语言目前是碎片化的**：SDK 没有任何本地化契约，插件文案各写各的；宿主只有自己的 `PluginStrings`。这是 T1 契约要补的一课（用 `textKey` 而不是硬编码文案）。

#### （3）插件 UI 契约建议：三层，不要一刀切

| 层 | 形态 | 谁渲染 | 优点 | 代价 | 适用 |
|---|---|---|---|---|---|
| **T1 声明式 UI（长期主线）** | 插件返回 `PluginUiNode` 树（JSON/POCO，节点含 `textKey`、绑定到设置键、命令 ID），宿主用自身控件渲染 | 宿主 | 前端无关；主题/DPI/IME/无障碍/多语言统一；可沙箱、可进程外 | 表达力有限；宿主要实现控件词汇表与命令回调；复杂可视化做不了 | 设置页、表单、工具栏配置、新插件默认 |
| **T2 控件工厂（现状，兼容层）** | `Func<FrameworkElement>` / `UIElement` | 插件（WPF） | 表达力最强；现有插件零改动；迁移成本 0 | 与 WPF + 宿主控件库 ABI 绑死；换前端即全灭 | 现有插件、复杂可视化、**画布内元素** |
| **T3 插件自有窗口** | 插件自建 `Window`/HWND | 插件 | 最自由；宿主最省事 | 主题/DPI/焦点/层级不受控；进程内仍不隔离 | 独立工具窗、调试器、逃生舱 |

建议的落地顺序：

1. **一期不动 T2**。任何“统一改成声明式”的强推都会直接打断现有插件生态。
2. **新增 T1**，先覆盖“设置页 + 工具栏配置 + 简单面板”，控件词汇表建议先做
   `Label / Button / Toggle / Slider / ComboBox / Number / Text / Color / FilePicker / Group / Tabs`，
   命令仍走现有的 `RegisterIpcHandler` 或新增命令回调，不引入第二套 RPC。
3. **T3 明确为逃生舱**：不保证主题一致，也不进入宿主导航；文档写清楚。
4. **`ICanvasElementService` 是 T2 的硬边界**：任意 `FrameworkElement` 进画布无法声明式化，
   因此“画布内嵌插件 UI”永久绑定 WPF。想在画布内嵌任意插件控件的同时保留换前端自由，不成立。

对“将来能否换前端”的影响：

- 只有 T1 是前端无关的；T2/T3（尤其画布元素）锁死 WPF。
- 所以“以后可能换前端”的唯一正确投资是：**新增表单型插件 UI 一律走 T1，T2 冻结在兼容层**。
- 不做 T1 就直接承诺“将来可换 Qt/Avalonia”，是自欺欺人。

#### （4）明确结论

- **如果确认要插件化，前端选型仍然是 W1，而且没有第二选择。** 不是 W1 性能最好，
  而是 W1 是唯一不破坏插件二进制生态的方案。
- 取代 W1 的代价：Qt 5.15 / Avalonia / WebView2 都要求“现有插件全量重写 + 宿主控件库重写 + SDK 重新发布”，
  等于放弃现有插件市场。其中 WebView2 还能顺带获得隔离，但 Win7 冻结运行时 + 画布无法嵌入，只能做设置页。
- **若“隔离”是硬需求**（不可信第三方插件），正确做法是 **W1 + 可选进程外插件宿主**：
  插件 UI 跑在自己的 WPF 进程里，宿主用命名管道/共享内存做数据面，watchdog 负责卡死终止；
  成本是窗口归属、焦点、主题、DPI、拖拽的代理，需单独立项。
- 一句话：**W1 + 三层契约 + 可选进程外宿主**。前端不变，插件架构升级。

#### （5）与 Q2/Q7/Q9 的联动

- 现有插件的 TFM 是 `net6.0-windows10.0.19041.0`，且 SDK README 声明 Win10 1903+。
  **宿主选 net48 = 现有插件 100% 无法加载**；因此 Q2 不再是运行时偏好，而是插件生态存续问题。
- 要支持 Win7，SDK 需要**增发 `net6.0-windows`（Win7 腿）**，保留现有
  `net6.0-windows10.0.19041.0` 供 Win10+ 使用；这是对插件作者的“重编译一次”级破坏，源码通常不变。
- 旧二进制在 Win10+ 继续可用；Win7 上只承诺“不依赖 WinRT 投影”的插件可运行，需在兼容矩阵里逐项验证。
- 若最终为“非 EOL”选 net48（Q7），必须同时接受插件生态重启，并在 Q9 重新定义 SDK 与插件市场策略。

### D2. 文档状态归谁：应用层还是渲染器？

- 推荐：**应用层文档为唯一真相，渲染器只做显示与湿墨。**
- 现状问题：渲染器既存笔画又存撤销栈（`DCompInkLayer` 第 93-94 行），对外不可查询；
  多页、保存、选择都绕不过去。
- 落地：
  - 抬笔时 `End` 返回可提交的笔画数据（或在文档层用同一批采样构造）
  - 渲染器新增 `add_stroke` / `replace_page` / `clear` / `snapshot`
  - 撤销/重做由 `UndoStack` 驱动，渲染器不再维护长期历史
- 风险：需要修改 AOT 核心契约；Win7/net6 腿还要同步维护同源托管实现，两份行为必须一致。

### D3. 坐标系与多显示器

- 推荐：**文档坐标统一为 DIP（96 DPI 逻辑像素），渲染器接收“变换 + 缩放”。**
  输入层负责把物理像素换算成文档坐标；PPT/图片/文本等 WPF 元素直接用文档坐标。
- 现状：`InkSurfaceWindow` 只铺主屏，原点 (0,0)，启动时取 `SM_CXSCREEN`（第 33-38 行）；
  RawInput 按虚拟屏换算后再裁剪进主屏（`MainWindow.xaml.cs` 第 545-563 行）。
- 需要拍板：一期是否要求“扩展屏全屏批注/双屏白板”。
  - 若需要：画布层改为每个显示器一个 surface，或一个覆盖虚拟屏的 surface；
    文档坐标要记录目标显示器与 DPI。
  - 若不需要：代码里把“只主屏”写成显式限制，避免以后悄悄踩坑。
- **Win7 额外限制**：Win7 只有系统级 DPI，没有 Per-Monitor V2；混合 DPI 多屏无法正确缩放。
  在 Win7 上建议只承诺“同 DPI 多屏”或单屏；不要把“Windows 通用多屏 DPI”写进验收标准。

### D4. 输入管线：保持纯 RawInput，全平台单一路径

- 结论：**输入层已经是终态，不需要为 Win7 做任何分支，也不引入 WM_POINTER。**
  TouchSuite 当前就是纯 RawInput：`RawHidTouch` 全量解析 HID 报文 + `ContactTracker` 合成手指身份。
- 平台事实：RawInput 自 Windows XP 起可用，**Win7 SP1 原生完整支持**；
  WM_POINTER 是 Win8+ 的封装层，本项目不依赖它，因此输入管线没有任何 Win7 平台缺口。
- 触摸：继续走现有 HID 触摸报文解析（含 Contact Identifier、宽高、Scan Time 回推）。
- 笔/压感：走 RawInput HID 数字化仪报文（Usage Page 0x0D：Tip Switch、Pressure、Barrel Switch、
  In Range、方位/倾角），同样在 Win7 上可用；如需接入，在 `RawHidTouch` 旁边增加同类解析器即可，
  不改变 ContactTracker 的下游契约。
- WPF Touch/Stylus 事件不进入画布，只留给工具栏等 WPF 控件。
- 仅剩的设备差异问题（与 OS 无关）：个别厂商白板 HID 报文不规范，需要设备能力探测与校准档
  （community 的 `TouchCalibration*` 与探针工具可复用）。

### D5. 目标框架：Win7 硬约束下的运行时选择

- 事实：.NET 8/9/10 不支持 Win7；最后一个支持 Win7/8.1 的运行时是 **.NET 6**，已于 2024-11-12 EOL。
  因此 `net10.0-windows` **只能是 Win10+ 分支，不能作为 Win7 分发目标**。
- 现状：`TouchSuite.Ink` 已经是 `net6.0-windows;net10.0-windows` 双目标，
  且 `App.xaml.cs` 有 Win7 兼容分支（第 35-66 行）；这正好可以演化成“Win7 腿 + Win10+ 腿”。

| 方案 | Win7 SP1 | Win10+ | 开发/维护成本 | 主要代价 | 适用判断 |
|---|---|---|---|---|---|
| **D-a. net6 + net10 双目标（现状延续）** | net6 自包含 | net10 | 低：工程已具备 | net6 已 EOL，无安全补丁；AOT 仅 net10 可用 | **推荐作为迁移期默认** |
| D-b. 仅 net6 | net6 自包含 | net6 | 中：需去掉 net10 条件代码 | 放弃现代运行时与 AOT；仍是 EOL | 只求尽快收敛时可接受 |
| D-c. 仅 net48 | net48 | net48 | 高：C#/NuGet/工程适配 | 放弃 net6/net10 生态；性能与现代化受限 | 采购要求“非 EOL 运行时”时选 |
| D-d. net48 + net10 双目标 | net48 | net10 | 最高：两条渲染/插件/CI 腿 | 维护面积接近翻倍 | 长期支持 Win7 且要现代 Win10+ 能力时选 |

- 推荐：**先用 D-a 完成 Phase 0-3（改动最小、与 community 的 net6 代码最匹配）；
  如果交付要求“运行时必须仍在支持期内”，在 Phase 0 就评估切到 D-c/D-d，而不是到后期再返工。**
- 必须同步遵守：
  - **Win7 腿使用 `net6.0-windows`，不要用 `net6.0-windows10.0.19041.0`**；后者会把 Win10 平台契约带进目标，
    容易误用 Win10-only API（community 当前正是这个 TFM，移植时需逐项降级）。
  - 所有共享代码只用 net6 可用的 API；net7+ API 用条件编译隔离。
  - NativeAOT 只在 net10 腿启用；net6/net48 腿跑同源托管渲染器（性能以实测为准）。
  - 插件 SDK 至少提供 net6（或 net48）包；只发 net10 包等于把 Win7 用户挡在门外。
- 需要拍板：**Win7 腿选 net6 还是 net48；是否保留 net10 腿；是否接受 net6 EOL 的安全风险。**

### D6. PPT 联动架构

- 推荐：**只保留 Agent/VSTO 进程外管道**，COM/ROT 作为 `IPPTLinkManager` 的可选适配器后置。
- 理由：主进程直接持有 Office COM 会带来权限、崩溃、版本兼容、WPS 差异等长期问题；
  community 已经有三套实现，说明单一路径不稳。
- **Win7 现实约束**：Office 365 不支持 Win7；Win7 上通常是 Office 2010/2013/2016。
  VSTO 加载项位数必须与 Office 一致（常见为 x86），而主程序可能是 x64——这正是必须进程外管道的原因。
- 需要拍板：Win7 要覆盖哪些 Office 版本；是否必须兼容 WPS；是否要求“不装加载项也能联动”。

### D7. 插件体系：ABI 宿主、三层 UI 契约与隔离

- 现状（已核实，详见 D1.1）：进程内加载，每插件一个可回收 ALC；SDK 是 `net6.0-windows10.0.19041.0` + WPF；
  插件通过 `Func<FrameworkElement>` / `UIElement` 直接进工具栏、设置页、画布；**无进程隔离**。
- 结论：**保留 WPF 作为插件 UI 的 ABI 宿主**，这是 W1 的组成部分；换任何非 WPF 前端等于让已发布插件全部失效。
- UI 契约分三层（见 D1.1）：
  - **T1 声明式 UI**：插件返回 `PluginUiNode` 树，宿主渲染；前端无关，新增表单型插件默认走这条。
  - **T2 控件工厂**：返回 `FrameworkElement`，现有插件原样；冻结为兼容层，不再扩大。
  - **T3 插件自有窗口**：逃生舱，不保证主题/DPI 一致。
- `ICanvasElementService`（任意 `FrameworkElement` 进画布）属于 T2，**永久绑定 WPF**，是 W1 的硬边界。
- 迁移要求：
  - 保留程序集名 `InkCanvas.PluginSdk`、命名空间、接口签名；`ApiVersion` 大版本不变。
  - SDK **增发 `net6.0-windows`（Win7 腿）**，保留现有 `net6.0-windows10.0.19041.0`；
    旧二进制在 Win10+ 继续可用，Win7 只承诺不依赖 WinRT 投影的插件。
  - 宿主必须保留 net6 运行时腿才能加载现有插件；net48 等于插件生态重启（见 Q2/Q7/Q9）。
- 隔离：一期不做进程隔离；Phase 4 后评估“可选进程外插件宿主”
  （插件 UI 跑独立 WPF 进程 + 命名管道 IPC + watchdog），用于不可信插件与卡死隔离。
  需要代理窗口归属、焦点、主题、DPI、拖拽，成本单列。
- 不承诺：插件访问 `MainWindow` 内部字段、旧 `InkCanvas` 控件、`FindName("inkCanvas")`；这类插件按不兼容处理。

### D8. 窗口拓扑：Win8.1+ 与 Win7 必须分开设计

- **Win8.1+（A 档）**：保留“独立画布 HWND + WPF 壳置顶”的现状，新增统一 Z 序协调器。
- **Win7 SP1（B 档）**：渲染仍是同一套 D2D/D3D GPU，只是没有 DComp 合成。
  白板（不透明）模式直接用 DXGI 交换链在普通 HWND 呈现；批注（透明覆盖）模式改用
  “WPF 透明窗口 + `D3DImage` + D3D9Ex”把画布放进 WPF 窗口内——此时画布与工具栏同属一个 HWND，
  命中测试更简单，但会多出 WPF 合成的一帧左右延迟。
- **Win7 最终回退（C 档）**：Aero/DWM 不可用或 RDP 时，退回 GDI+ `UpdateLayeredWindow`。
- **不推荐 `HwndHost` 作为统一方案**：它在 WPF 里仍是独立子 HWND，空域与透明问题都还在；
  Win7 应优先 `D3DImage`，DComp 档应继续用顶层独立 HWND。
- 必须处理：PPT 放映窗口、浮动工具栏、通知、其他置顶窗口的层级竞争；三档后端都要走同一个 `IInkSurface` 契约。

### D9. 画布合成路径与运行时探测（因 DComp 版本限制新增）

- **关键认知：DComp 是合成/呈现层，不是渲染层。** 拆成两半看：
  - **渲染（画笔画到哪里）**：D2D/D3D GPU 绘制，Win7 完全可用，三档共用同一套渲染代码。
  - **呈现（渲染结果怎么上屏）**：只有这一步需要分档。DComp 只是 A 档的呈现通道。
- **硬事实**：
  - `DCompositionCreateDevice` 最低 Windows 8；`DCompositionCreateDevice2` 最低 Windows 8.1。
  - TouchSuite 当前使用的是 device2，因此 **Win7 与 Win8.0 不能用 DComp 呈现**（渲染不受影响）。
  - Platform Update KB2670838 只补 D2D/DWrite/D3D11.1/DXGI1.2/WIC/WARP/WAM，**不包含 DComp**。
- **三档呈现后端（渲染器同一套）**：

| 档位 | 触发条件 | 呈现方式 | 渲染 | 能力 |
|---|---|---|---|---|
| A | Win8.1+、DWM 开启、`dcomp.dll` 可加载 | 独立 HWND + DComp 合成 | D2D/D3D GPU | 现有全部能力（预测/笔锋/144Hz 节流） |
| B | Win7 SP1+、DWM/Aero 开启、有可用 GPU | D2D/D3D GPU 渲染 → D3DImage/交换链上屏 | D2D/D3D GPU | 全部能力；延迟略高；可关部分预测换稳定 |
| C | 无 DWM/Aero、RDP、无 GPU、D3DImage 初始化失败 | GDI+ `UpdateLayeredWindow` | GDI+（CPU） | 基础书写；自动降帧率/关笔锋预测 |

- **B 档的实现要点**：`D3DImage` 只接受 D3D9/D3D9Ex 表面，现有 D3D11 渲染结果不能直接塞进去，
  但**渲染本身仍然是 GPU**。两条路径：
  1. D3D11 渲染到共享纹理 → D3D9Ex `OpenSharedResource` 打开 → `D3DImage`——单一渲染器，跨 API 共享，Win7 上必须实测；
  2. 新写 D3D9Ex 绘制实现（复用 `StrokeModeler` 的几何/采样）——最稳，但要维护第二套绘制代码。
  兜底 B1 = WPF `InkCanvas`（最省事，性能最差）。
  **另外：白板（不透明背景）模式下，B 档可以直接用 DXGI 交换链在普通 HWND 上呈现，
  完全绕开 D3DImage——这是最接近 A 档性能的路径，应优先验证。**
  **Phase 0 尖刺必须先验证交换链直呈与共享纹理路径，否则 Win7 后端工作量会被严重低估。**
- B 档还要求 **Aero/DWM 开启且 WPF 未退到软件渲染**；`D3DImage` 在软件渲染下不可用。
  因此 Phase 0 必须实测“`AllowsTransparency` 透明窗 + D3DImage”组合；失败则退 B1 或 C 档。

- **探测顺序（启动时一次）**：
  1. OS 版本（用 `RtlGetVersion` 或 `VerifyVersionInfo`，不要信 `GetVersionEx` 的兼容层）。
  2. `DwmIsCompositionEnabled`；`SM_REMOTESESSION` 判断 RDP。
  3. `LoadLibrary("dcomp.dll")` + `GetProcAddress("DCompositionCreateDevice2")`；
     **不要在启动路径无条件加载或调用 dcomp.dll**（P/Invoke 与 `NativeLibrary` 都可能抛异常），
     必须探测成功后再创建 DComp 设备。
  4. `D3D11CreateDevice` 取 feature level；失败再试 D3D9Ex。
  5. 选择 A/B/C，并把结果写入诊断日志与设置页“当前渲染后端”。
- **行为差异只在呈现**：A 档保留预测与高频呈现；B/C 档可自动关闭预测、降低呈现频率，
  但笔迹落点与文档数据必须与 A 档一致；档位切换对用户透明，不改变任何功能的可用性。
- **测试矩阵**：Win7 SP1（Aero 开/关、RDP、Basic 显卡）、Win8.1、Win10、Win11；每档都要跑保存/打开与撤销。

### D10. NativeAOT 与 Win7 腿（因运行时新增）

- NativeAOT 从 .NET 7 起才可用；**net6/net48 腿没有 AOT**，`TouchSuite.Ink.Core` 只能服务 net10 腿。
- 选项：
  1. Win7 腿跑同源托管渲染器（推荐先做，代码同一份，行为最一致）。
  2. 另编一个纯 C++/Win32 渲染 DLL（D2D/D3D9Ex），两腿共用；工作量大，但可同时服务 Win7 与 Win10。
  3. 只为 net10 腿保留 AOT，Win7 不管——等于接受 Win7 性能略低。
- 推荐：**Phase 1-3 用托管渲染器，Phase 0 实测 Win7 的输入到显示延迟；
  若明显不达标，再评估 C++ 渲染 DLL，而不是提前重写。**
- 需要拍板：Win7 是否需要 32 位支持（AOT 只有 x64；32 位 Win7 只能走托管或 C++ x86 DLL）。

---

## 6. 风险清单

| # | 风险 | 影响 | 规避 |
|---|---|---|---|
| R1 | 渲染器无读取/回放接口 | 阻塞多页、保存、选择、PPT | Phase 0 先做 C ABI 尖刺；不改完不进入 Phase 1 |
| R2 | 撤销/擦除语义迁移 | 用户数据丢失、撤销错乱 | 文档层记录“删除的笔画”而非像素；用一致性自检 |
| R3 | 每页重放成本 | 翻页卡顿 | 页级缓存 + 只回放可见页；必要时双缓冲页面层 |
| R4 | 物理像素 vs DIP | 笔迹偏移、选择框错位、PPT 对不齐 | D3 先定坐标系；坐标转换只在输入边界发生 |
| R5 | DComp 表面与 WPF 层级 | 工具栏被盖、点击穿透失效 | A 档保留独立窗口；B 档画布进 WPF 窗口；统一 Z 序管理器 |
| R6 | 多显示器/DPI 热插拔 | 画布尺寸错、笔迹画到屏外 | 一期明确单屏限制；Win7 只承诺系统 DPI/同 DPI 多屏 |
| R7 | 输入设备差异 | 部分白板收不到/身份错乱 | 纯 RawInput HID 单一路径（Win7 无平台缺口）+ 设备能力探测 + 现有探针工具 |
| R8 | AOT 工具链缺失 | CI/新机器构建失败 | AOT 只用于 net10 腿；Win7 腿托管回退；CI 双构建校验 |
| R9 | 运行时两条腿长期并存 | 特性漂移、测试面积翻倍 | D5 拍板；CI 同时构建 net6/net10；维护显式特性矩阵 |
| R10 | 插件 ABI/反射 | 旧插件崩溃 | 兼容清单 + 进程内隔离 + 失败禁用；必要时插件进程外 |
| R11 | Office/VSTO 权限与位数 | PPT 联动时好时坏 | 保持进程外；加载项位数随 Office；主程序位数独立 |
| R12 | 文件格式兼容 | 旧 .uink 打不开 | 以旧社区读取器做黄金文件回归；只增不改字段 |
| R13 | 热路径被文档层拖慢 | 书写延迟回退 | 文档层只在抬笔提交；实时段仍由渲染器独占 |
| R14 | 媒体/文本进入原生画布 | 命中测试、排版、输入法复杂化 | 媒体与文本优先留在 WPF 层，文档只存变换与引用 |
| R15 | 大规模 UI 移植的回归面 | 设置/工具栏行为漂移 | 按“能力开关”分阶段；每阶段附回归清单 |
| **R16** | **Win7 没有 DComp** | 仅呈现通道不可用（渲染仍是 GPU）；若误绑 DComp 则透明层黑屏/闪烁 | D9 三档呈现 + 启动探测；dcomp.dll 延迟加载；Phase 0 必须在 Win7 实机验证 |
| **R17** | **Win7 关闭 Aero/DWM 或 RDP** | WPF 透明窗黑底、绘制退化 | 检测 `DwmIsCompositionEnabled`/`SM_REMOTESESSION`，切不透明模式或 C 档 GDI |
| **R18** | **net6 已 EOL** | 安全合规风险、无补丁 | 自包含分发；若交付要求受支持运行时，Phase 0 切 net48；限制高权限网络面 |
| **R19** | **Win7 腿无 AOT/老 GPU** | 书写延迟可能回退 | 托管渲染器先实测；不达标再评估 C++ 渲染 DLL；B 档可关预测 |
| **R20** | **Win7 32 位 / Office 位数组合** | 构建与插件矩阵爆炸 | 明确支持矩阵；32 位只走托管；PPT 始终进程外 |
| **R21** | **D3DImage 跨显卡/跨屏性能下降** | B 档多屏书写掉帧 | Win7 建议单屏或同显卡多屏；跨显卡不承诺 |
| **R22** | **Win7 无 Per-Monitor V2** | 混合 DPI 下界面/笔迹错位 | 自动按系统 DPI 缩放；混合 DPI 场景提示用户并降级为单屏适配 |
| **R23** | **B 档呈现路径不确定** | 共享纹理跨 API 在 Win7 未验证；可能需要第二套 D3D9Ex 绘制实现 | Phase 0 按序验证：交换链直呈（白板）→ 共享纹理 D3DImage（批注）→ D3D9Ex 绘制；兜底 B1 = WPF InkCanvas |

---

## 7. 迁移顺序与最小可验证起点

### 7.1 先做哪一块最容易验证？

**第一优先：UInk 纯托管读写器移植。**

- 输入：`UInk/UInkModel.cs`、`UInkReader.cs`、`UInkWriter.cs`、`UInkExtraArchive.cs`、`UInkFormatters.cs`
- 方式：原样搬进 `TouchSuite.Ink.Model/IO`，只改命名空间
- 验证：构造含 3 页、若干笔/形状/媒体的文档 → 写 → 读 → 再写，做字节级/结构级对比
- 为什么最容易：无 UI、无 P/Invoke、无 Office；失败点单一，几分钟就能判断

**第二优先（决定成败）：渲染器回放尖刺。**

- 给 `TouchSuite.Ink.Core` 增加最小导出：装载一批已提交笔画、清空、枚举/快照
- 用 `--selftest` 生成 1000 笔，清空，再回放，比较笔画数/包围盒/宽度/颜色
- 同时验证 DComp 与 GDI 两个后端
- 为什么必须先做：如果渲染器无法成为“页面显示器”，整个文档模型方案要重设计

**第三优先：浮动工具栏最小集。**

- 搬 `InkCanvas.Controls` 的按钮/弹层，接到现有 `InkToolViewModel`
- 这是“看得见”的成果，风险低，可用于给老师试用

### 7.2 每一步怎么判断可以继续？

| 检查点 | 通过标准 | 不通过怎么办 |
|---|---|---|
| C0 构建 | net6 与 net10 两个 TFM 构建通过，现有 `--selftest` 通过 | 先修构建，不进入移植 |
| **C0-W Win7 启动** | **Win7 SP1 实机/虚拟机可启动、可书写；渲染后端被正确探测（A/B/C）** | **先修后端探测与回退，不进入 Phase 1** |
| C1 UInk 回归 | 往返结构一致；旧读取器能打开新文件 | 只保留旧格式导出，暂缓新字段 |
| C2 回放尖刺 | 1000 笔回放 ≤ 1 帧；画面与直接书写一致 | 缩小到“每页缓存 + 仅可见页回放”，或重设渲染契约 |
| C3 单页白板 | 写/擦/撤销/保存/打开全通过；30 分钟无内存增长 | 不进入多页，先修文档层一致性 |
| C4 多页白板 | 20 页 × 500 笔切换可接受；选择/移动撤销正确 | 降级为“页数上限 + 手动清理”，或优化页缓存 |
| C5 PPT | Win7 两种 Office + Win10 三种 Office 回归通过；进程隔离有效 | 只保留 Agent 路径，COM/ROT 延后 |
| C6 插件 | 至少 2 个真实插件通过；失败可禁用；Win7 腿可加载 | 降低兼容承诺，改为源码级迁移 |
| C7 切换 | 必选功能清单 ≥90%；Win7 与 Win10 均无 P0/P1 | 保留旧程序作为并行入口 |

### 7.3 建议的第一个可运行里程碑

`TouchSuite.Ink --whiteboard`：

- 单页、可写、可擦、可撤销、可保存/打开 `.uink`
- 输入仍是现有 RawInput 管线；Win8.1+ 走 DComp，Win7 走 B/C 档
- 不引入 PPT、插件、设置页大改
- **在 Win7 SP1 与 Win10+ 各写一节课，再打开文件确认笔迹还在**
- 验收人可直接用触控屏操作，不需要开发环境

---

## 8. 待拍板清单

### 8.1 已确认前提

- **Windows 7 SP1 及以上是硬约束**，所有阶段都必须有 Win7 可运行路径或明确降级。
- **功能不因 Win7 而砍**：单一功能集，运行时能力探测自动回退；高平台完整能力，Win7 自动降级。
- **DComp 只是合成层**：Win7 缺 DComp 不影响 D2D/D3D GPU 渲染；回退的是呈现通道，不是渲染器。
- **输入已是终态**：TouchSuite 现为纯 RawInput（XP 起可用），Win7 无平台缺口，不引入 WM_POINTER。
- 本次先做规划，不进行大手术式改动。
- TouchSuite 现有画布输入/渲染主体保留；community 的 `Ink/Native` 不复活。

### 8.2 必须先拍板的点（阻塞 Phase 0/1）

| 编号 | 决策 | 推荐 | 为什么必须先定 |
|---|---|---|---|
| Q1 | UI 前端是否确认横向评估结论 W1（WPF 壳 + 独立原生画布窗 + 三档呈现） | 是；WPF 只做不透明窗体与小面积浮窗，全屏透明覆盖由原生画布窗承担；插件视角复核见 D1.1，结论不变 | 决定 Phase 2 UI/控件与 Phase 4 插件 UI 的复用率与工作量 |
| Q1a | 若否决 W1，备选顺序与重做范围 | Qt 5.15 Widgets（+ .NET 业务进程）> Avalonia > WebView2 > Uno；否决即重做 Phase 2/4 并重估复用率。**若插件生态是硬前提，本备选顺序不成立（见 D1.1）** | 决定是否换语言、是否引入 IPC、是否接受 Win7 POC 风险 |
| Q2 | Win7 腿运行时：net6 还是 net48 | 迁移期 net6（现状延续）；**插件二进制生态强制 net6**：选 net48 会让现有插件全部无法加载；若要求非 EOL，则 net6(Win7) + net10(Win10+) 双腿 | 决定依赖、插件 TFM、CI 与安装包 |
| Q3 | 是否保留 net10 腿 | 保留（Win10+ 性能与现代能力） | 决定是否双构建、AOT 是否保留 |
| Q4 | Win7 的 B 档呈现路径选哪条：交换链直呈（白板）/ 共享纹理 D3DImage（批注）/ D3D9Ex 绘制 | Phase 0 按 R23 顺序实测后定；C 档 GDI 恒为最终回退 | 决定 Win7 书写延迟上限与实现量 |
| Q5 | Win7 是否支持 32 位 | 建议只支持 64 位；32 位另评估 | 决定 AOT/渲染 DLL/插件位数矩阵 |
| Q6 | 多显示器范围 | Win7 单屏或同 DPI 多屏；Win10+ 可虚拟屏 | 决定文档坐标系与 surface 拓扑 |
| Q7 | 是否接受 net6 EOL 的安全风险 | 需产品/安全负责人确认；但选 net48 等于放弃现有插件生态，必须与 Q2/Q9 联动决策 | 影响交付合规与后续补丁策略 |

### 8.3 进入对应阶段前必须拍板

| 编号 | 决策 | 推荐 | 最晚时间 |
|---|---|---|---|
| Q8 | PPT 只保留 Agent/VSTO？覆盖哪些 Office 版本？是否兼容 WPS？ | 只保留 Agent；Win7 覆盖 2010/2013/2016 | Phase 3 前 |
| Q9 | 插件二进制兼容是否硬要求；SDK 发哪些 TFM | 源码兼容优先；SDK 增发 net6.0-windows（Win7 腿），保留 net6.0-windows10.0.19041.0；T2 控件契约冻结 | Phase 4 前 |
| Q10 | UInk 是否唯一规范格式；是否需要内部 JSON 草稿 | UInk 唯一规范格式 | Phase 1 前 |
| Q11 | Z 序协调器覆盖范围（PPT/浮动栏/通知/其他置顶窗） | 统一入口，禁止各处自行 SetWindowPos | Phase 3 前 |
| Q12 | 是否接受 Win7 上关闭笔锋预测/降低帧率 | 接受，作为 B/C 档明确行为 | Phase 0 结束前 |
| Q13 | 插件 UI 契约是否按 T1/T2/T3 分层落地 | 是；新插件默认 T1，T2 冻结为兼容层，T3 仅作逃生舱 | Phase 4 前 |
| Q14 | 是否引入进程外插件宿主，优先级如何 | Phase 4 后评估；不可信第三方插件场景视为硬需求 | Phase 4 前 |
| Q15 | 插件多语言与主题由谁统一 | 主题由宿主统一；T1 使用 `textKey`，T2 插件自管文案 | Phase 4 前 |

---

## 附录：证据索引

TouchSuite（相对 `TouchSuite/`）：

- `src/TouchSuite.Ink/TouchSuite.Ink.csproj`：多目标、AOT 发布与源链接（第 5、20-30、42-63 行）
- `src/TouchSuite.Ink.Core/Ink/InkTypes.cs`：`InkSample`/`InkStroke`/`InkCommand`/`IInkLayer`（第 17-203 行）
- `src/TouchSuite.Ink.Core/Ink/DCompInkLayer.cs`：DComp+D2D 结构与撤销栈（第 7-35、93-94 行）
- `src/TouchSuite.Ink.Core/Ink/GdiInkLayer.cs`：ULW/GDI+ 回退
- `src/TouchSuite.Ink.Core/InkSurfaceWindow.cs`：独立画布窗口与命中测试（第 5-13、33-38 行）
- `src/TouchSuite.Ink.Core/Input/RawHidTouch.cs`：HID 全量解析（第 5-23 行）
- `src/TouchSuite.Ink.Core/Input/ContactTracker.cs`：身份合成与抬手确认（第 5-14、38-61 行）
- `src/TouchSuite.Ink/MainWindow.xaml.cs`：输入/手势/手掌/落笔（第 470-703 行）、后端选择（第 318-320 行）
- `src/TouchSuite.Ink.Core/NativeApi.cs`：现有 C ABI 导出（无文档读取接口）
- `src/TouchSuite.Ink.Core/TouchSuite.Ink.Core.csproj`：画布源码归属（默认通配编译，不再有链接清单）
- `src/TouchSuite.Ink.Core/Settings/InkSettings.cs`：AOT 安全的手写 JSON 解析

community（相对 `InkCanvasForClass/community/`）：

- `Ink Canvas/InkCanvasForClass.csproj`：TFM、依赖、项目引用、原生墨迹排除（第 6-9、121-175、485-495 行）
- `Ink Canvas/MainWindow.xaml.cs`：页模型与主窗口 partial（第 47-49、2555-2561 行）
- `Ink Canvas/MainWindow.xaml`：`inkCanvas`、`EraserOverlayCanvas`、媒体/视频元素（第 217-240 行）
- `Ink Canvas/MainWindow_cs/MW_CanvasInk.cs`：插件画布服务与 `StrokeCollection`
- `Ink Canvas/MainWindow_cs/MW_PageListView.cs`：页缩略图与 TimeMachine 重放（第 45-60 行）
- `Ink Canvas/MainWindow_cs/MW_TouchEvents.cs`：WPF 触摸/多指路径
- `Ink Canvas/Ink/Native/`：已回退的原生湿墨实验（21 文件）
- `Ink Canvas/UInk/UInkSaveService.cs`、`UInkWriter.cs`：两阶段原子保存
- `Ink Canvas/Helpers/PPTAgentLinkManager.cs`、`IPC/PPTAgentPipeClient.cs`：进程外 PPT 管道
- `Ink Canvas/Plugins/`、`InkCanvas.PluginSdk/IPluginHost.cs`：插件宿主与 SDK 面
- `Ink Canvas/Automation/AutomationBootstrap.cs`：DI 工作流引擎
- `Ink Canvas/Windows/SettingsViews/Helpers/SettingsManager.cs`：强类型设置与 419 个保存点
- `InkCanvas.PowerPointAddIn/`：VSTO 加载项（net472，独立构建）

---

## 参考资料（Win7 相关，均为官方文档）

- [DCompositionCreateDevice（最低 Windows 8）](https://learn.microsoft.com/en-us/windows/win32/api/dcomp/nf-dcomp-dcompositioncreatedevice)
- [DCompositionCreateDevice2（最低 Windows 8.1）](https://learn.microsoft.com/en-us/windows/win32/api/dcomp/nf-dcomp-dcompositioncreatedevice2)
- [Install .NET on Windows：Win7/8.1 已无受支持版本](https://learn.microsoft.com/en-us/dotnet/core/install/windows)
- [.NET Framework 4.8 离线安装程序（支持 Windows 7 SP1）](https://support.microsoft.com/en-us/servicing/dotnetframework/2019/10/microsoft-net-framework-4-8-offline-installer-for-windows)
- [Platform update for Windows 7 SP1（KB2670838：D2D/D3D11.1/DXGI1.2，不含 DComp）](https://support.microsoft.com/help/2670838)
- [WPF and Direct3D9 interop（D3DImage/D3D9Ex）](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/wpf-and-direct3d9-interoperation)
- [Performance considerations for Direct3D9 and WPF interop](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/performance-considerations-for-direct3d9-and-wpf-interoperability)
- [Qt 5.15 支持平台（含 Windows 7）](https://doc.qt.io/qt-5/supported-platforms.html)
- [Qt 6 支持平台（Windows 10 1809+）](https://doc.qt.io/qt-6/supported-platforms.html)
- [Flutter Windows desktop 环境要求（Windows 10+）](https://docs.flutter.dev/platform-integration/windows)
- [Electron 对 Windows 7/8/8.1 的停止支持（Electron 22 为最后版本）](https://www.electronjs.org/blog/windows-7-to-8-1-deprecation)
- [Windows App SDK 系统要求（Windows 10 1809+）](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/system-requirements)
- [Microsoft Edge / WebView2 支持的操作系统（Win7 已停止支持）](https://learn.microsoft.com/en-us/deployedge/microsoft-edge-supported-operating-systems)
