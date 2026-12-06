namespace TouchSuite.RawInput;

/// <summary>
/// 输入层诊断输出。库本身不依赖任何宿主的日志实现：
/// 宿主把 <see cref="Sink"/> 指向自己的日志（例如 TouchSuite.Ink 的 Log.Write），
/// 其他软件也可以接 Console / Debug / 自建文件日志。默认丢弃。
/// </summary>
public static class RawInputDiagnostics
{
    /// <summary>诊断日志落点；null = 不输出。</summary>
    public static Action<string>? Sink { get; set; }

    /// <summary>写一条诊断日志（没有接 <see cref="Sink"/> 时静默丢弃，不影响输入路径）。</summary>
    public static void Write(string message) => Sink?.Invoke(message);
}
