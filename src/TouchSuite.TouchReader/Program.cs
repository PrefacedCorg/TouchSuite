using System.Globalization;

namespace TouchSuite.TouchReader;

/// <summary>
/// TouchSuite.TouchReader —— 用 CreateFile + ReadFile 直接读取触摸屏 HID 输入报文。
/// <para>
/// 用法：
///   TouchSuite.TouchReader              自动选第一块触摸屏并开始读
///   TouchSuite.TouchReader --list       只列出触摸类 HID 集合
///   TouchSuite.TouchReader --all        列出全部可打开的 HID 集合（含厂商自定义集合）
///   TouchSuite.TouchReader 1            按列表序号选设备
///   TouchSuite.TouchReader VID_1234     按路径 / 产品名子串选设备
///   TouchSuite.TouchReader --hex        每帧额外打印原始报文十六进制
///   TouchSuite.TouchReader --verbose    打印枚举过程与打开失败原因
/// </para>
/// </summary>
internal static class Program
{
    private static volatile bool _stop;

    private static int Main(string[] args)
    {
        bool listOnly = HasFlag(args, "--list");
        bool dumpHex = HasFlag(args, "--hex");
        bool allMode = HasFlag(args, "--all");
        HidDevice.Verbose = HasFlag(args, "--verbose");
        string? selector = args.FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal));

        Console.WriteLine("TouchSuite.TouchReader — CreateFile + ReadFile 读取触摸屏");
        Console.WriteLine();

        List<HidDevice> all = HidDevice.EnumerateAll();
        if (all.Count == 0)
        {
            Console.WriteLine("没有任何可打开的 HID 集合。");
            Console.WriteLine("请确认设备已连接；系统键盘等受限设备需要管理员权限。");
            return 2;
        }

        List<HidDevice> devices = allMode ? all : all.Where(d => d.IsTouch).ToList();
        if (devices.Count == 0)
        {
            Console.WriteLine("未发现触摸类 HID 集合（0x0D:0x04 / 0x05 / 0x20 / 0x22 / 0x23）。");
            Console.WriteLine($"当前系统有 {all.Count} 个可读 HID 集合，可加 --all 查看并选择（例如读厂商自定义集合的原始报文）。");
            if (HidDevice.OpenFailures.Count > 0)
                Console.WriteLine($"另有 {HidDevice.OpenFailures.Count} 个 HID 接口打开失败（被独占或权限不足），加 --verbose 可看具体路径与错误码。");
            DisposeAll(all);
            return 2;
        }

        for (int i = 0; i < devices.Count; i++)
        {
            HidDevice d = devices[i];
            string product = d.Product.Length > 0 ? d.Product : "(未提供产品名)";
            string tag = d.IsTouch ? "[触摸]" : "[其他]";
            Console.WriteLine($"  [{i}] {tag} {d.Tlc}  {product}");
            Console.WriteLine($"      {d.Path}");
        }
        if (HidDevice.OpenFailures.Count > 0)
            Console.WriteLine($"  另有 {HidDevice.OpenFailures.Count} 个 HID 接口无法打开（被独占或权限不足），加 --verbose 可看具体路径与错误码。");
        Console.WriteLine();

        if (listOnly)
        {
            DisposeAll(all);
            return 0;
        }

        HidDevice? dev = Pick(devices, selector);
        DisposeAll(all.Where(d => !ReferenceEquals(d, dev)).ToList());

        if (dev is null)
        {
            Console.WriteLine($"没有匹配的设备：{selector}");
            return 2;
        }

        int bytes = dev.Caps.InputReportByteLength;
        if (bytes <= 0)
        {
            Console.WriteLine("设备未声明 InputReportByteLength，无法读取。");
            dev.Dispose();
            return 2;
        }

        TouchLayout layout = TouchDecoder.BuildLayout(dev.Preparsed, dev.Caps);
        Console.WriteLine($"已选中：{dev.Tlc} {(dev.Product.Length > 0 ? dev.Product : "")}");
        Console.WriteLine($"报文长度：{bytes} 字节；触点槽位：{layout.Slots.Count}"
                          + $"；CID：{(layout.Slots.Any(s => s.HasCid) ? "有" : "无")}"
                          + $"；压感：{(layout.Slots.Any(s => s.HasPressure) ? "有" : "无")}"
                          + $"；接触数：{(layout.HasContactCount ? "有" : "无")}");
        Console.WriteLine("按 Ctrl+C 结束。");
        Console.WriteLine();

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            _stop = true;
            dev.CancelPendingRead();
        };

        var buffer = new byte[bytes];
        int reports = 0;

        try
        {
            while (!_stop)
            {
                if (!dev.Read(buffer, out int read, out int error))
                {
                    if (_stop || error == 995)   // ERROR_OPERATION_ABORTED：Ctrl+C 取消
                        break;

                    Console.WriteLine($"[读取失败] Win32={error}"
                                      + (error == 1167 ? "（设备已移除）" : ""));
                    return 1;
                }

                if (read <= 0)
                    continue;

                reports++;
                PrintFrame(TouchDecoder.Decode(layout, dev.Preparsed, buffer, read), read, buffer, dumpHex);
            }
        }
        finally
        {
            dev.Dispose();
        }

        Console.WriteLine();
        Console.WriteLine($"结束：共读取 {reports} 条输入报文。");
        return 0;
    }

    private static HidDevice? Pick(List<HidDevice> devices, string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return devices[0];

        if (int.TryParse(selector, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index)
            && index >= 0 && index < devices.Count)
            return devices[index];

        return devices.FirstOrDefault(d =>
            d.Path.Contains(selector, StringComparison.OrdinalIgnoreCase)
            || d.Product.Contains(selector, StringComparison.OrdinalIgnoreCase));
    }

    private static void PrintFrame(TouchFrame frame, int length, byte[] buffer, bool dumpHex)
    {
        string head = $"{DateTime.Now:HH:mm:ss.fff}  len={length}";
        if (frame.ReportId != 0)
            head += $"  id={frame.ReportId}";
        if (frame.ScanTime is uint scan)
            head += $"  scan={scan}";
        head += $"  count={frame.ContactCount}";
        Console.WriteLine(head);

        foreach (TouchContact c in frame.Contacts)
        {
            string cid = c.ContactId >= 0 ? c.ContactId.ToString(CultureInfo.InvariantCulture) : "-";
            string pressure = c.Pressure is double p ? p.ToString("0.00", CultureInfo.InvariantCulture) : "-";
            string width = c.Width >= 0 ? c.Width.ToString(CultureInfo.InvariantCulture) : "-";
            string height = c.Height >= 0 ? c.Height.ToString(CultureInfo.InvariantCulture) : "-";

            Console.WriteLine($"   L{c.Link}  cid={cid}  x={c.X}  y={c.Y}"
                              + $"  ({c.Nx:0.000},{c.Ny:0.000})"
                              + $"  p={pressure}  w={width}  h={height}");
        }

        if (dumpHex)
            Console.WriteLine("   " + Convert.ToHexString(buffer, 0, length));
    }

    private static bool HasFlag(string[] args, string flag)
        => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static void DisposeAll(List<HidDevice> devices)
    {
        foreach (HidDevice d in devices)
            d.Dispose();
        devices.Clear();
    }
}
