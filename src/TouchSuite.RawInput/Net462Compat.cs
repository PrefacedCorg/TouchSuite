// ---------------------------------------------------------------------------
// net462 兼容层 —— 只在 .NET Framework 目标下生效（与 HidDump / HidTouchBridge 同一套做法）。
//
// net462 缺三样东西，这里补齐：
//   1) 编译 record / init 访问器所需的 IsExternalInit；
//   2) .NET Core 才有的 MathF（ContactTracker 用）；
//   3) Environment.TickCount64（统一走 RawInputClock）。
// ---------------------------------------------------------------------------
#if NETFRAMEWORK
namespace System.Runtime.CompilerServices
{
    /// <summary>编译 record / init 访问器所需（net462 无此类型）。</summary>
    internal static class IsExternalInit { }
}

namespace System
{
    /// <summary>net462 缺失的 <see cref="MathF"/>（只实现本库用到的成员）。</summary>
    internal static class MathF
    {
        public static float Max(float a, float b) => a > b ? a : b;
        public static float Min(float a, float b) => a < b ? a : b;
        public static float Abs(float x) => Math.Abs(x);
        public static float Sqrt(float x) => (float)Math.Sqrt(x);
    }
}
#endif

namespace TouchSuite.RawInput
{
    /// <summary>输入路径用的单调毫秒时钟（net462 没有 Environment.TickCount64）。</summary>
    internal static class RawInputClock
    {
#if NETFRAMEWORK
        private static readonly System.Diagnostics.Stopwatch Sw = System.Diagnostics.Stopwatch.StartNew();
        public static long NowMs => Sw.ElapsedMilliseconds;
#else
        public static long NowMs => Environment.TickCount64;
#endif
    }

    /// <summary>net462 没有 Math.Clamp，统一走这里。</summary>
    internal static class RawInputMath
    {
        public static int Clamp(int v, int lo, int hi) => v < lo ? lo : v > hi ? hi : v;
        public static double Clamp(double v, double lo, double hi) => v < lo ? lo : v > hi ? hi : v;
    }
}
