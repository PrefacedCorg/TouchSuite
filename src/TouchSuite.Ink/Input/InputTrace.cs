using System.Diagnostics;
using System.IO;
using System.Text;

namespace TouchSuite.Ink;

/// <summary>
/// RawInput 触摸诊断日志。默认关闭；`--inputtrace` 或环境变量 `TSINK_INPUT_TRACE=1` 打开。
/// 写到独立的 logs/InputTrace_*.log，不污染正常日志；每行前缀是从启动开始的毫秒数，便于对齐时序。
/// </summary>
internal static class InputTrace
{
    private static readonly object Gate = new();

    private static StreamWriter? _writer;
    private static long _startTicks;

    public static bool Enabled { get; private set; }

    // 汇总计数：停止时打到文件末尾，方便先看总量再看细节。
    public static long Messages;
    public static long Frames;
    public static long Contacts;
    public static long Events;

    public static void Start()
    {
        if (Enabled)
            return;

        _startTicks = Stopwatch.GetTimestamp();
        string dir = Path.GetDirectoryName(Log.FilePath) ?? ".";
        string path = Path.Combine(dir, $"InputTrace_{DateTime.Now:yyyyMMdd_HHmmss}.log");

        try
        {
            _writer = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false));
            _writer.AutoFlush = true;
        }
        catch
        {
            _writer = null;
        }

        Enabled = true;
        Write($"===== input trace start {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        Log.Write($"[Trace] 输入跟踪已开启：{path}");
    }

    public static void Write(string message)
    {
        if (!Enabled)
            return;

        long ms = (Stopwatch.GetTimestamp() - _startTicks) * 1000 / Stopwatch.Frequency;
        lock (Gate)
        {
            try { _writer?.WriteLine($"{ms,7} {message}"); }
            catch { /* 写盘失败不影响输入 */ }
        }
    }

    public static void Stop()
    {
        if (!Enabled)
            return;

        Write($"===== summary messages={Messages} frames={Frames} contacts={Contacts} events={Events} =====");
        lock (Gate)
        {
            try { _writer?.Flush(); _writer?.Dispose(); }
            catch { /* 忽略 */ }
            _writer = null;
        }
        Enabled = false;
    }
}
