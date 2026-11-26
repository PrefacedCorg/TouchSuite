# 渲染后端方案全集（决策文档）

> 目标：在「Win7 也要能跑」的前提下，把墨迹呈现路径收敛到**一套绘制 + 若干提交方式**。
> 相关背景见 `docs/architecture.md` §5（呈现策略）与 §5.3（Win7 兼容矩阵）。
>
> **现状（2026-11-16）**：`GdiInkLayer` 已删除，主路径只剩 DComp / D2D+ULW 两档，
> 平滑/笔锋/预测/几何/撤销都只有一份。本文剩下的 B/C 两条是为「无 PU 的 Win7」准备的待选方案。

## 0. 一句话结论

**如果那台 Win7 能装 KB2670838，就什么都不用改** —— 现有 `d2d_ulw` 路径直接可用。
只有「客户机器不能动系统」时，才需要新写一条免 PU 的后端。

---

## 1. 能力矩阵（决定能用什么）

| 系统 | D2D | D3D 可拿到 | 能用的呈现 |
|---|---|---|---|
| Win10 / Win11 | 1.1 | D3D11 FL11+ | **DComp**（现状） |
| Win8.1 | 1.1 | D3D11 FL11+ | **DComp**（现状） |
| Win8 | 1.1 | D3D11 FL11+ | D2D1.1 + D3D11 + ULW（`topmost` 参数要 8.1，DComp 会失败） |
| Win7 SP1 **+ PU** | 1.1 | D3D11 FL≤11_0 | D2D1.1 + D3D11 + ULW（现状） |
| Win7 SP1 裸机 | 1.0 | D3D11 FL≤10_1 / D3D10.1 | 只能用 D2D **1.0**：D3D10.1 纹理 或 WIC 位图 |

两条硬约束（都已核对官方文档）：

1. **D2D 1.0 只与 D3D10.1 设备互操作**，给它 D3D11 纹理会被拒。所谓"D2D 1.0 + D3D11 高性能组合"不存在。
2. **D2D 版本取决于 OS 有没有 1.1 运行时**，与硬件 FL 无关。FL10.0 硬件 + Win7 PU 照样能用 1.1。

---

## 2. 五个方案

### 方案 A：装 Platform Update（运维方案，零代码）

```
wusa.exe Windows6.1-KB2670838-x64.msu /quiet /norestart   → 重启
```

- 前置：Win7 SP1；包 11.3 MB；官方下载页 `microsoft.com/download/details.aspx?id=36805`
- 装上后 `C:\Windows\System32\d2d1.dll` 变为 `6.2.9200.x`，D2D 1.1 / D3D11.1 / WARP11 / WIC 全齐
- **效果：现有代码原地可用**，`d2d_ulw` 路径即 Win7 的最终形态
- 风险：Intel+AMD 双显卡老笔记本可能蓝屏（`Igdpmd64.sys`），装 `KB2834140` 或更新显卡驱动
- 注意：**装了 PU 也不会出现 DComp**（`dcomp.dll` 是 Win8 的），Win7 上限就是 ULW

| 项 | 评价 |
|---|---|
| 工作量 | 0 行代码 |
| 性能 | GPU + D2D 1.1，最好 |
| 维护 | 无新增 |
| 适用 | 自有设备、可批量分发补丁的客户机 |

### 方案 B：D3D10.1 + D2D 1.0 + ULW（免 PU，仍是 GPU）

```
D3D10CreateDevice1(HARDWARE, BGRA_SUPPORT, FL 10_0)  →  ID3D10Texture2D → IDXGISurface
    → CreateDxgiSurfaceRenderTarget（D2D 1.0）→ 绘制 → Map 读回 → ULW
    硬件失败 → D3D10_DRIVER_TYPE_WARP
```

- 复用：现有绘制函数、ULW 提交、DIB、脏区、命令队列，**一行绘制代码都不改**
- 新增：`d3d10_1.dll` 的 interop（设备/纹理/上下文 vtable），约 250 行
- 性能：光栅化仍在 GPU，只是特性上限 10.1 —— 对 2D 笔迹无影响
- 触发条件：`D2D1CreateFactory(IID_ID2D1Factory1)` 失败（即只有 D2D 1.0）
- 收益：裸 Win7 也能 GPU 加速；由于 `GdiInkLayer` 已删，它同时也是「无 D3D 环境没有画布」这个缺口的补丁

### 方案 C：WIC + D2D 1.0 + ULW（免 PU，纯 CPU）

```
IWICImagingFactory::CreateBitmap(32bppPBGRA) → CreateWicBitmapRenderTarget
    → 绘制 → IWICBitmap::Lock → 拷进 DIB → ULW
```

- 复用：同样一套绘制、同样的 DIB/ULW 提交
- 新增：WIC 工厂 + bitmap + Lock 的 interop，约 150 行
- 性能：软件光栅化。4K 全屏靠脏区裁剪，帧率待真机验证；比已删除的 GDI+ 后端快且效果更准
- 触发条件：连 `D3D10CreateDevice1` 都失败（无 WDDM 驱动的虚拟机、部分远程桌面）
- 定位：**D3D10.1 也起不来时的最后一条路**（GDI+ 已删，不留就会没画布），而不是 Win7 主力

### 方案 D：1.1 / 1.0 双档探测（健壮性，非新后端）

```csharp
D2D1CreateFactory(IID_ID2D1Factory1) 成功 → 走 1.1（DeviceContext）
                                    失败 → 走 1.0（RenderTarget）
```

- 比读 OS 版本可靠（`GetVersionEx` 在 8.1+ 会撒谎，也覆盖精简系统 / Wine）
- 因为绘制只用 `ID2D1RenderTarget` 槽位，两档共用同一份绘制，只多一个"建目标"分支
- 与 A/B/C 都不冲突，是它们的前置判断

### 方案 E：结构治理（与 A–D 正交，长期）

1. 抽 `TaperEngine`（收锋）、`PredictionEngine`、`InkSceneOps`（擦除/撤销/变换）—— `GdiInkLayer` 删除后，
   收锋/平滑/预测已经只有 `DCompInkLayer` + `StrokeModeler` 一份（此项已基本达成，剩下的是把纯数据操作拆出渲染线程）
2. 抽 `IPresenter`：`DCompPresenter` / `UlwPresenter`，对外只有 `Present(dirty, full)`
3. 降级时**在原 HWND 上恢复**，不再销毁重建窗口（学 Inkeys 的 `RecoverFromRuntimeFailure`）
4. 清理 `InkSettings.D3DRender` 实验分支（第二套光栅化）
5. 复用 `FillOutline` 的 `ID2D1PathGeometry`（现在每帧新建）

---

## 3. 决策树

```
那台 Win7 能由我们决定装补丁吗？
├─ 能 ────────────────→ 方案 A（装 KB2670838），收工，代码零改动
└─ 不能
   ├─ 需要 GPU 加速？ 
   │  ├─ 是 ──→ 方案 D（探测）+ 方案 B（D3D10.1）+ 方案 C（WIC 兜底）
   │  │        绘制与算法共用现有唯一一份，不新增后端类
   │  └─ 否 ──→ 方案 D + 方案 C 就够（CPU 光栅化）
   └─ 顺带做方案 E（收锋/预测抽共享层），避免 B/C 抄出第三份算法
```

---

## 4. 推荐组合

| 场景 | 做法 |
|---|---|
| 机器可控（自有/可管客户） | **方案 A**，代码零改动 |
| 机器不可控，且要求 GPU | **D + B + C**（`GdiInkLayer` 已删，B/C 是唯一补回画布的办法） |
| 机器不可控，只求能画 | **D + C** |
| 任何情况 | **E** 里的第 1、5 项优先做（收锋共享 + geometry 复用） |

---

## 5. 验证方法（看日志就够）

启动后 `logs/Ink_*.log` 的关键行：

| 日志 | 含义 |
|---|---|
| `D3D11CreateDevice(硬件, FL=0xB100/0xB000)` + `D2D1CreateFactory(ID2D1Factory1)` 均 S_OK + `ULW GPU 路径就绪` | Win7+PU 正常，方案 A 生效 |
| `FL11_1 被拒（本机无 D3D11.1 runtime）→ 去掉 11_1 重试` 后 `D2D1CreateFactory 失败` | 缺 PU，走方案 B/C |
| `DCompositionCreateDevice2 失败` → `ULW GPU 路径就绪` | 正常降级（Win8 / 设置关闭） |
| `墨迹层后端 = GDI+ 兜底` | 不会再出现（该后端已删除） |

---

## 6. 明确不推荐的做法

| 做法 | 为什么不行 |
|---|---|
| D2D 1.0 + D3D11 设备 | API 层不接受，D2D 1.0 只与 D3D10.1 互操作 |
| 按 FL 决定 D2D 版本 | 维度错了；D2D 版本看 OS 运行时，FL 只管 D3D 侧 |
| 为 Win7 再写一套绘制代码 | 绘制只用到 `ID2D1RenderTarget` 槽位，换目标即可，写第二套必然分叉（已删的 `GdiInkLayer` 就是教训：它连 `StrokeModeler` 都不引用，收锋自己一套） |
| 在 Win7 上追 DComp | `dcomp.dll` 是 Win8 才有的，无论怎么装补丁都没有 |
