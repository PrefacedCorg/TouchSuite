using System.Runtime.InteropServices;

namespace TouchSuite.TouchReader;

/// <summary>从描述符解析出的触点槽位（LinkCollection）与报文级字段。</summary>
internal sealed class TouchLayout
{
    public sealed class Slot
    {
        public ushort Link;
        public bool HasX, HasY;
        public bool HasTip, HasInRange;
        public bool HasPressure, HasCid, HasWidth, HasHeight;
        public int XMin, XMax, YMin, YMax;
        public int PMin, PMax;
        public int WMax, HMax;
    }

    public readonly List<Slot> Slots = new();

    /// <summary>设备是否使用 Report ID（第一个字节就是 ID），从值帽的 ReportID 字段推断。</summary>
    public bool UsesReportIds;

    public bool HasContactCount;
    public ushort ContactCountLink;

    /// <summary>厂商时间戳 0x0D:0x80（若声明）。</summary>
    public bool HasScanTime;
    public ushort ScanTimeLink;
}

/// <summary>一帧里的一根按下触点（保留原始逻辑量纲 + 归一化值）。</summary>
internal readonly record struct TouchContact(
    int Link, int ContactId, int X, int Y, double Nx, double Ny,
    double? Pressure, int Width, int Height);

/// <summary>一条输入报文解出的快照。</summary>
internal sealed record TouchFrame(
    int ReportId, int ContactCount, uint? ScanTime, IReadOnlyList<TouchContact> Contacts);

/// <summary>
/// 用 HidP_* 解析报告描述符并解码每条输入报文。
/// <para>
/// 关键点与仓库其他项目一致：每个 usage 必须按**自己的 LinkCollection（触点槽位）**取，
/// 绝不能全传 0 —— 多触点设备的 X/Y 声明在 L1..LN，传 0 取不到。
/// 值帽/按钮帽都是 72 字节定长结构，这里按偏移手工解。
/// </para>
/// </summary>
internal static class TouchDecoder
{
    private const int HidPInput = 0;
    private const int HidpStatusSuccess = 0x00110000;
    private const int CapSize = 72;   // sizeof(HIDP_VALUE_CAPS) == sizeof(HIDP_BUTTON_CAPS)

    private const ushort UsagePageDigitizer = 0x0D;
    private const ushort UsagePageGenericDesktop = 0x01;

    private const ushort UsageX = 0x30;
    private const ushort UsageY = 0x31;
    private const ushort UsageTipPressure = 0x30;      // 0x0D:0x30
    private const ushort UsageInRange = 0x32;          // 0x0D:0x32
    private const ushort UsageTipSwitch = 0x42;        // 0x0D:0x42
    private const ushort UsageWidth = 0x48;            // 0x0D:0x48
    private const ushort UsageHeight = 0x49;           // 0x0D:0x49
    private const ushort UsageContactId = 0x51;        // 0x0D:0x51
    private const ushort UsageContactCount = 0x54;     // 0x0D:0x54
    private const ushort UsageScanTime = 0x80;         // 0x0D:0x80

    public static TouchLayout BuildLayout(IntPtr preparsed, HidDevice.HidCaps caps)
    {
        var layout = new TouchLayout();
        var byLink = new Dictionary<ushort, TouchLayout.Slot>();

        TouchLayout.Slot Get(ushort link)
        {
            if (!byLink.TryGetValue(link, out TouchLayout.Slot? slot))
                byLink[link] = slot = new TouchLayout.Slot { Link = link };
            return slot;
        }

        // ---- 值帽：坐标 / 尺寸 / 压感 / CID / 接触数 / 时间戳 ----
        if (caps.NumberInputValueCaps > 0)
        {
            var buf = new byte[CapSize * caps.NumberInputValueCaps];
            ushort len = caps.NumberInputValueCaps;
            if (HidP_GetValueCaps(HidPInput, buf, ref len, preparsed) == HidpStatusSuccess)
            {
                for (int k = 0; k < len; k++)
                {
                    int off = k * CapSize;
                    ushort page = BitConverter.ToUInt16(buf, off + 0);
                    ushort reportId = buf[off + 2];
                    ushort link = BitConverter.ToUInt16(buf, off + 6);
                    ushort usage = BitConverter.ToUInt16(buf, off + 56);
                    int logicalMin = BitConverter.ToInt32(buf, off + 40);
                    int logicalMax = BitConverter.ToInt32(buf, off + 44);

                    if (reportId != 0)
                        layout.UsesReportIds = true;

                    if (page == UsagePageDigitizer && usage == UsageContactCount)
                    {
                        layout.HasContactCount = true;
                        layout.ContactCountLink = link;
                        continue;
                    }

                    if (page == UsagePageDigitizer && usage == UsageScanTime)
                    {
                        layout.HasScanTime = true;
                        layout.ScanTimeLink = link;
                        continue;
                    }

                    if (page == UsagePageGenericDesktop && usage == UsageX)
                    {
                        TouchLayout.Slot s = Get(link);
                        s.HasX = true; s.XMin = logicalMin; s.XMax = logicalMax;
                    }
                    else if (page == UsagePageGenericDesktop && usage == UsageY)
                    {
                        TouchLayout.Slot s = Get(link);
                        s.HasY = true; s.YMin = logicalMin; s.YMax = logicalMax;
                    }
                    else if (page == UsagePageDigitizer && usage == UsageTipPressure)
                    {
                        TouchLayout.Slot s = Get(link);
                        s.HasPressure = true; s.PMin = logicalMin; s.PMax = logicalMax;
                    }
                    else if (page == UsagePageDigitizer && usage == UsageContactId)
                    {
                        Get(link).HasCid = true;
                    }
                    else if (page == UsagePageDigitizer && usage == UsageWidth)
                    {
                        TouchLayout.Slot s = Get(link);
                        s.HasWidth = true; s.WMax = logicalMax;
                    }
                    else if (page == UsagePageDigitizer && usage == UsageHeight)
                    {
                        TouchLayout.Slot s = Get(link);
                        s.HasHeight = true; s.HMax = logicalMax;
                    }
                }
            }
        }

        // ---- 按钮帽：判断某槽位是否真的按下（TipSwitch 优先，其次 InRange）----
        if (caps.NumberInputButtonCaps > 0)
        {
            var buf = new byte[CapSize * caps.NumberInputButtonCaps];
            ushort len = caps.NumberInputButtonCaps;
            if (HidP_GetButtonCaps(HidPInput, buf, ref len, preparsed) == HidpStatusSuccess)
            {
                for (int k = 0; k < len; k++)
                {
                    int off = k * CapSize;
                    ushort page = BitConverter.ToUInt16(buf, off + 0);
                    if (page != UsagePageDigitizer)
                        continue;

                    ushort link = BitConverter.ToUInt16(buf, off + 6);
                    bool isRange = buf[off + 12] != 0;
                    ushort usageMin = BitConverter.ToUInt16(buf, off + 56);
                    ushort usageMax = BitConverter.ToUInt16(buf, off + 58);

                    TouchLayout.Slot slot = Get(link);
                    if (Contains(isRange, usageMin, usageMax, UsageTipSwitch))
                        slot.HasTip = true;
                    if (Contains(isRange, usageMin, usageMax, UsageInRange))
                        slot.HasInRange = true;
                }
            }
        }

        // 只有同时声明了 X/Y 的槽位才是触点；link 0 的单触点描述符也能落到这里。
        layout.Slots.AddRange(byLink.Values
            .Where(s => s.HasX && s.HasY)
            .OrderBy(s => s.Link));

        return layout;
    }

    /// <summary>调试输出：把输入值帽 / 按钮帽按 page:usage@link 拼成一行。</summary>
    public static string DescribeCaps(IntPtr preparsed, HidDevice.HidCaps caps)
    {
        var parts = new List<string>();

        if (caps.NumberInputValueCaps > 0)
        {
            var buf = new byte[CapSize * caps.NumberInputValueCaps];
            ushort len = caps.NumberInputValueCaps;
            if (HidP_GetValueCaps(HidPInput, buf, ref len, preparsed) == HidpStatusSuccess)
            {
                for (int k = 0; k < len; k++)
                {
                    int off = k * CapSize;
                    ushort page = BitConverter.ToUInt16(buf, off);
                    ushort link = BitConverter.ToUInt16(buf, off + 6);
                    ushort usage = BitConverter.ToUInt16(buf, off + 56);
                    int min = BitConverter.ToInt32(buf, off + 40);
                    int max = BitConverter.ToInt32(buf, off + 44);
                    parts.Add($"值{page:X2}:{usage:X2}@L{link}[{min}..{max}]");
                }
            }
        }

        if (caps.NumberInputButtonCaps > 0)
        {
            var buf = new byte[CapSize * caps.NumberInputButtonCaps];
            ushort len = caps.NumberInputButtonCaps;
            if (HidP_GetButtonCaps(HidPInput, buf, ref len, preparsed) == HidpStatusSuccess)
            {
                for (int k = 0; k < len; k++)
                {
                    int off = k * CapSize;
                    ushort page = BitConverter.ToUInt16(buf, off);
                    ushort link = BitConverter.ToUInt16(buf, off + 6);
                    bool isRange = buf[off + 12] != 0;
                    ushort min = BitConverter.ToUInt16(buf, off + 56);
                    ushort max = BitConverter.ToUInt16(buf, off + 58);
                    parts.Add(isRange ? $"钮{page:X2}:{min:X2}-{max:X2}@L{link}" : $"钮{page:X2}:{min:X2}@L{link}");
                }
            }
        }

        return parts.Count == 0 ? "(无输入帽)" : string.Join(" ", parts);
    }

    private static bool Contains(bool isRange, ushort min, ushort max, ushort usage)
        => isRange ? min <= usage && usage <= max : min == usage;

    public static TouchFrame Decode(TouchLayout layout, IntPtr preparsed, byte[] report, int length)
    {
        int reportId = layout.UsesReportIds && length > 0 ? report[0] : 0;

        int contactCount = -1;
        if (layout.HasContactCount && TryGet(UsagePageDigitizer, layout.ContactCountLink, UsageContactCount, out uint cc))
            contactCount = (int)cc;

        uint? scanTime = null;
        if (layout.HasScanTime && TryGet(UsagePageDigitizer, layout.ScanTimeLink, UsageScanTime, out uint st))
            scanTime = st;

        var contacts = new List<TouchContact>();

        foreach (TouchLayout.Slot slot in layout.Slots)
        {
            bool pressed;
            if (slot.HasTip)
                pressed = IsPressed(slot.Link, UsageTipSwitch);
            else if (slot.HasInRange)
                pressed = IsPressed(slot.Link, UsageInRange);
            else
                pressed = true;   // 没有任何按钮可判：有坐标就当按下

            if (!pressed)
                continue;

            if (!TryGet(UsagePageGenericDesktop, slot.Link, UsageX, out uint x))
                continue;
            if (!TryGet(UsagePageGenericDesktop, slot.Link, UsageY, out uint y))
                continue;

            int cid = -1;
            if (slot.HasCid && TryGet(UsagePageDigitizer, slot.Link, UsageContactId, out uint c))
                cid = (int)c;

            double? pressure = null;
            if (slot.HasPressure && TryGet(UsagePageDigitizer, slot.Link, UsageTipPressure, out uint p) && slot.PMax > slot.PMin)
                pressure = Math.Clamp(((long)p - slot.PMin) / (double)(slot.PMax - slot.PMin), 0, 1);

            int width = -1;
            if (slot.HasWidth && TryGet(UsagePageDigitizer, slot.Link, UsageWidth, out uint w))
                width = slot.WMax > 0 ? (int)Math.Min(w, (uint)slot.WMax) : (int)w;

            int height = -1;
            if (slot.HasHeight && TryGet(UsagePageDigitizer, slot.Link, UsageHeight, out uint h))
                height = slot.HMax > 0 ? (int)Math.Min(h, (uint)slot.HMax) : (int)h;

            contacts.Add(new TouchContact(
                slot.Link, cid, (int)x, (int)y,
                Normalize(x, slot.XMin, slot.XMax),
                Normalize(y, slot.YMin, slot.YMax),
                pressure, width, height));
        }

        return new TouchFrame(reportId, contactCount >= 0 ? contactCount : contacts.Count, scanTime, contacts);

        bool TryGet(ushort page, ushort link, ushort usage, out uint value)
            => HidP_GetUsageValue(HidPInput, page, link, usage, out value, preparsed, report, (uint)length) == HidpStatusSuccess;

        bool IsPressed(ushort link, ushort usage)
        {
            var usages = new ushort[64];
            uint n = (uint)usages.Length;
            if (HidP_GetUsages(HidPInput, UsagePageDigitizer, link, usages, ref n, preparsed, report, (uint)length) != HidpStatusSuccess)
                return false;
            for (uint i = 0; i < n; i++)
                if (usages[i] == usage)
                    return true;
            return false;
        }
    }

    private static double Normalize(uint raw, int min, int max)
    {
        if (max <= min)
            return 0;
        double t = ((long)raw - min) / (double)(max - min);
        return t < 0 ? 0 : t > 1 ? 1 : t;
    }

    [DllImport("hid.dll")]
    private static extern int HidP_GetValueCaps(int reportType, byte[] valueCaps, ref ushort valueCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetButtonCaps(int reportType, byte[] buttonCaps, ref ushort buttonCapsLength, IntPtr preparsedData);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection, ushort usage,
        out uint usageValue, IntPtr preparsedData, byte[] report, uint reportLength);

    [DllImport("hid.dll")]
    private static extern int HidP_GetUsages(int reportType, ushort usagePage, ushort linkCollection,
        [Out] ushort[] usageList, ref uint usageLength, IntPtr preparsedData, byte[] report, uint reportLength);
}
