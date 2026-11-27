# 4K 墨迹掉帧排查交接

**状态**：根因已定位到「合成侧」，尚未改架构。下一步是窗口化工具栏 + 覆盖层迁移（见第 5 节）。

## 1. 现象

- 本机 3840×2160（Intel UHD，device `0x4628`，DPI 2.5，输出 60Hz）。
- 通过网易 UU 远程操作时，墨迹只有约 20fps；本机直接操作「好像能满帧」，但两段日志的落笔全部来自 `VIRTUAL#2`（远程的虚拟触摸），**缺少本机直触的对照日志**。
- 对照应用 Inkeys.exe 在同样 4K 下流畅。

## 2. 已确认的结论

**不是输入、不是光栅化、不是我们的节流。**

| 指标 | 读数 | 来源 |
| --- | --- | --- |
| 输入线程 → UI 线程 | P50 0.4–1.7ms，P95 ≤10ms | 日志 `[输入]` |
| `[呈现]` P50 | 2.2–3.9ms（Draw 只 0.1–0.5ms） | 日志 `[呈现]` |
| `Commit` 分段 | 12–77ms | 日志 `[呈现] ... Commit xx` |
| 「等上一帧被合成」 | 20.5–46.3ms | 日志 `[同步]` |
| 采样 → 墨水提交 | P50 7–13ms，P95 27–60ms，最大 106ms | 日志 `[延迟]` |
| 帧周期 | 33–50ms（≈20–30fps） | `[呈现汇总]` |

关键证据：`[呈现] 77.1ms ... Commit 76.2 墨迹区=77x97`。**77×97 的脏区，Commit 仍阻塞 76ms**，说明成本不在「我们画了多少像素」，而在于 DWM 每次 Commit 都要处理整块 4K 表面。

任务管理器（GPU 引擎口径）：

| | DWM | 应用自身 | UU 远程 |
| --- | --- | --- | --- |
| TouchSuite.Ink | 72.5%（3D） | 0% | 33.8% |
| Inkeys.exe | 2.3%（3D） | 3.1% | 74.1%（编码引擎） |

- 我们的 D2D 绘制几乎免费，**72.5% 全在 DWM 合成两张 4K 全屏层**：墨迹 DComp 表面 + 全屏 `AllowsTransparency=True` 的 WPF 窗。
- Inkeys 的 3D 几乎空闲，说明它不走 DWM 合成：不透明画布 → 独立翻转（direct flip / MPO），显示控制器直接扫它的 backbuffer。UU 的 74.1% 是独立的视频编码引擎，不与 3D 争执行单元。
- 两者共享显存带宽与功耗预算，所以我们的 3D 占满后，编码也拿不到带宽 → 远程只有 20fps。

## 3. 为什么「只提交脏区」在我们这条路上不生效

两件事要分开：

- **光栅化脏区**：`IDCompositionSurface::BeginDraw(updateRect)` 只省重画，我们已经做了（Present 2–3ms）。
- **合成脏区**：DComp 没有「只让合成器混合改动区域」的语义，`Commit` 之后 DWM 面对的是整块 4K 视觉。

Inkeys 的 `Present1` 脏区属于前者，只是再省一点显存写入；它流畅的主因是不透明 + 独立翻转。透明批注层必须经过 DWM 混合，这层开销绕不开，只能「减层 + 减每层成本」。

## 4. 已加的诊断能力

1. **调试浮层**（右上角，`MainWindow.OnPerfTick`）：
   - 第一行：帧率 / 帧时间 / 最近一帧 / `MaxFps` / `DWM 合成 xHz/刷新 yHz`（`DwmGetCompositionTimingInfo`）。
   - 第二行：输入延迟 / 墨迹延迟 / **等合成 P50/P95** / 活动接触数。
2. **等合成统计跨模块导出**：AOT 与宿主静态变量不共享，新增导出函数 `tsink_layer_sync`（`NativeApi.LayerSync`），宿主经 `NativeCanvas.LayerSync` 读取。接口见 `IInkLayer.GetSyncStats`。
3. **窗口化诊断开关**：

   ```powershell
   cd src\TouchSuite.Ink\bin\Release\net10.0-windows
   $env:TSSUITE_SMALL_WINDOW='1'; .\TouchSuite.Ink.exe
   ```

   把上层 WPF 窗缩成工具栏大小（窗口置顶居中、调试浮层挪到工具栏下方），等于把整张全屏 layered 层从 DWM 合成里摘掉。代价：`ShapeGrid` / `ShapeLabels` / `EraserCursorLayer` / `CursorLayer` 被裁掉，落笔遮挡判定临时关闭（桌面会暴露，批注时点击可能触发桌面）。

   判读（只看 DWM 的 3D 占用）：
   - 降到 5–15% → 这张 WPF 窗是主因（很可能是它把整屏标脏），窗口化即可解决大半；
   - 仍 50%+ → DWM 对 DComp 表面也是整块合成，需要降采样或分块。

## 5. 下一步方案（按优先级）

### 5.1 窗口化工具栏（结构必做）

`MainWindow` 改成工具栏大小的窗口（`SizeToContent` + 顶部居中），并处理以下依赖：

| 元素 | 现状用途 | 迁移方案 |
| --- | --- | --- |
| `InputSurface`（#01000000） | 批注模式下吞掉鼠标点击 | 删除；由墨迹窗按模式接管 `WM_NCHITTEST`（批注 `HTCLIENT` / 鼠标 `HTTRANSPARENT`） |
| `ShapeGrid` / `ShapeLabels` | 全屏几何网格与边长标签 | 独立「按需显示」的全屏覆盖窗（只在拖图形时可见） |
| `EraserCursorLayer` | 橡皮光标圆/矩形 | 同上覆盖窗，或跟随指针的小窗 |
| `CursorLayer` | 多鼠标软件光标 | 同上覆盖窗 |
| 右上角调试浮层 | 性能读数 | 留在工具栏窗内（工具栏下方） |

推荐做法：新建一个全屏、`AllowsTransparency=True`、`IsHitTestVisible=False`、`WS_EX_NOACTIVATE` 的 `OverlayWindow`，把四个 Canvas 从 `MainWindow` 重挂过去（`x:Name` 字段仍有效），**平时 `Hide()`，只有几何拖动 / 橡皮光标 / 多鼠标光标出现时才 `Show()`**。这样正常书写时只剩墨迹一层。

注意：
- 覆盖窗必须与主屏原点对齐（`Left=0, Top=0`，尺寸=主屏），现有大量 `PointFromScreen/PointToScreen` 计算才能不变。
- `PenMenu`（Popup）、`_shapeMenu`（ContextMenu）、ComboBox 下拉的 owner 仍可留在 `MainWindow`。
- `IsOwnOverlayHit` 目前用 `PointToScreen` + `ActualWidth/Height` 判 ComboBox 的 `PART_Popup`，窗口化后要复核。

### 5.2 墨迹层降采样（可选降级开关）

表面从 3840×2160 降到 0.5–0.7 倍，DComp 视觉按反比放大。合成输出像素不变，但采样/写入带宽降 1/2–1/4；核显是带宽瓶颈，通常有 20–40% 收益。代价是笔迹略糊，建议做成设置项默认关闭。

### 5.3 视觉裁剪到墨迹包围盒（低成本试验）

给墨迹 visual 设 `SetClip` 到所有笔画的 bbox，让 DWM 少混合空白区。几行代码，效果待验证；画满屏后无收益。

### 5.4 不建议

- **换 flip-model swapchain**：透明层拿不到 direct flip，`CreateSwapChainForComposition` 仍是 DComp，收益接近零。
- **自己截桌面当背景做成不透明画布**：能拿到 Inkeys 那种 3D≈0，但要持续截桌面、桌面变化会滞后，不适合批注工具。

## 6. 复现与测量

1. 构建：`dotnet build src/TouchSuite.Ink/TouchSuite.Ink.csproj -c Release -v m --nologo`
2. 日志：`src/TouchSuite.Ink/bin/Release/net10.0-windows/logs/Ink_*.log`
   - `Ink_*_1.log` 是宿主，`_2.log` 是 AOT 画布核心；`[呈现]/[同步]/[呈现汇总]/[延迟]` 只在 AOT 日志里。
3. 任务管理器 → 进程 → 右键列标题 → GPU 引擎 → **3D**，只看 DWM 那一行的 3D 占用。
4. 已知干扰：`InkCanvasForClass`（自带 FloatingToolbar 全屏窗）、`GCLecturerApp`（授课助手，会注入 `VIRTUAL#2` 触摸）同时运行会污染读数，也会抢落笔（日志 `落笔点命中上层窗口 ... 本笔作废`）。

## 7. 其它

- 当前 `settings.json`：`MaxFps=240`、`DwmSync=true`。屏幕只有 60Hz，`MaxFps` 调到 60 可减少无谓提交（不解决根因）。
- DwmSync 是深度 1 的 `WaitForCommitCompletion`；关掉它不会提高可见帧率（`Commit` 自己就会阻塞），只能去掉额外等待和抖动。
