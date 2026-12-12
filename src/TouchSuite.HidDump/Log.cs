using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace TouchSuite.HidDump;

/// <summary>
/// 异步文件日志：调用线程只入队；后台线程批量写盘并在 100ms 内刷新。
/// </summary>
internal static class Log
{
    private const int Capacity = 100_000;
    private static BlockingCollection<string>? _queue;
    private static Thread? _writer;
    private static string _path = "";

    public static string Path => _path;

    public static void Init()
    {
        try
        {
            string dir = System.IO.Path.Combine(AppContext.BaseDirectory, "logs");
            Directory.CreateDirectory(dir);
            _path = System.IO.Path.Combine(dir, $"HidDump_{DateTime.Now:yyyyMMdd_HHmmss}.log");
            _queue = new BlockingCollection<string>(Capacity);
            _writer = new Thread(WriterLoop)
            {
                IsBackground = true,
                Name = "HidDumpLog",
            };
            _writer.Start();
            Line($"==== TouchSuite.HidDump 启动 {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} ====");
            Line($"环境：OS {Environment.OSVersion}，{(Environment.Is64BitProcess ? "x64" : "x86")}，.NET {Environment.Version}");
        }
        catch
        {
            _path = "";
        }
    }

    public static void Line(string text)
    {
        BlockingCollection<string>? queue = _queue;
        if (_path.Length == 0 || queue is null)
            return;

        // 高回报率输入下宁可丢最末尾的调试行，也绝不阻塞输入/UI 线程。
        if (!queue.TryAdd(text))
            Interlocked.Increment(ref _dropped);
    }

    private static long _dropped;

    private static void WriterLoop()
    {
        BlockingCollection<string>? queue = _queue;
        if (queue is null)
            return;

        try
        {
            using var stream = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            var flushClock = System.Diagnostics.Stopwatch.StartNew();
            int pending = 0;

            while (!queue.IsCompleted)
            {
                if (!queue.TryTake(out string? line, 100))
                {
                    writer.Flush();
                    flushClock.Restart();
                    continue;
                }

                writer.WriteLine(line);
                pending++;

                while (pending < 512 && queue.TryTake(out line))
                {
                    writer.WriteLine(line);
                    pending++;
                }

                if (pending >= 512 || flushClock.ElapsedMilliseconds >= 100)
                {
                    writer.Flush();
                    pending = 0;
                    flushClock.Restart();
                }
            }

            while (queue.TryTake(out string? line))
                writer.WriteLine(line);
            if (_dropped > 0)
                writer.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [W] 日志队列满，丢弃 {_dropped} 行");
            writer.Flush();
        }
        catch
        {
            // 日志写失败不影响主流程
        }
    }

    public static void Shutdown()
    {
        BlockingCollection<string>? queue = _queue;
        Thread? writer = _writer;
        if (queue is null || writer is null)
            return;

        try
        {
            queue.CompleteAdding();
            writer.Join(1500);
        }
        catch
        {
            // 关机路径不抛
        }
        finally
        {
            _queue = null;
            _writer = null;
            if (!writer.IsAlive)
            {
                queue.Dispose();
            }
        }
    }

    public static void Info(string text) => Line($"{DateTime.Now:HH:mm:ss.fff} [I] {text}");
    public static void Warn(string text) => Line($"{DateTime.Now:HH:mm:ss.fff} [W] {text}");
    public static void Error(string text, Exception? ex = null) => Line($"{DateTime.Now:HH:mm:ss.fff} [E] {text}{(ex is null ? "" : " :: " + ex)}");
}
