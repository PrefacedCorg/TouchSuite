# TouchSuite.Ink / TouchSuite.Ink.Core 项目地图

> **范围**：只覆盖 `src/TouchSuite.Ink`（WPF 宿主）与 `src/TouchSuite.Ink.Core`（AOT 画布核心）。
> 仓库里的 `Receiver` / `android` / `driver` / `App`（校准）/ `HidDump` / `HidTouchBridge` / `App.old` **不属于本范围**，
> 除构建顺序外不要顺手改。
> 最后核对：2026-11-16，HEAD `7dc85a2`，本机实测通过（Win10 19045 / .NET 10.0.403 / 3840×2160 DPI3 / DComp 硬件 / AOT version=1）。

---

## 1. 这两个项目是什么关系

```
TouchSuite.Ink.exe（WPF 宿主，net6 + net10 双腿）
├─ WPF 层：工具栏 / 设置窗 / 模式与工具状态 / 输入分发 / 笔画与手势业务
└─ 引用 TouchSuite.Ink.Core.csproj —— 只为「构建顺序 + AOT 发布」，ReferenceOutputAssembly=false
      │
      ├─ 情况 A：输出目录里有原生 TouchSuite.Ink.Core.dll（3.2MB，NativeAOT）
      │     → Native/NativeCanvas.cs 用 NativeLibrary 加载，画布走 tsink_* 导出（P/Invoke）
      └─ 情况 B：加载失败（没装 MSVC / 没发布 / net6 腿）
            → csproj 把 Core 的源码「链接」进宿主，直接 new 托管实现（DCompInkLayer …）

TouchSuite.Ink.Core（net10.0-windows，无 WPF、无 WinForms）
└─ 画布源码的唯一所有者：渲染器 / 笔迹模型 / 几何 / 形状识别 / HID 解析 / Win32·D2D 互操作 / 设置 / 日志
```

**一句话**：Core 是「画布的一切」，Ink 是「工具栏 + 输入编排 + 业务规则」。
两者同一个 `namespace TouchSuite.Ink`，靠 `internal` 在链接编译时互通。

> net6 腿（Win7 兼容）**没有 AOT**：NativeAOT 从 .NET 7 才有。所以 Win7 上必定走托管实现，
> 且只能得 D2D+ULW 一档（DComp 需要 Win8.1+）。

---

## 2. 文件地图

### 2.1 `TouchSuite.Ink.Core`（10,325 行）

| 文件 | 行 | 职责 | 改它要小心 |
|---|---:|---|---|
| `NativeApi.cs` | 337 | 唯一 C ABI 导出面（`tsink_*`），把托管对象包成 `GCHandle` | **导出名/签名即 ABI**，宿主 `NativeCanvas.cs` 必须同步 |
| `InkSurfaceWindow.cs` | 150 | 纯 Win32 全屏画布窗（永不收输入），承载 DComp 树 / ULW 位图 | 静态 WndProc + `LiveWindows` 字典，委托不能随实例释放 |
| `Log.cs` | 64 | 写 `<exe>/logs/Ink_时间戳.log`，跨宿主/核心共用一份 | AOT 下 `AppContext.BaseDirectory` 是 dotnet 目录，靠 `TSINK_LOG_DIR` |
| `Ink/InkTypes.cs` | 272 | **全部数据契约**：`InkSample` `RectI` `InkMatrix` `InkStroke` `UndoEntry` `InkCommand` 家族、`IInkLayer` `IMouseHost` `IInkSurface` `InkLayerBase` | 改 `InkCommand` 只需同步 `DCompInkLayer.Process`（唯一消费者） |
| `Ink/DCompInkLayer.cs` | 2927 | 主力渲染器：D3D11 + D2D1，**唯一绘制实现**（提交分 DComp / ULW，另有实验 D3D11 三角）+ 渲染线程 + 命令处理 + 撤销栈 + 脏区 + 预测 | 最复杂的文件，动前先读 `RenderLoop` / `Process` |
| `Ink/StrokeModeler.cs` | 775 | 位置模型：弹簧平滑 + wobble + 固定间隔重采样、曲率感知预测、速度→笔宽、收锋、`Finish` | 观感（跟手度/笔锋）都在这里 |
| `Ink/StrokeOutline.cs` | 381 | 整条笔画轮廓回环生成 + `FillOutline`（`OutlineFill` 渲染路径） | 虚线与几何抬手连线的问题集中在这 |
| `Ink/GeometryShapes.cs` | 827 | 几何图形生成（矩形/圆/椭圆/多边形/箭头…）与折线加密 | 与形状标签、吸附点耦合 |
| `Ink/ShapeRecognizer.cs` | 275 | 手绘识别成 线/三角/四边/圆椭圆（RDP + 模式拟合） | 与 `MainWindow.TryRecognizeShape` 配对 |
| `Ink/SvgExporter.cs` | 156 | 导出当前笔画为 SVG | 在渲染线程跑（`CmdExportSvg`） |
| `Ink/D3D11StrokeShaders.cs` | 89 | 实验 D3D 三角渲染的 HLSL 与顶点格式 | 由 `InkSettings.D3DRender` 开关 |
| `Interop/Graphics.cs` | 501 | D2D1 / D3D11 / DComp / DWrite 的 COM 互操作声明 | 手写 vtable 顺序，错一位就崩 |
| `Interop/Vtbl.cs` | 203 | 手写 COM vtable 调用助手 | 同上 |
| `Interop/Win32.cs` | 153 | user32/gdi32/kernel32 P/Invoke 与结构体 | — |
| `Input/InputThread.cs` | 300 | **唯一输入线程**：自己的隐藏窗口 + `RIDEV_INPUTSINK`，解析后整批投给 UI | 触摸与鼠标必须共用一条线程保序 |
| `Input/RawHidTouch.cs` | 819 | HID 触摸报文解析（一个 WM_INPUT 多份子报文逐份回放、按 LinkCollection 取值、Units 低 4 位、合成指针设备适配） | 别改成按数组取值（.NET 10 会崩） |
| `Input/RawMouseInput.cs` | 643 | RAWMOUSE 多鼠标、绝对/相对、触摸提升去重（`NoteTouchContacts`） | 与 `NativeMouseRouter` 配对 |
| `Input/ContactTracker.cs` | 567 | 触点合成：CID 优先、最近邻兜底、位置不滤波、宽高中值滤波、抬手确认窗 | 断笔/粘笔问题都在这 |
| `Input/NativeMouseRouter.cs` | 116 | 鼠标报文 → 画布/工具栏命中路由 | 工具栏命中依赖宿主推的 `ToolbarHit` |
| `Input/InputTrace.cs` | 85 | `--inputtrace` 的逐帧跟踪日志 | — |
| `Native/CursorImage.cs` | 290 | 软件鼠标光标位图 | — |
| `Settings/InkSettings.cs` | 283 | `settings.json` 读写（手写扫描，不用反射）+ 命令行覆盖 | `Save` 必须写 `_data` 原值 |

### 2.2 `TouchSuite.Ink`（4,715 行）

| 文件 | 行 | 职责 |
|---|---:|---|
| `App.xaml.cs` | 103 | 启动参数解析、日志初始化、Win7 兼容兜底（`SetProcessDPIAware`、Aero 检查） |
| `MainWindow.xaml` | 145 | 透明置顶工具栏 + 输入面（`#01000000`）+ 橡皮光标 + 几何网格/标签 |
| `MainWindow.xaml.cs` | **3236** | 宿主全部业务：输入分发、模式/工具、笔画生命周期、手掌擦、双指手势、形状、工具栏命中、设置联动 |
| `SettingsWindow.xaml(.cs)` | 82 / 169 | 设置对话框；「校准」按钮 `ShowDialog` 打开 `TouchSuite.App.MainWindow`（唯一跨界依赖） |
| `ViewModels/InkToolViewModel.cs` | 210 | 工具栏状态唯一来源（模式/工具/颜色/粗细/橡皮/双指/手掌擦/几何） |
| `ViewModels/InkColor.cs` | 17 | 颜色值对象 |
| `Native/NativeCanvas.cs` | 554 | AOT 核心加载器（`SetDllImportResolver`、`TSINK_CORE_DLL`/`TSINK_HOST_DIR`/`TSINK_LOG_DIR`）+ `NativeSurface`/`NativeLayer` 包装 |

---

## 3. 线程模型与数据所有权

| 线程 | 谁在跑 | 拥有什么 |
|---|---|---|
| **UI（WPF）线程** | `MainWindow`、`ContactTracker`、手势、工具栏命中、`InkToolViewModel` | 触点状态、pointerId→笔画映射、工具栏矩形、`_annotating` |
| **输入线程** | `InputThread`（1 条） | HID 设备表、RawInput 注册、帧解析；只解析不做业务 |
| **渲染线程** | `InkLayerBase` 队列消费者（1 条） | `_strokes` / `_active` / `_previews` / undo-redo 栈 / D3D·D2D 资源 |

- UI → 渲染：**只投递不可变 `InkCommand`**（`BlockingCollection`），不共享可变状态。
- 输入线程 → UI：`List<InputItem>` + `PostMessage(WakeMessage)` 唤醒，`Drain` 整批取走保序。
- 渲染线程 → UI：无回调（除日志）。

**因此**：任何「要读笔画内容」的新功能（保存、缩略图、选择、命中测试）都不能在 UI 线程直接读渲染器的列表 ——
要么新增命令 + 回调/导出，要么整段在渲染线程内完成。这是当前架构最大的结构性缺口。

---

## 4. 运行链路（从落笔到上屏）

```
① 输入线程：WM_INPUT
     RawMouseInput.TryRead     → 鼠标项
     RawHidTouch.TryReadFrames → 触摸帧（多子帧），并 NoteTouchContacts 供鼠标去重
② UI 线程：DispatchPointerEvents → FeedEvents
     ├─ _annotating == false → 丢弃（鼠标模式下窗口可穿透但仍收报文）
     ├─ 工具栏命中 / 工具栏内起笔 → 整笔作废（_toolbarSuppressed）
     ├─ 手掌擦：接触宽高 ≥ PalmMinSizePx(24px) → EraseAt（不落笔）
     ├─ 双指：AutoGesture / MultiWrite / Gesture 三模式判定
     └─ PointerDown / PointerMove / PointerUp（**唯一落点函数**）
③ UI 线程：MakeSample → 压感/接触尺寸 → 笔宽 → _layer.Begin/Extend/End
④ 渲染线程：Process(cmd)
     StrokeModeler.Update（平滑/重采样）→ 收锋宽 → MarkDirty → 预测尾巴
⑤ 呈现：DComp 提交 / ULW 脏区提交 → 读回校验（[缺笔] / [呈现] 日志）
```

**落点函数只有三个**：`PointerDown` / `PointerMove` / `PointerUp`（`MainWindow.xaml.cs` 2007 / 2115 / 2162）。
新增输入源不许绕开它们（历史教训：WPF 事件 / WM_POINTER 各开一条通路，判重逻辑分裂）。

---

## 5. 呈现策略：一套绘制 + 两种提交

**核心事实**：真正决定"笔迹长什么样"的只有 `<see cref="DCompInkLayer"/>` 一套代码；
`ulwMode` 只是换提交方式。所以 DComp 与 D2D+ULW 两档的效果**天然一致**。

> Win7 / 免 Platform Update / D3D10.1 / WIC 的全部可选路径见 **`docs/render-backends.md`**（方案全集 + 决策树）。
>
> 摄像头实时预览垫在墨迹下层（视频展台）的方案见 **`docs/camera-preview.md`**：
> Win8+ 走同一棵 DComp 视觉树加根容器 + 组合交换链 + MF 的 `IMFDXGIBuffer`（CPU 零拷贝）；
> Win7 走双窗口 + 独立 D3D11 交换链，靠 TOPMOST z 序压在 ULW 墨迹窗之下（1 次上传、0 回读）。

`MainWindow.OnLoaded` 的尝试顺序：

| 顺序 | 档位 | 触发条件 | 实现要点 |
|---|---|---|---|
| 1 | **DComp**（正常） | Win8.1+ 且 `settings.DComp=true` 且初始化成功 | 独立 HWND + `CreateTargetForHwnd(topmost)` + 墨迹/预览两个 visual，延迟最低 |
| 2 | **D2D + ULW**（正常） | 无 DComp（Win7 / 设置关闭 / DComp 失败） | 同一个 `DCompInkLayer(ulwMode:true)`：D2D 画到纹理 → 脏区读回 → `UpdateLayeredWindow` |

**没有第三档**。原来的 `GdiInkLayer`（1265 行、GDI+ CPU 绘制）已删除 —— 它是第二套绘制实现，
连 `StrokeModeler` 都不引用，收锋/平滑各写一份，已经和主路径分叉。删除后：

- 两档都是 `DCompInkLayer`，`ulwMode` 只换提交方式 → 效果天然一致
- 无 D3D 环境（无 WDDM 驱动的虚拟机、部分远程桌面、未打 PU 的 Win7）没有画布，只剩工具栏
  —— 这类机器本来也没有可用的 GPU 合成路径（见 `docs/render-backends.md` 方案 B/C）

**仍需注意的两点**：

- 降级到 ULW 需要 `WS_EX_LAYERED`，当前实现是**销毁并重建画布窗**（`CreateSurface(layered:true)`）。
  Inkeys 的做法是「在原 HWND 上 `RecoverFromRuntimeFailure()`」，改造时应向它靠。
- 实验档 `InkSettings.D3DRender`：D2D+ULW 层改用纯 D3D11 三角渲染（`D3D11StrokeShaders`），默认关。
  它是**同一个类里的第二套光栅化**，是后续统一时应清理的分支。

### 5.1 与 Inkeys（参考实现）的对照

Inkeys 从不让"呈现方式"分叉成两套绘制代码，这正是它不乱的原因：

| Inkeys `Draw3` | 作用 | TouchSuite 现状 |
|---|---|---|
| `InkRenderer`（唯一渲染器） | 一套绘制 | `DCompInkLayer`（但内含 D2D / D3D 两套光栅化） |
| `TransparentPresentationController` | 内部 `DirectCompositionVisualTree` / `UlwDirtyRect`，对外只有 `Present(dirty, full)` | 由 `ulwMode` 布尔 + 宿主分支模拟，降级要重建窗口 |
| `CreateSelectedDevice`：HARDWARE → **WARP** → 失败 | Win7 靠换驱动类型而不是换绘制代码 | **已一致**：`CreateResources` 硬件失败即试 `D3D_DRIVER_TYPE_WARP` |
| `Win7GuardedShader.h` | Win7 只降 shader / 特性级别 | 无（当前 FeatureLevels 已含低级别，未做 shader 兼容守卫） |
| `RecoverFromRuntimeFailure()` | 原 HWND 上恢复，不重建窗口 | 销毁重建 |
| `InkDocument` / `InkHistory` / `InkPrediction` / `StrokeGeometry` | 文档、历史、预测、几何分家 | 全在 `DCompInkLayer` 里一份（`GdiInkLayer` 已删） |

> **重要澄清**：WARP 兜底不是"待补"，`CreateResources` 里早就有（`DCompInkLayer.cs` 278-286 行）。
> 正常机器上只有 DComp / D2D+ULW 两档，共用同一套绘制，效果一致。

### 5.2 收敛路线

1. ~~加 WARP 兜底~~ —— **已具备**（`CreateResources` 硬件 → WARP）。
2. ~~删 `GdiInkLayer`~~ —— **已完成**（2026-11-16）。删掉 1265 行、`tsink_layer_create_gdi` 导出、
   `NativeLayer` 的 `gdi` 参数；`Gdi` 里的 ULW/DIB interop 拆到 `Interop/Gdi.cs` 保留。
   现在平滑/预测/收锋/轮廓/撤销全部只有一份，同名 `TaperFactor` 的分叉消失。
3. **抽 `IInkPresenter`**：`DCompPresenter` / `UlwPresenter`，对外 `Present(dirty, full)`；
   降级改为原 HWND 恢复，不再重建窗口。
4. **清理 `D3DRender` 实验分支**：同一类里的第二套光栅化，只保留一条（或明确其定位）。
   它复用同一批样本与已算好的宽度，不重复算法，但重复绘制。
5. **复用 `FillOutline` 的 `ID2D1PathGeometry`**：现在每帧新建，是笔迹路径上最实在的一处开销。
6. **可选**：补 WIC/D3D10.1 免 PU 后端（`docs/render-backends.md` 方案 B/C），
   让"无 D3D 环境无画布"这个代价也消掉。

### 5.3 Win7 兼容矩阵（实测与 API 门槛核对）

**结论：D2D+ULW 能跑在 Win7，但要求 Win7 SP1 + Platform Update（KB2670838），且只能用 net6 腿。**

| 项 | Win7 SP1 裸机 | Win7 SP1 + Platform Update |
|---|---|---|
| DComp 档 | ❌ 无 `dcomp.dll`（Win8+） | ❌ `CreateTargetForHwnd` 需 Win8.1 |
| D2D + ULW 档 | ❌ `ID2D1Factory1` 不存在（只有 D2D 1.0）；且 D2D 1.0 只能与 D3D10.1 互操作，配不了 D3D11 纹理 | ✅ D2D 1.1 + D3D11 互操作齐备 |
| D3D11 设备 | 硬件 FL ≤ 10_1；WARP FL ≤ 10_1 | 硬件 FL ≤ 11_0；WARP FL ≤ 11_0 |
| FL11_1 数组 | ⚠️ 整个调用 `E_INVALIDARG`（已修：命中后去掉 11_1 重试） | 不报错，但只返回 ≤ 11_0 |
| ULW 本身 | ✅ XP 起就有 | ✅ |
| 宿主运行时 | net10 腿起不来（.NET 8+ 最低 Win10 1607），只能 net6 腿 | 同左 |

三条硬约束的来源：

1. **D2D 1.1 是硬门槛**。`CreateD2DDevice` 用 `IID_ID2D1Factory1` + `ID2D1Factory1::CreateDevice`；
   `ID2D1Device` / `ID2D1DeviceContext` 的官方最低配就是「Windows 8 或 Windows 7 的 Platform Update」。
   ULW 路径虽然最终画在 `ID2D1RenderTarget` 上（D2D 1.0 接口），但设备和工厂那两步已经要求 1.1。
2. **D2D 1.0 只与 D3D10.1 互操作**。想用 D3D11 纹理当 D2D 目标，必须有 D2D 1.1 的实现（PU 提供）。
   所以"裸 Win7 也让它跑"需要把设备换成 D3D10.1 —— 不值得，没人会为一台没打 PU 的机器重写渲染栈。
3. **纯 RawInput 的输入设计正好是 Win7 能工作的前提**：Win7 没有 `WM_POINTER`（Win8 才引入），
   `RIDEV_INPUTSINK` + `WM_INPUT` 是 Win7 上唯一稳定的触控笔/触摸路径。这也解释了为什么不能退回 WPF 事件或 WM_POINTER。

Win7 部署清单：`Win7 SP1` + `KB2670838` + `.NET 6 Desktop Runtime` + `VC++ 2015-2019 运行库` + `KB3063858`，
发布用 `bin/Release/net6.0-windows` 那一腿。

回到正常情况：Win7 + PU 上跑的是**同一套 D2D 绘制**，所以笔迹形状、收锋、预测与 Win10 的 DComp 档一致；
差别只剩「DWM 合成 + 脏区 CPU 读回」带来的延迟，以及 Win7 Basic 主题（DWM 关闭）时 ULW 会退化为整窗重绘。

---

## 6. 宿主状态机（写功能前先定位自己属于哪一格）

**模式**（`InkToolViewModel.Annotating`）
- `鼠标`：画布窗 `WS_EX_TRANSPARENT`，`_annotating=false`，输入全部丢弃，桌面可点。
- `批注`：画布窗可命中，`InputSurface` 接住点击，落笔生效。

**工具**（`InkToolKind` + `ShapeToolKind` + `EraserShape`）
- 笔 / 橡皮（`Line=0` 线擦、`Circle=1` 圆擦、`Rect=2` 矩形擦）/ 几何（矩形、圆、箭头…带网格吸附与边长标签）。

**双指策略**（`TwoFingerMode`）
- `Auto`：阈值严（200ms + 40px 起手），达不到就按多指书写；
- `MultiWrite`：一根手指一条笔画；
- `Gesture`：双指平移/缩放/旋转（`CmdTransform`）。

**笔画生命周期**
`PointerDown` → `_strokeOfPointer[id] = strokeId` → `Begin` → 多次 `PointerMove`/`Extend`
→ `PointerUp`：收锋 `End`；若判定轻点 → 撤销该笔画；若开形状识别 → `TryRecognizeShape` 替换成矢量图形。

**关键旁路标记**：`_toolbarSuppressed`（工具栏内起笔作废）、`_predictionHeld`（抬手窗冻结预测尾）、
`_palmPointers`、`_gestureIgnore`、`_lineErasePointers`、`_mousePointers`（0 / -1 / -2…）。

---

## 7. 配置与日志

- **`settings.json`**：与 exe 同目录。宿主加载核心前写 `TSINK_HOST_DIR`，核心据此定位（AOT 里 `AppContext.BaseDirectory` 指向 dotnet 目录）。
- 字段：`DComp` `PredictionTouch` `PredictionMouse` `Smoothing` `Taper` `OutlineFill` `SimulatedWidth` `D3DRender` `MultiMouse` `WidthMode` `Width` `WidthScale` `PressureInfluence` `EraserAreaSize` `EraserMode`。
- **命令行覆盖**：`InkSettings.ForceBool/ForceInt` 只作用于读取侧，`Save()` 写 `_data` 原值（曾把 `--segments` 落盘的坑）。
- **日志**：`<exe 目录>/logs/Ink_yyyyMMdd_HHmmss.log`；`--inputtrace` / `TSINK_INPUT_TRACE=1` 另出输入跟踪。

---

## 8. 构建 / 运行 / 调试

```bash
# 日常（托管回退，跳过 AOT，最快）
dotnet build src/TouchSuite.Ink/TouchSuite.Ink.csproj -c Release -p:PublishInkAotCore=false

# 完整体验（构建后自动 AOT 发布并复制原生核心；需要 VS 的 C++ 工作负载）
dotnet build src/TouchSuite.Ink/TouchSuite.Ink.csproj -c Release

# 只做 AOT 核心（CI 走法，避免 MSBuild 嵌套 publish 抢 obj 锁）
dotnet publish src/TouchSuite.Ink.Core/TouchSuite.Ink.Core.csproj -c Release -r win-x64 -p:PublishAot=true -p:NativeLib=Shared

# 运行（必须交互式桌面会话：已登录、未锁屏）
src/TouchSuite.Ink/bin/Release/net10.0-windows/TouchSuite.Ink.exe

# 渲染快验（不碰真实输入，画一条正弦笔画后退出）
...\TouchSuite.Ink.exe --selftest        # 2.5s 后退出
...\TouchSuite.Ink.exe --selftest-hold   # 停 12s，方便截图比对
...\TouchSuite.Ink.exe --selftest-thick  # 粗笔强变宽，放大轮廓填充差异
```

**其它参数**：`--inputprobe`（只测 RawInput 收帧，10s 后打直方图）、`--inputtrace`（逐帧输入跟踪）、
`--segments`（强制逐段渲染，A/B 对比 `OutlineFill`）、`--no-simwidth`（关速度→笔宽）。

**产物辨析（最容易踩的坑）**：
- `src/TouchSuite.Ink/bin/Release/net10.0-windows/TouchSuite.Ink.Core.dll` = **3.2MB 原生库**（宿主实际加载的）。
- `src/TouchSuite.Ink.Core/bin/Release/net10.0-windows/TouchSuite.Ink.Core.dll` = 272KB **托管程序集**（链接编译产物）。
- 两者同名不同物。若手工把托管那份盖到宿主目录，`NativeLibrary.Load` 会失败 → 静默回退托管画布（功能在，但延迟/性能结论全错）。

**AOT 增量**：`PublishAotCore` target 以 `@(InkCoreSource)` 为 `Inputs`、`$(AotCoreDll)` 为 `Outputs`，源不变就跳过；改 Core 任意源文件会触发重发布（几十秒）。

---

## 9. 边界与坑（改代码前逐条对照）

1. **源码单份**：画布实现只在 Core；Ink 目录下不得出现副本，只能靠 csproj 的 `Compile Include` 链接。
2. **Core 不引 WPF/WinForms**（`UseWPF=false`），否则 AOT 与 net6 腿都会崩。
3. **热路径不碰 WPF**：落笔到上屏不经过 WPF、不加锁、不 LINQ、不分配；UI 只投递不可变命令。
4. **输入只走 RawInput**：不要再引回 `WM_POINTER` / `WM_TOUCH`（分层置顶窗投递不到，已删过一次）。
5. **`_annotating` 门控必须保留**：`RIDEV_INPUTSINK` 在任何前台状态都收报文，门掉了鼠标模式会凭空画线。
6. **共享代码不要用未探测的 Win8+/Win10+ API**（DComp、WinRT、Per-Monitor V2），先能力探测再降级。
7. **`settings.json` 只增字段不改语义**，`Load` 兼容旧键（如旧 `Prediction`）。
8. **画布只铺主屏**（`InkSurfaceWindow` 写死 `(0,0)+主屏尺寸`）；虚拟屏坐标只用于裁剪，多屏未实现。
9. **`NativeApi` 导出即 ABI**：加/改导出必须同步 `NativeCanvas.cs`，并考虑旧 DLL 兼容（`tsink_settings_reload` 已有 `catch { }` 兜底）。
10. **WndProc / InputThread 的委托要存静态或字段**，否则 GC 后回调悬空（`InkSurfaceWindow` 注释记着这个崩溃）。

---

## 10. 现状 vs `docs/refactor-plan.md`

| 项 | 规划说法 | 代码现状 |
|---|---|---|
| 呈现档位 | A=DComp / B=D3DImage+交换链 / C=GDI+ULW | 只有 **DComp / D2D+ULW** 两档（同一绘制器，效果一致）；GDI+ 档已删除。B 档的 D3DImage、交换链直呈未实现，`d2d_ulw` 是等价折中 |
| AOT | 仅 net10 腿 | 已落地（`tsink_version=1`，本机日志确认加载成功） |
| 文档模型 | 新增 `TouchSuite.Ink.Model` | **未创建**；笔画只活在渲染线程内 |
| 输入 | 曾规划 WPF 事件 / WM_POINTER 可切换 | 已收敛为纯 RawInput；`../.trae/documents/ink-input-rawinput-wmpointer.md` 是**过时规划**，别照它改 |
| Win7 | 必须可运行 | net6 腿 + 托管渲染 + D2D1.1/ULW（Pro：需 KB2670838）；免 PU 路径见 `render-backends.md`，需真机回归 |

**下一步唯一高价值入口**：给核心加「已提交笔画的装载 / 替换 / 枚举 / 回放」能力
（`IInkLayer` + `NativeApi` + 渲染线程内实现）。没有它，多页白板、保存/打开、选择、PPT 逐页墨迹都无从下手。

---

## 11. 本机实测基线（2026-11-16）

- `dotnet build src/TouchSuite.Ink -c Release -p:PublishInkAotCore=false` → **0 警告 0 错误**，net6/net10 双腿均产出。
- 运行日志：`Windows 10.0.19045`、屏幕 `3840×2160`、`DPI=3`、`D3D11CreateDevice` 硬件 `FL=0xB100`、
  `DCompositionCreateDevice2` 成功、`[AOT] 画布核心已加载 version=1`、`BeginDraw 通路 = D2D（GPU 光栅化）`；
  `[轮廓填充] 环=1 结果=成功`、`[呈现] 墨迹区=… 已绘=…` 正常推进。
