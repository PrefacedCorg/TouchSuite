# 视频展台：摄像头实时预览垫在墨迹下层

> 目标：摄像头画面作为**最底层**铺满屏幕，墨迹画在它上面，边看实物/纸张边批注。
>
> **两条实现路线，目标是同一个**——CPU 全程不碰像素：
>
> | 平台 | 做法 | 每帧成本 | 章节 |
> |---|---|---|---|
> | Win8+ | 相机塞进墨迹的 DComp 视觉树最底层，`CreateSwapChainForComposition` + `ID3D11VideoProcessor` | **0 次 CPU 拷贝**，1 次 GPU blit | §1 ~ §9 |
> | Win7 | 双窗口：独立相机窗口走 D3D11 交换链，靠 TOPMOST z 序压在 ULW 墨迹窗之下 | **1 次上传**（相机帧本来就在系统内存，物理上省不掉），0 次回读 | §10 |
>
> 两档共用：MF 取帧、格式协商、功能层（定格/拍照/镜像/变焦）、UI 与 C ABI。分叉只在"怎么上屏"。

---

## 1. 结论先说清楚：能，但要认清"零拷贝"的边界

一条 1080p30 的链路上，拷贝点只有三处，只有中间那一处无法消除：

```
摄像头驱动 / Frame Server
      │  ① 帧直接写进「我们的」D3D11 纹理（同一块 GPU 显存，无拷贝）
      ▼
ID3D11Texture2D  YUV @ GPU（NV12 或 YUY2，见 §4.1）
      │  ② YUV → BGRA + 缩放：ID3D11VideoProcessor blit（1 次 GPU 拷贝，不可避免）
      ▼
交换链后台缓冲  BGRA
      │  ③ DComp 合成 + DWM 上屏（无拷贝）
      ▼
屏幕
```

**为什么 ② 省不掉**：合成交换链（`CreateSwapChainForComposition`）只接受 `B8G8R8A8` / `R8G8B8A8` /
16 位浮点，不接受 NV12 这类 YUV 格式；而相机交给我们的**一定是 YUV**（NV12 或 YUY2，
见 §4.1——**不一定**是 NV12）。所以必须做一次 YUV→RGB 转换，放在 GPU 上就是一次 blit。
**能省掉的是「GPU → CPU → GPU」的往返**——传统写法
（`ReadSample` 拿 RGB32 系统内存 → `UpdateSubresource`）每帧要 8.3MB 的 CPU 拷贝，
4K 下是 33MB/帧，这才是风扇转起来的原因。

**本方案的指标**：CPU 侧内存带宽 0 byte/frame；GPU 侧每帧 1 次 blit（1080p 约 0.05ms，4K 约 0.2ms）。

### 1.1 为什么不用 WPF `MediaElement` / MediaKit 那种"一行搞定"的写法

先说结论：**能做到，但"一行"的代价是废掉 Ink 现在的三条架构前提，而且展台要的功能它根本没有 API。**

#### 那些库的"轮椅"是怎么造成的

- **WPF 自带的 `MediaElement` 播不了摄像头**。它的 `Source` 只接受 URI（文件/网络流），WPF 没有
  "采集设备"这个概念（那是 UWP `MediaCapture` 的事）。所以 WPF-MediaKit 这类库的
  `VideoCaptureElement` 并不是"薄的语法糖"——它自己搭了一张 **DirectShow 图**
  （`SampleGrabber` + EVR/VMR9），复杂度一行没少，只是搬进了库。
- 这些库面向的是"整个应用就是一个普通 WPF 窗口，视频是视觉树里的一个元素，窗口不透明，
  交给 DWM 合成"。**它们的"轮椅"是靠放弃架构自由度换来的。**

#### 塞回 Ink 的三条路，各自怎么死

| 做法 | 死法 |
|---|---|
| 把视频塞进现有的 WPF 窗口（`AllowsTransparency=true`） | ULW 分层窗口**不能承载硬件加速的视频表面**，WPF 在该窗口上会禁用 D3D 加速 → 视频走软件渲染，1080p30 直接把 CPU 打满，延迟上百毫秒 |
| 把墨迹窗口改成不透明，视频当背景 | 笔迹立刻透不出 PPT / 桌面 —— Ink 的核心能力没了 |
| 另开一个 WPF 视频窗口垫在最下面 | 结构上和本方案的 `HwndSwapChainPresenter` **完全一样**（都是独立 HWND + z 序），但要多背一条 WPF 渲染线程、要处理 `MediaElement` 的异步打开/布局/错误事件，**比直接用交换链更重**，还额外多一层合成延迟 |

#### 更硬的一条：功能上它给不了

展台要的不是"能看见画面"，是这四件事，`MediaElement`/`MediaPlayer` 一个都没有：

| 需求 | `MediaElement` | 本方案 |
|---|---|---|
| 定格（保持当前帧，继续批注） | 只有 `Pause`，无法拿到当前帧，恢复时机不可控 | 停止 `ReadSample`，最后一帧留在交换链上 |
| 拍照（存 PNG，原始分辨率） | 只能 `RenderTargetBitmap` 截窗口——带 UI、分辨率是窗口的、不是相机的 | 把 `IMFDXGIBuffer` 那张纹理读回一次，原分辨率存盘 |
| 数字变焦 / 平移 | 无 API。缩放 `LayoutTransform` 只是放大已渲染的画面（变糊） | 改 `ID3D11VideoProcessor` 的 `srcRect`，从原始像素裁，零额外拷贝 |
| 延迟 < 100ms | 播放器管线为抗抖动会缓冲，实测 200ms+ | `MF_LOW_LATENCY` + 直连交换链，1~2 帧 |

#### 那 DirectShow 呢（Win7 上的老实答案）

DirectShow 在 Win7 上确实更"轮椅"：`ICaptureGraphBuilder2` + `VideoMixingRenderer9` 一百多行就能出画面，
老 UVC 相机兼容性也最好。但它有三条硬伤，恰好都打在 Ink 的要害上：

1. **拿不到 D3D11 纹理** —— 没有零拷贝，每帧至少一次系统内存往返（也就是 §1 要消灭的那个东西）。
2. 延迟和色彩管理（`IAMDroppedFrames`、色空间）比 MF 粗糙，展台对着画面写字会明显跟不上手。
3. 微软已明确不再演进（Win11 仍在，但新设备/新格式优先走 MF），属于技术债。

所以定位是：**如果哪天只要求在 Win7 上"先跑起来让人看见"，DirectShow 是一条可以接受的临时腿；
但主路径不该建在它上面。**

#### 真正的折中：分层，而不是二选一

- **开发/排查期**：完全可以写一个几十行的 WPF + DirectShow（或 MF EVR）小工具，只为了
  "插上相机就能看到画面、列出格式"。这活儿本方案不抢。
- **产品路径**：MF 取帧那部分（设备枚举、格式协商、取帧循环）在 Win8+ 和 Win7 **是同一份代码**，
  真正分叉的只有最后"怎么上屏"那几十行。一次性成本换掉的是零拷贝、低延迟、4K 和四项展台功能。

---

## 2. 为什么必须放进同一棵 DComp 视觉树

现有结构（`DCompInkLayer.CreateResources`）：

```
IDCompositionTarget (CreateTargetForHwnd, topmost=TRUE)
  └── _visual            ← SetContent(_surface)   墨迹面（BGRA 预乘，脏区清成 (0,0,0,0)）
        └── _previewVisual  ← SetContent(_previewSurface)  几何预览，盖在墨迹之上
```

三个事实决定了实现方式：

1. **一个 HWND 只能有一个 composition target**，所以不能"再开一个 DComp 设备挂到同一个窗口"。
2. **visual 的 children 画在自身 content 之上**，所以摄像头不能当 `_visual` 的子节点（那会盖住墨迹）。
3. **墨迹面本身就是透明的**：`Draw()` 每个更新区都 `Clear(0,0,0,0)` 再画笔画
   （`DCompInkLayer.cs:2066`），所以没笔画的地方本来就能透出下层。

因此只需在根上加一个**容器 visual**，把顺序摆成"摄像头最底 → 墨迹 → 几何预览"：

```
IDCompositionTarget
  └── _rootVisual              （新建，无 content，纯容器）
        ├── _cameraVisual      ← SetContent(swapChain)                ① 最底
        └── _visual            ← SetContent(_surface)      墨迹       ②
              └── _previewVisual                             预览      ③
```

改动只有三行：`SetRoot` 的目标从 `_visual` 换成 `_rootVisual`，然后
`_rootVisual.AddVisual(_cameraVisual, insertAbove=FALSE, null)`、
`_rootVisual.AddVisual(_visual, insertAbove=TRUE, _cameraVisual)`。

> `_previewVisual` 仍挂在 `_visual` 下，不动。

**关掉摄像头**时对 `_cameraVisual` 调 `SetContent(NULL)` 再 `Commit()`，墨迹层恢复成
"透出桌面"的批注模式；这个能力正好复用了现有透明清屏逻辑，不需要任何额外开关。

---

## 3. 三条硬前提（漏一条就退化成 CPU 拷贝或直接失败）

### 3.1 同一个 `ID3D11Device`

相机帧必须落在**DComp 用的那块设备**上，否则要跨设备共享纹理 + KeyedMutex 同步，等于多一次拷贝。

现有设备创建（`DCompInkLayer.CreateResources` → `CreateD3DDevice`）只带了 `BGRA_SUPPORT`，需要补两个东西：

| 项 | 值 | 理由 |
|---|---|---|
| 创建标志 | `D3D11_CREATE_DEVICE_VIDEO_SUPPORT`（0x800） | 视频接口与 `IMFDXGIDeviceManager` 的前提 |
| 多线程保护 | `ID3D10Multithread::SetMultithreadProtected(TRUE)` | Frame Server 的后台线程会并发碰这块设备；不开会随机死锁 |

**坑**：`D3D11_CREATE_DEVICE_VIDEO_SUPPORT` 在驱动未达 WDDM 1.2（Win7）时**会让整个
`D3D11CreateDevice` 失败**，不是忽略。所以沿用现有的"探测 + 重试"套路：

```csharp
int flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
int hr = D3D11CreateDevice(..., flags, ...);
if (hr == Gfx.E_INVALIDARG)          // Win7 / 老驱动不认这个标志
    hr = D3D11CreateDevice(..., D3D11_CREATE_DEVICE_BGRA_SUPPORT, ...), /* 相机功能自动关闭 */;
```

同时**必须保留 immediate context**。现在 DComp 路径在建完 D2D 设备后调了
`Vtbl.Release(context); _d3dContext = IntPtr.Zero;`（因为绘制走 D2D 不需要它），
但视频处理器 blit 需要 `ID3D11VideoContext`，而它由 immediate context 提供。
DComp 模式下渲染线程不用 immediate context（那是 ULW 路径在用），所以给相机线程独占是安全的。

### 3.2 MF 的设备管理器

```csharp
MFCreateDXGIDeviceManager(out uint token, out IMFDXGIDeviceManager mgr);
mgr.ResetDevice(d3dDevice, token);              // 复用我们的设备
readerAttrs.SetUnknown(MF_SOURCE_READER_D3D_MANAGER, mgr);
```

设了这条属性，相机源才会把帧交付成 `IMFDXGIBuffer`（GPU 纹理）而不是系统内存。
Chromium 的 `dxgi_device_manager.cc` 就是这套顺序（`VIDEO_SUPPORT | BGRA_SUPPORT` →
`SetMultithreadProtected` → `ResetDevice` → `MF_SOURCE_READER_D3D_MANAGER`），可以直接对照。

### 3.3 组合交换链

```csharp
var desc = new DXGI_SWAP_CHAIN_DESC1 {
    Width = screenW, Height = screenH,
    Format = DXGI_FORMAT_B8G8R8A8_UNORM,
    SampleDesc = { Count = 1 },
    BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT,
    BufferCount = 2,
    Scaling = DXGI_SCALING_STRETCH,             // 官方强制
    SwapEffect = DXGI_SWAP_EFFECT_FLIP_SEQUENTIAL,  // 官方强制
    AlphaMode = DXGI_ALPHA_MODE_IGNORE,          // 相机不透明；要叠桌面就换 PREMULTIPLIED
};
factory2.CreateSwapChainForComposition(d3dDevice, ref desc, null, out swapChain);
visual.SetContent(swapChain);                    // 同一个槽位 15，参数换成 swapchain 指针
```

`Scaling` 必须是 `STRETCH`、`SwapEffect` 必须是 `FLIP_SEQUENTIAL`，否则 `DXGI_ERROR_INVALID_CALL`。
交换链大小按**屏幕**开（后面 VP 直接缩放到屏幕），这样 DWM 不需要再缩一次。

---

## 4. 相机这一侧：Media Foundation

不用 WinRT `MediaCapture`：它要引 CsWinRT，而 NativeAOT 下这是实打实的体积与裁剪麻烦；
MF 的 COM 面和我们现有的 `Vtbl` / `ComImport` 风格一致。

### 4.1 打开与选格式

**第一条要先纠正的认知：UVC 相机的原生输出不是 NV12。**

`usbvideo.sys` 的官方支持清单里未压缩格式写着 `YUY2` / `NV12` 两种，但这只代表**驱动层认这两种
payload**，不代表相机固件会实现它们。实际设备分布：

| 真实分布 | 典型设备 | 说明 |
|---|---|---|
| **YUY2 低分辨率 + MJPG 高分辨率** | 绝大多数 USB 摄像头 | 1080p 基本只给 MJPG（USB2 带宽所限） |
| **MJPG only** | 便宜的 USB2 摄像头、部分 HDMI 采集卡 | 全程 CPU 解码 |
| **NV12** | 少数工业相机、文档相机 | 展台（document camera）里概率相对高一些 |
| **H.264** | UVC 1.5 相机、HDMI 采集卡 | Win8+ 支持，**Win7 不支持 UVC 1.5** |

**USB2 是绕不过去的物理约束**：YUY2 720p30 需要约 55 MB/s，而 USB2 高速的等时传输有效带宽
只有 30~35 MB/s。所以插在 USB2 口（或走了 USB2 Hub / 老线）的相机，**720p 以上必然走 MJPG**。
这不是软件能改的，也不是换驱动能改的。

#### 协商顺序

```
MFCreateAttributes(MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS=TRUE,          // Win7 也可
                   MF_SOURCE_READER_D3D_MANAGER=mgr,                      // Win8+
                   MF_LOW_LATENCY=TRUE,                                  // Win8+
                   MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING=TRUE) // Win8+
MFEnumDeviceSources(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID)   → IMFActivate[] + FriendlyName
MFCreateSourceReaderFromMediaSource(activate, attrs, out reader)
reader.SetStreamSelection(ALL_STREAMS, FALSE); reader.SetStreamSelection(FIRST_VIDEO_STREAM, TRUE)
reader.SetCurrentMediaType(FIRST_VIDEO_STREAM, mediaType{ Video / NV12 / Progressive })
```

> Win7 上 `D3D_MANAGER` / `LOW_LATENCY` / `ADVANCED_VIDEO_PROCESSING` 三项都不可用，
> 属性表按 Win7 版构造（见 §10.3）。

**不要猜格式，按这个顺序试，每一步都记日志：**

| 步 | Win8+ 路线 | Win7 路线（§10.3） |
|---|---|---|
| 1 | 枚举原生格式 `GetNativeMediaType`（诊断用，见下） | 同左 |
| 2 | 请求 **NV12**（MF 允许插 Video Processor MFT 转） | 请求 **NV12**（仅当相机原生支持） |
| 3 | 失败 → 请求该分辨率的**原生 subtype**（YUY2 / MJPG / H264） | 失败 → 请求 **YUY2** |
| 4 | 仍失败 → 降分辨率 / 降帧率重试 | 同左 |
| 5 | 取到 sample 后判 `IMFDXGIBuffer` | 不判，一律系统内存 |

第 2 步为什么可以先要 NV12：`MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING=TRUE` 时
Source Reader 会往管线里插一个 `MFT_CATEGORY_VIDEO_PROCESSOR`，官方文档明确写了
"**Some conversions can be performed in hardware using the GPU**"。所以相机原生 YUY2、
我们请求 NV12，转换很可能在 GPU 上完成，拿到的**仍然是 `IMFDXGIBuffer`**——零拷贝成立。

但这个属性**是 Win8+ 的**，Win7 上设置无效（多数情况被忽略，个别系统会让
`MFCreateSourceReaderFromMediaSource` 直接失败），所以 Win7 一律不设 ——
只能拿原生格式自己转，这正是 §10.3 那张表的由来。

**唯一可信的判据是 `IMFDXGIBuffer`，不是 subtype。** 拿到 NV12 不等于零拷贝（可能是 CPU 转换
后拷进系统内存），拿到 YUY2 也不等于有拷贝（可能是 GPU 纹理）。所以日志里要打的是三件事：

```
[相机] 协商结果 native=YUY2 1920x1080@30 → 输出=NV12 → 缓冲=DXGI 纹理（零拷贝）
[相机] 协商结果 native=MJPG 1920x1080@30 → 输出=NV12 → 缓冲=系统内存（CPU 解码 + 上传）
```

**MJPG 这一格要提前告诉用户**：MJPEG Decoder MFT 是 CPU 的，1080p 每帧约 2~4ms，
30fps 就是 6~12% 的 CPU 常驻。展台上如果画面卡顿，先看这条日志。

#### 怎么在目标机器上 30 秒查清相机到底给什么

```bash
# 最直接：列出该相机的全部格式、分辨率、帧率
ffmpeg -f dshow -list_options true -i video="相机名"

# 没有 ffmpeg 就看设备在不在、叫什么
powershell -c "Get-PnpDevice -PresentOnly -Class Camera | fl Status,FriendlyName,InstanceId"
```

输出里出现 `vcodec=mjpeg` 的 1920x1080 就是"只有 MJPG"；出现 `pixel_format=yuyv422`
且分辨率被卡在 640x480，就是 USB2 带宽限制。**这一步应该在选型阶段做，不要等装到现场。**

#### 枚举原生格式（顺便喂给设置窗口）

```csharp
// 不要硬编码 1920×1080，也不要假设存在哪些格式
for (uint i = 0; ; i++)
{
    hr = reader.GetNativeMediaType(FirstVideoStream, i, out IMFMediaType native);
    if (hr != S_OK) break;              // MF_E_NO_MORE_TYPES 结束
    Guid sub = native.GetGUID(MF_MT_SUBTYPE);
    native.GetUINT64(MF_MT_FRAME_SIZE, out ulong size);   // 高 32 位宽、低 32 位高
    // → 记成 (subtype, width, height, fps) 列表
}
```

设置窗口的分辨率下拉应该由这份列表生成；格式**不给用户选**（用户不懂），由程序按上表优先级挑，
但要把"实际生效格式"显示出来，例如 `MJPG 1920×1080@30（CPU 解码）`。
现场"某台机器特别卡"十有八九就是这一行和别的机器不一样。

#### 设备选型（采购/部署时看这张表）

| 目标 | 该选什么 | 结果 |
|---|---|---|
| CPU 充裕（Win10/11、i5 以上） | USB2 的 1080p MJPG 相机也够用 | CPU +6~12%，画面清晰 |
| CPU 紧张（老 Win7 机器） | **USB3 + YUY2 1080p**，或退到 720p YUY2 | 无解码开销，上传 4.1MB/帧 |
| 追求极限延迟 | USB3 + 原生 NV12 的工业/文档相机 | 无解码、上传 3.1MB/帧 |
| 已有 HDMI 展台（输出到采集卡） | 采集卡给 YUY2 最省；给 H.264 则要解码 | 注意 Win7 不支持 UVC 1.5 的 H.264 |

一句话：**展台相机的格式能力比分辨率更重要**。同为 1080p，"原生 YUY2" 和 "MJPG only"
在这套方案里的 CPU 开销差 5 倍以上，而外观上完全看不出来——只能查 `ffmpeg -list_options`。

### 4.2 取帧（阻塞读，专用线程）

```csharp
reader.ReadSample(FIRST_VIDEO_STREAM, 0, out _, out flags, out long ts, out IMFSample sample);
// flags 要处理：ENDOFSTREAM / CURRENTMEDIATYPECHANGED（重新读一次类型）/ STREAMTICK

sample.GetBufferByIndex(0, out IMFMediaBuffer buf);
if (buf is IMFDXGIBuffer dxgi) {
    dxgi.GetResource(IID_ID3D11Texture2D, out IntPtr tex);   // ← 就在我们的设备上，零拷贝
} else {
    // 回退：系统内存 NV12 → UpdateSubresource 到动态纹理（一次 CPU→GPU 上传，仍无回读）
    // 日志打一条 [相机] 系统内存帧，出现就说明该设备没走 D3D 路径
}
```

**必须在下次 `ReadSample` 之前释放 sample/buffer**——纹理属于 MF 的样本池，持有不放会让它
另开一块缓冲，池子膨胀。所以流程是：取帧 → blit → Present → 释放，一步都不能拖到下一帧。

---

## 5. 转换与上屏：`ID3D11VideoProcessor`

比"自己写 YUV→RGB 着色器"更好的选择：颜色空间矩阵、studio range（16–235）、色度上采样、
缩放滤波全都在硬件里做，而且不用引入 HLSL 与 `d3dcompiler`（Win7 上那是额外依赖）。

初始化一次：

```
d3dDevice.QueryInterface<ID3D11VideoDevice>()
videoDevice.CreateVideoProcessorEnumerator(desc{ 1920×1080, BGRA }, out enumerator)
videoDevice.CreateVideoProcessor(enumerator, 0, out vp)
videoDevice.CreateVideoProcessorOutputView(swapChainBuffer0, enumerator, desc, out outView)
```

每帧：

```
videoDevice.CreateVideoProcessorInputView(cameraTexture, enumerator, desc, out inView)   // 可缓存复用
videoContext.VideoProcessorSetStreamFrameFormat(INPUT, FRAME_FORMAT_PROGRESSIVE)
videoContext.VideoProcessorSetStreamColorSpace(INPUT, BT709 + studio range)   // ← 不做这步颜色发灰
videoContext.VideoProcessorSetStreamDestRect(INPUT, 居中保持宽高比的矩形)      // 4:3 相机 → 左右留边
videoContext.VideoProcessorSetOutputBackgroundColor(BLACK)
videoContext.VideoProcessorBlt(vp, outView, 0, 1, [stream{ inputView, srcRect, dstRect }])
swapChain.Present(0, 0)
```

**BT.709 vs BT.601 是个真坑**：不改色空间时很多驱动按 SD 的 601 + full range 解释，
高清画面会明显偏灰/偏色，而且只在部分机器上出现——这类问题最难在客户现场排查，一次设对。

顺带一个好处：**数字变焦 = 改 `srcRect`**，不做第二次重采样；
**宽高比适配 = 改 `dstRect`**，比在视觉树上做变换更准（不会和笔迹坐标系纠缠）。

---

## 6. 线程模型（不要动墨迹那条线程）

```
渲染线程（既有，1 条）       D2D 绘制墨迹；创建/销毁 _cameraVisual、交换链、VP 对象
相机线程（新增，1 条）       ReadSample → VP blit → Present，阻塞式循环
输入线程（既有，1 条）       不动
UI 线程（既有）              工具栏按钮 → 投命令
```

- **不能在渲染线程读帧**：`ReadSample` 最长会阻塞一整帧（33ms），墨迹立刻跟着卡。
- **不能在相机线程建 visual**：DComp 设备是挂在 `D2D1_FACTORY_TYPE_SINGLE_THREADED` 的工厂上的，
  跨线程用会踩未定义行为。所以"开/关摄像头"走**命令队列**，由渲染线程执行设备侧动作，
  再把交换链指针交给相机线程；关闭顺序反过来（停线程 → 释放 view/swapchain → 渲染线程 `SetContent(NULL)` + `Commit`）。
- 相机线程自己 `CoInitializeEx(MTA)`；`MFStartup` 全局一次。
- 帧率天然被相机限制（通常 30fps），不需要额外节流；`Present(0,0)` 不等垂直同步，
  避免和设备刷新率打架，DWM 会按合成节奏取最新帧。

---

## 7. 功能映射（视频展台的常规操作，全部零额外拷贝）

| 功能 | 实现 | 代价 |
|---|---|---|
| 全屏铺满 / 保持宽高比 | VP 的 `dstRect` | 0 |
| 数字变焦、平移 | VP 的 `srcRect` | 0（同一次 blit 内） |
| 镜像（左右/上下） | `_cameraVisual.SetTransform(M11=-1)` | 0（合成器做） |
| 旋转 90/180/270 | 同上，`SetTransform` 旋转矩阵 + 交换 `dstRect` 宽高 | 0 |
| 定格（讲解时冻结画面） | 相机线程暂停 `ReadSample`，保留最后一帧 | 0 |
| 拍照存档 | 一次 `CopyResource` → staging → `Map` → PNG | 单次回读，用户触发 |
| 背景色（4:3 留边） | `VideoProcessorSetOutputBackgroundColor` | 0 |
| 亮度/对比/曝光 | `IAMVideoProcAmp` / `IAMCameraControl` | 0 |

---

## 8. 延迟预算

| 环节 | 1080p30 | 说明 |
|---|---|---|
| 相机曝光 + 驱动 | 33~50ms | 相机本身决定，软件无法优化 |
| MF 管线 | 1 帧 ≈ 33ms | `MF_LOW_LATENCY`（1803+）能压一些 |
| VP blit + Present | < 1ms | GPU，1080p 约 0.05ms |
| DWM 合成 | 1 帧 ≈ 16ms | 与刷新率同步 |
| **合计** | **80~100ms** | 与"打开相机 App 看预览"体感一致 |

**墨迹延迟完全不受影响**：两条线程、两个 visual，相机掉帧只会让画面停一下，笔不会抖。
这也是为什么不做"把相机画进墨迹面"——那会让每帧都脏整屏，脏区策略直接失效。

---

## 9. 失败与回退矩阵

| 失败点 | 表现 | 处理 |
|---|---|---|
| `VIDEO_SUPPORT` 被拒 | 设备创建 `E_INVALIDARG` | 去掉标志重建 → 说明是 Win7/WDDM1.1，改走 §10 路线 |
| 没有可用设备 / 被占用 | `MF_E_NOT_FOUND` / `ACCESS_DENIED` | 工具栏按钮置灰 + 明确提示（Win10/11 需"允许桌面应用访问相机"） |
| 拿不到 `IMFDXGIBuffer` | 帧在系统内存 | 转走上传 + 着色器路径（§10.3），日志标 `[相机] 系统内存帧` |
| 请求的格式相机不支持 | `SetCurrentMediaType` 返回 `MF_E_INVALIDMEDIATYPE` | 按 §4.1 的协商表逐级回退，最终以 `GetNativeMediaType` 枚举结果为准 |
| 相机只给 MJPG | 能出图但 CPU 偏高（1080p 6~12%） | 不是故障，是设备能力；日志标注并在设置窗显示"CPU 解码" |
| 无 `ID3D11VideoDevice` | VP 建不起来（含全部 Win7） | 用自写像素着色器做 YUV→RGB（§10.4），效果等价，不降级 |
| 组合交换链创建失败 | `E_NOTIMPL`（Win7）/`INVALID_CALL` | 自动切到 `HwndSwapChainPresenter`（§10） |
| 设备被拔 / 休眠恢复 | `ReadSample` 返回错误 | 关流 → 重新枚举 → 重开，最多重试 3 次 |
| 分辨率中途变化 | `CURRENTMEDIATYPECHANGED` | 重读类型 → 重建 input view / 交换链 |

---

## 10. Win7：双窗口 + 独立交换链（能用，代价是 1 次上传）

### 10.0 先把"不可能"和"可以"分清楚

| 能力 | Win7 SP1 | 影响 |
|---|---|---|
| DComp / `CreateSwapChainForComposition` | ✘（`E_NOTIMPL`） | 相机进不了墨迹的合成树 → 只能另开窗口 |
| `IMFDXGIDeviceManager`（`mfplat.dll` 无此导出） | ✘ | **相机帧进不了 GPU**，只能在系统内存 |
| `ID3D11VideoProcessor` / `ID3D11VideoDevice` | ✘（Win8+） | 没有硬件 VP 做 NV12→RGB |
| `D3D11_CREATE_DEVICE_VIDEO_SUPPORT` | ✘（WDDM 1.1 会整体失败） | 设备只能按图形用途建 |
| D3D11 / HWND 交换链 / 着色器 | ✔（FL10_0 起） | **仍可纯 GPU 渲染** |
| `MFEnumDeviceSources` 枚举相机 | ✔ | 相机能打开 |
| ULW 分层窗口逐像素 alpha | ✔ | 墨迹叠在别的窗口之上仍然成立 |

**关键认知**：Win7 上"零 CPU 拷贝"物理上不存在——相机驱动从一开始就把帧交给系统内存，
不存在一个"能让它直接写进你的纹理"的接口。所以 Win7 的目标不是零拷贝，而是：

> **1 次上传（相机系统内存 → GPU 纹理）+ 0 次回读**，之后全程在 GPU 上跑。

对比一下如果偷懒把相机画进墨迹那张 DIB：每帧都要整屏从 GPU 拷回 CPU
（1080p = 8.3MB/帧 ≈ 250MB/s，4K ≈ 1GB/s），而且墨迹的脏区优化直接作废。**这条不要走。**

### 10.1 结构

```
┌───────────────────────────────────────────────┐
│ 墨迹窗口 HWND   WS_EX_LAYERED + ULW            │  ← 现有 d2d_ulw 档，一行不用改
│ 逐像素 alpha，没笔画的地方透明                  │
└───────────────────────────────────────────────┘
                 ↑ 由 DWM 合成（z 序在下）
┌───────────────────────────────────────────────┐
│ 相机窗口 HWND   普通窗口（不能 layered）        │  ← 新增
│ D3D11 交换链，不透明，全屏，点击穿透             │
└───────────────────────────────────────────────┘
```

两个窗口都是 `WS_EX_TOPMOST`，用一句 `SetWindowPos` 把相机紧贴在墨迹**下面**：

```csharp
// hWndInsertAfter = 墨迹窗 → 相机窗排在墨迹窗之后（即 z 序更低）
SetWindowPos(camHwnd, inkHwnd, 0, 0, 0, 0,
    SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
```

之所以能成立，是因为**墨迹窗本来就是 ULW 分层窗口**（`InkSurfaceWindow(layered: true)`），
DWM 会按它的 alpha 与下层窗口混合——这正是现在"笔迹叠在桌面/PPT 上"的原理，
把下层换成相机窗口，语义完全一样。

### 10.2 相机窗口的创建参数

| 项 | 值 | 理由 |
|---|---|---|
| `WS_EX_TOPMOST` | ✔ | 与墨迹窗同处 topmost band，才能配对 z 序 |
| `WS_EX_TOOLWINDOW` | ✔ | 不出现在 Alt-Tab |
| `WS_EX_NOACTIVATE` | ✔ | 不抢焦点（否则批注时焦点会被相机窗拿走） |
| `WS_EX_TRANSPARENT` | ✔ | 点击穿透（墨迹窗在批注模式下会自己接住输入） |
| `WS_EX_LAYERED` | **绝对不能加** | 分层窗口挂 D3D11 交换链不成立 |
| 窗口样式 | `WS_POPUP`，全屏，无边框 | 与墨迹窗同尺寸同位置 |
| 父窗口 | **不要设 owner** | 设了 owner 会被强制排在 owner 之上，方向正好相反 |

### 10.3 取帧：MF 在 Win7 上的差异

- `MFCreateDXGIDeviceManager` **不存在**（Win8+ 才有）。直接 P/Invoke 会抛
  `EntryPointNotFoundException`，所以要先 `GetProcAddress` 探测，探测不到就走系统内存路径。
  `MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING`、`MF_LOW_LATENCY` 同理，Win7 一律不设。
- 输出格式按"离 GPU 最近"优先。注意**这四行是协商优先级，不是设备清单**——Win7 上没有
  `ADVANCED_VIDEO_PROCESSING`，请求什么就得是什么，必须先 `GetNativeMediaType` 查清再请求（见 §4.1）：

| 相机原生格式 | 处理 | 每帧上传量（1080p） |
|---|---|---|
| **NV12**（最省带宽，但**相机很少原生支持**） | 拆 Y/UV 两平面分别上传 → 着色器转换 | **3.1 MB** |
| **YUY2**（老 UVC 最常见，**实际主力**） | 单平面打包上传 → 着色器解码 | **4.1 MB** |
| MJPG（USB2 相机的 720p 以上唯一选择） | MF 先 CPU 解码成 NV12（无法避免） | 3.1 MB + 每帧 2~4ms 解码 CPU |
| RGB32 | 直接上传，不用着色器 | 8.3 MB |

- 上传用 `D3D11_USAGE_DYNAMIC` + `Map(D3D11_MAP_WRITE_DISCARD)`，逐行 `memcpy`
  （帧的 stride 来自 `IMF2DBuffer::Lock2D`，和纹理 `RowPitch` 一般不相等，必须按行拷）。
- **不要用 `PlaneSlice` 采样 NV12**：`D3D11_SHADER_RESOURCE_VIEW_DESC.Texture2DArray.PlaneSlice`
  是 D3D11.1 / Win8 的能力。既然上传是自己做的，直接把 Y 平面放进一张 R8 纹理、
  UV 平面放进一张 R8G8 纹理，着色器采两张图——**D3D11.0 就能跑**，还省了格式兼容性判断。

### 10.4 转换：自写像素着色器（预编译字节码）

复用项目里已有的做法（`D3D11StrokeShaders`）：HLSL 离线编译成 DXBC，base64 内嵌进源码，
运行时 `CreatePixelShader(bytes)`。**这样不依赖 `d3dcompiler_47.dll`——Win7 默认没有这个 dll**，
现场也不会因为少个运行库黑屏。`ps_4_0` 在 FL10_0 设备上就能跑。

- NV12 → RGB：`Y' = (Y-16)/219`，`Cb/Cr = (C-128)/224`，矩阵按 BT.709
- YUY2 → RGB：同一套矩阵，只是采样位置差半个像素
- 输出预乘 alpha = 1，直接进交换链

顺便说，**自己算色空间反而比 Win8+ 依赖驱动默认值更稳**：那个"高清画面发灰"的坑
（驱动按 BT.601 解释）在 Win7 这条路上不存在。

### 10.5 线程与时序

```
相机线程（新增，1 条）
  ReadSample → Lock2D → Map(WRITE_DISCARD) 逐行拷贝 → Unmap
             → 全屏 quad + 像素着色器 → 交换链 Present(1, 0)
墨迹渲染线程（既有）  完全不参与，60fps 不受影响
```

两条链路彻底解耦：相机掉帧只会让画面停一下，笔不会抖。
`Present(1,0)` 会等垂直同步（最长 16ms），但它在相机线程上，卡不到墨迹。

### 10.6 z 序维护（唯一需要小心的地方）

在以下时刻都要重新配对一次，封装成 `EnsureCameraZOrder()`：

1. 相机窗首次 `ShowWindow` 之后
2. 墨迹窗 `SetVisible(true)` 之后（切换回批注模式）
3. 任一窗口因降级/重建而重新创建之后
4. 收到 `WM_WINDOWPOSCHANGED` 且 `hwndInsertAfter` 不在预期位置时（可选，防御性）

另外**相机窗的显隐跟随墨迹窗**：鼠标模式下墨迹窗整体隐藏（让位给桌面），
相机窗也要一起隐藏，否则用户看得见画面却点不到桌面。

### 10.7 风险矩阵

| 风险 | 判断 | 处理 |
|---|---|---|
| Win7 Basic 主题（DWM 关闭）下 ULW 与交换链窗叠加 | 理论上可以，但**必须真机验** | P0 阶段强制关 DWM 测一遍 |
| 相机只有 DirectShow 驱动，MF 枚举不到 | 老设备真实存在 | 保留 DShow + SampleGrabber 兜底（独立工作量，先做能力探测提示） |
| 机器只能 WARP（无独显 / 远程桌面） | 交换链 + 着色器仍能出画面 | 1080p30 CPU 几 ms，可接受；日志标 `[相机] WARP` |
| 4K 相机 + 老机器 | 上传 12.4MB/帧 ≈ 373MB/s | 默认把分辨率上限压到 1080p，可在设置里放开 |
| 拔插 / 休眠恢复 | `ReadSample` 报错 | 关流 → 重新枚举 → 重开，最多 3 次 |

### 10.8 Win7 也能在本机开发（重要）

这条路径的窗口/z 序/交换链部分**不需要 Win7 也能验证**：把 `settings.json` 里的
`DComp` 置为 `false`，墨迹就走 `d2d_ulw` 分层窗口档，与 Win7 的窗口环境完全一致。
所以 P0/P1 可以在这台 Win10 上做完，只有"真 Win7 + 真老显卡"的回归要留到现场。

阶段：

| 阶段 | 内容 | 可在本机验证 |
|---|---|---|
| **W0** | 相机窗 HWND + D3D11 交换链 + 纯色/滚动条纹，z 序压在 ULW 墨迹窗下 | ✔（`DComp=false`） |
| **W1** | MF 取帧 → RGB32 → 上传 → 上屏（最简单的能看） | ✔ |
| **W2** | NV12/YUY2 拆平面 + 预编译着色器（上传量减半、去掉 MF 的 CPU 转换） | ✔ |
| **W3** | 功能层（定格/拍照/镜像/变焦）+ 恢复逻辑 + 现场 Win7 回归 | 部分 |

### 10.9 与 Win8+ 路的共用与分叉

共用（一份代码）：MF 取帧循环、格式协商、上传/着色器、功能层（定格/拍照/镜像/变焦）、
设置项、C ABI、工具栏。

分叉（只有"怎么上屏"这一层）：

```csharp
internal interface ICameraPresenter : IDisposable
{
    bool Initialize(IntPtr d3dDevice, int width, int height);
    void Present(IntPtr bgraTexture);   // 或交给具体实现自己上屏
    void SetVisible(bool visible);
    void Resize(int width, int height);
}
```

| 实现 | 平台 | 上屏方式 |
|---|---|---|
| `VisualTreePresenter` | Win8+ | `CreateSwapChainForComposition` → `_cameraVisual.SetContent` → `Commit` |
| `HwndSwapChainPresenter` | Win7 | 自建 HWND + `IDXGIFactory::CreateSwapChain` + `EnsureCameraZOrder` |

着色器转换路径在 Win8+ 也有用（VP 建不起来时的兜底），所以两档并不是彻底的二选一。

---

## 11. 双轨实施路线（评审后）

> 两条轨道沿用一份外部方案的骨架，下面逐条标了核实结果：
> ✅ 可行 / ⚠️ 需修正 / ❌ 该平台不成立 / ❓ 待 spike。

### 11.1 Win8+ 轨（D2D + DComp）

| # | 步骤 | 结论 | 要点 |
|---|---|---|---|
| 1 | D3D11 设备加 `VIDEO_SUPPORT + BGRA_SUPPORT` + `SetMultithreadProtected(TRUE)`，D2D/DComp 同设备重建 | ✅ | 三个附加条件见下，漏一个就炸 |
| 2 | MFSR + `IMFDXGIDeviceManager` + `ENABLE_ADVANCED_VIDEO_INPUT`，原生 NV12 直设 | ⚠️ | **属性名不存在**，正确的是 `MF_SOURCE_READER_ENABLE_ADVANCED_VIDEO_PROCESSING`；"直设"只在相机原生给 NV12 时成立（§4.1） |
| 3 | `OnReadSample` → `IMFDXGIBuffer::GetResource` 拿纹理（含 subresource index） | ✅ | 必须在 sample 释放前完成 blit |
| 4 | `VideoProcessorBlt`（NV12→BGRA）写视频专用 composition swap chain | ✅ | `DXVA2_VideoProcessBltParams` 控 src/dst rect |
| 5 | 新增视频 visual，`SetContent` = 交换链，墨迹之下 | ⚠️ | **"墨迹层零改动"不成立**：要新增 `_rootVisual` 并重挂 `_visual`，约 15 行 |
| 6 | `IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle` + YUV 直通 | ❓ | **降为独立 spike**，原因见 §11.4 |

#### 第 1 步的三个附加条件

1. `D3D11_CREATE_DEVICE_VIDEO_SUPPORT` 会让 **WDDM 1.1 / Win7 上整个设备创建失败**。现有
   `CreateD3DDevice` 里那套「FL11_1 被拒 → 去掉重试」的逻辑要**一并带上这个标志**，否则老机器
   会从"能画只是不能播视频"退化成"整个墨迹初始化失败"。
2. **`SetMultithreadProtected(TRUE)` 必须在 `CreateD2DDevice` 之前**。D2D 在 `CreateDevice` 时会
   QI `ID3D10Multithread` 决定要不要加锁；顺序反了它不知道还有别的线程在碰这块设备。
3. **WARP 设备不支持 `ID3D11VideoDevice`**。现有 `CreateResources` 是「硬件失败 → WARP」，
   加了 VIDEO_SUPPORT 后必须把两件事拆开：墨迹能否初始化（WARP 可以）、视频能否开（WARP 不行）。
   视频可用性单独一个 `_videoAvailable` 标志，**不能让视频的失败拖垮墨迹**。

#### 第 3 步：blit 必须在 sample 释放前完成

`IMFDXGIBuffer::GetResource` 拿到的是 MF **样本池**里的纹理。`Release` sample 之后纹理回池，
继续 blit 会读到下一帧或已被复用的内容。所以 `OnReadSample` 里必须是
`GetResource → blit → Present → Release` 一气呵成，中间不能 `await`、不能派发到 UI 线程。

另外：异步回调跑在 MF 的工作线程上，**不要在里面用 `Present(1, 0)`** —— vsync 等待会堵住
回调线程，直接把取帧节奏拖垮。用 `Present(0, 0)`，或者把 Present 挪到自己的线程。

#### 第 5 步：视觉树要改，不是"零改动"

```
现有： target → _visual(墨迹) → _previewVisual(预览)
目标： target → _rootVisual(空) → [ _cameraVisual, _visual, _previewVisual ]
```

`_previewVisual` **保持挂在 `_visual` 下不动**（它必须盖在墨迹上）。改动量约 15 行
（`CreateResources` 里多建一个 visual + 两次 `AddVisual`），但绝不是零。

### 11.2 Win7 轨（D2D + ULW）

| # | 步骤 | 结论 | 要点 |
|---|---|---|---|
| 1 | 视频走独立 `WS_CHILD` 子窗口（绝不进 ULW 位图） | ❌ | **`WS_CHILD` 不行**：ULW 窗口的整个表面由位图决定，**子窗口不会被绘制**。必须是独立顶层 popup |
| 2 | 墨迹 ULW 顶层窗口保持现状叠加其上，DWM 做 alpha 混合 | ✅ | 正是现有 `InkSurfaceWindow(layered:true)` 的机制 |
| 3 | MFSR 用 `IDirect3DDeviceManager9` → `IDirectXVideoProcessor::VideoProcessBlt` → D3D9 swap chain | ❌ | Win7 无 Frame Server，**相机帧永远是系统内存**；D3D9 device manager 只对解码器有意义，对 raw capture 无用 |
| 4 | 备选：CPU 输出 → 上传 → **D3D11 VP Blt** | ❌ | **D3D11 VP 是 Win8+**（D3D11.1 才有 video 接口），Win7 只有 DXVA2/DXVA-HD（D3D9） |

#### 第 1 步的正确写法

```cpp
CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,  // 不要 WS_EX_LAYERED
               L"CameraPreviewHost", ..., WS_POPUP,                   // 不要 WS_CHILD
               0, 0, w, h, nullptr /* 不要 owner */, ...);
SetWindowPos(camHwnd, inkHwnd, 0,0,0,0, SWP_NOMOVE|SWP_NOSIZE|SWP_NOACTIVATE);
```

- `WS_CHILD`：ULW 窗口不绘制子窗口 → 视频看不见。
- owner 设成墨迹窗：**owner 会被强制排到 owner 之上**，方向正好反了。
- `WS_EX_LAYERED`：分层窗口承载不了独立交换链的 Present。

#### 第 3、4 步为什么都不成立，替代是什么

- **第 3 步**：`IDirect3DDeviceManager9` 的用途是让**解码器**（DXVA2）输出 D3D9 纹理。而相机是
  raw capture，不是解码器；Win7 上 `usbvideo.sys` 只把帧交给系统内存。想让相机出 GPU 纹理，
  需要 Win8+ 的 Frame Server + `MF_SOURCE_READER_D3D_MANAGER`，Win7 没有。
- **第 4 步**：`ID3D11VideoDevice` / `ID3D11VideoProcessor` 属 D3D11.1，**最低 Win8**。
  Win7 的 D3D11 只有 11.0，没有 video 接口。DXVA-HD（`IDXVAHD_Device`）确实是 Win7 的，
  但要另建一套 D3D9Ex 设备，收益抵不上成本。

**因此 Win7 上唯一可行的是 CPU 上传 + 自写像素着色器**（§10.3 / §10.4）：

```
MF 输出 NV12 或 YUY2 系统内存帧
  → Map(WRITE_DISCARD) 按行 memcpy 上传（NV12 拆 R8 + R8G8 两张纹理，避开 D3D11.1 的 PlaneSlice）
  → 预编译 DXBC 像素着色器做 YUV→RGB（复用 D3D11StrokeShaders 的既有做法，不依赖 d3dcompiler_47）
  → 交换链 Present
```

没有第二条更省的路。

### 11.3 参数控制（两轨通用，方向正确）

```
IMFActivate::GetString(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK)
  → CreateFile(GENERIC_READ|GENERIC_WRITE, FILE_SHARE_READ|FILE_SHARE_WRITE)
  → DeviceIoControl(IOCTL_KS_PROPERTY) 发 KSPROPERTY
```

| 类别 | 属性集 | 说明 |
|---|---|---|
| 对焦 / 曝光 / 变焦 | `PROPSETID_VIDCAP_CAMERACONTROL` | 老的 `KSPROPERTY_CAMERACONTROL_FOCUS` 很多相机不实现；UVC 1.1 优先 `KSPROPERTY_VIDCAP_CAMERACONTROL_EXTENDED` |
| 亮度 / 对比度 / 饱和度 | `PROPSETID_VIDCAP_VIDEOPROCAMP` | 支持率比 CAMERACONTROL 高 |
| 定焦相机 | —— | 没有对焦能力，UI 优雅置灰，不要弹错误 |

**一个必须处理的现实**：Win10/11 的 Frame Server 模式下相机被 `svchost` 持有，
`CreateFile` 可能返回 `ERROR_ACCESS_DENIED`。优先试
`IMFMediaSource::QueryInterface(IID_IKsControl)` 直接发属性（取流不中断），失败再回退 `CreateFile`。

### 11.4 第 6 步（YUV 直通）先 spike，不进主线

`IDXGIFactoryMedia::CreateSwapChainForCompositionSurfaceHandle` 的官方描述确实是
"Creates a **YUV** swap chain for an existing DirectComposition surface handle"（Win8.1+），
方向有官方依据。但两个未解决的点：

1. **`hSurface` 不能为 NULL**，要 `DCompositionCreateSurfaceHandle` 的 handle。而该 handle 的
   标准消费者是 XAML 的 `ISwapChainPanelNative2::SetSwapChainHandle`。纯 Win32 DComp 的
   `IDCompositionVisual::SetContent` 只接受 `IDCompositionSurface`（BGRA）或 `IDXGISwapChain`
   （BGRA / RGBA / fp16 / R10G10B10A2）—— **没有消费 YUV swap chain 的入口**。
2. Chromium 的实测（issue 41280075）：overlay 的 YUV 格式**只认 YUY2**，NV12 还得先转 YUY2，
   "would hurt power consumption"。即使打通也可能不免费。

**收益**：省掉 4K 下约 0.2ms/帧的 blit + 一次色度转换质量损失。
**成本**：半天 spike + 不确定性。
**结论**：写成独立 spike，成功再考虑合入；失败就保留 NV12→BGRA 的 VP blit —— 那本来就是正确路径。

### 11.5 迭代顺序（相对原方案的两处调整）

```
W0  (0.5d)  双窗口 + 纯色画面      → 验证 z 序与 ULW 叠加（本机 settings.DComp=false 就能测）
P0  (0.5d)  _rootVisual + 纯色     → 验证 DComp 插层与透明度
P1  (1~2d)  MF 取帧（系统内存）→ 上传 → 交换链 → 出真画面（两轨各自的 presenter）
P2  (1~2d)  切 GPU 纹理路径        → Win8+ 走 IMFDXGIBuffer + VP；Win7 走着色器
spike(0.5d) YUV 直通验证（§11.4）  → 不阻塞主线，失败不影响交付
P3  (1~2d)  定格/拍照/变焦 → 热插拔/设备丢失 → 设置持久化
```

- **W0 提到最前**：原方案把 Win7 轨放最后，但 W0 只要一个 HWND + 交换链，半天就能验证
  "画面在笔迹下面"这个最容易出错的地方，而且**本机 `settings.DComp=false` 就能测**，不必等 Win7 机器。
- **spike 独立于主线**，不占计划时间。

### 验收硬指标

1. 1080p30 满屏播放时，**进程 CPU 占用 < 2%**（Win8+ 且相机原生 YUY2/NV12；Win7 因有一次上传，放宽到 < 6%）。
   **相机只给 MJPG 时不适用**——CPU 解码本身就是 6~12%，这是设备能力上限，不是实现问题。
2. `Present` 线程无长任务；`[呈现]` 日志里墨迹帧耗时不变（现有 `ReportLatency` 可直接对比）。
3. 拔插相机、切分辨率、休眠恢复各 5 次不崩、不黑屏。
4. 关闭摄像头后刷新率与关闭前一致，墨迹能重新透出桌面。

### 需要新增的接口面

```
Ink.Core：  CameraCapture（MF 取帧 + 格式协商 + 上传/转换，两平台共用）
            CameraControl（KSPROPERTY：对焦/曝光/亮度/对比度，取流不中断，§11.3）
            ICameraPresenter → VisualTreePresenter（Win8+）/ HwndSwapChainPresenter（Win7）
            IInkLayer += EnableCamera(int index, CameraFit fit) / DisableCamera() / FreezeCamera(bool)
            CmdCameraStart / CmdCameraStop / CmdCameraFreeze（设备侧操作走渲染线程）
            InkSettings += CameraIndex / CameraWidth / CameraHeight / CameraMirror / CameraFit
C ABI：     tsink_camera_devices / tsink_camera_open / tsink_camera_close
            tsink_camera_freeze / tsink_camera_snapshot / tsink_camera_stats / tsink_camera_backend
            tsink_camera_caps / tsink_camera_get_prop / tsink_camera_set_prop   ← 参数控制
宿主：      MainWindow 加"摄像头"下拉（设备 + 分辨率）、"定格"、"拍照"
            设置窗加亮度/对比度滑杆（按 tsink_camera_caps 动态显示，不支持的隐藏）
            NativeCanvas 加对应 P/Invoke
```

**平台差异只在 `ICameraPresenter` 的选取**：DComp 档 → `VisualTreePresenter`；ULW 档（Win7 或
`settings.DComp=false`）→ `HwndSwapChainPresenter`。宿主不需要分支，按钮也不用置灰。

**`_videoAvailable` 要一路暴露到 UI**：WARP 设备、无 `ID3D11VideoDevice`、相机全被占用这三种情况下
`tsink_camera_open` 返回失败原因，宿主据此置灰按钮并显示原因，而不是静默不响应。

---

## 12. 现有代码里容易踩的点

1. **`_d3dContext` 在 DComp 路径被释放了**（`CreateResources` 中间那行 `Vtbl.Release(context)`）。
   视频处理器需要它 → 要改成保留，别顺手删。
2. **`CmdResize` 会重建 surface**（`DCompInkLayer.cs:1636` 附近）。屏幕尺寸变化时交换链也要重建，
   否则画面会被拉伸或黑边——加一个 `RecreateCameraSwapChain()` 跟着走。
3. **`_previewVisual` 是 `_visual` 的子节点**，不是 `_rootVisual` 的。改动根节点时别把它
   连带挂错层，否则几何预览会被墨迹盖住。
4. **Win7 的相机窗绝不能带 `WS_EX_LAYERED`**，也**不能把 owner 设成墨迹窗**（owner 会被强制
   排在所有者之上，正好反了）。`InkSurfaceWindow` 的 `layered:true` 参数只给墨迹窗用。
5. **`MFCreateDXGIDeviceManager` 在 Win7 上不存在**。直接 P/Invoke 会抛
   `EntryPointNotFoundException`；必须先 `GetProcAddress` 探测再决定走不走 D3D 路径。
6. **`InkSurfaceWindow.SetVisible` 会改 exStyle 并 `SetWindowPos`**——相机窗的 z 序要在这之后
   重新配对，否则窗口重建/显隐后相机可能跑到墨迹上面把笔迹盖掉。
