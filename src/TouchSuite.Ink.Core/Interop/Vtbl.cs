using System.Runtime.InteropServices;

namespace TouchSuite.Ink;

/// <summary>
/// COM 槽位直调。
///
/// <para>有些接口（例如 IDCompositionVisual）的 IID 没法在这里核对，用 <c>[ComImport]</c> 声明时
/// 返回对象的 QueryInterface 会直接 E_NOINTERFACE 而拿不到接口。这时就退回最底层的做法：
/// 只拿 IUnknown 裸指针，按 vtable 下标直接取函数指针调用 —— 只依赖「方法在 vtable 里的序号」，
/// 而这个序号是稳定且可以对照头文件数出来的。</para>
///
/// <para>槽位编号规则：IUnknown 占 0/1/2，之后每个接口的方法按声明顺序依次排下去；
/// 派生接口的方法排在基接口所有方法之后。所以只要数到你要调用的那个方法为止。</para>
/// </summary>
internal static class Vtbl
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int D0(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int D1(IntPtr self, IntPtr a);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int D2(IntPtr self, IntPtr a, IntPtr b);

    /// <summary>IDCompositionVisual::AddVisual(visual, insertAbove, referenceVisual)。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int VisualAddVisual(IntPtr self, IntPtr visual, int insertAbove, IntPtr referenceVisual);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int DTargetForHwnd(IntPtr self, IntPtr hwnd, int topmost, out IntPtr target);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int DOutPtr(IntPtr self, out IntPtr value);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int DCreateSurface(IntPtr self, uint width, uint height, int pixelFormat, int alphaMode, out IntPtr surface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int DWithGuidRef(IntPtr self, IntPtr updateRect, ref Guid iid, out IntPtr updateObject, out Gfx.POINT offset);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateBrush(IntPtr self, ref Gfx.D2D1_COLOR_F color, IntPtr props, out IntPtr brush);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FillEllipse(IntPtr self, ref Gfx.D2D1_ELLIPSE ellipse, IntPtr brush);

    // ---- 几何（笔迹轮廓填充用；槽位见 Gfx.Factory/Path/Sink 的注释，已实测）----

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int FactoryCreatePathGeometry(IntPtr self, out IntPtr geometry);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int GeometryOpen(IntPtr self, out IntPtr sink);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void SinkSetFillMode(IntPtr self, int fillMode);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void SinkBeginFigure(IntPtr self, ulong point, int beginFigure);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void SinkAddLines(IntPtr self, IntPtr points, uint count);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void SinkEndFigure(IntPtr self, int endFigure);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int SinkClose(IntPtr self);

    /// <summary>
    /// ID2D1RenderTarget::FillGeometry(geometry, brush, opacityBrush)。
    /// 一次填充 = 一条笔画只被合成一次，斜线/粗笔不会出现逐段拼接的台阶。
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void FillGeometry(IntPtr self, IntPtr geometry, IntPtr brush, IntPtr opacityBrush);

    /// <summary>
    /// ID2D1RenderTarget::DrawLine（返回 void）。strokeStyle 传 NULL = 平头端点。
    /// <para>用它画笔迹主体而不是盖一串圆：一条线只被"覆盖一次"，抗锯齿边缘的覆盖率是正确的；
    /// 盖圆时相邻圆的重叠会把边缘的半覆盖像素反复合成成接近全黑，边缘梯度塌陷成台阶（锯齿）。</para>
    /// <para>参数按 x64 ABI：D2D1_POINT_2F 是 8 字节 POD → 走**整数**寄存器，所以这里收两个 ulong
    /// （低 32 位 X、高 32 位 Y）；strokeStyle 必须显式传 NULL，否则 D2D 会去读调用者的影子空间。</para>
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void DrawLine(
        IntPtr self, ulong p0, ulong p1, IntPtr brush, float strokeWidth, IntPtr strokeStyle);

    /// <summary>两个 float 打包成一个 64 位整数（低 32 位 = X）。</summary>
    public static ulong PackPoint(float x, float y) =>
        BitConverter.SingleToUInt32Bits(x) | ((ulong)BitConverter.SingleToUInt32Bits(y) << 32);

    /// <summary>ID2D1Factory::CreateStrokeStyle（返回 HRESULT）。用来做圆头/圆角端点，否则相邻段会留缺口。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int FactoryCreateStrokeStyle(
        IntPtr self, ref Gfx.D2D1_STROKE_STYLE_PROPERTIES props, IntPtr dashes, uint dashesCount,
        out IntPtr strokeStyle);

    /// <summary>
    /// ID2D1RenderTarget::PushLayer（返回 void）。layer 传 NULL 时由 D2D 自己分配/复用图层资源，
    /// 不用维护 ID2D1Layer 的生命周期。
    /// </summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void PushLayer(IntPtr self, ref Gfx.D2D1_LAYER_PARAMETERS layerParameters, IntPtr layer);

    /// <summary>ID2D1RenderTarget::SetTransform（返回 void）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetTransform(IntPtr self, ref Gfx.D2D1_MATRIX_3X2_F transform);

    /// <summary>ID2D1RenderTarget::SetDpi（返回 void）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetDpi(IntPtr self, float dpiX, float dpiY);

    /// <summary>ID2D1RenderTarget::PushAxisAlignedClip（返回 void）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void PushClip(IntPtr self, ref Gfx.D2D1_RECT_F clipRect, int antialiasMode);

    /// <summary>ID2D1RenderTarget::Clear（返回 void）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void Clear(IntPtr self, ref Gfx.D2D1_COLOR_F color);

    /// <summary>ID2D1Factory1::CreateDevice（返回 HRESULT）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int FactoryCreateDevice(IntPtr self, IntPtr dxgiDevice, out IntPtr d2dDevice);

    /// <summary>ID2D1Factory::CreateDxgiSurfaceRenderTarget：把 D3D11 纹理包成 D2D 渲染目标（CPU 不参与的 GPU 绘制）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int FactoryCreateDxgiSurfaceRenderTarget(IntPtr self, IntPtr dxgiSurface,
        ref Gfx.D2D1_RENDER_TARGET_PROPERTIES props, out IntPtr renderTarget);

    /// <summary>ID3D11Device::CreateTexture2D。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateTexture2D(IntPtr self, ref Gfx.D3D11_TEXTURE2D_DESC desc,
        IntPtr initialData, out IntPtr texture);

    /// <summary>ID3D11DeviceContext::CopySubresourceRegion（返回 void）。srcBox 必须非空。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void ContextCopySubresourceRegion(IntPtr self, IntPtr dstResource, int dstSubresource,
        int dstX, int dstY, int dstZ, IntPtr srcResource, int srcSubresource, ref Gfx.D3D11_BOX srcBox);

    /// <summary>ID3D11DeviceContext::Map（返回 HRESULT）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int ContextMap(IntPtr self, IntPtr resource, int subresource, int mapType,
        int mapFlags, ref Gfx.D3D11_MAPPED_SUBRESOURCE mapped);

    /// <summary>ID3D11DeviceContext::Unmap（返回 void）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextUnmap(IntPtr self, IntPtr resource, int subresource);

    /// <summary>ID2D1RenderTarget::EndDraw（两个 tag 都可空）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int RtEndDraw(IntPtr self, IntPtr tag1, IntPtr tag2);

    // ---- 纯 D3D11 实验渲染用 ----

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateBuffer(IntPtr self, ref Gfx.D3D11_BUFFER_DESC desc,
        IntPtr initialData, out IntPtr buffer);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateRenderTargetView(IntPtr self, IntPtr resource, IntPtr desc, out IntPtr rtv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateInputLayout(IntPtr self, IntPtr elements, int count,
        IntPtr shaderByteCode, IntPtr byteCodeLength, out IntPtr layout);

    /// <summary>CreateVertexShader / CreatePixelShader（签名相同）。长度是 SIZE_T，按 IntPtr 传。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateShader(IntPtr self, IntPtr byteCode, IntPtr byteCodeLength,
        IntPtr classLinkage, out IntPtr shader);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateBlendState(IntPtr self, ref Gfx.D3D11_BLEND_DESC desc, out IntPtr state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate int DeviceCreateRasterizerState(IntPtr self, ref Gfx.D3D11_RASTERIZER_DESC desc, out IntPtr state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextIAInputLayout(IntPtr self, IntPtr layout);

    /// <summary>IASetVertexBuffers：buffers / strides / offsets 都是数组指针。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void ContextIAVertexBuffers(IntPtr self, int startSlot, int numBuffers,
        IntPtr buffers, IntPtr strides, IntPtr offsets);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextIAPrimitiveTopology(IntPtr self, int topology);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextShader(IntPtr self, IntPtr shader, IntPtr classInstances, int count);

    /// <summary>OMSetRenderTargets：rtv 传 ref 即"只有一个元素的数组"。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void ContextOMSetRenderTargets(IntPtr self, int numViews, ref IntPtr rtv, IntPtr dsv);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate void ContextOMSetBlendState(IntPtr self, IntPtr state, IntPtr blendFactor, int sampleMask);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextRSSetState(IntPtr self, IntPtr state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextRSSetViewports(IntPtr self, int count, ref Gfx.D3D11_VIEWPORT viewport);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextDraw(IntPtr self, int vertexCount, int startVertex);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ContextClearRenderTargetView(IntPtr self, IntPtr rtv, ref Gfx.D2D1_COLOR_F color);

    /// <summary>IUnknown::QueryInterface（槽位 0）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int QueryInterface(IntPtr self, ref Guid iid, out IntPtr ppv);

    /// <summary>IDXGIAdapter::GetDesc（槽位 8）：desc 指向 DXGI_ADAPTER_DESC（x64 下 304 字节）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int AdapterGetDesc(IntPtr self, IntPtr desc);

    /// <summary>无参、返回 void 的方法（例如 ID2D1RenderTarget::PopAxisAlignedClip）。</summary>
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void V0(IntPtr self);

    /// <summary>IUnknown::Release（槽位 2）。</summary>
    public static void Release(IntPtr punk)
    {
        if (punk == IntPtr.Zero)
            return;
        D0 release = Slot<D0>(punk, 2);
        release(punk);
    }

    /// <summary>取 vtable 第 index 个槽位（0 = QueryInterface，1 = AddRef，2 = Release）并转成委托。</summary>
    public static T Slot<T>(IntPtr punk, int index) where T : Delegate
    {
        if (punk == IntPtr.Zero)
            throw new ArgumentNullException(nameof(punk));
        IntPtr vtbl = Marshal.ReadIntPtr(punk);
        IntPtr fn = Marshal.ReadIntPtr(vtbl, index * IntPtr.Size);
        if (fn == IntPtr.Zero)
            throw new InvalidOperationException($"vtable 槽位 {index} 为空");
        return Marshal.GetDelegateForFunctionPointer<T>(fn);
    }
}
