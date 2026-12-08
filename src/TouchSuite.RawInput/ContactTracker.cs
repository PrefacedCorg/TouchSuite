namespace TouchSuite.RawInput;

/// <summary>
/// 把「一帧原始触点」合成「稳定的手指事件」。
///
/// <para><b>为什么需要它</b>：有些触摸屏标称 10 指但只有 6 个通道，不足的通道由多根手指
/// <b>交替上报</b> —— 所以槽位号（LinkCollection）只能当"运输容器"，绝不能当手指身份。
/// 身份按这个优先级取：① 设备报了 Contact Identifier(0x0D:0x51) → 直接用 CID
/// （<b>CID=0 也是有效身份</b>，这台屏 L1 恒为 0；只有"本帧所有触点的 CID 都一样"时才认为该 CID 不可用）；
/// ② 否则（例如 Microsoft HID RID 屏根本没声明 CID）→ 按位置做相邻帧最近邻跟踪，分配 StableId。</para>
///
/// <para><b>两条不能违反的经验</b>：位置<b>绝不</b>滤波（滤波会滞后约 2 帧，导致末梢漏点）；
/// 宽高做中值滤波（稳定手掌/书写判定）。</para>
/// </summary>
public sealed class ContactTracker
{
    public enum Kind { Down, Move, Up }

    /// <summary>一帧里的一根触点（来自 RawInput）。Transport = LinkCollection 槽位，只当容器。</summary>
    public readonly record struct TrackIn(int Transport, bool HasCid, int ContactId, bool Down,
        float X, float Y, float W, float H, float Pressure01,
        int RawW = 0, int RawH = 0);

    /// <summary>合成后交给上层的"手指事件"。StableId 在按下→抬起期间保持不变，且恒 &gt;= 1（0 留给鼠标）。</summary>
    public readonly record struct ContactEvent(int StableId, Kind Kind,
        float X, float Y, float W, float H, float Pressure01,
        int RawW = 0, int RawH = 0);

    private const int MedianWindow = 5;

    /// <summary>最近邻匹配半径（px）。&lt;=0 表示自动：min(屏宽,屏高) × 6%。</summary>
    public float MatchRadiusPx { get; set; }

    /// <summary>连续多少帧没出现才认为抬手（配合 CountZero 用）。</summary>
    public int HoldFrames { get; set; } = 3;

    /// <summary>抬手的最长容忍时间（ms）：超过就强制抬手，避免轨道永远挂在表里。</summary>
    public int TtlMs { get; set; } = 500;

    /// <summary>
    /// 轨道"还能被匹配"的最长静默（ms）。超过这个时间没被任何一帧更新过，就<b>不再参与匹配</b>
    /// （位置几乎没变的除外，见 <see cref="ResumeRadiusPx"/>）。
    /// <para>为什么必须收紧：手指抬起后如果只靠 <see cref="TtlMs"/> 回收，快速连写时下一笔的
    /// Down 会被最近邻/CID 匹配成上一笔的 Move —— 表现就是"上一笔的抬笔点和下一笔的落笔点连成一条线"。</para>
    /// <para>为什么要放宽到 200：这台设备的报点间隔可以超过 60ms（按住不动的停顿更久），
    /// 60ms 会把同一根手指判成"新手指"，派生出一条幽灵轨道 —— 几何拖动时表现为
    /// "手指没抬却被固定、再移动变成另一个图形"。</para>
    /// </summary>
    public int StaleMatchMs { get; set; } = 200;

    /// <summary>
    /// 抬手确认窗口（ms）：设备报"整体抬手"后<b>不立刻结束轨道</b>，而是先挂起 ——
    /// 窗口内又收到同一位置的触点（设备误报零接触的抖动）就撤销挂起继续原轨道；
    /// 窗口内再收不到任何报文才真抬手（由宿主定时器 <see cref="FlushPendingLifts"/> 补齐）。
    /// </summary>
    /// <remarks>
    /// 只在"证据不足"时才生效（设备在按住时报了零接触、或抬手过渡帧）。
    /// 设备明确报整体零接触的抬手走 <see cref="Sync"/> 里的立即结束分支，不受这个窗口影响。
    /// 从 80 收到 45：即使走确认路径，也不该让人感觉"抬手有延迟"。
    /// </remarks>
    public int LiftConfirmMs { get; set; } = 45;

    /// <summary>
    /// CID 匹配的最大位移速度（px/ms）。4 槽位设备在 5 指快速落抬时会把刚释放的 CID
    /// 复用给另一根手指；若同一 CID 在一帧内跳到另一根手指的位置，必须按新手指处理，
    /// 否则笔画会把两根手指连成一条线。
    /// </summary>
    public float CidJumpSpeedPxPerMs { get; set; } = 4f;

    /// <summary>CID 跳变判定的位移下限（px），覆盖 30ms 以内的正常报点间隔。</summary>
    public float CidJumpFloorPx { get; set; } = 40f;

    /// <summary>CID 跳变的绝对上限（px）。静默再久也不允许超过这个位移，避免长静默把阈值放大。</summary>
    public float CidJumpMaxPx { get; set; } = 200f;

    /// <summary>轨道在最近一次采样里移动小于这个值，就视为“静止轨道”。</summary>
    public float CidStaticMovePx { get; set; } = 5f;

    /// <summary>静止轨道静默超过这个时间后，再出现同一 CID 的位移上限。</summary>
    public float CidStaticJumpPx { get; set; } = 20f;

    /// <summary>静止轨道静默超过这个时间（ms）后，才启用上面的严格上限。</summary>
    public int CidStaticSilenceMs { get; set; } = 50;

    /// <summary>
    /// <b>CID 恒为 0 时的那套区分算法</b>（默认关闭，可用 --cidzero 强制开启做 A/B）。
    /// <para>开启：把 CID=0 一律降级成"设备没报身份"，这根手指完全靠位置最近邻/抬手补位等
    /// 算法认人 —— 用于那种所有槽位 CID 恒为 0、CID 根本不能用来区分手指的屏。</para>
    /// <para>关闭（默认，两块屏 CID 都正常时报这个）：本帧该 CID 不重复就直接用 CID 认人，
    /// CID=0 也是有效身份（第一根手指）。</para>
    /// </summary>
    public bool CidZeroAlgorithm { get; set; }

    /// <summary>
    /// 挂起抬手中 / 长时间静默后，新触点离原位置这么近（px）就认为还是同一根手指。
    /// <para>手指按住不动时设备可能很久才报一帧，位置几乎没变就一定是同一根 ——
    /// 不能因为"静默超时"把它当成新的一笔。而真正换了地方落笔会被当成新轨道。</para>
    /// </summary>
    public float ResumeRadiusPx { get; set; } = 14f;

    private sealed class Track
    {
        public int StableId;
        public bool HasCid;        // 设备报过 Contact Identifier（此时 Cid=0 也算有效身份）
        public int Cid;
        public int Transport = -1;
        public float X, Y, Pressure01;
        /// <summary>最近一帧设备上报的原始宽/高计数（未做量程换算，调试用）。</summary>
        public int RawW, RawH;
        /// <summary>上一次采样位置（判断最近是否静止）；Samples=已收到的采样数。</summary>
        public float PrevX, PrevY;
        public int Samples;
        public readonly Queue<float> Ws = new();
        public readonly Queue<float> Hs = new();
        public int MissingFrames;
        public long LastSeenMs;
        public bool LiftSent;      // 已发过 Move(补位)，避免重复
        /// <summary>已收到抬手信号、但还没确认（确认窗口内没有任何后续报文才算真抬手）。</summary>
        public bool PendingLift;
        public long PendingLiftMs;
    }

    private readonly float _autoRadius;
    private readonly Dictionary<int, Track> _byStable = new();   // StableId → Track
    /// <summary>Contact Identifier → StableId：设备报了 CID 时用它做真身份（_byStable 的键是自增 StableId，不是 CID）。</summary>
    private readonly Dictionary<int, int> _cidToStable = new();
    private int _nextId = 1;
    private int _newTracks;
    private int _cidReuses;
    private int _maxCid = -1;

    /// <summary>
    /// CID 是否可作为身份使用。
    /// <para>本机触摸屏声明并上报了 Contact Identifier，单指时恒为 0 —— <b>CID=0 也是有效身份</b>。
    /// 只要设备报了 CID 且本帧不重复，就直接用它认人，不再拿“距离最近”去猜；
    /// 后者等价于固定 129.6px/帧的位移阈值，快速划过一帧跳 150~200px 就会断成十几笔
    /// （日志 20261111_123803 的 12:48:50 一段就是这样）。</para>
    /// <para>“所有触点恒报同一个 CID”这种无效情况由每帧的 dupCids 单独排除；
    /// 抬手后 CID 被复用给另一根手指，由 PendingLift 的 14px 拆笔单独拦。</para>
    /// <para>255 这类异常值仍不算。</para>
    /// </summary>
    public bool CidReliable => _maxCid is >= 0 and < 64;

    /// <summary>诊断跟踪回调（--inputtrace 时由宿主挂上；核心/NativeAOT 侧保持 null）。</summary>
    public Action<string>? Trace { get; set; }

    public int ActiveCount => _byStable.Count;
    public int NewTrackCount => _newTracks;
    public int CidReuseCount => _cidReuses;

    /// <summary>某个触点是否处于“已收到抬手信号、等待确认”的窗口。</summary>
    public bool IsPendingLift(int stableId) =>
        _byStable.TryGetValue(stableId, out Track? t) && t.PendingLift;

    public ContactTracker(int screenW, int screenH)
    {
        _autoRadius = MathF.Max(24f, MathF.Min(screenW, screenH) * 0.06f);
    }

    private float Radius => MatchRadiusPx > 0 ? MatchRadiusPx : _autoRadius;

    public void Reset()
    {
        _byStable.Clear();
        _cidToStable.Clear();
        _nextId = 1;
        _newTracks = 0;
        _maxCid = -1;
    }

    public string Describe() =>
        $"轨道={_byStable.Count} 新分配={_newTracks} CID复用={_cidReuses} "
        + $"CID可靠={CidReliable}(max={_maxCid}) CID0算法={CidZeroAlgorithm} 半径={Radius:0}px "
        + $"保持={HoldFrames}帧/{TtlMs}ms 抬手确认={LiftConfirmMs}ms";

    /// <summary>
    /// 处理「一帧」原始触点。countZero = true 表示设备明确报了「接触数 0x0D:0x54 == 0」= 整体抬手。
    /// outEvents 里的事件顺序固定为 Down → Move → Up。
    /// </summary>
    public void Sync(IReadOnlyList<TrackIn> contacts, bool countZero, List<ContactEvent> outEvents)
    {
        long now = RawInputClock.NowMs;
        outEvents.Clear();

        // CID 恒为 0 的适配算法：把 CID=0 降级成“没报身份”，一律走位置最近邻。
        // 只在入口降级一次，后面的匹配/去重/补绑都按降级后的结果走，避免各处口径不一致。
        IReadOnlyList<TrackIn> inputs = contacts;
        if (CidZeroAlgorithm)
        {
            var normalized = new List<TrackIn>(contacts.Count);
            foreach (TrackIn c in contacts)
                normalized.Add(c.HasCid && c.ContactId == 0 ? c with { HasCid = false } : c);
            inputs = normalized;
        }

        var live = new List<TrackIn>();
        var lift = new List<TrackIn>();
        foreach (TrackIn c in inputs)
            (c.Down ? live : lift).Add(c);

        Trace?.Invoke($"sync zero={countZero} in={inputs.Count} live={live.Count} lift={lift.Count} "
                    + $"cid0Algo={CidZeroAlgorithm}");

        // 同一帧里出现重复 CID → 这台设备的 CID 不是真身份（典型：所有槽位恒报 0）。
        // 只对这些 CID 退回最近邻，其余照常用 CID（CID=0 本身完全可以是唯一合法身份）。
        var dupCids = new HashSet<int>();
        var seenCids = new HashSet<int>();
        foreach (TrackIn c in inputs)
        {
            if (!c.HasCid)
                continue;
            _maxCid = Math.Max(_maxCid, c.ContactId);
            if (!seenCids.Add(c.ContactId))
                dupCids.Add(c.ContactId);
        }
        if (dupCids.Count > 0)
        {
            Trace?.Invoke($"dupCid cids={string.Join(",", dupCids)}");
            foreach (Track t in _byStable.Values)
            {
                if (t.HasCid && dupCids.Contains(t.Cid))
                {
                    Forget(t);
                    t.HasCid = false;
                }
            }
        }

        var matched = new HashSet<int>();

        // ① 按下 / 移动
        foreach (TrackIn c in live)
        {
            Track? t = Match(c, matched, dupCids);

            // CID 位移合理性校验：只有屏幕上存在多条轨道时才可能“CID 被复用给另一根手指”。
            // 单指快速滑动本来就会一帧跳很远，不能按这个规则切断。
            if (_byStable.Count > 1 && t is not null && t.HasCid && c.HasCid && t.Cid == c.ContactId)
            {
                float dx = t.X - c.X, dy = t.Y - c.Y;
                float dist = MathF.Sqrt(dx * dx + dy * dy);
                float silentMs = MathF.Max(0, now - t.LastSeenMs);
                float maxJump = MathF.Min(CidJumpMaxPx,
                    MathF.Max(CidJumpFloorPx, silentMs * CidJumpSpeedPxPerMs));

                // 静止轨道静默一段时间后又带着同一 CID 出现，且位置变了：这是设备把 CID
                // 复用给了另一根手指，不是同一根手指续写。静止轨道不可能在静默后瞬移。
                float recentMove = MathF.Sqrt((t.X - t.PrevX) * (t.X - t.PrevX)
                                             + (t.Y - t.PrevY) * (t.Y - t.PrevY));
                if (t.Samples <= 1)
                    maxJump = MathF.Max(maxJump, CidJumpMaxPx);          // 起笔第一帧
                else if (recentMove >= CidStaticMovePx)
                    maxJump = MathF.Max(maxJump,
                        MathF.Min(CidJumpMaxPx, recentMove * 3f + 50f)); // 跟着自身速度
                else if (silentMs > CidStaticSilenceMs)
                    maxJump = MathF.Min(maxJump, CidStaticJumpPx);       // 静止后瞬移 = 复用
                else
                    maxJump = MathF.Max(maxJump, CidJumpFloorPx * 2f);   // 刚见过，给一次加速余量

                if (dist > maxJump)
                {
                    _cidReuses++;
                    Trace?.Invoke($"cidJump sid={t.StableId} cid={c.ContactId} dist={dist:0.0} "
                                + $"max={maxJump:0.0} silent={silentMs:0}ms recent={recentMove:0.0} "
                                + $"reuse={_cidReuses}");
                    outEvents.Add(Event(t, Kind.Up));
                    matched.Add(t.StableId);
                    Remove(t.StableId);
                    t = null;
                }
            }

            Trace?.Invoke($"in trans={c.Transport} cid={(c.HasCid ? c.ContactId.ToString() : "-")} "
                        + $"down={c.Down} at=({c.X:0.0},{c.Y:0.0}) match={(t is null ? "new" : $"sid={t.StableId}")}");

            // 挂起抬手后又来的触点：位置几乎没动 = 还是同一根手指（设备误报抬手），继续原轨道；
            // 明显换了地方 = 这已经是新的一笔，先把旧轨道确认抬手，再重建。
            if (t is not null && t.PendingLift)
            {
                float dx = t.X - c.X, dy = t.Y - c.Y;
                Trace?.Invoke($"pendingLift sid={t.StableId} dist={MathF.Sqrt(dx * dx + dy * dy):0.0} "
                            + $"resumeRadius={ResumeRadiusPx:0.0}");
                // 这里不能再加"只有多条轨道才拆"的限制：单指快速连写时，上一笔的抬笔点和
                // 下一笔的落笔点会被并进同一条轨道，画出来就是两笔被一条直线连起来。
                if (dx * dx + dy * dy > ResumeRadiusPx * ResumeRadiusPx)
                {
                    outEvents.Add(Event(t, Kind.Up));
                    matched.Add(t.StableId);
                    Remove(t.StableId);
                    t = null;
                }
            }

            if (t is null)
            {
                t = new Track { StableId = NextStableId(), Transport = c.Transport };
                _byStable[t.StableId] = t;
                BindCid(t, c, dupCids);
                _newTracks++;
                Seed(t, c);
                Trace?.Invoke($"new sid={t.StableId} trans={c.Transport} "
                            + $"cid={(c.HasCid ? c.ContactId.ToString() : "-")} at=({c.X:0.0},{c.Y:0.0})");
                outEvents.Add(Event(t, Kind.Down));
            }
            else
            {
                t.PendingLift = false;      // 手指还在：撤销挂起的抬手判定
                t.Transport = c.Transport;
                if (!t.HasCid)
                    BindCid(t, c, dupCids);     // 之前没有身份，这次有了：补绑
                TrackSample(t, c);
                outEvents.Add(Event(t, Kind.Move));
            }
            t.MissingFrames = 0;
            t.LastSeenMs = now;
            t.LiftSent = false;
            matched.Add(t.StableId);
        }

        // ② 抬手过渡帧（设备把 TipSwitch 清零但坐标/尺寸还在）：补一个 Move 把末点画到真实位置，
        //    然后立即结束轨道 —— 这一帧本身就是"哪根手指抬了"的明确证据。
        //    （旧实现在这里挂起等确认窗口，是造成"抬手要等 80ms+"的主因之一。）
        // 立即抬手的轨道要在本帧末尾统一移除（与 countZero 分支共用这份清单）。
        var toRemoveEarly = new List<int>();

        foreach (TrackIn c in lift)
        {
            Track? t = Match(c, matched, dupCids, relaxed: true);
            Trace?.Invoke($"liftIn trans={c.Transport} cid={(c.HasCid ? c.ContactId.ToString() : "-")} "
                        + $"at=({c.X:0.0},{c.Y:0.0}) match={(t is null ? "none" : $"sid={t.StableId}")}");
            if (t is null)
                continue;
            // 能走到这里说明 Match 已经用与按下帧相同的规则核对过身份和位移合理性，
            // 所以补位是安全的。
            if (!t.LiftSent && c.X != 0 && c.Y != 0)
            {
                float ldx = t.X - c.X, ldy = t.Y - c.Y;
                float liftDist = MathF.Sqrt(ldx * ldx + ldy * ldy);
                // 补位只允许把末点挪一点点。抬手帧里那个槽位的坐标可能是**另一根手指**的残留，
                // 一旦一次跳几十上百像素，画出来就是两根手指之间的一条凭空连线。
                // 超过这个距离就按轨道最后已知位置结束，宁可末点少几个像素，也不连线。
                float liftMoveMax = MathF.Max(ResumeRadiusPx, Radius * 0.25f);
                if (liftDist <= liftMoveMax)
                {
                    t.X = c.X;
                    t.Y = c.Y;
                    TrackSample(t, c);
                    outEvents.Add(Event(t, Kind.Move));   // 末点补位：画到真实抬手位置
                }
                else
                {
                    Trace?.Invoke($"liftSkipMove sid={t.StableId} dist={liftDist:0.0} max={liftMoveMax:0}");
                }
                t.LiftSent = true;
            }

            // 设备已经用「TipSwitch 清零 + 坐标还在」明确点名这根手指抬了，
            // 这就是确凿证据，不必再等确认窗口 —— 直接结束轨道，抬手零延迟。
            //
            // 确认窗口原本要防的是"触摸通道整体误报零接触"，那种情况不会有
            // 带坐标的抬手指点（走的是下面 countZero 分支），与这里互不干扰。
            outEvents.Add(Event(t, Kind.Up));

            // ⚠ 必须立即把轨道从表里移除。
            // 只发 Up 而不 Remove 的话，轨道会以 PendingLift=false 的状态留在 _byStable 里，
            // 于是"抬手后马上又落笔"时 Match() 会把它当成同一根手指继续匹配 → 新笔画收到的
            // 是 Move 而不是 Down，落笔直接被吞掉（表现：快速连写时第二笔写不出来）。
            // 这正是本函数之前走的 PendingLift 路径做过的事，改成立即抬手时必须一并补上。
            toRemoveEarly.Add(t.StableId);
            // 同时记成"本帧已匹配"：否则下面③段会把它当成漏匹配再扫一遍
            // （MissingFrames++、置 PendingLift、极端情况下同一帧再补一个 Up）。
            matched.Add(t.StableId);
            Trace?.Invoke($"liftFrame sid={t.StableId} immediateUp");
        }

        // ③ 这一帧没被匹配到的轨道：先挂起（countZero 抖动）/ 超过容忍窗口才真抬手
        var toRemove = new List<int>(toRemoveEarly);
        foreach (KeyValuePair<int, Track> kv in _byStable)
        {
            Track t = kv.Value;
            if (matched.Contains(t.StableId))
                continue;

            t.MissingFrames++;

            // 设备明确报「接触数 == 0」且这一帧一根按下的触点都没有 = 真抬手。
            //
            // ⚠ 这里原来和"误报抖动"走同一条挂起路径，于是每次抬手都要等
            // LiftConfirmMs(80ms) + 10ms 定时器轮询，用户感觉"抬手确认太久"。
            // 但确认窗口本来只为两种情况准备：
            //   ① 设备在按住不动时偶尔误报一帧零接触（见 lift 分支的注释）；
            //   ② 抬手过渡帧（TipSwitch 清零但坐标还在）。
            // 这两种都发生在<h4>收到过该触点</h4>的帧里，而不是"整帧零接触"。
            // 所以整帧零接触可以直接结束轨道，不必再等确认。
            if (countZero && live.Count == 0 && lift.Count == 0)
            {
                Trace?.Invoke($"unmatched sid={t.StableId} miss={t.MissingFrames} countZero=immediateUp");
                outEvents.Add(Event(t, Kind.Up));
                toRemove.Add(t.StableId);
                continue;
            }
            if (countZero)
            {
                // 零接触帧里还带着别的抬手指点：说明是多指场景里某一根走了，
                // 保守起见仍走挂起确认，避免误伤正在拖动的另一根。
                t.PendingLift = true;
                t.PendingLiftMs = now;
                Trace?.Invoke($"unmatched sid={t.StableId} miss={t.MissingFrames} suspend=countZero");
                continue;
            }
            bool giveUp = t.MissingFrames >= HoldFrames && now - t.LastSeenMs > TtlMs;
            Trace?.Invoke($"unmatched sid={t.StableId} miss={t.MissingFrames} "
                        + $"silent={now - t.LastSeenMs}ms giveUp={giveUp} ttl={TtlMs}ms hold={HoldFrames}");
            if (!giveUp)
                continue;

            outEvents.Add(Event(t, Kind.Up));
            toRemove.Add(t.StableId);
        }
        foreach (int id in toRemove)
            Remove(id);
    }

    /// <summary>轨道下线：清掉 CID 绑定后从表里移除（避免 CID 被复用到别的轨道上）。</summary>
    private void Remove(int stableId)
    {
        if (_byStable.TryGetValue(stableId, out Track? t))
        {
            Forget(t);
            _byStable.Remove(stableId);
        }
    }

    /// <summary>
    /// 定时器回调（宿主每 ~30ms 调一次）：把「挂起抬手」且确认窗口内再没有任何报文的轨道真正结束。
    /// <para>为什么必须靠定时器：真实抬手之后设备就不再发 WM_INPUT 了，
    /// 没有新帧就不会有 <see cref="Sync"/>，这个 Up 只能由外部补齐。</para>
    /// </summary>
    /// <returns>是否产生了事件（宿主据此决定要不要跑 PointerUp 流程）。</returns>
    public bool FlushPendingLifts(List<ContactEvent> outEvents)
    {
        long now = RawInputClock.NowMs;
        outEvents.Clear();

        List<int>? done = null;
        foreach (KeyValuePair<int, Track> kv in _byStable)
        {
            Track t = kv.Value;
            if (!t.PendingLift || now - t.PendingLiftMs < LiftConfirmMs)
                continue;
            Trace?.Invoke($"flush sid={t.StableId} pending={now - t.PendingLiftMs}ms confirm={LiftConfirmMs}ms");
            outEvents.Add(Event(t, Kind.Up));
            (done ??= new List<int>()).Add(t.StableId);
        }

        if (done is null)
            return false;
        foreach (int id in done)
            Remove(id);
        return true;
    }

    /// <summary>轨道下线时一并清掉 CID 绑定，避免 CID 被复用到别的轨道上。</summary>
    private void Forget(Track t)
    {
        if (t.HasCid && _cidToStable.TryGetValue(t.Cid, out int sid) && sid == t.StableId)
            _cidToStable.Remove(t.Cid);
    }

    /// <summary>给轨道绑定设备报的 CID（CID=0 也算有效身份，只要本帧没有重复）。</summary>
    private void BindCid(Track t, TrackIn c, HashSet<int> dupCids)
    {
        if (!CidReliable || !c.HasCid || dupCids.Contains(c.ContactId))
            return;
        t.HasCid = true;
        t.Cid = c.ContactId;
        _cidToStable[c.ContactId] = t.StableId;
    }

    private int NextStableId() => _nextId++;

    private static void Seed(Track t, TrackIn c)
    {
        t.X = c.X;
        t.Y = c.Y;
        t.PrevX = c.X;
        t.PrevY = c.Y;
        t.Samples = 1;
        t.Pressure01 = c.Pressure01;
        t.RawW = c.RawW;
        t.RawH = c.RawH;
        t.Ws.Enqueue(c.W);
        t.Hs.Enqueue(c.H);
    }

    /// <summary>位置原样采用（绝不滤波）；宽高进中值窗口。</summary>
    private static void TrackSample(Track t, TrackIn c)
    {
        t.PrevX = t.X;
        t.PrevY = t.Y;
        t.X = c.X;
        t.Y = c.Y;
        t.Samples++;
        t.Pressure01 = c.Pressure01;
        t.RawW = c.RawW;
        t.RawH = c.RawH;
        Push(t.Ws, c.W);
        Push(t.Hs, c.H);
    }

    private static void Push(Queue<float> q, float v)
    {
        q.Enqueue(v);
        while (q.Count > MedianWindow)
            q.Dequeue();
    }

    private static float Median(Queue<float> q)
    {
        if (q.Count == 0)
            return 0f;
        float[] a = q.ToArray();
        Array.Sort(a);
        return a[a.Length / 2];
    }

    private static ContactEvent Event(Track t, Kind kind) =>
        new(t.StableId, kind, t.X, t.Y, Median(t.Ws), Median(t.Hs), t.Pressure01, t.RawW, t.RawH);

    /// <summary>按身份优先级找轨道：CID 可用时直接用 CID（0 也算）；否则位置最近邻（同槽位视为弱证据，优先）。</summary>
    private Track? Match(TrackIn c, HashSet<int> taken, HashSet<int> dupCids, bool relaxed = false)
    {
        long now = RawInputClock.NowMs;

        // 静默太久的轨道一律不再匹配（它就是"上一笔"，不是这根手指）。
        // 抬手补位（relaxed）例外：那一帧本来就是紧跟最后一次按压的。
        // 位置几乎没变的也例外：按住不动时设备报点很稀疏（这台虚拟数字化器可超过 60ms、停顿更久），
        // 不能因为"静默"就把同一根手指判成新手指。
        bool usable(Track t) =>
            !taken.Contains(t.StableId)
            && (relaxed
                || t.PendingLift
                || now - t.LastSeenMs <= StaleMatchMs
                || IsNear(t, c));

        // 位置几乎没变 → 同一根手指（按住不动时报点可能很久才来一帧）。
        bool IsNear(Track t, TrackIn contact)
        {
            float dx = t.X - contact.X, dy = t.Y - contact.Y;
            return dx * dx + dy * dy <= ResumeRadiusPx * ResumeRadiusPx;
        }

        // 设备报了 CID → 用 CID 做真身份（_byStable 的键是自增 StableId，所以要经 _cidToStable 转一道）
        if (CidReliable && c.HasCid && !dupCids.Contains(c.ContactId)
            && _cidToStable.TryGetValue(c.ContactId, out int sid)
            && _byStable.TryGetValue(sid, out Track? byCid)
            && byCid.HasCid && byCid.Cid == c.ContactId
            && usable(byCid))
        {
            Trace?.Invoke($"matchCid cid={c.ContactId} sid={byCid.StableId}");
            return byCid;
        }

        float radius = Radius * (relaxed ? 1.6f : 1f);
        Track? best = null;
        float bestScore = float.MaxValue;

        // 这根触点能不能用 CID 当身份（本帧这个 CID 只有一个触点才算有效）。
        bool cidIdentity = CidReliable && c.HasCid && !dupCids.Contains(c.ContactId);

        foreach (KeyValuePair<int, Track> kv in _byStable)
        {
            Track t = kv.Value;
            if (!usable(t))
                continue;

            // CID 是可信身份：两根手指的 CID 不同，就绝不可能是同一根。
            // 少了这一条，新手指（CID 还没绑定过）会按"离得最近"抢走旁边手指的轨道，
            // 表现就是五指同时落下时有两根手指的落笔点被连成一条线。
            if (cidIdentity && t.HasCid && t.Cid != c.ContactId)
            {
                Trace?.Invoke($"matchSkip sid={t.StableId} cidTrack={t.Cid} cidIn={c.ContactId}");
                continue;
            }

            float dx = t.X - c.X, dy = t.Y - c.Y;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist > radius)
                continue;

            // 槽位只做**弱**证据（同槽位略优先），绝不能压过距离：
            // 6 通道 7 指的屏会把第 7 根手指轮流塞进某个槽位，权重太大它就会
            // 抢走该槽原来那根手指的轨道 —— 表现为两根手指被连成一条线、画出实心图形。
            // 这个触点自己没有可信 CID 时（如 Microsoft HID RID），槽位连续性比距离可靠，压到 0.5。
            float score = dist * (t.Transport == c.Transport ? (cidIdentity ? 0.9f : 0.5f) : 1f);
            if (score < bestScore)
            {
                bestScore = score;
                best = t;
            }
        }

        if (best is not null)
            Trace?.Invoke($"matchNear sid={best.StableId} score={bestScore:0.0} trans={c.Transport} radius={radius:0}");
        else
            Trace?.Invoke($"matchNone trans={c.Transport} cid={(c.HasCid ? c.ContactId.ToString() : "-")} radius={radius:0}");
        return best;
    }
}
