using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace TouchSuite.Ink;

/// <summary>
/// RawInput 触摸诊断日志。默认关闭；`--inputtrace` 或环境变量 `TSINK_INPUT_TRACE=1` 打开。
/// 写到独立的 logs/InputTrace_*.log，不污染正常日志；每行前缀是从启动开始的毫秒数，便于对齐时序。
/// 写盘在独立线程：输入路径只入队，不在 UI 线程上做同步文件 I/O。
/// </summary>
internal static class InputTrace
{
    private static BlockingCollection<string>? _queue;
    private static Thread? _writerThread;
    private static long _startTicks;

    public static bool Enabled { get; private set; }

    // 汇总计数：停止时打到文件末尾，方便先看总量再看细节。
    public static long Messages = 0;
    public static long Frames = 0;
    public static long Contacts = 0;
    public static long Events = 0;

    public static void Start()
    {
        if (Enabled)
            return;

        _startTicks = Stopwatch.GetTimestamp();
        string dir = Path.GetDirectoryName(Log.FilePath) ?? ".";
        string path = Path.Combine(dir, $"InputTrace_{DateTime.Now:yyyyMMdd_HHmmss}.log");

        _queue = new BlockingCollection<string>(new ConcurrentQueue<string>());
        _writerThread = new Thread(() => WriterLoop(path)) { IsBackground = true, Name = "InputTrace-Writer" };
        _writerThread.Start();

        Enabled = true;
        Write($"===== input trace start {DateTime.Now:yyyy-MM-dd HH:mm:ss} =====");
        Log.Write($"[Trace] 输入跟踪已开启：{path}");
    }

    private static void WriterLoop(string path)
    {
        try
        {
            using var writer = new StreamWriter(
                new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read),
                new UTF8Encoding(false));
            writer.AutoFlush = true;   // 在写盘线程上 flush，不阻塞输入
            foreach (string line in _queue!.GetConsumingEnumerable())
                writer.WriteLine(line);
        }
        catch
        {
            // 写盘失败不影响输入
        }
    }

    public static void Write(string message)
    {
        if (!Enabled || _queue is null)
            return;

        long ms = (Stopwatch.GetTimestamp() - _startTicks) * 1000 / Stopwatch.Frequency;
        _queue.TryAdd($"{ms,7} {message}");
    }

    public static void Stop()
    {
        if (!Enabled)
            return;

        Write($"===== summary messages={Messages} frames={Frames} contacts={Contacts} events={Events} =====");
        _queue?.CompleteAdding();
        try { _writerThread?.Join(TimeSpan.FromSeconds(2)); } catch { /* 忽略 */ }
        _writerThread = null;

        _queue?.Dispose();
        _queue = null;
        Enabled = false;
    }
}
