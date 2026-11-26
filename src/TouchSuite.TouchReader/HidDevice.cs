using System.Runtime.InteropServices;
using System.Text;

namespace TouchSuite.TouchReader;

/// <summary>
/// HID 设备枚举与读取。
/// <para>
/// 与仓库其他项目（RawInput + WM_INPUT）刻意不同：这里走纯文件 I/O 路线 ——
/// SetupAPI 枚举 HID 接口路径 → CreateFile 打开 → ReadFile 阻塞读输入报文。
/// 不注册 RawInput，也不依赖窗口消息，适合单独验证「触摸屏到底往驱动里写了什么」。
/// </para>
/// </summary>
internal sealed class HidDevice : IDisposable
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x1;
    private const uint FILE_SHARE_WRITE = 0x2;
    private const uint OPEN_EXISTING = 3;

    private const uint DIGCF_PRESENT = 0x2;
    private const uint DIGCF_DEVICEINTERFACE = 0x10;

    private static readonly IntPtr InvalidHandle = new(-1);

    /// <summary>HID 设备接口类 GUID（HidD_GetHidGuid 的固定值）。</summary>
    private static readonly Guid HidInterfaceGuid = new("4D1E55B2-F16F-11CF-88CB-001111000030");

    public required string Path { get; init; }
    public required string Product { get; init; }
    public required ushort UsagePage { get; init; }
    public required ushort Usage { get; init; }
    public required HidCaps Caps { get; init; }
    public required IntPtr Handle { get; init; }
    public required IntPtr Preparsed { get; init; }

    /// <summary>触摸屏 / 触摸板 / 笔 / 手指 等数字化器顶层集合。</summary>
    public bool IsTouch => UsagePage == 0x0D && Usage is 0x04 or 0x05 or 0x20 or 0x22 or 0x23;

    public string Tlc => $"0x{UsagePage:X2}:0x{Usage:X2}";

    /// <summary>枚举诊断输出（--verbose 时打开），打印每个接口路径与打开失败原因。</summary>
    public static bool Verbose { get; set; }

    /// <summary>本次枚举中打开失败的接口（被独占 / 权限不足），供上层提示。</summary>
    public static List<(string Path, string Error)> OpenFailures { get; } = new();

    // ================= 枚举 =================

    /// <summary>
    /// 枚举当前系统里全部 HID 集合，并保留已打开的设备句柄（供 ReadFile 使用）。
    /// 触摸类集合排在最前面；打不开的集合（被独占 / 系统键盘）直接跳过。
    /// </summary>
    public static List<HidDevice> EnumerateAll()
    {
        var results = new List<HidDevice>();
        OpenFailures.Clear();
        Guid guid = HidInterfaceGuid;

        IntPtr set = SetupDiGetClassDevs(ref guid, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
        if (set == InvalidHandle || set == IntPtr.Zero)
        {
            if (Verbose)
                Console.Error.WriteLine($"[enum] SetupDiGetClassDevs 失败 Win32={Marshal.GetLastWin32Error()}");
            return results;
        }

        var seen = new HashSet<(string Path, ushort Page, ushort Usage)>();
        try
        {
            for (uint index = 0; ; index++)
            {
                var did = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref guid, index, ref did))
                    break;   // ERROR_NO_MORE_ITEMS

                string path = GetInterfacePath(set, ref did);
                if (path.Length == 0)
                {
                    if (Verbose)
                        Console.Error.WriteLine($"[enum] #{index} 取接口路径失败 Win32={Marshal.GetLastWin32Error()}");
                    continue;
                }

                if (Verbose)
                    Console.Error.WriteLine($"[enum] #{index} {path}");

                HidDevice? dev = TryOpen(path, out string openError);
                if (dev is null)
                {
                    OpenFailures.Add((path, openError));
                    if (Verbose)
                        Console.Error.WriteLine($"[enum]   打开失败：{openError}");
                    continue;
                }

                if (Verbose)
                    Console.Error.WriteLine($"[enum]   {dev.Tlc} touch={dev.IsTouch} 报文长={dev.Caps.InputReportByteLength} "
                                            + $"值帽={dev.Caps.NumberInputValueCaps} 按钮帽={dev.Caps.NumberInputButtonCaps} "
                                            + $"{TouchDecoder.DescribeCaps(dev.Preparsed, dev.Caps)}");

                if (!seen.Add((dev.Path, dev.UsagePage, dev.Usage)))
                {
                    dev.Dispose();
                    continue;
                }

                results.Add(dev);
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }

        // 触摸集合优先，方便默认选中第一块触摸屏。
        return results
            .OrderByDescending(d => d.IsTouch)
            .ThenBy(d => d.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static string GetInterfacePath(IntPtr set, ref SP_DEVICE_INTERFACE_DATA did)
    {
        // 第一次调用只为取所需长度，必然返回 FALSE + ERROR_INSUFFICIENT_BUFFER，不能用返回值判失败。
        SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out uint need, IntPtr.Zero);
        if (need == 0)
            return "";

        IntPtr buf = Marshal.AllocHGlobal((int)need);
        try
        {
            // cbSize = sizeof(SP_DEVICE_INTERFACE_DETAIL_DATA_W)：x86=6，x64=8；路径字符串起点固定为 +4。
            Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
            if (!SetupDiGetDeviceInterfaceDetail(set, ref did, buf, need, out _, IntPtr.Zero))
                return "";
            return Marshal.PtrToStringUni(buf + 4) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    /// <summary>打开一个 HID 接口并取能力；不是触摸集合也要先打开才能读 HIDP_CAPS。</summary>
    private static HidDevice? TryOpen(string path, out string error)
    {
        error = "";
        IntPtr h = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
            IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
        if (!Ok(h))
        {
            error = $"CreateFile Win32={Marshal.GetLastWin32Error()}";
            return null;
        }

        if (!HidD_GetPreparsedData(h, out IntPtr preparsed) || preparsed == IntPtr.Zero)
        {
            error = $"HidD_GetPreparsedData Win32={Marshal.GetLastWin32Error()}";
            CloseHandle(h);
            return null;
        }

        if (!HidP_GetCaps(preparsed, out HidCaps caps))
        {
            error = "HidP_GetCaps 失败";
            HidD_FreePreparsedData(preparsed);
            CloseHandle(h);
            return null;
        }

        return new HidDevice
        {
            Path = path,
            Product = GetProductString(h),
            UsagePage = caps.UsagePage,
            Usage = caps.Usage,
            Caps = caps,
            Handle = h,
            Preparsed = preparsed,
        };
    }

    private static string GetProductString(IntPtr h)
    {
        var sb = new StringBuilder(256);
        return HidD_GetProductString(h, sb, (uint)(sb.Capacity * 2)) ? sb.ToString().Trim('\0') : "";
    }

    private static bool Ok(IntPtr h) => h != IntPtr.Zero && h != InvalidHandle;

    // ================= 读取 =================

    /// <summary>阻塞读一条输入报文；返回 false 时 <paramref name="error"/> 为 Win32 错误码。</summary>
    public bool Read(byte[] buffer, out int read, out int error)
    {
        if (ReadFile(Handle, buffer, buffer.Length, out read, IntPtr.Zero))
        {
            error = 0;
            return true;
        }

        error = Marshal.GetLastWin32Error();
        return false;
    }

    /// <summary>取消挂起的 ReadFile（Ctrl+C 退出时用），读线程会收到 ERROR_OPERATION_ABORTED(995)。</summary>
    public void CancelPendingRead() => CancelIoEx(Handle, IntPtr.Zero);

    public void Dispose()
    {
        if (Ok(Handle))
            CloseHandle(Handle);
        if (Preparsed != IntPtr.Zero)
            HidD_FreePreparsedData(Preparsed);
    }

    // ================= Win32 结构 / P/Invoke =================

    /// <summary>HIDP_CAPS：中间 Reserved[17] 展平成独立字段（与仓库其他项目一致，避开 ByValArray 编组问题）。</summary>
    public struct HidCaps
    {
        public ushort Usage; public ushort UsagePage;
        public ushort InputReportByteLength; public ushort OutputReportByteLength; public ushort FeatureReportByteLength;
        public ushort Res01, Res02, Res03, Res04, Res05, Res06, Res07, Res08;
        public ushort Res09, Res10, Res11, Res12, Res13, Res14, Res15, Res16, Res17;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps; public ushort NumberInputValueCaps; public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps; public ushort NumberOutputValueCaps; public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps; public ushort NumberFeatureValueCaps; public ushort NumberFeatureDataIndices;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
        ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData,
        uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll")]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFile(string name, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadFile(IntPtr handle, [Out] byte[] buffer, int toRead, out int read, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(IntPtr handle, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("hid.dll")]
    private static extern bool HidD_GetPreparsedData(IntPtr handle, out IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern bool HidP_GetCaps(IntPtr preparsedData, out HidCaps caps);

    [DllImport("hid.dll", CharSet = CharSet.Unicode)]
    private static extern bool HidD_GetProductString(IntPtr handle, [Out] StringBuilder buffer, uint bufferLength);
}
