using System.Diagnostics;

namespace TouchSuite.Ink;

/// <summary>
/// 笔迹位置模型：移植 Chromium ink_stroke_modeler 的核心三步（Inkeys 3 用的就是它）。
///
/// <para>① <b>Wobble 平滑</b>：对原始采样做"按时间加权的滑动平均"，再按平均速度在
/// 「均值位置」与「原始位置」之间插值 —— 低速几乎全用均值（抑制数字板抖动），
/// 快速书写时逼近原始位置（不拖泥带水）。</para>
///
/// <para>② <b>弹簧-质量-阻尼</b>：笔尖不是直接跳到输入点，而是被一根弹簧拉着追输入，
/// 同时受阻尼器减速。这是"顺滑但不飘"的来源：位置二阶连续，速度不会突变。</para>
///
/// <para>③ <b>固定间隔重采样</b>：把每次输入按 min_output_rate 拆成若干小步逐积分，
/// 输出间隔均匀的点。这样渲染与输入采样率解耦，画出来的折线段足够短，看不出棱角。</para>
///
/// <para>参数对齐 Inkeys 3 的 <b>Fps120</b> profile（Draw3.StrokeGeometry.cpp 的
/// GetStrokeTimingProfile）：min_output_rate=360、wobble_timeout=2.5/120。
/// 之前这里是 Fps60 档（240 / 2.5/60），窗口宽了一倍 —— 在 120Hz 面板上白白多出
/// 约一帧的平滑滞后，转弯处还会把圆弧拉成弦（半径内缩）。</para>
///
/// <para>④ <b>运动学估计（预测用）</b>：额外维护一个约 90ms 的<b>原始输入</b>窗口，从中算出
/// 末端速度、角速度 ω 与轨迹线性度。预测段因此可以沿<b>圆弧</b>外推而不是沿切线直着甩出去 ——
/// 这是"转圈时尾巴不乱甩"的关键，详见 <see cref="BuildPrediction"/>。</para>
///
/// 单位：位置 = 屏幕物理像素，时间 = 秒。
/// </summary>
internal sealed class StrokeModeler
{
    private const double SpringMass = 11.0 / 32400.0;   // s²，弹簧质量的倒数（Chromium 默认）
    private const double Drag = 72.0;                   // 1/s，阻尼
    private const double MinOutputRate = 360.0;         // Hz，重采样输出率（Inkeys Fps120 档）
    private const double WobbleTimeout = 2.5 / 120.0;   // s，滑动平均窗口（Inkeys Fps120 档）
    private const double ExpectedSpeed = 500.0;         // px/s，96dpi 下的期望书写速度
    private const double WobbleSpeedFloor = 0.015 * ExpectedSpeed;     // 7.5 px/s：以下全用均值
    private const double WobbleSpeedCeiling = 0.08 * ExpectedSpeed;    // 40 px/s：以上不用平滑
    private const int MaxStepsPerInput = 700;           // 单次输入最多拆多少步（防挂起后爆量）

    /// <summary>
    /// 输入间隔低于它（约 550Hz 以上）就不再走弹簧：这么密的采样本身已经足够平滑，
    /// 再让弹簧去"追"只会白白增加几十毫秒的滞后（高回报率鼠标绕圈时会明显不跟手）。
    /// </summary>
    private const double DirectTrackInterval = 0.0018;

    // ---- 预测参数 ----
    private const double MotionWindowSeconds = 0.09;    // 运动学窗口：足够算角速度，又不至于跟丢转弯
    private const int MotionWindowMax = 40;
    private const double PredictMinSpeed = 25.0;        // px/s，低于它不预测（手停住/抖动）
    private const double PredictMaxSpeed = 125.0;       // px/s，达到它就满置信度
    private const double PredictMaxArc = 40.0;          // px，预测段弧长上限
    private const double PredictMinLead = 0.012;        // s，预测提前量下限
    private const double PredictMaxLead = 0.033;        // s，预测提前量上限
    private const double PredictStepDt = 1.0 / 600.0;   // s，弧线积分步长
    private const double EmitSpacing = 2.5;             // px，预测折线点间距
    private const double MaxTurnRate = 18.0;            // rad/s，角速度钳位（≈2.9 圈/秒）
    private const double PredictSmoothTau = 0.032;      // s，运动学量的 EMA 时间常数
    private const double OmegaDeadZone = 1.2;           // rad/s，直线死区（≈69°/s），以下当成不转弯

    private sealed class WobbleSample
    {
        public double X, Y, T;      // 原始位置与时间
        public double Wx, Wy;       // 位置 × 停留时长（加权和用）
        public double Dur;          // 距上一个采样的时长
        public double Dist;         // 距上一个采样的距离
    }

    /// <summary>运动学窗口里的一个原始采样（只用于估速度/角速度，不参与画图）。</summary>
    private readonly record struct MotionSample(double X, double Y, double T);

    private readonly List<WobbleSample> _window = new();
    private readonly Queue<MotionSample> _motion = new();
    private double _sumWx, _sumWy, _sumDur, _sumDist;

    private double _tipX, _tipY;          // 模型笔尖（弹簧端点）
    private double _velX, _velY;          // 笔尖速度 px/s（弹簧状态，不是输入速度）
    private double _time;                 // 模型当前时间（s）
    private double _anchorX, _anchorY;    // 上一次输入（wobble 平滑后）的位置
    private double _lastInputT;           // 上一次输入的时间
    private double _inputInterval = 1.0 / 120.0;   // 采样间隔的指数平均（预测提前量按它自适应）
    private double _lastMotionT;                   // 运动学窗口里最后一个采样的时间
    private float _lastWidth;

    // ---- 笔宽估计（速度 → 宽度，按模型输出点推进；与 Inkeys StrokeWidthEstimator 同参数）----
    // 单独一个状态，是因为它必须跟着"输出点"而不是"原始点"走：
    // 位置经过 wobble+弹簧平滑后已经滞后，宽度若直接吃原始速度就会和位置错相位，
    // 快速转折时表现为"位置拐过去了、宽度还在按上一段的速度变化"。

    /// <summary>慢写（速度 0）时的笔径比例。</summary>
    private const double WidthSlowScale = 1.4;
    /// <summary>达到参考速度时的笔径比例。</summary>
    private const double WidthFastScale = 0.8;
    /// <summary>参考速度（px/s）；Inkeys 用 500 × DPI 缩放，这里按物理像素直接用 500。</summary>
    private const double WidthExpectedSpeed = 500.0;
    /// <summary>宽度跟随时间常数（s）。</summary>
    private const double WidthFollowSeconds = 0.060;
    /// <summary>半径每毫秒允许变化基准直径的比例（时间限速）。</summary>
    private const double WidthMaxChangePerBasePerSecond = 3.0;
    /// <summary>半径每像素允许变化量（空间限速）——保证相邻输出点仍能形成公切线。</summary>
    private const double WidthMaxRadiusChangePerPixel = 0.35;

    private double _estDiameter;
    private bool _estInitialized;
    /// <summary>最近一个输出点位置，用来算空间限速。</summary>
    private double _estLastX, _estLastY;
    private readonly float[] _widthWindow = new float[5];   // 最近 5 个原始笔宽（中值滤波用，固定数组避免每次采样都分配）
    private int _widthCount;
    private double _rawX, _rawY;                     // 最后一个**原始**采样位置（抬笔收尾要追到它）
    private double _lastPredictDir;                  // 上一次预测方向（抑制方向反转时的"甩"）

    // ---- 平滑后的预测运动学（EMA 状态）----
    private double _pSpeed, _pDirSin, _pDirCos, _pOmega, _pLag, _pConf;
    private double _pLastT;
    private bool _pInit, _pLagInit, _pConfInit;

    /// <summary>模型笔尖位置（屏幕物理像素）。</summary>
    public float X => (float)_tipX;
    public float Y => (float)_tipY;

    /// <summary>弹簧速度（px/s）。预测<b>不再</b>用它：欠阻尼弹簧在拐弯处会摆，拿它外推正好会甩。</summary>
    public float VelX => (float)_velX;
    public float VelY => (float)_velY;
    public float Speed => (float)Math.Sqrt(_velX * _velX + _velY * _velY);

    /// <summary>是否已经有可用的速度估计（采样太少时预测没有意义）。</summary>
    public bool HasVelocity { get; private set; }

    public void Reset(InkSample s)
    {
        _window.Clear();
        _sumWx = _sumWy = _sumDur = _sumDist = 0;

        _tipX = s.X;
        _tipY = s.Y;
        _velX = _velY = 0;
        _time = TicksToSeconds(s.Ticks);
        _anchorX = s.X;
        _anchorY = s.Y;
        _rawX = s.X;
        _rawY = s.Y;
        _lastInputT = _time;
        _lastWidth = s.Width;
        _estDiameter = s.Width;
        _estInitialized = true;
        // 起笔用"最粗"那一档起，随后按速度收敛：从细直接变粗会比从粗变细更刺眼。
        _estLastX = s.X;
        _estLastY = s.Y;
        HasVelocity = false;

        _widthCount = 1;
        _widthWindow[0] = s.Width;

        _window.Add(new WobbleSample { X = s.X, Y = s.Y, T = _time });

        _motion.Clear();
        _motion.Enqueue(new MotionSample(s.X, s.Y, _time));
        _lastPredictDir = double.NaN;
        _pInit = false;
        _pLagInit = false;
        _pConfInit = false;
    }

    /// <summary>
    /// 吃一个原始采样，把这段位移按固定输出率拆成若干步积分，追加到 <paramref name="output"/>。
    /// 返回新追加的点数。
    /// </summary>
    public int Update(InkSample s, List<InkSample> output)
    {
        double t = TicksToSeconds(s.Ticks);
        double dt = t - _lastInputT;
        if (dt <= 0)
            return 0;                       // 时间戳相同/倒流：不建模，由调用方补原始点
        if (dt > 0.5)
        {
            // 中间断过（设备挂起/丢包）：直接用原始点重启模型，避免一次性补上千步
            Reset(s);
            return 0;
        }

        // 采样间隔指数平均：预测提前量要跟着面板/设备的实际出点率走
        _inputInterval += (Math.Clamp(dt, 1.0 / 1000.0, 0.05) - _inputInterval) * 0.2;

        (double ax, double ay) = Wobble(s.X, s.Y, t);
        PushMotion(s.X, s.Y, t);

        int steps = (int)Math.Ceiling(dt * MinOutputRate);
        steps = Math.Clamp(steps, 1, MaxStepsPerInput);

        double stepDt = dt / steps;
        double fromX = _anchorX, fromY = _anchorY;
        float fromW = _lastWidth;
        // 笔宽做中值滤波：有些面板/驱动的压感（或接触面积换算出的压力）逐点跳变，
        // 直接跟会画成"一会细一会粗"。中值只去尖峰、不改变真正缓慢升降的压感。
        float toW = MedianWidth(s.Width);

        // 输入速度用"原始采样"算（不是弹簧速度）：弹簧在起步/回摆时速度会过冲，
        // 拿它调宽度会把起笔那一段画成一个鼓包。
        double rawDx = s.X - _rawX, rawDy = s.Y - _rawY;
        float inputSpeed = (float)(Math.Sqrt(rawDx * rawDx + rawDy * rawDy) / dt);
        int added = 0;
        // ⚠ 这里原来在输入间隔 < 1.8ms（约 550Hz 以上）时把弹簧/阻尼<i>整套跳过</i>，
        // 笔尖直接跟最新输入 —— 于是 1000Hz 鼠标反而是**完全没有平滑**的那一档，
        // 正好与实测相反（1000Hz 手感最差、500Hz 正常）。
        //
        // 正确做法：高采样率下不是"跳过平滑"，而是"少一点相位滞后"。
        // 采样越密，弹簧可以跟得越紧（拖后只体现在绕圈上），
        // 所以按输入间隔把弹簧质量连续调小，而不是开关式地关掉。
        bool highRate = _inputInterval < DirectTrackInterval;
        // 1.0 = 原始质量；0.35 = 跟得最紧。仍然经过弹簧积分，抖动依旧被吸收。
        double springScale = highRate ? 0.35 : 1.0;

        for (int i = 1; i <= steps; i++)
        {
            double u = (double)i / steps;
            double anchorX = fromX + (ax - fromX) * u;   // 输入点之间线性插值当"锚点"
            double anchorY = fromY + (ay - fromY) * u;

            {
                // 弹簧 + 阻尼积分（半隐式欧拉，与 Chromium 一致）。
                // 高采样率只把质量调小（跟得更紧），平滑本身不缺席。
                double accX = (anchorX - _tipX) / (SpringMass * springScale) - Drag * _velX;
                double accY = (anchorY - _tipY) / (SpringMass * springScale) - Drag * _velY;
                _velX += accX * stepDt;
                _velY += accY * stepDt;
                _tipX += _velX * stepDt;
                _tipY += _velY * stepDt;
            }
            _time += stepDt;

            // 压力/接触尺寸提供的基准宽度按 u 线性过渡（这一层是"手施加的压力"），
            // 再乘速度系数（这一层是"笔快速划过自然变细"）。
            float baseW = (float)(fromW + (toW - fromW) * u);
            float w = baseW * EstimateWidthScale(baseW, inputSpeed, stepDt, _tipX, _tipY);
            output.Add(new InkSample((float)_tipX, (float)_tipY, w, s.R, s.G, s.B, s.A, s.Ticks));
            added++;
        }

        _anchorX = ax;
        _anchorY = ay;
        _lastInputT = t;
        _lastWidth = toW;
        _rawX = s.X;
        _rawY = s.Y;

        // 速度稳定到"真的在动"之后才允许预测（Chromium 的 confidence 里也是按速度门限来的）
        HasVelocity = _motion.Count >= 3 && (_lastMotionT - _motion.Peek().T) >= 0.012;
        if (!HasVelocity)
            _lastPredictDir = double.NaN;

        return added;
    }

    // ================= 墨迹预测（曲率感知外推） =================

    /// <summary>
    /// 生成预测段，从<b>模型笔尖</b>沿<b>运动学拟合出来的弧线</b>外推，追加到 <paramref name="output"/>。
    /// 返回点数（&lt;2 表示这一帧不该画预测）。
    ///
    /// <para><b>为什么必须是弧线</b>：直线外推在转圈时等于沿切线飞出去，偏离真实轨迹的距离是
    /// v²t²/(2R) —— 半径 30px、速度 1000px/s 时 22ms 就差 8px，写得再快一点就是几十像素的"乱甩"。
    /// 改成把速度矢量随角速度 ω 旋转（等于圆弧积分），转圈时预测点就贴着自己即将走过的轨迹。</para>
    ///
    /// <para><b>为什么不能只用弹簧速度</b>：SpringMass=11/32400、Drag=72 对应 ζ≈0.66，是欠阻尼。
    /// 拐弯时弹簧速度会先冲过头再回来，方向本身在摆；拿它外推等于把摆动放大到笔尖前面。
    /// 所以速度/方向全部来自<b>原始输入</b>窗口（arc/t、总转角/t），弹簧只负责画已确认的笔迹。</para>
    ///
    /// <para><b>三道置信度闸门</b>（任一为 0 就不画，避免"墨甩在手指前面"）：
    /// ① 速度：低于 25px/s（手停住）不预测；
    /// ② 角速度：转得越快，弧外推的方向误差越大 → 超过 ≈1 圈/秒开始衰减，≈3 圈/秒归零；
    /// ③ 方向反转：本次方向与上一次预测方向夹角 &gt; 100° → 置信度乘 0.35（急停回勾时先收，等方向稳定）。</para>
    /// </summary>
    /// <param name="ageSeconds">距最后一次输入已经过去的时间。它直接吃预测提前量：
    /// 手指停住后预测段会一帧帧<b>缩回去</b>，而不是原地挂 70ms 再突然消失。</param>
    public int BuildPrediction(InkSample style, double ageSeconds, List<InkSample> output)
    {
        output.Clear();
        if (!HasVelocity)
            return 0;
        if (!TryGetSmoothedMotion(out double speed, out double omega, out double dirRad))
            return 0;
        if (speed < PredictMinSpeed)
            return 0;

        // ① 速度置信度
        double speedConf = Clamp01((speed - PredictMinSpeed) / (PredictMaxSpeed - PredictMinSpeed));

        // ② 角速度：先过死区，再算置信度。
        // 直线上的 ω 是纯噪声（拟合残差 + 采样抖动），必须<b>硬归零</b>：
        // 否则预测段会随机向上/向下弯，表现就是"直线时上下跳"。
        double omegaMag = Math.Abs(omega);
        if (omegaMag < OmegaDeadZone)
        {
            omega = 0;
        }
        else
        {
            // 死区外做一次软过渡，避免刚出死区时突然跳成弧线
            double ramp = SmoothStep01((omegaMag - OmegaDeadZone) / OmegaDeadZone);
            omega = Math.Sign(omega) * (omegaMag - OmegaDeadZone) * ramp;
        }

        omega = Math.Clamp(omega, -MaxTurnRate, MaxTurnRate);
        double turnConf = 1.0 - SmoothStep01((Math.Abs(omega) - 6.0) / 14.0);

        // ③ 方向反转惩罚：急停/回勾意味着输入方向正在翻，这时候任何外推都是猜的
        double reverseConf = 1.0;
        if (!double.IsNaN(_lastPredictDir))
        {
            double diff = Math.Abs(NormalizeAngle(dirRad - _lastPredictDir));
            if (diff > 100.0 * Math.PI / 180.0)
                reverseConf = 0.35;
            else if (diff > 55.0 * Math.PI / 180.0)
                reverseConf = 0.75;
        }
        _lastPredictDir = dirRad;

        double conf = speedConf * turnConf * reverseConf;
        if (conf <= 0.02)
            return 0;

        // 置信度本身也过一道 EMA：它直接决定预测长度，抖动 10% 就是尖端前后跳几个像素。
        _pConf = _pConfInit ? _pConf + (conf - _pConf) * 0.3 : conf;
        _pConfInit = true;
        conf = _pConf;

        // 提前量：跟着实际出点间隔走（120Hz≈8.3ms→18ms；60Hz≈16.7ms→33ms），再乘置信度。
        //
        // age 里要留一个「一个采样周期」的容差：渲染节拍(8ms)和采样节拍(8.3ms)不同步，
        // 必然有帧"这一帧还没来新样本"。如果 age 直接线性扣减，预测长度就会在
        // 满长/短一截之间来回抖 —— 尖端看起来就是在前后跳。只有真的超时（手停了）
        // 才开始缩，一帧的相位差不算。
        double stale = Math.Max(0.0, ageSeconds - _inputInterval * 1.2);
        double nominalLead = Math.Clamp(_inputInterval * 2.2, PredictMinLead, PredictMaxLead);
        double remain = nominalLead - stale;
        if (remain <= 0.002)
            return 0;
        double freshness = remain / nominalLead;
        double lead = remain * conf;

        // 预测的不是"下一帧"，而是"从笔尖补到手指现在的位置"：笔尖本身还落后 raw 点一段距离，
        // 这段距离必须补上，否则预测再准也还是慢半拍。停手时 freshness 下降，补偿同步收掉。
        // lag 也要平滑：它随笔尖追赶在变，直接用会让预测长度跟着一起跳。
        double lagX = _rawX - _tipX, lagY = _rawY - _tipY;
        double lagNow = Math.Sqrt(lagX * lagX + lagY * lagY);
        _pLag = _pLagInit ? _pLag + (lagNow - _pLag) * 0.25 : lagNow;
        _pLagInit = true;
        double lagBudget = Math.Min(_pLag, PredictMaxArc * 0.5) * freshness;
        double target = speed * lead + lagBudget;
        if (target < 1.0)
            return 0;
        target = Math.Min(target, PredictMaxArc);

        // 弧线积分：速度矢量按 ω 旋转（= 沿圆弧走），大小恒定（短时内足够准）
        double px = _tipX, py = _tipY;
        double travelled = 0.0, ang = 0.0;
        double nextEmit = EmitSpacing;
        double w0 = MathF.Max(0.6f, style.Width);
        float r = style.R, g = style.G, b = style.B, a = style.A;
        long ticks = style.Ticks;
        int guard = 0;

        while (travelled < target && guard++ < 500)
        {
            ang += omega * PredictStepDt;
            double dir = dirRad + ang;
            px += Math.Cos(dir) * speed * PredictStepDt;
            py += Math.Sin(dir) * speed * PredictStepDt;
            travelled += speed * PredictStepDt;

            if (travelled + 1e-6 >= nextEmit)
            {
                double u = Clamp01(travelled / target);
                // 末端收到 0.3 倍而不是 0.12：太尖的"针尖"会把零点几度的方向误差放大成人眼可见的摆动。
                double taper = 1.0 - 0.70 * SmoothStep01(u);
                float w = (float)Math.Max(0.5, w0 * taper);
                output.Add(new InkSample((float)px, (float)py, w, (byte)r, (byte)g, (byte)b, (byte)a, ticks));
                nextEmit += EmitSpacing;
            }
        }

        if (output.Count == 0)
        {
            // 太短也要给一段，否则低速时预测永远显不出来
            double dir = dirRad + ang;
            output.Add(new InkSample((float)px, (float)py, (float)Math.Max(0.5, w0 * 0.8),
                (byte)r, (byte)g, (byte)b, (byte)a, ticks));
        }
        return output.Count;
    }

    /// <summary>
    /// 取出<b>平滑后</b>的运动学量（速度、角速度、方向）。
    ///
    /// <para>拟合用<b>加权二次最小二乘</b>：权重按时间指数衰减（新点权重大），u=(t-t_end)/span ∈ [-1,0]。
    /// 一次项就是当前速度，二次项就是加速度 —— 直线上二次项天然趋近 0（零均值噪声被最小二乘平均掉），
    /// 圆弧上它正好是向心加速度，所以"直线 / 转弯"不需要另外判断，也不会像逐点差分那样被 0.5px 抖动带飞。</para>
    ///
    /// <para>拟合结果再过一道时间常数 32ms 的 EMA（方向用 sin/cos 双分量，避开 ±π 环绕）。
    /// 这一步是"直线不上下跳"的关键：单帧拟合残差仍有残余，直接画成预测段就是肉眼可见的抖动。</para>
    /// </summary>
    private bool TryGetSmoothedMotion(out double speed, out double omega, out double dirRad)
    {
        speed = omega = dirRad = 0;
        if (!FitMotion(out double rawSpeed, out double rawDir, out double rawOmega, out double tEnd))
            return false;

        if (!_pInit)
        {
            _pSpeed = rawSpeed;
            _pDirSin = Math.Sin(rawDir);
            _pDirCos = Math.Cos(rawDir);
            _pOmega = rawOmega;
            _pInit = true;
            _pLastT = tEnd;
        }
        else
        {
            double dt = tEnd - _pLastT;
            if (dt > 0.0005)
            {
                double k = 1.0 - Math.Exp(-dt / PredictSmoothTau);
                _pSpeed += (rawSpeed - _pSpeed) * k;
                _pDirSin += (Math.Sin(rawDir) - _pDirSin) * k;
                _pDirCos += (Math.Cos(rawDir) - _pDirCos) * k;
                _pOmega += (rawOmega - _pOmega) * k;
                _pLastT = tEnd;
            }
        }

        speed = _pSpeed;
        dirRad = Math.Atan2(_pDirSin, _pDirCos);
        omega = _pOmega;
        return speed > 0.001;
    }

    /// <summary>
    /// 加权最小二乘拟合最近的运动学：位置对时间拟合成 c0 + c1·u + c2·u²。
    /// 点数不足 5 时只做线性拟合（二次项由 3 个点拟合纯属过拟合，会把噪声放大成 ω）。
    /// </summary>
    private bool FitMotion(out double speed, out double dirRad, out double omega, out double tEnd)
    {
        speed = dirRad = omega = tEnd = 0;
        if (_motion.Count < 3)
            return false;

        MotionSample[] a = _motion.ToArray();
        tEnd = a[^1].T;
        if (tEnd - a[0].T < 0.015)
            return false;

        double span = Math.Clamp(tEnd - a[0].T, 0.04, 0.10);
        double s0 = 0, s1 = 0, s2 = 0, s3 = 0, s4 = 0;
        double tx0 = 0, tx1 = 0, tx2 = 0, ty0 = 0, ty1 = 0, ty2 = 0;
        int n = 0;

        for (int i = a.Length - 1; i >= 0; i--)
        {
            double u = (a[i].T - tEnd) / span;
            if (u < -1.2)
                break;                     // 只吃最近 1.2 个 span（≈ 48~120ms）
            double w = Math.Exp(u * 1.6);  // u=-1 → 0.20，u=0 → 1.0
            double u2 = u * u;
            s0 += w;
            s1 += w * u;
            s2 += w * u2;
            s3 += w * u2 * u;
            s4 += w * u2 * u2;
            tx0 += w * a[i].X;
            tx1 += w * u * a[i].X;
            tx2 += w * u2 * a[i].X;
            ty0 += w * a[i].Y;
            ty1 += w * u * a[i].Y;
            ty2 += w * u2 * a[i].Y;
            n++;
        }

        if (n < 3)
            return false;

        bool quadratic = n >= 5;
        double vx, ax2, vy, ay2;
        if (quadratic)
        {
            if (!Solve3(s0, s1, s2, s1, s2, s3, s2, s3, s4, tx0, tx1, tx2, out _, out vx, out ax2))
                return false;
            if (!Solve3(s0, s1, s2, s1, s2, s3, s2, s3, s4, ty0, ty1, ty2, out _, out vy, out ay2))
                return false;
        }
        else
        {
            if (!Solve2(s0, s1, s1, s2, tx0, tx1, out _, out vx))
                return false;
            if (!Solve2(s0, s1, s1, s2, ty0, ty1, out _, out vy))
                return false;
            ax2 = ay2 = 0;
        }

        // u = (t - tEnd)/span ⇒ 一阶导 = c1/span，二阶导 = 2·c2/span²
        vx /= span;
        vy /= span;
        double ax = 2 * ax2 / (span * span);
        double ay = 2 * ay2 / (span * span);

        speed = Math.Sqrt(vx * vx + vy * vy);
        if (speed < 0.001)
            return false;
        dirRad = Math.Atan2(vy, vx);

        // 角速度 = 法向加速度 / 速度（κ·v）。切向分量只管快慢，不影响方向，丢掉。
        double nx = -vy / speed, ny = vx / speed;
        omega = (ax * nx + ay * ny) / speed;
        return true;
    }

    private static bool Solve2(double a11, double a12, double a21, double a22,
        double b1, double b2, out double x1, out double x2)
    {
        double det = a11 * a22 - a12 * a21;
        if (Math.Abs(det) < 1e-12)
        {
            x1 = x2 = 0;
            return false;
        }
        x1 = (b1 * a22 - a12 * b2) / det;
        x2 = (a11 * b2 - b1 * a21) / det;
        return true;
    }

    private static bool Solve3(double a11, double a12, double a13,
        double a21, double a22, double a23,
        double a31, double a32, double a33,
        double b1, double b2, double b3,
        out double x1, out double x2, out double x3)
    {
        double c11 = a22 * a33 - a23 * a32;
        double c12 = a21 * a33 - a23 * a31;
        double c13 = a21 * a32 - a22 * a31;
        double det = a11 * c11 - a12 * c12 + a13 * c13;
        if (Math.Abs(det) < 1e-18)
        {
            x1 = x2 = x3 = 0;
            return false;
        }
        x1 = (b1 * c11 - a12 * (b2 * a33 - a23 * b3) + a13 * (b2 * a32 - a22 * b3)) / det;
        x2 = (a11 * (b2 * a33 - a23 * b3) - b1 * c12 + a13 * (a21 * b3 - b2 * a31)) / det;
        x3 = (a11 * (a22 * b3 - b2 * a32) - a12 * (a21 * b3 - b2 * a31) + b1 * c13) / det;
        return true;
    }

    /// <summary>把原始采样塞进运动学窗口（只保留最近 90ms / 40 点）。</summary>
    private void PushMotion(double x, double y, double t)
    {
        _lastMotionT = t;
        _motion.Enqueue(new MotionSample(x, y, t));
        while (_motion.Count > 2 &&
               (_motion.Count > MotionWindowMax || _motion.Peek().T < t - MotionWindowSeconds))
            _motion.Dequeue();
    }

    /// <summary>
    /// wobble 平滑：返回"按速度混合后的输入位置"。
    /// 均值按每段停留时长加权（而不是简单算术平均），所以手停住时不会漂。
    /// </summary>
    private (double X, double Y) Wobble(float x, float y, double t)
    {
        if (_window.Count == 0)
            return (x, y);

        WobbleSample last = _window[^1];
        double dur = t - last.T;
        double dist = Math.Sqrt((x - last.X) * (x - last.X) + (y - last.Y) * (y - last.Y));
        var sample = new WobbleSample
        {
            X = x,
            Y = y,
            T = t,
            Wx = x * dur,
            Wy = y * dur,
            Dur = dur,
            Dist = dist,
        };
        _window.Add(sample);
        _sumWx += sample.Wx;
        _sumWy += sample.Wy;
        _sumDur += dur;
        _sumDist += dist;

        while (_window.Count > 2 && _window[0].T < t - WobbleTimeout)
        {
            WobbleSample old = _window[0];
            _sumWx -= old.Wx;
            _sumWy -= old.Wy;
            _sumDur -= old.Dur;
            _sumDist -= old.Dist;
            _window.RemoveAt(0);
        }

        if (_sumDur <= 0)
            return (x, y);

        double avgX = _sumWx / _sumDur;
        double avgY = _sumWy / _sumDur;
        double avgSpeed = _sumDist / _sumDur;

        // 速度越低越信均值（更平滑），越快越贴原始位置（不拖）
        double k = (avgSpeed - WobbleSpeedFloor) / (WobbleSpeedCeiling - WobbleSpeedFloor);
        k = Math.Clamp(k, 0, 1);
        return (avgX + (x - avgX) * k, avgY + (y - avgY) * k);
    }

    /// <summary>
    /// 抬笔收尾：锚点固定在最后一次原始输入，继续用同一套弹簧积分把笔尖追过去，
    /// 但只接受"离终点越来越近"的点 —— 弹簧一旦开始回头（过冲）立即停。
    ///
    /// <para><b>为什么不直接连直线</b>：平滑笔尖在弯道内侧滞后，直线补到真实末点会在最尾部
    /// 折出一个横向小勾（收锋把笔尖收细之后尤其明显）。继续积分弹簧保留了末端切线，
    /// 补出来的尾段与前面笔迹同向连续；单调收敛门又挡住了欠阻尼弹簧的来回摆。</para>
    ///
    /// <para><b>只积分、不补点</b>：真实抬手坐标只用来当积分目标，那个点本身永远不进几何。
    /// 这样既不会在多画出的尾巴里出现"从平滑末点拉向真实抬手位置"的直线，
    /// 也不会把笔画停在一帧之前的位置上。</para>
    /// </summary>
    public int Finish(InkSample last, List<InkSample> output)
    {
        // 目标取最后一次原始采样：wobble 均值滞后半个窗口（500px/s 时可达 20px）、
        // 弹簧再滞后十几像素，不往真实末点追的话笔画会短一截。
        // 注意这是**积分目标**，末点本身不会被 append 到输出里（见函数末尾的说明）。
        double targetX = _rawX, targetY = _rawY;
        double dx = targetX - _tipX, dy = targetY - _tipY;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 0.5)
            return 0;

        float w = MathF.Max(0.5f, _lastWidth);
        double x = _tipX, y = _tipY, vx = _velX, vy = _velY;
        double prevDist = dist;
        double stepDt = 1.0 / MinOutputRate;
        int added = 0;
        const int maxSteps = 24;   // ≈67ms @360Hz：够追上常见滞后，又不会无限收敛

        for (int i = 0; i < maxSteps; i++)
        {
            double accX = (targetX - x) / SpringMass - Drag * vx;
            double accY = (targetY - y) / SpringMass - Drag * vy;
            vx += accX * stepDt;
            vy += accY * stepDt;
            double nx = x + vx * stepDt;
            double ny = y + vy * stepDt;

            double d = Math.Sqrt((targetX - nx) * (targetX - nx) + (targetY - ny) * (targetY - ny));
            if (!(d < prevDist - 0.01))
                break;   // 开始过冲/回头：到此为止，不把回勾画出来

            output.Add(new InkSample((float)nx, (float)ny, w, last.R, last.G, last.B, last.A, last.Ticks));
            x = nx;
            y = ny;
            prevDist = d;
            added++;

            if (d < 0.05)
                break;
        }

        // 注意：这里**不再**强行补"最后一个原始采样点"。
        //
        // 原始末点是设备报的抬手位置，而屏幕上看到的笔尖是平滑之后的落点，
        // 两者本来就有几像素差。以前为了"笔画不要短一截"把那个原始点补回去，
        // 结果就是从平滑末点拉出一小段直到真实抬手位置的直线 ——
        // 看起来就像墨迹尾巴多了一条几像素的连线。
        //
        // 现在墨迹止于平滑末点（也就是屏幕上最后画到的位置），
        // 抬手的真实坐标不再参与几何。代价是笔画末端最多短一个平滑滞后量
        // （通常几像素），换来的是"看到的最后一笔就是最终形态"。

        _tipX = x;
        _tipY = y;
        _velX = _velY = 0;
        return added;
    }

    /// <summary>
    /// 速度 → 宽度系数。慢写 1.4×、达到参考速度 0.8×，中间 smoothstep；
    /// 一阶低通跟随（时间常数 60ms），再做时间/空间双重限速，
    /// 保证相邻输出点的半径差不会让胶囊失去公切线（这是折线变宽时"边缘起棱"的根因）。
    /// </summary>
    private float EstimateWidthScale(float baseDiameter, float inputSpeed, double stepDt,
        double x, double y)
    {
        if (!InkSettings.SimulatedWidth)
            return 1f;

        double speedRatio = Math.Clamp(inputSpeed / WidthExpectedSpeed, 0.0, 1.0);
        double target = WidthSlowScale + (WidthFastScale - WidthSlowScale) * SmoothStep01(speedRatio);
        double targetDiameter = Math.Max(0.5, baseDiameter * target);

        if (!_estInitialized)
        {
            _estDiameter = targetDiameter;
            _estInitialized = true;
            _estLastX = x;
            _estLastY = y;
            return (float)(targetDiameter / Math.Max(0.5, baseDiameter));
        }

        double alpha = Math.Clamp(1.0 - Math.Exp(-stepDt / WidthFollowSeconds), 0.02, 0.35);
        double desired = _estDiameter + (targetDiameter - _estDiameter) * alpha;

        double deltaX = x - _estLastX, deltaY = y - _estLastY;
        double pointDistance = Math.Sqrt(deltaX * deltaX + deltaY * deltaY);

        double maxRadiusDeltaByTime = 0.5 * baseDiameter * WidthMaxChangePerBasePerSecond * stepDt;
        double maxRadiusDeltaByDistance = WidthMaxRadiusChangePerPixel * pointDistance;
        double maxRadiusDelta = Math.Min(maxRadiusDeltaByTime, maxRadiusDeltaByDistance);

        double previousRadius = _estDiameter * 0.5;
        double desiredRadius = desired * 0.5;
        double radius = previousRadius + Math.Clamp(desiredRadius - previousRadius, -maxRadiusDelta, maxRadiusDelta);
        _estDiameter = Math.Max(0.5, radius * 2.0);

        _estLastX = x;
        _estLastY = y;
        return (float)(_estDiameter / Math.Max(0.5, baseDiameter));
    }

    /// <summary>笔宽中值滤波（窗口 5）：去掉单点尖峰，保留真实的压感升降。固定数组 + 插入排序，不分配。</summary>
    private float MedianWidth(float w)
    {
        if (_widthCount < 5)
        {
            _widthWindow[_widthCount++] = w;
        }
        else
        {
            for (int i = 0; i < 4; i++)
                _widthWindow[i] = _widthWindow[i + 1];
            _widthWindow[4] = w;
        }

        Span<float> a = stackalloc float[5];
        int n = _widthCount;
        for (int i = 0; i < n; i++)
            a[i] = _widthWindow[i];
        for (int i = 1; i < n; i++)
        {
            float v = a[i];
            int j = i - 1;
            while (j >= 0 && a[j] > v)
            {
                a[j + 1] = a[j];
                j--;
            }
            a[j + 1] = v;
        }
        return a[n / 2];
    }

    private static double NormalizeAngle(double a)
    {
        while (a > Math.PI)
            a -= 2 * Math.PI;
        while (a < -Math.PI)
            a += 2 * Math.PI;
        return a;
    }

    private static double Clamp01(double v) => v < 0 ? 0 : v > 1 ? 1 : v;

    private static double SmoothStep01(double t)
    {
        t = Clamp01(t);
        return t * t * (3 - 2 * t);
    }

    private static double TicksToSeconds(long ticks) => ticks <= 0 ? 0 : ticks / (double)Stopwatch.Frequency;
}
