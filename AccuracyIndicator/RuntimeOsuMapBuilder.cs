using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AccuracyIndicator;

internal static class RuntimeOsuMapBuilder
{
    private const float PreferredMinGapSec = 0.2f;
    private const float BalanceWindowSec = 4f;
    // 起跳后滞空总时长 500ms：前 400ms 为有效滞空（可避开齿轮、判定收集类音符），后 100ms 视为地面。
    // 只有处于地面（或上一次滞空已满 500ms）时按空键才能起跳；滞空期间按空键不会刷新滞空。
    private const float EffectiveAirSec = 0.4f;
    private const float AirborneSec = 0.5f;
    // 自然落地后留出这 100ms 余量再直接起跳；余量不足时先生成提前落地键，再起跳，
    // 避免把“落地瞬间”当成起跳点，实际帧容错过低。
    private const float NaturalLandingJumpMarginSec = 0.1f;
    // 收集音符判定窗（探针实测）：[Time, Time + 0.16s]，窗口内只要有一小段姿态正确即算收集到。
    private const float MusicLeftWindowSec = 0f;
    private const float MusicRightWindowSec = 0.16f;
    // 齿轮：只在齿轮到达时刻 Time 判定一次姿态（谱面都是按该时刻的状态设计的），
    // 探针 CFG 里的 leftRange/rightRange 并不要求整个区间全程安全。
    private const float MultiEndPaddingSec = 0.08f;
    // “先落地再起跳”兜底方案里，落地键相对起跳点的提前量（从早到晚尝试，给两次输入留出间隔）
    private static readonly float[] LandLeadsSec = { 0.100f, 0.050f, 0.020f, 0.005f, 0.001f };

    // 本次构建中未能建立左右对拍的 multi 数量，只在结束时汇总成一行日志。
    private static int _multiPatternFallbacks;

    // 阶段1的空地键描述：只含姿态（空/地）与时间，不含具体轨道。轨道在阶段2分配。
    private readonly struct KeyDesc
    {
        internal readonly float StartSec;
        internal readonly float EndSec;
        internal readonly LanePosture Posture;
        internal readonly OsuPlayObjectKind Kind;
        internal readonly int MultiSlot;

        internal KeyDesc(float startSec, float endSec, LanePosture posture, OsuPlayObjectKind kind, int multiSlot = -1)
        {
            StartSec = startSec;
            EndSec = Math.Max(startSec, endSec);
            Posture = posture;
            Kind = kind;
            MultiSlot = multiSlot;
        }

        internal bool IsHold => EndSec > StartSec;
    }

    internal static IReadOnlyList<OsuPlayObject> Build(IReadOnlyList<NoteInfo> notes, float bpm, PlayerConfig config)
    {
        var multiNotes = notes.Where(n => n.Type == 8).ToList();

        // 阶段1：构建空地键集合（只定姿态与时间，不分配轨道）
        var keys = BuildKeyCollection(notes, bpm, config);

        // 阶段2：根据集合分配轨道
        return AssignLanes(keys, multiNotes, bpm, config);
    }

    // ===== 阶段1：构建空地键集合（只定姿态，不分轨道） =====

    private static List<KeyDesc> BuildKeyCollection(IReadOnlyList<NoteInfo> notes, float bpm, PlayerConfig config)
    {
        var keys = new List<KeyDesc>();
        var multiNotes = notes.Where(n => n.Type == 8).ToList();

        // 怪物/幽灵/长按/boss/multi：姿态来自谱面数据（boss 用平衡启发式，multi 用交替启发式）
        foreach (var note in notes.OrderBy(n => n.TimeSec))
        {
            if (note.Type != 8 && IsInsideMulti(note, multiNotes))
                continue;

            switch (note.Type)
            {
                case 1:
                case 4:
                    keys.Add(new KeyDesc(note.TimeSec, note.TimeSec, note.IsAir ? LanePosture.Air : LanePosture.Ground, OsuPlayObjectKind.RegularTap));
                    break;
                case 3:
                    if (note.EndTimeSec > note.TimeSec)
                        keys.Add(new KeyDesc(note.TimeSec, note.EndTimeSec, note.IsAir ? LanePosture.Air : LanePosture.Ground, OsuPlayObjectKind.Hold));
                    break;
                case 5:
                    keys.Add(new KeyDesc(note.TimeSec, note.TimeSec, DecideBossPosture(keys, note.TimeSec), OsuPlayObjectKind.BossTap));
                    break;
                case 8:
                    AddMultiMarker(keys, note);
                    break;
            }
        }

        // 收集音符（type 7）与齿轮（type 2）：统一成姿态需求，单遍求解并补键
        ResolvePostureRequirements(keys, notes, multiNotes);

        keys.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        return keys;
    }

    // ===== 姿态需求：收集音符 + 齿轮（统一阶段） =====
    // 两者都是"某时刻要求处于某个姿态"，只是需求姿态互为对面：
    //   收集音符 → 需要自身姿态；齿轮 → 需要对面姿态。
    // 判定条件不同：
    //   收集音符：判定窗口内只要有一小段姿态正确即可收集；
    //   齿轮：判定窗口必须全程处于安全姿态（整个区间都要覆盖）。
    // 求解方式：按时间顺序逐个需求检查，已满足就不补键；不满足才补一次切换
    //（起跳 / 落地）；无论如何都满足不了就跳过该需求，继续处理后面的。

    private enum PostureNeedKind
    {
        Collect,
        Gear
    }

    private readonly struct PostureRequirement
    {
        internal readonly float Time;
        internal readonly float LeftWindow;
        internal readonly float RightWindow;
        internal readonly LanePosture Need;
        internal readonly PostureNeedKind Kind;

        internal PostureRequirement(float time, float leftWindow, float rightWindow, LanePosture need, PostureNeedKind kind)
        {
            Time = time;
            LeftWindow = leftWindow;
            RightWindow = rightWindow;
            Need = need;
            Kind = kind;
        }

        internal bool IsGear => Kind == PostureNeedKind.Gear;
        internal float Left => Time - LeftWindow;
        internal float Right => Time + RightWindow;
    }

    private readonly struct PostureSpan
    {
        internal readonly float Start;
        internal readonly float End;
        internal readonly LanePosture Posture;
        // 仅“姿态”还不够：起跳后 400~500ms 的尾段按地面姿态处理，但角色仍在滞空中，并没有落地。
        internal readonly bool Landed;

        internal PostureSpan(float start, float end, LanePosture posture, bool landed)
        {
            Start = start;
            End = end;
            Posture = posture;
            Landed = landed;
        }
    }

    private static LanePosture PostureOfState(bool grounded, float airUntil, float holdUntil, LanePosture holdPosture, float timeSec)
    {
        if (timeSec < holdUntil)
            return holdPosture;
        if (!grounded && timeSec < airUntil)
            return LanePosture.Air;
        return LanePosture.Ground;
    }

    // 角色是否真的已经落地。有效滞空结束（400ms）只表示姿态变成地面等价，真正落地要等 500ms 滞空结束，
    // 或中途按地面键。空中长按期间仍锁在空中，不算落地。
    private static bool IsLandedState(bool grounded, float animUntil, float holdUntil, LanePosture holdPosture, float timeSec)
    {
        if (timeSec < holdUntil)
            return holdPosture == LanePosture.Ground;
        return grounded || timeSec >= animUntil;
    }

    // 根据当前键集合模拟一条姿态时间线：
    // 按空键起跳（仅在已落地时有效）后滞空 500ms，其中前 400ms 视为空中，
    // 后 100ms 的姿态按地面等价处理，但角色仍未落地；滞空期间再按空键不会刷新滞空（起跳失败）；
    // 按地面键立即落地；长按期间姿态锁定；同毫秒地面优先（天地双押 = 落地）。
    private static List<PostureSpan> BuildPostureSpans(IReadOnlyList<KeyDesc> keys)
    {
        var sorted = keys
            .OrderBy(k => k.StartSec)
            .ThenBy(k => k.Posture == LanePosture.Ground ? 0 : 1)
            .ToList();

        var spans = new List<PostureSpan>();
        if (sorted.Count == 0)
        {
            spans.Add(new PostureSpan(0f, float.PositiveInfinity, LanePosture.Ground, true));
            return spans;
        }

        bool grounded = true;
        float airUntil = float.NegativeInfinity;
        float animUntil = float.NegativeInfinity;
        float holdUntil = float.NegativeInfinity;
        LanePosture holdPosture = LanePosture.Ground;

        float cursor = 0f;
        int i = 0;

        while (true)
        {
            float nextKey = i < sorted.Count ? sorted[i].StartSec : float.PositiveInfinity;
            float nextAirEnd = !grounded && airUntil > cursor ? airUntil : float.PositiveInfinity;
            float nextHoldEnd = holdUntil > cursor ? holdUntil : float.PositiveInfinity;
            float next = Math.Min(nextKey, Math.Min(nextAirEnd, nextHoldEnd));

            if (float.IsPositiveInfinity(next))
                break;

            if (next > cursor)
            {
                spans.Add(new PostureSpan(
                    cursor,
                    next,
                    PostureOfState(grounded, airUntil, holdUntil, holdPosture, cursor),
                    IsLandedState(grounded, animUntil, holdUntil, holdPosture, cursor)));
                cursor = next;
            }

            // 长按结束：回到地面姿态（处理一次后清掉 holdUntil，避免后续把起跳状态覆盖掉）
            if (holdUntil > float.NegativeInfinity && holdUntil <= cursor + 0.0005f)
            {
                grounded = true;
                holdUntil = float.NegativeInfinity;
            }

            if (nextKey <= cursor + 0.0005f)
            {
                int groupMs = (int)Math.Round(sorted[i].StartSec * 1000f);
                bool hasGround = false;
                bool hasAir = false;
                bool hasHold = false;
                float groupHoldEnd = float.NegativeInfinity;
                LanePosture groupHoldPosture = LanePosture.Ground;

                int j = i;
                while (j < sorted.Count && (int)Math.Round(sorted[j].StartSec * 1000f) == groupMs)
                {
                    var key = sorted[j];
                    if (key.IsHold)
                    {
                        hasHold = true;
                        if (key.EndSec > groupHoldEnd)
                        {
                            groupHoldEnd = key.EndSec;
                            groupHoldPosture = key.Posture;
                        }
                    }
                    else if (key.Posture == LanePosture.Ground)
                    {
                        hasGround = true;
                    }
                    else
                    {
                        hasAir = true;
                    }

                    j++;
                }

                i = j;

                if (hasHold)
                {
                    holdUntil = Math.Max(holdUntil, groupHoldEnd);
                    holdPosture = groupHoldPosture;
                }

            if (hasGround)
            {
                grounded = true;
            }
            else if (hasAir)
            {
                // 按空键起跳：只有已落地（或上一次滞空已满 500ms）才能起跳，滞空期间按空键不生效
                if (grounded || cursor >= animUntil + NaturalLandingJumpMarginSec)
                {
                    airUntil = cursor + EffectiveAirSec;
                    animUntil = cursor + AirborneSec;
                    grounded = false;
                }
            }
            }
        }

        spans.Add(new PostureSpan(
            cursor,
            float.PositiveInfinity,
            PostureOfState(grounded, airUntil, holdUntil, holdPosture, cursor),
            IsLandedState(grounded, animUntil, holdUntil, holdPosture, cursor)));
        return spans;
    }

    private static bool IsRequirementSatisfied(IReadOnlyList<PostureSpan> spans, PostureRequirement req)
    {
        float left = req.Left;
        float right = req.Right;

        if (req.IsGear)
        {
            // 齿轮：只看齿轮到达时刻 Time 的姿态
            float t = req.Time;
            foreach (var span in spans)
            {
                if (span.End <= t)
                    continue;
                if (span.Start > t)
                    break;
                return span.Posture == req.Need;
            }

            return false;
        }

        // 收集音符：判定窗口内只要有一小段姿态正确就算收集到。
        // 地面收集音符要求真正落地；起跳后的最后 100ms 虽然姿态等价于地面，但仍在空中，不能算收集到。
        foreach (var span in spans)
        {
            if (span.End <= left)
                continue;
            if (span.Start >= right)
                break;
            if (span.Posture != req.Need)
                continue;
            if (req.Need == LanePosture.Ground && !span.Landed)
                continue;
            return true;
        }

        return false;
    }

    private static IEnumerable<List<KeyDesc>> BuildRequirementPlans(PostureRequirement req)
    {
        const float GapSec = 0.001f;
        float left = req.Left;
        float right = req.Right;

        if (req.Need == LanePosture.Air)
        {
            var jumpTimes = new List<float>();

            if (req.IsGear)
            {
                // 齿轮只在 Time 时刻判姿态：在 Time 起跳即可（若此刻还滞空，会有“先落地再跳”的方案）
                jumpTimes.Add(req.Time);
            }
            else
            {
                jumpTimes.Add(left);
                jumpTimes.Add(req.Time);
                jumpTimes.Add((left + right) * 0.5f);
                jumpTimes.Add(right - GapSec);
            }

            foreach (float jump in jumpTimes.Distinct())
            {
                if (jump < 0f)
                    continue;

                // 直接起跳（先试所有“直接起跳”候选，滞空里起不来才用“先落地再跳”的兜底方案）
                yield return new List<KeyDesc>
                {
                    new KeyDesc(jump, jump, LanePosture.Air, OsuPlayObjectKind.UtilityTap)
                };
            }

            // 滞空里起不来时的兜底：先提前落地、再起跳。
            // 落地键从早到晚试（提前量从大到小），避免“落地”和“起跳”两次输入挤在同一帧里（那样会被当成同时按下、地面优先）。
            foreach (float landLead in LandLeadsSec)
            {
                foreach (float jump in jumpTimes.Distinct())
                {
                    if (jump < 0f)
                        continue;

                    float land = jump - landLead;
                    if (land < 0f)
                        continue;

                    yield return new List<KeyDesc>
                    {
                        new KeyDesc(land, land, LanePosture.Ground, OsuPlayObjectKind.UtilityTap),
                        new KeyDesc(jump, jump, LanePosture.Air, OsuPlayObjectKind.UtilityTap)
                    };
                }
            }

            yield break;
        }

        // 需要地面：补一个落地键（提前落地）
        var landTimes = req.IsGear
            ? new[] { req.Time, req.Time - GapSec }
            : new[] { left, req.Time, right - GapSec };

        foreach (float land in landTimes.Distinct())
        {
            if (land < 0f)
                continue;

            yield return new List<KeyDesc>
            {
                new KeyDesc(land, land, LanePosture.Ground, OsuPlayObjectKind.UtilityTap)
            };
        }
    }

    private static void ResolvePostureRequirements(
        List<KeyDesc> keys,
        IReadOnlyList<NoteInfo> notes,
        IReadOnlyList<NoteInfo> multiNotes)
    {
        var holds = notes.Where(n => n.Type == 3 && n.EndTimeSec > n.TimeSec).ToList();

        var requirements = new List<PostureRequirement>();
        foreach (var note in notes.Where(n => n.Type is 2 or 7).OrderBy(n => n.TimeSec))
        {
            if (IsInsideMulti(note, multiNotes))
                continue;

            // 齿轮 / 收集音符在长按期间自动判定，不需要额外操作
            if (holds.Any(h => note.TimeSec >= h.TimeSec && note.TimeSec <= h.EndTimeSec))
                continue;

            bool isGear = note.Type == 2;
            LanePosture need = isGear
                ? (note.IsAir ? LanePosture.Ground : LanePosture.Air)
                : (note.IsAir ? LanePosture.Air : LanePosture.Ground);

            requirements.Add(new PostureRequirement(
                note.TimeSec,
                isGear ? 0f : MusicLeftWindowSec,
                isGear ? 0f : MusicRightWindowSec,
                need,
                isGear ? PostureNeedKind.Gear : PostureNeedKind.Collect));
        }

        keys.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));

        var satisfied = new List<PostureRequirement>();
        int skipped = 0;

        foreach (var req in requirements)
        {
            var spans = BuildPostureSpans(keys);
            if (IsRequirementSatisfied(spans, req))
            {
                satisfied.Add(req);
                continue;
            }

            bool solved = false;
            foreach (var plan in BuildRequirementPlans(req))
            {
                var backup = new List<KeyDesc>(keys);
                keys.AddRange(plan);
                keys.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));

                var newSpans = BuildPostureSpans(keys);
                bool ok = IsRequirementSatisfied(newSpans, req);

                if (ok)
                {
                    foreach (var prev in satisfied)
                    {
                        if (!IsRequirementSatisfied(newSpans, prev))
                        {
                            ok = false;
                            break;
                        }
                    }
                }

                if (ok)
                {
                    solved = true;
                    break;
                }

                keys.Clear();
                keys.AddRange(backup);
            }

            if (solved)
                satisfied.Add(req);
            else
                skipped++;
        }

        if (skipped > 0)
            ModLog.Warning($"[ManiaInMuse] Posture solver: {skipped}/{requirements.Count} 个姿态需求无法满足，已跳过（前面的尽量保留）");
    }

    // boss 可以空/地任选，阶段1用平衡启发式决定其姿态，阶段2再落到具体轨道。
    private static LanePosture DecideBossPosture(List<KeyDesc> keys, float timeSec)
    {
        int air = 0;
        int ground = 0;
        float begin = timeSec - BalanceWindowSec;
        foreach (var key in keys)
        {
            if (key.StartSec < begin || key.StartSec > timeSec)
                continue;

            if (key.Posture == LanePosture.Air)
                air++;
            else
                ground++;
        }

        return ground > air ? LanePosture.Air : LanePosture.Ground;
    }

    private static bool IsInsideMulti(NoteInfo note, IReadOnlyList<NoteInfo> multiNotes)
    {
        foreach (var multi in multiNotes)
        {
            float end = multi.EndTimeSec > multi.TimeSec ? multi.EndTimeSec : multi.TimeSec + multi.MultiDurationSec;
            if (note.Type != 8 && note.TimeSec >= multi.TimeSec && note.TimeSec <= end)
                return true;
        }

        return false;
    }

    // 阶段1：multi 结束后立即处于地面，只记录一个地面姿态标记（用于姿态模拟）。
    // 实际的 multi 轨道（左右对拍，受 Split 控制）在阶段2批量分配。
    private static void AddMultiMarker(List<KeyDesc> keys, NoteInfo note)
    {
        float endSec = note.EndTimeSec > note.TimeSec ? note.EndTimeSec : note.TimeSec + Math.Max(note.MultiDurationSec, 0);
        keys.Add(new KeyDesc(endSec, endSec, LanePosture.Ground, OsuPlayObjectKind.Multi));
    }

    // 阶段2：批量分配 multi 轨道（原始逻辑：ChooseMultiPattern 左右对拍，受 Split 控制）。
    private static void AddMultiBatch(NoteInfo note, RuntimeLaneScheduler scheduler, float bpm)
    {
        int hitCount = Math.Max(1, note.MultiMaxHitCount);
        float endSec = note.EndTimeSec > note.TimeSec ? note.EndTimeSec : note.TimeSec + Math.Max(note.MultiDurationSec, 0);
        float available = Math.Max(0, endSec - note.TimeSec - MultiEndPaddingSec);
        if (available <= 0 || hitCount == 1)
        {
            foreach (int lane in scheduler.ChooseMultiLanes(note.TimeSec, 1, 0))
                scheduler.Add(lane, note.TimeSec, note.TimeSec, OsuPlayObjectKind.Multi);
            return;
        }

        var pattern = scheduler.ChooseMultiPattern(note.TimeSec, endSec, hitCount, available);
        if (!pattern.IsUsable)
        {
            _multiPatternFallbacks++;
            AddFallbackMulti(note, scheduler, bpm, hitCount, endSec, available);
            return;
        }

        int slotCount = pattern.SlotsNeeded(hitCount);
        double fallbackStep = slotCount <= 1 ? 0 : available / (double)(slotCount - 1);
        double bpmStep = ChooseBpmStepSec(bpm);
        double step = fallbackStep >= 0.1 && fallbackStep <= 0.125 ? fallbackStep : Math.Min(0.125, Math.Max(0.1, bpmStep));
        if (slotCount > 1 && step * (slotCount - 1) > available)
            step = available / (double)(slotCount - 1);

        int remaining = hitCount;
        int slot = 0;
        float latestTime = endSec - MultiEndPaddingSec;
        while (remaining > 0)
        {
            float time = note.TimeSec + (float)(step * slot);
            if (time > latestTime + 0.0005f)
                break;

            int[] lanes = pattern.LanesForSlot(slot, remaining);
            if (!scheduler.AreLanesFreeAt(lanes, time))
            {
                _multiPatternFallbacks++;
                AddFallbackMulti(note, scheduler, bpm, remaining, endSec, Math.Max(0, latestTime - time), time, slot);
                return;
            }

            foreach (int lane in lanes)
                scheduler.Add(lane, time, time, OsuPlayObjectKind.Multi);

            remaining -= lanes.Length;
            slot++;
        }

        if (remaining > 0)
            ModLog.Warning($"[ManiaInMuse] Multi at {note.TimeSec:F3}s could not place {remaining}/{hitCount} hits without lane overlap");
    }

    private static void AddFallbackMulti(NoteInfo note, RuntimeLaneScheduler scheduler, float bpm, int hitCount, float endSec, float available, float startSec = -1, int firstSlot = 0)
    {
        int chordSize = ChooseMultiChordSize(hitCount, available, scheduler.MaxSideLaneCount);
        int slotCount = Math.Max(1, (int)Math.Ceiling(hitCount / (double)chordSize));
        double fallbackStep = slotCount <= 1 ? 0 : available / (double)(slotCount - 1);
        double bpmStep = ChooseBpmStepSec(bpm);
        double step = fallbackStep >= 0.1 && fallbackStep <= 0.125 ? fallbackStep : Math.Min(0.125, Math.Max(0.1, bpmStep));
        if (slotCount > 1 && step * (slotCount - 1) > available)
            step = available / (double)(slotCount - 1);

        int remaining = hitCount;
        int slot = firstSlot;
        float baseTime = startSec >= 0 ? startSec : note.TimeSec;
        float latestTime = endSec - MultiEndPaddingSec;
        while (remaining > 0)
        {
            float time = baseTime + (float)(step * (slot - firstSlot));
            if (time > latestTime + 0.0005f)
                break;

            int[] lanes = scheduler.ChooseMultiLanes(time, Math.Min(chordSize, remaining), slot);
            if (lanes.Length == 0)
            {
                slot++;
                continue;
            }

            foreach (int lane in lanes)
                scheduler.Add(lane, time, time, OsuPlayObjectKind.Multi);

            remaining -= lanes.Length;
            slot++;
        }

        if (remaining > 0)
            ModLog.Warning($"[ManiaInMuse] Multi at {note.TimeSec:F3}s fallback could not place {remaining}/{hitCount} hits without lane overlap");
    }

    private static int ChooseMultiChordSize(int hitCount, float availableSec, int laneCount)
    {
        for (int chordSize = 1; chordSize <= laneCount; chordSize++)
        {
            int slots = (int)Math.Ceiling(hitCount / (double)chordSize);
            if (slots <= 1 || availableSec / (slots - 1) >= 0.1)
                return chordSize;
        }

        return laneCount;
    }

    private static double ChooseBpmStepSec(float bpm)
    {
        double beatSec = 60.0 / Math.Max(1, bpm);
        for (int div = 1; div <= 32; div *= 2)
        {
            double step = beatSec / div;
            if (step <= 0.125 && step >= 0.1)
                return step;
        }

        return 0.125;
    }

    // ===== 阶段2：根据空地键集合分配轨道 =====

    private static IReadOnlyList<OsuPlayObject> AssignLanes(List<KeyDesc> keys, IReadOnlyList<NoteInfo> multiNotes, float bpm, PlayerConfig config)
    {
        var objects = new List<OsuPlayObject>();
        var scheduler = new RuntimeLaneScheduler(objects, config);
        // 只有同一时刻仅有一个玩家按键时才算“单键”。同时发生的多押交给换轨优化器按同一只手编排，
        // 不能把它们逐个当成单键去交替双手，否则会给优化器制造互相矛盾的候选。
        var interactiveKeyCounts = keys
            .Where(k => k.Kind is OsuPlayObjectKind.RegularTap or OsuPlayObjectKind.BossTap or OsuPlayObjectKind.Hold)
            .GroupBy(k => (int)Math.Round(k.StartSec * 1000f))
            .ToDictionary(g => g.Key, g => g.Count());

        // 非 multi 键：逐个分配轨道（multi 姿态标记在这里跳过）
        foreach (var key in keys)
        {
            if (key.Kind == OsuPlayObjectKind.Multi)
                continue;

            bool isSingleTap = (key.Kind is OsuPlayObjectKind.RegularTap or OsuPlayObjectKind.BossTap)
                && interactiveKeyCounts[(int)Math.Round(key.StartSec * 1000f)] == 1;
            int lane = scheduler.ChooseLane(key.StartSec, key.EndSec, key.Posture, isSingleTap);
            scheduler.Add(lane, key.StartSec, key.EndSec, key.Kind);
        }

        // multi 键：批量分配（左右对拍，受 Split 控制）
        _multiPatternFallbacks = 0;
        foreach (var multi in multiNotes.OrderBy(n => n.TimeSec))
        {
            AddMultiBatch(multi, scheduler, bpm);
        }

        if (_multiPatternFallbacks > 0)
        {
            ModLog.Warning($"[ManiaInMuse] Multi: {_multiPatternFallbacks}/{multiNotes.Count} 未能建立左右对拍，已回落自由轨道");
            _multiPatternFallbacks = 0;
        }

        if (config.EnableLocalSwapOptimizer)
            LocalSwapOptimizer.Optimize(objects, config);

        objects.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
        RemoveExactDuplicates(objects);
        if (config.EnableLocalSwapOptimizer)
        {
            LocalSwapOptimizer.ReduceSingleLaneRepeats(objects, config);
            LocalSwapOptimizer.CoordinateSingleLaneAndChords(objects, config);
            LocalSwapOptimizer.OptimizeHoldTailChords(objects, config);
        }
        return objects;
    }

    private static void RemoveExactDuplicates(List<OsuPlayObject> objects)
    {
        var seen = new HashSet<(int Lane, float Start, float End)>();
        for (int i = objects.Count - 1; i >= 0; i--)
        {
            var obj = objects[i];
            if (!seen.Add((obj.Lane, obj.StartSec, obj.EndSec)))
                objects.RemoveAt(i);
        }
    }

    private static class LocalSwapOptimizer
    {
        private const float SegmentGapSec = 0.75f;
        private const float ContextSec = 0.4f;
        private const float HardMinGapSec = 0.1f;
        private const float SoftMinGapSec = 0.2f;
        private const float SameTimeEpsilon = 0.0005f;
        private const float SingleLaneRepeatGapSec = 0.35f;
        private const float SingleLaneBoundarySec = 0.5f;
        private const double AcceptScoreDelta = 0.15;

        internal static void Optimize(List<OsuPlayObject> objects, PlayerConfig config)
        {
            if (objects.Count == 0 || config.KeyCount < 2)
                return;

            int optimizedRuns = 0;
            var chords = BuildChords(objects, config.OptimizerChordWindowSec);
            // 长按只在能组成触发多押时参与换轨；单独一个长按不构成多押，继续作为固定障碍，
            // 避免它插进连续触发和弦之间、把原本完整的交替段断开。
            chords.RemoveAll(c => !c.IsTrigger(config) && c.Indices.Any(index => objects[index].IsHold));

            if (chords.Count >= config.OptimizerMinConsecutiveChords)
            {
                for (int i = 0; i < chords.Count;)
                {
                    if (!chords[i].IsTrigger(config))
                    {
                        i++;
                        continue;
                    }

                    int start = i;
                    int end = i;
                    while (end + 1 < chords.Count
                        && chords[end + 1].IsTrigger(config)
                        && chords[end + 1].TimeSec - chords[end].TimeSec <= SegmentGapSec)
                    {
                        end++;
                    }

                    int runLength = end - start + 1;
                    if (runLength >= config.OptimizerMinConsecutiveChords)
                    {
                        var run = chords.GetRange(start, runLength);
                        if (TryOptimizeRun(objects, run, config))
                            optimizedRuns++;
                    }

                    i = end + 1;
                }
            }

            if (config.EnableShortGapRepair)
                RepairShortGaps(objects, config);
        }

        private static List<Chord> BuildChords(List<OsuPlayObject> objects, float windowSec)
        {
            var candidates = objects
                .Select((Obj, Index) => new IndexedObject(Index, Obj))
                .Where(x => x.Obj.IsLocalSwapCandidate || x.Obj.IsHold)
                .OrderBy(x => x.Obj.StartSec)
                .ThenBy(x => x.Index)
                .ToList();

            var chords = new List<Chord>();
            Chord current = null;
            foreach (var candidate in candidates)
            {
                if (current == null || candidate.Obj.StartSec - current.TimeSec > windowSec)
                {
                    current = new Chord(candidate.Obj.StartSec);
                    chords.Add(current);
                }

                current.Indices.Add(candidate.Index);
            }

            return chords;
        }

        private static bool TryOptimizeRun(List<OsuPlayObject> objects, List<Chord> run, PlayerConfig config)
        {
            double baselineScore = ScoreArrangement(objects, null, run, config);
            Dictionary<int, int> bestMap = null;
            double bestScore = baselineScore;

            foreach (bool startLeft in new[] { true, false })
            {
                if (!TryBuildAlternatingCandidate(objects, run, config, startLeft, out var candidateMap))
                    continue;

                double score = ScoreArrangement(objects, candidateMap, run, config);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestMap = candidateMap;
                }
            }

            if (bestMap == null || bestScore < baselineScore + AcceptScoreDelta)
                return false;

            foreach (var pair in bestMap)
            {
                if (objects[pair.Key].Lane != pair.Value)
                    objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
            }

            return true;
        }

        private static bool TryBuildAlternatingCandidate(
            List<OsuPlayObject> objects,
            List<Chord> run,
            PlayerConfig config,
            bool startLeft,
            out Dictionary<int, int> map)
        {
            map = new Dictionary<int, int>();
            var movable = run.SelectMany(c => c.Indices).ToHashSet();

            for (int slot = 0; slot < run.Count; slot++)
            {
                bool preferLeft = slot % 2 == 0 ? startLeft : !startLeft;
                var usedInChord = new HashSet<int>();
                var orderedIndices = run[slot].Indices
                    .OrderBy(index => objects[index].AllowsAnyPosture ? 1 : 0)
                    .ThenBy(index => objects[index].Lane)
                    .ToList();

                foreach (int index in orderedIndices)
                {
                    var obj = objects[index];
                    int lane = ChooseLaneForChordObject(objects, obj, index, preferLeft, usedInChord, movable, map, config);
                    if (lane <= 0)
                        return false;

                    map[index] = lane;
                    usedInChord.Add(lane);
                }
            }

            return map.Count > 0;
        }

        private static int ChooseLaneForChordObject(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            bool preferLeft,
            HashSet<int> usedInChord,
            HashSet<int> movable,
            Dictionary<int, int> map,
            PlayerConfig config)
        {
            // 优先把本槽位放在预设的一只手：只要这一侧还有合法轨道，就不为了更大的间隔跳到另一只手。
            // 这一侧确实放不下（例如三押、或同侧轨道都仍被占用）时，才无条件回退到所有合法轨道。
            foreach (bool onlyPreferredSide in new[] { true, false })
            {
                int[] laneOrder = onlyPreferredSide
                    ? OrderedLanes(config, preferLeft, obj.AllowsAnyPosture ? null : config.IsAirLane(obj.Lane)).ToArray()
                    : BuildLanePreference(obj, preferLeft, config);
                int bestLane = ChooseBestLaneOnSide(objects, obj, index, laneOrder, usedInChord, movable, map, config);
                if (bestLane > 0)
                    return bestLane;
            }

            return 0;
        }

        private static int ChooseBestLaneOnSide(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            int[] laneOrder,
            HashSet<int> usedInChord,
            HashSet<int> movable,
            Dictionary<int, int> map,
            PlayerConfig config)
        {
            int bestLane = 0;
            double bestScore = double.NegativeInfinity;
            foreach (int lane in laneOrder)
            {
                if (!IsLaneAvailable(objects, obj, index, lane, usedInChord, movable, map, config))
                    continue;

                double score = CandidateLaneScore(objects, obj, index, lane, movable, map, config);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestLane = lane;
                }
            }

            return bestLane;
        }

        private static int[] BuildLanePreference(OsuPlayObject obj, bool preferLeft, PlayerConfig config)
        {
            bool? air = obj.AllowsAnyPosture ? null : config.IsAirLane(obj.Lane);
            var preferred = OrderedLanes(config, preferLeft, air);
            var secondary = OrderedLanes(config, !preferLeft, air);

            if (obj.AllowsAnyPosture)
                return preferred.Concat(secondary).Distinct().ToArray();

            return preferred
                .Concat(secondary)
                .Concat(OrderedLanes(config, preferLeft, null))
                .Concat(OrderedLanes(config, !preferLeft, null))
                .Distinct()
                .ToArray();
        }

        private static IEnumerable<int> OrderedLanes(PlayerConfig config, bool leftSide, bool? air)
        {
            return config.AllLaneIndexes
                .Where(lane => config.IsLeftSide(lane) == leftSide)
                .Where(lane => !air.HasValue || config.IsAirLane(lane) == air.Value)
                .OrderBy(lane => Math.Abs(config.LaneToX(lane) - 256))
                .ThenBy(lane => config.LaneToX(lane));
        }

        private static bool IsLaneAvailable(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            int lane,
            HashSet<int> usedInChord,
            HashSet<int> movable,
            Dictionary<int, int> map,
            PlayerConfig config)
        {
            if (usedInChord.Contains(lane))
                return false;

            if (!obj.AllowsAnyPosture && config.IsAirLane(lane) != config.IsAirLane(obj.Lane))
                return false;

            for (int i = 0; i < objects.Count; i++)
            {
                if (i == index)
                    continue;

                bool isUnmappedMovable = movable.Contains(i) && !map.ContainsKey(i);
                if (isUnmappedMovable)
                    continue;

                var other = objects[i];
                int otherLane = FinalLane(other, i, map);
                if (otherLane != lane)
                    continue;

                if (Math.Abs(other.StartSec - obj.StartSec) < SameTimeEpsilon)
                    return false;

                if (other.IsHold && RangesOverlap(other.StartSec, other.EndSec, obj.StartSec, obj.EndSec))
                    return false;

                // 同一轨道两次输入之间必须留出最短间隔；把这项硬约束放进候选的可行性检查，
                // 这样偏好侧冲突时才会真正转向另一只手，而不是生成一个评分阶段必然失效的候选。
                if (other.EndSec <= obj.StartSec && obj.StartSec - other.EndSec < HardMinGapSec - SameTimeEpsilon)
                    return false;
                if (other.StartSec >= obj.StartSec && other.StartSec - obj.EndSec < HardMinGapSec - SameTimeEpsilon)
                    return false;
            }

            return true;
        }

        private static double CandidateLaneScore(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            int lane,
            HashSet<int> movable,
            Dictionary<int, int> map,
            PlayerConfig config)
        {
            float previousEnd = float.MinValue;
            float nextStart = float.MaxValue;
            for (int i = 0; i < objects.Count; i++)
            {
                if (i == index)
                    continue;
                if (movable.Contains(i) && !map.ContainsKey(i))
                    continue;

                var other = objects[i];
                if (FinalLane(other, i, map) != lane)
                    continue;

                if (other.EndSec <= obj.StartSec)
                    previousEnd = Math.Max(previousEnd, other.EndSec);
                if (other.StartSec >= obj.StartSec)
                    nextStart = Math.Min(nextStart, other.StartSec);
            }

            float previousGap = previousEnd == float.MinValue ? 1f : obj.StartSec - previousEnd;
            float nextGap = nextStart == float.MaxValue ? 1f : nextStart - obj.StartSec;
            double score = Math.Min(previousGap, nextGap);
            if (lane == obj.Lane)
                score += 0.02;
            if (config.IsLeftSide(lane) == config.IsLeftSide(obj.Lane))
                score += 0.01;
            return score;
        }

        private static double ScoreArrangement(List<OsuPlayObject> objects, Dictionary<int, int> map, List<Chord> run, PlayerConfig config)
        {
            map ??= new Dictionary<int, int>();
            float contextStart = run[0].TimeSec - ContextSec;
            float contextEnd = run[^1].TimeSec + ContextSec;

            var contextObjects = objects
                .Select((Obj, Index) => new ArrangedObject(Index, Obj, FinalLane(Obj, Index, map)))
                .Where(x => x.Obj.EndSec >= contextStart && x.Obj.StartSec <= contextEnd)
                .ToList();

            foreach (var arranged in contextObjects)
            {
                if (arranged.Obj.IsLocalSwapCandidate
                    && !arranged.Obj.AllowsAnyPosture
                    && config.IsAirLane(arranged.Lane) != config.IsAirLane(arranged.Obj.Lane))
                {
                    return double.NegativeInfinity;
                }
            }

            for (int i = 0; i < contextObjects.Count; i++)
            {
                var a = contextObjects[i];
                for (int j = i + 1; j < contextObjects.Count; j++)
                {
                    var b = contextObjects[j];
                    if (a.Lane != b.Lane)
                        continue;

                    if (Math.Abs(a.Obj.StartSec - b.Obj.StartSec) < SameTimeEpsilon)
                        return double.NegativeInfinity;
                    if ((a.Obj.IsHold || b.Obj.IsHold) && RangesOverlap(a.Obj.StartSec, a.Obj.EndSec, b.Obj.StartSec, b.Obj.EndSec))
                        return double.NegativeInfinity;
                }
            }

            double score = 0;
            foreach (var laneGroup in contextObjects.GroupBy(x => x.Lane))
            {
                var ordered = laneGroup.OrderBy(x => x.Obj.StartSec).ToList();
                for (int i = 1; i < ordered.Count; i++)
                {
                    float gap = ordered[i].Obj.StartSec - ordered[i - 1].Obj.EndSec;
                    if (gap < HardMinGapSec - SameTimeEpsilon)
                        return double.NegativeInfinity;
                    if (gap < SoftMinGapSec)
                        score -= (SoftMinGapSec - gap) * 30.0;
                }
            }

            for (int i = 0; i < run.Count; i++)
            {
                int left = 0;
                int right = 0;
                foreach (int index in run[i].Indices)
                {
                    if (config.IsLeftSide(FinalLane(objects[index], index, map)))
                        left++;
                    else
                        right++;
                }

                int sameSideCount = Math.Max(left, right);
                int splitSideCount = Math.Min(left, right);
                score += sameSideCount / (double)Math.Max(1, run[i].Indices.Count);
                score -= splitSideCount * 0.5;

                if (i == 0)
                    continue;

                bool previousLeft = MajoritySideIsLeft(objects, run[i - 1], map, config);
                bool currentLeft = MajoritySideIsLeft(objects, run[i], map, config);
                score += previousLeft != currentLeft ? 3.0 : -2.0;
            }

            foreach (var pair in map)
            {
                if (objects[pair.Key].Lane != pair.Value)
                    score -= 0.04;
            }

            return score;
        }

        private static bool MajoritySideIsLeft(List<OsuPlayObject> objects, Chord chord, Dictionary<int, int> map, PlayerConfig config)
        {
            int left = 0;
            int right = 0;
            foreach (int index in chord.Indices)
            {
                if (config.IsLeftSide(FinalLane(objects[index], index, map)))
                    left++;
                else
                    right++;
            }

            return left > right;
        }

        private static int FinalLane(OsuPlayObject obj, int index, Dictionary<int, int> map)
        {
            return map != null && map.TryGetValue(index, out int lane) ? lane : obj.Lane;
        }

        private static bool RangesOverlap(float aStart, float aEnd, float bStart, float bEnd)
        {
            return aStart < bEnd + SameTimeEpsilon && aEnd > bStart - SameTimeEpsilon;
        }

        // 放在相邻轨道/多押优化与短间隔修复之后：只调整单键，不动多押、长按和内部补键。
        // 连续的同一姿态单键如果反复使用同一条轨道，会把整段读谱变成同一根手指连点。
        // 这里对整段连续单键统一重排，在可用轨道中尽量减少相邻同轨，同时保住长按、和弦和最小间隔约束。
        internal static void ReduceSingleLaneRepeats(List<OsuPlayObject> objects, PlayerConfig config)
        {
            if (objects.Count < 2)
                return;

            var singles = new List<IndexedObject>();
            foreach (var group in objects
                .Select((Obj, Index) => new IndexedObject(Index, Obj))
                .GroupBy(x => (int)Math.Round(x.Obj.StartSec * 1000f)))
            {
                if (group.Count() != 1)
                    continue;

                var only = group.First();
                if (only.Obj.IsLocalSwapCandidate)
                    singles.Add(only);
            }

            singles.Sort((a, b) => a.Obj.StartSec.CompareTo(b.Obj.StartSec));
            var presses = BuildPressEvents(objects);
            int runStart = 0;
            for (int i = 1; i <= singles.Count; i++)
            {
                bool continues = i < singles.Count
                    && config.IsAirLane(singles[i].Obj.Lane) == config.IsAirLane(singles[i - 1].Obj.Lane)
                    && singles[i].Obj.StartSec - singles[i - 1].Obj.StartSec <= SingleLaneRepeatGapSec
                    && !HasPlayerPressBetween(presses, singles[i - 1].Obj.StartSec, singles[i].Obj.StartSec);
                if (continues)
                    continue;

                if (i - runStart >= 2)
                {
                    float firstTime = singles[runStart].Obj.StartSec;
                    float lastTime = singles[i - 1].Obj.StartSec;
                    PressEvent? previousPress = null;
                    foreach (var press in presses)
                    {
                        if (press.TimeSec < firstTime - SameTimeEpsilon)
                            previousPress = press;
                        else
                            break;
                    }

                    PressEvent? nextPress = null;
                    foreach (var press in presses)
                    {
                        if (press.TimeSec > lastTime + SameTimeEpsilon)
                        {
                            nextPress = press;
                            break;
                        }
                    }

                    int beforeLane = -1;
                    int afterLane = -1;
                    if (previousPress.HasValue
                        && firstTime - previousPress.Value.TimeSec <= SingleLaneBoundarySec
                        && config.IsAirLane(previousPress.Value.Lane) == config.IsAirLane(singles[runStart].Obj.Lane))
                    {
                        beforeLane = previousPress.Value.Lane;
                    }

                    if (nextPress.HasValue
                        && nextPress.Value.TimeSec - lastTime <= SingleLaneBoundarySec
                        && config.IsAirLane(nextPress.Value.Lane) == config.IsAirLane(singles[i - 1].Obj.Lane))
                    {
                        afterLane = nextPress.Value.Lane;
                    }

                    TryAlternateSingleLaneRun(objects, singles, runStart, i - runStart, beforeLane, afterLane, config);
                }
                runStart = i;
            }
        }

        private static void TryAlternateSingleLaneRun(
            List<OsuPlayObject> objects,
            List<IndexedObject> singles,
            int start,
            int count,
            int beforeLane,
            int afterLane,
            PlayerConfig config,
            bool strictFeasibility = false,
            bool applyOnEqual = false,
            bool checkGlobalConflicts = true)
        {
            bool air = config.IsAirLane(singles[start].Obj.Lane);
            int[] options = config.LaneIndexesFor(air ? LanePosture.Air : LanePosture.Ground);
            if (options.Length != 2)
                return;

            var movable = new HashSet<int>();
            for (int i = 0; i < count; i++)
                movable.Add(singles[start + i].Index);

            var allowed = new List<int>[count];
            for (int i = 0; i < count; i++)
            {
                int index = singles[start + i].Index;
                var obj = objects[index];
                allowed[i] = options
                    .Where(lane => (!strictFeasibility && lane == obj.Lane)
                        || IsSingleLaneFeasible(objects, obj, index, lane, movable, config))
                    .ToList();
                if (allowed[i].Count == 0)
                    return;
            }

            int baselineRepeats = 0;
            for (int i = 1; i < count; i++)
            {
                if (objects[singles[start + i].Index].Lane == objects[singles[start + i - 1].Index].Lane)
                    baselineRepeats++;
            }
            if (beforeLane == objects[singles[start].Index].Lane)
                baselineRepeats++;
            if (afterLane == objects[singles[start + count - 1].Index].Lane)
                baselineRepeats++;
            int baselineHardGaps = CountRunHardGaps(objects, singles, start, count);

            // 状态保存“当前所在的轨道”和“另一条轨道上次使用的位置”。
            // 这样每次换回另一条轨道时，能直接检查与上一条同轨单键是否仍满足最短间隔。
            var layer = new Dictionary<(int Lane, int OtherLastIndex), SingleLaneDpNode>();
            int firstIndex = singles[start].Index;
            foreach (int lane in allowed[0])
            {
                bool firstChanged = lane != objects[firstIndex].Lane;
                layer[(lane, -1)] = new SingleLaneDpNode(
                    lane,
                    -1,
                    beforeLane == lane ? 1 : 0,
                    0,
                    firstChanged,
                    firstChanged ? 1 : 0,
                    null);
            }

            for (int i = 1; i < count; i++)
            {
                var next = new Dictionary<(int Lane, int OtherLastIndex), SingleLaneDpNode>();
                float time = singles[start + i].Obj.StartSec;
                float previousTime = singles[start + i - 1].Obj.StartSec;
                int originalLane = objects[singles[start + i].Index].Lane;
                foreach (var node in layer.Values)
                {
                    foreach (int lane in allowed[i])
                    {
                        bool sameLane = lane == node.Lane;
                        int otherLast;
                        int hardGap = 0;
                        if (sameLane)
                        {
                            if (time - previousTime < HardMinGapSec - SameTimeEpsilon)
                                hardGap = 1;
                            otherLast = node.OtherLastIndex;
                        }
                        else
                        {
                            if (node.OtherLastIndex >= 0
                                && time - singles[start + node.OtherLastIndex].Obj.StartSec < HardMinGapSec - SameTimeEpsilon)
                            {
                                hardGap = 1;
                            }

                            otherLast = i - 1;
                        }

                        int repeats = node.Repeats + (sameLane ? 1 : 0);
                        int hardGaps = node.HardGaps + hardGap;
                        int changes = node.Changes + (lane == originalLane ? 0 : 1);
                        bool firstChanged = node.FirstChanged;
                        var key = (lane, otherLast);
                        if (next.TryGetValue(key, out var existing)
                            && (existing.Repeats < repeats
                                || (existing.Repeats == repeats
                                    && (existing.HardGaps < hardGaps
                                        || (existing.HardGaps == hardGaps
                                            && (existing.FirstChanged == firstChanged
                                                ? existing.Changes <= changes
                                                : !existing.FirstChanged))))))
                        {
                            continue;
                        }

                        next[key] = new SingleLaneDpNode(lane, otherLast, repeats, hardGaps, firstChanged, changes, node);
                    }
                }

                if (next.Count == 0)
                    return;
                layer = next;
            }

            var best = layer.Values
                .OrderBy(node => node.Repeats + (afterLane == node.Lane ? 1 : 0))
                .ThenBy(node => node.HardGaps)
                .ThenBy(node => node.FirstChanged)
                .ThenBy(node => node.Changes)
                .First();
            int bestRepeats = best.Repeats + (afterLane == best.Lane ? 1 : 0);
            if (bestRepeats > baselineRepeats
                || (bestRepeats == baselineRepeats && !applyOnEqual))
                return;
            if (best.HardGaps > baselineHardGaps)
                return;

            var chosen = new int[count];
            for (int i = count - 1; i >= 0; i--)
            {
                chosen[i] = best.Lane;
                best = best.Parent;
            }

            int conflictsBefore = checkGlobalConflicts ? CountLaneConflicts(objects) : 0;
            int holdOverlapsBefore = checkGlobalConflicts ? CountHoldKeyOverlaps(objects) : 0;
            var originalLanes = new int[count];
            for (int i = 0; i < count; i++)
                originalLanes[i] = objects[singles[start + i].Index].Lane;
            for (int i = 0; i < count; i++)
            {
                int index = singles[start + i].Index;
                if (objects[index].Lane != chosen[i])
                    objects[index] = objects[index].WithLane(chosen[i]);
            }

            if (checkGlobalConflicts
                && (CountLaneConflicts(objects) > conflictsBefore
                    || CountHoldKeyOverlaps(objects) > holdOverlapsBefore))
            {
                for (int i = 0; i < count; i++)
                    objects[singles[start + i].Index] = objects[singles[start + i].Index].WithLane(originalLanes[i]);
            }
        }

        private static bool IsSingleLaneFeasible(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            int lane,
            HashSet<int> movable,
            PlayerConfig config)
        {
            if (config.IsAirLane(lane) != config.IsAirLane(obj.Lane))
                return false;

            for (int i = 0; i < objects.Count; i++)
            {
                if (i == index || movable.Contains(i))
                    continue;

                var other = objects[i];
                if (other.Lane != lane)
                    continue;

                if (Math.Abs(other.StartSec - obj.StartSec) < SameTimeEpsilon)
                    return false;
                if (other.IsHold && RangesOverlap(other.StartSec, other.EndSec, obj.StartSec, obj.EndSec))
                    return false;
                if (other.EndSec <= obj.StartSec && obj.StartSec - other.EndSec < HardMinGapSec - SameTimeEpsilon)
                    return false;
                if (other.StartSec >= obj.StartSec && other.StartSec - obj.EndSec < HardMinGapSec - SameTimeEpsilon)
                    return false;
            }

            return true;
        }

        private static int CountRunHardGaps(List<OsuPlayObject> objects, List<IndexedObject> singles, int start, int count)
        {
            var lastUse = new Dictionary<int, int>();
            int hardGaps = 0;
            for (int i = 0; i < count; i++)
            {
                var obj = objects[singles[start + i].Index];
                if (lastUse.TryGetValue(obj.Lane, out int previous)
                    && obj.StartSec - objects[singles[start + previous].Index].EndSec < HardMinGapSec - SameTimeEpsilon)
                {
                    hardGaps++;
                }

                lastUse[obj.Lane] = i;
            }

            return hardGaps;
        }

        private sealed class SingleLaneDpNode
        {
            internal readonly int Lane;
            internal readonly int OtherLastIndex;
            internal readonly int Repeats;
            internal readonly int HardGaps;
            internal readonly bool FirstChanged;
            internal readonly int Changes;
            internal readonly SingleLaneDpNode Parent;

            internal SingleLaneDpNode(int lane, int otherLastIndex, int repeats, int hardGaps, bool firstChanged, int changes, SingleLaneDpNode parent)
            {
                Lane = lane;
                OtherLastIndex = otherLastIndex;
                Repeats = repeats;
                HardGaps = hardGaps;
                FirstChanged = firstChanged;
                Changes = changes;
                Parent = parent;
            }
        }

        // 单键串的首尾有时同时被两侧和弦夹住：只改单键，无论从哪条轨道开始交替，都会有一端与和弦同轨。
        // 这里在单键收尾优化之后，再尝试调整相邻的两键和弦（只保留或改成同一只手的 12/34），
        // 并把前后单键串和和弦作为一个整体比较。只有整体同轨相邻次数下降、相邻一手双押数量不下降、
        // 也不增加同轨硬冲突时才采用，避免为单键拆掉已经完成的多押编排。
        internal static void CoordinateSingleLaneAndChords(List<OsuPlayObject> objects, PlayerConfig config)
        {
            if (objects.Count < 3 || config.KeyCount < 2)
                return;

            int allowedConflicts = CountLaneConflicts(objects);
            int allowedHoldOverlaps = CountHoldKeyOverlaps(objects);
            for (int pass = 0; pass < 8; pass++)
            {
                var singles = new List<IndexedObject>();
                foreach (var group in objects
                    .Select((Obj, Index) => new IndexedObject(Index, Obj))
                    .GroupBy(x => (int)Math.Round(x.Obj.StartSec * 1000f)))
                {
                    if (group.Count() != 1)
                        continue;
                    var only = group.First();
                    if (only.Obj.IsLocalSwapCandidate)
                        singles.Add(only);
                }

                singles.Sort((a, b) => a.Obj.StartSec.CompareTo(b.Obj.StartSec));
                var presses = BuildPressEvents(objects);
                int currentRepeats = CountFlattenedRepeats(objects);
                int currentOneHandChords = CountOneHandChords(objects, config);
                double currentShortGapPenalty = CountShortGapPenalty(objects, config);
                bool changed = false;
                int runStart = 0;
                for (int i = 1; i <= singles.Count; i++)
                {
                    bool continues = i < singles.Count
                        && config.IsAirLane(singles[i].Obj.Lane) == config.IsAirLane(singles[i - 1].Obj.Lane)
                        && singles[i].Obj.StartSec - singles[i - 1].Obj.StartSec <= SingleLaneRepeatGapSec
                        && !HasPlayerPressBetween(presses, singles[i - 1].Obj.StartSec, singles[i].Obj.StartSec);
                    if (continues)
                        continue;

                    if (i - runStart >= 1
                        && TryCoordinateRun(
                            objects,
                            singles,
                            runStart,
                            i - runStart,
                            allowedConflicts,
                            allowedHoldOverlaps,
                            ref currentRepeats,
                            ref currentOneHandChords,
                            ref currentShortGapPenalty,
                            config))
                    {
                        changed = true;
                    }

                    runStart = i;
                }

                if (!changed)
                    break;
            }
        }

        internal static void OptimizeHoldTailChords(List<OsuPlayObject> objects, PlayerConfig config)
        {
            if (objects.Count < 3)
                return;

            for (int pass = 0; pass < 4; pass++)
            {
                int allowedConflicts = CountLaneConflicts(objects);
                int allowedHoldOverlaps = CountHoldKeyOverlaps(objects);
                int currentRepeats = CountFlattenedRepeats(objects);
                double currentPenalty = CountShortGapPenalty(objects, config);
                bool changed = false;

                int[] tailTimes = objects
                    .Where(o => o.IsHold && o.EndSec > o.StartSec + SameTimeEpsilon)
                    .Select(o => (int)Math.Round(o.EndSec * 1000f))
                    .Distinct()
                    .OrderBy(t => t)
                    .ToArray();
                foreach (int tailTimeMs in tailTimes)
                {
                    var tail = objects.First(o =>
                        o.IsHold
                        && (int)Math.Round(o.EndSec * 1000f) == tailTimeMs);
                    var tailProbe = new IndexedObject(
                        -1,
                        new OsuPlayObject(tail.Lane, tail.EndSec, tail.EndSec, false));
                    var options = BuildBoundaryOptions(objects, tailProbe, tail.EndSec, false, config);

                    var bestChanges = new Dictionary<int, int>();
                    int bestRepeats = currentRepeats;
                    double bestPenalty = currentPenalty;
                    foreach (var option in options)
                    {
                        if (option.Indices.Length == 0)
                            continue;
                        var original = option.Indices.ToDictionary(index => index, index => objects[index].Lane);
                        ApplyBoundaryOption(objects, option);

                        int repeats = CountFlattenedRepeats(objects);
                        double penalty = CountShortGapPenalty(objects, config);
                        int conflicts = CountLaneConflicts(objects);
                        int holdOverlaps = CountHoldKeyOverlaps(objects);
                        bool improves = conflicts <= allowedConflicts
                            && holdOverlaps <= allowedHoldOverlaps
                            && (repeats < currentRepeats
                                || (repeats == currentRepeats && penalty < currentPenalty - 0.0001));
                        if (improves
                            && (repeats < bestRepeats
                                || (repeats == bestRepeats && penalty < bestPenalty - 0.0001)))
                        {
                            bestChanges = option.Indices
                                .Where(index => objects[index].Lane != original[index])
                                .ToDictionary(index => index, index => objects[index].Lane);
                            bestRepeats = repeats;
                            bestPenalty = penalty;
                        }

                        foreach (var pair in original)
                            objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
                    }

                    if (bestChanges.Count > 0)
                    {
                        foreach (var pair in bestChanges)
                            objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
                        currentRepeats = bestRepeats;
                        currentPenalty = bestPenalty;
                        changed = true;
                    }
                }

                if (!changed)
                    break;
            }
        }

        private static bool TryCoordinateRun(
            List<OsuPlayObject> objects,
            List<IndexedObject> singles,
            int start,
            int count,
            int allowedConflicts,
            int allowedHoldOverlaps,
            ref int currentRepeats,
            ref int currentOneHandChords,
            ref double currentShortGapPenalty,
            PlayerConfig config)
        {
            float firstTime = singles[start].Obj.StartSec;
            float lastTime = singles[start + count - 1].Obj.StartSec;
            var presses = BuildPressEvents(objects);

            PressEvent? previousPress = null;
            foreach (var press in presses)
            {
                if (press.TimeSec < firstTime - SameTimeEpsilon)
                    previousPress = press;
                else
                    break;
            }

            PressEvent? nextPress = null;
            foreach (var press in presses)
            {
                if (press.TimeSec > lastTime + SameTimeEpsilon)
                {
                    nextPress = press;
                    break;
                }
            }

            PressEvent? beforeEvent = previousPress;
            if (previousPress.HasValue)
            {
                foreach (var press in presses)
                {
                    if (press.IsHoldEnd
                        && Math.Abs(press.TimeSec - previousPress.Value.TimeSec) < SameTimeEpsilon
                        && config.IsAirLane(press.Lane) == config.IsAirLane(singles[start].Obj.Lane))
                    {
                        beforeEvent = press;
                        if (press.Lane == singles[start].Obj.Lane)
                            break;
                    }
                }
            }

            var beforeOptions = BuildBoundaryOptionsForEvent(
                objects,
                beforeEvent,
                firstTime,
                true,
                config);
            var afterOptions = BuildBoundaryOptionsForEvent(
                objects,
                nextPress,
                lastTime,
                false,
                config);

            var bestChanges = new Dictionary<int, int>();
            int bestRepeats = currentRepeats;
            int bestOneHandChords = currentOneHandChords;
            double bestShortGapPenalty = currentShortGapPenalty;
            int bestChangesCount = int.MaxValue;

            foreach (var before in beforeOptions)
            {
                foreach (var after in afterOptions)
                {
                    var affected = new Dictionary<int, int>();
                    for (int i = 0; i < count; i++)
                        affected[singles[start + i].Index] = objects[singles[start + i].Index].Lane;
                    foreach (int index in before.Indices)
                        affected[index] = objects[index].Lane;
                    foreach (int index in after.Indices)
                        affected[index] = objects[index].Lane;

                    ApplyBoundaryOption(objects, before);
                    ApplyBoundaryOption(objects, after);
                    TryAlternateSingleLaneRun(
                        objects,
                        singles,
                        start,
                        count,
                        before.BoundaryLane,
                        after.BoundaryLane,
                        config,
                        strictFeasibility: true,
                        applyOnEqual: true,
                        checkGlobalConflicts: false);

                    var candidateChanges = new Dictionary<int, int>();
                    foreach (int index in affected.Keys)
                    {
                        if (objects[index].Lane != affected[index])
                            candidateChanges[index] = objects[index].Lane;
                    }

                    if (candidateChanges.Count == 0)
                    {
                        foreach (var pair in affected)
                            objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
                        continue;
                    }

                    int repeats = CountFlattenedRepeats(objects);
                    int oneHandChords = currentOneHandChords;
                    double shortGapPenalty = currentShortGapPenalty;
                    bool improves = false;
                    if (repeats < currentRepeats
                        && CountLaneConflicts(objects) <= allowedConflicts
                        && CountHoldKeyOverlaps(objects) <= allowedHoldOverlaps)
                    {
                        oneHandChords = CountOneHandChords(objects, config);
                        shortGapPenalty = CountShortGapPenalty(objects, config);
                        improves = true;
                    }
                    else if (repeats == currentRepeats
                        && CountLaneConflicts(objects) <= allowedConflicts
                        && CountHoldKeyOverlaps(objects) <= allowedHoldOverlaps)
                    {
                        shortGapPenalty = CountShortGapPenalty(objects, config);
                        if (shortGapPenalty < currentShortGapPenalty - 0.0001)
                        {
                            oneHandChords = CountOneHandChords(objects, config);
                            improves = true;
                        }
                    }

                    bool better = false;
                    if (improves)
                    {
                        if (repeats < bestRepeats)
                            better = true;
                        else if (repeats == bestRepeats)
                        {
                            if (shortGapPenalty < bestShortGapPenalty - 0.0001)
                                better = true;
                            else if (Math.Abs(shortGapPenalty - bestShortGapPenalty) <= 0.0001)
                            {
                                if (oneHandChords > bestOneHandChords)
                                    better = true;
                                else if (oneHandChords == bestOneHandChords
                                    && candidateChanges.Count < bestChangesCount)
                                    better = true;
                            }
                        }
                    }
                    if (better)
                    {
                        bestChanges = candidateChanges;
                        bestRepeats = repeats;
                        bestOneHandChords = oneHandChords;
                        bestShortGapPenalty = shortGapPenalty;
                        bestChangesCount = candidateChanges.Count;
                    }

                    foreach (var pair in affected)
                        objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
                }
            }

            if (bestChanges.Count == 0)
                return false;

            foreach (var pair in bestChanges)
                objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
            currentRepeats = bestRepeats;
            currentOneHandChords = bestOneHandChords;
            currentShortGapPenalty = bestShortGapPenalty;
            return true;
        }

        private static void ApplyBoundaryOption(List<OsuPlayObject> objects, BoundaryChordOption option)
        {
            for (int i = 0; i < option.Indices.Length; i++)
            {
                int index = option.Indices[i];
                objects[index] = objects[index].WithLane(option.Lanes[i]);
            }
        }

        private static List<BoundaryChordOption> BuildBoundaryOptionsForEvent(
            List<OsuPlayObject> objects,
            PressEvent? press,
            float runTime,
            bool before,
            PlayerConfig config)
        {
            if (press.HasValue && press.Value.IsHoldEnd)
            {
                float gap = before
                    ? runTime - press.Value.TimeSec
                    : press.Value.TimeSec - runTime;
                var fixedResult = new List<BoundaryChordOption>
                {
                    BoundaryChordOption.Fixed(gap <= SingleLaneBoundarySec ? press.Value.Lane : -1),
                };
                return fixedResult;
            }

            if (!press.HasValue)
                return BuildBoundaryOptions(objects, null, runTime, before, config);
            return BuildBoundaryOptions(
                objects,
                new IndexedObject(press.Value.Index, objects[press.Value.Index]),
                runTime,
                before,
                config);
        }

        private static List<BoundaryChordOption> BuildBoundaryOptions(
            List<OsuPlayObject> objects,
            IndexedObject? press,
            float runTime,
            bool before,
            PlayerConfig config)
        {
            var result = new List<BoundaryChordOption>();
            if (!press.HasValue || Math.Abs(runTime - press.Value.Obj.StartSec) > SingleLaneBoundarySec)
            {
                result.Add(BoundaryChordOption.Fixed(-1));
                return result;
            }

            int groupMs = (int)Math.Round(press.Value.Obj.StartSec * 1000f);
            var group = objects
                .Select((Obj, Index) => new IndexedObject(Index, Obj))
                .Where(x => (int)Math.Round(x.Obj.StartSec * 1000f) == groupMs
                    && (x.Obj.Kind is OsuPlayObjectKind.RegularTap or OsuPlayObjectKind.BossTap or OsuPlayObjectKind.Hold))
                .ToList();
            if (group.Count == 0)
            {
                result.Add(BoundaryChordOption.Fixed(-1));
                return result;
            }

            if (group.Count != 2)
            {
                int fixedLane = before ? group.Max(x => x.Obj.Lane) : group.Min(x => x.Obj.Lane);
                result.Add(BoundaryChordOption.Fixed(fixedLane));
                return result;
            }

            int[] indices = group.Select(x => x.Index).ToArray();
            int[] currentLanes = group.Select(x => x.Obj.Lane).ToArray();
            if (group.Any(x => !x.Obj.IsLocalSwapCandidate))
            {
                // 长按与一个普通点击同时开始时，长按所在轨道不能动，但可以调整另一只手/同侧的那一个点击。
                var adjustable = group.Where(x => x.Obj.IsLocalSwapCandidate).ToList();
                var holding = group.Where(x => x.Obj.Kind == OsuPlayObjectKind.Hold).ToList();
                if (adjustable.Count != 1 || holding.Count != 1)
                {
                    result.Add(new BoundaryChordOption(
                        indices,
                        currentLanes,
                        before ? currentLanes.Max() : currentLanes.Min()));
                    return result;
                }

                int movableIndex = adjustable[0].Index;
                int movablePosition = Array.IndexOf(indices, movableIndex);
                int[] options = config.LaneIndexesFor(config.IsAirLane(adjustable[0].Obj.Lane) ? LanePosture.Air : LanePosture.Ground);
                foreach (int lane in options)
                {
                    if (holding[0].Obj.Lane == lane)
                        continue;
                    int[] lanes = (int[])currentLanes.Clone();
                    lanes[movablePosition] = lane;
                    if (!result.Any(o => o.Indices.SequenceEqual(indices) && o.Lanes.SequenceEqual(lanes)))
                        result.Add(new BoundaryChordOption(indices, lanes, before ? lanes.Max() : lanes.Min()));
                }

                if (result.Count == 0)
                    result.Add(BoundaryChordOption.Fixed(before ? currentLanes.Max() : currentLanes.Min()));
                return result;
            }

            bool[] air = group.Select(x => config.IsAirLane(x.Obj.Lane)).ToArray();
            if (air.Count(x => x) != 1)
            {
                result.Add(new BoundaryChordOption(
                    indices,
                    currentLanes,
                    before ? currentLanes.Max() : currentLanes.Min()));
                return result;
            }

            var candidates = new List<int[]> { currentLanes };
            var pairs = new List<(int AirLane, int GroundLane)>
            {
                (1, 2),
                (4, 3),
            };
            // 只有孤立的一手双押（所在连续和弦段里，同一只手没有第二次一手双押）才允许拆成跨手。
            // 已经形成 2 次及以上连续一手双押的段落继续保护，优先维持相邻轨道编排。
            if (!IsOneHandChordProtected(objects, groupMs, config))
            {
                pairs.Add((1, 3));
                pairs.Add((4, 2));
            }

            foreach (var pair in pairs)
            {
                int[] lanes = new int[group.Count];
                for (int i = 0; i < group.Count; i++)
                    lanes[i] = air[i] ? pair.AirLane : pair.GroundLane;
                if (!candidates.Any(c => c.SequenceEqual(lanes)))
                    candidates.Add(lanes);
            }

            foreach (int[] lanes in candidates)
                result.Add(new BoundaryChordOption(indices, lanes, before ? lanes.Max() : lanes.Min()));
            return result;
        }

        private static bool IsOneHandChordProtected(List<OsuPlayObject> objects, int groupMs, PlayerConfig config)
        {
            var chords = objects
                .Where(o => o.IsLocalSwapCandidate)
                .GroupBy(o => (int)Math.Round(o.StartSec * 1000f))
                .Where(g => g.Count() == 2)
                .OrderBy(g => g.Key)
                .ToList();
            int position = chords.FindIndex(g => g.Key == groupMs);
            if (position < 0)
                return false;

            int side = config.IsLeftSide(chords[position].First().Lane) ? 1 : -1;
            if (!chords[position].All(o => config.IsLeftSide(o.Lane) == (side > 0)))
                return false;

            int first = position;
            while (first > 0 && chords[first].Key - chords[first - 1].Key <= SegmentGapSec * 1000f)
                first--;
            int last = position;
            while (last + 1 < chords.Count && chords[last + 1].Key - chords[last].Key <= SegmentGapSec * 1000f)
                last++;

            int sameSideCount = 0;
            for (int i = first; i <= last; i++)
            {
                var chord = chords[i];
                if (chord.All(o => config.IsLeftSide(o.Lane) == (side > 0)))
                    sameSideCount++;
            }

            return sameSideCount >= 2;
        }

        private static int CountFlattenedRepeats(List<OsuPlayObject> objects)
        {
            var presses = BuildPressEvents(objects);
            int repeats = 0;
            List<PressEvent> previousGroup = null;
            float previousTime = float.NegativeInfinity;
            foreach (var group in presses
                .GroupBy(p => (int)Math.Round(p.TimeSec * 1000f))
                .OrderBy(g => g.Key))
            {
                var currentGroup = group.ToList();
                float currentTime = currentGroup[0].TimeSec;
                foreach (var laneEvents in currentGroup.GroupBy(p => p.Lane))
                    repeats += Math.Max(0, laneEvents.Count() - 1);

                if (previousGroup != null && currentTime - previousTime <= SingleLaneBoundarySec)
                {
                    var previousByLane = previousGroup.GroupBy(p => p.Lane).ToDictionary(g => g.Key, g => g.ToList());
                    var currentByLane = currentGroup.GroupBy(p => p.Lane).ToDictionary(g => g.Key, g => g.ToList());
                    foreach (int lane in previousByLane.Keys.Intersect(currentByLane.Keys))
                    {
                        var previousLaneEvents = previousByLane[lane];
                        var currentLaneEvents = currentByLane[lane];
                        bool sameHoldOnly = previousLaneEvents.Count == 1
                            && currentLaneEvents.Count == 1
                            && previousLaneEvents[0].Index == currentLaneEvents[0].Index
                            && !previousLaneEvents[0].IsHoldEnd
                            && currentLaneEvents[0].IsHoldEnd;
                        if (!sameHoldOnly)
                            repeats++;
                    }
                }

                previousGroup = currentGroup;
                previousTime = currentTime;
            }

            return repeats;
        }

        private static List<PressEvent> BuildPressEvents(List<OsuPlayObject> objects)
        {
            var presses = new List<PressEvent>();
            for (int index = 0; index < objects.Count; index++)
            {
                var obj = objects[index];
                if (obj.Kind is not (OsuPlayObjectKind.RegularTap or OsuPlayObjectKind.BossTap or OsuPlayObjectKind.Hold))
                    continue;
                presses.Add(new PressEvent(obj.StartSec, obj.Lane, index, false));
                if (obj.IsHold && obj.EndSec > obj.StartSec + SameTimeEpsilon)
                    presses.Add(new PressEvent(obj.EndSec, obj.Lane, index, true));
            }

            return presses
                .OrderBy(p => p.TimeSec)
                .ThenBy(p => p.Lane)
                .ThenBy(p => p.IsHoldEnd)
                .ToList();
        }

        private static bool HasPlayerPressBetween(List<PressEvent> presses, float first, float second)
        {
            foreach (var press in presses)
            {
                if (press.TimeSec <= first + SameTimeEpsilon)
                    continue;
                if (press.TimeSec >= second - SameTimeEpsilon)
                    return false;
                return true;
            }

            return false;
        }

        private readonly struct PressEvent
        {
            internal readonly float TimeSec;
            internal readonly int Lane;
            internal readonly int Index;
            internal readonly bool IsHoldEnd;

            internal PressEvent(float timeSec, int lane, int index, bool isHoldEnd)
            {
                TimeSec = timeSec;
                Lane = lane;
                Index = index;
                IsHoldEnd = isHoldEnd;
            }
        }

        private static double CountShortGapPenalty(List<OsuPlayObject> objects, PlayerConfig config)
        {
            double penalty = 0;
            foreach (var laneGroup in objects
                .Where(o => o.Kind is OsuPlayObjectKind.RegularTap or OsuPlayObjectKind.BossTap or OsuPlayObjectKind.Hold)
                .GroupBy(o => o.Lane))
            {
                var ordered = laneGroup.OrderBy(o => o.StartSec).ToList();
                for (int i = 1; i < ordered.Count; i++)
                {
                    float gap = ordered[i].StartSec - ordered[i - 1].EndSec;
                    if (gap < config.ShortGapTargetSec)
                        penalty += config.ShortGapTargetSec - gap;
                }
            }

            return penalty;
        }

        private static int CountOneHandChords(List<OsuPlayObject> objects, PlayerConfig config)
        {
            int count = 0;
            foreach (var group in objects
                .Where(o => o.IsLocalSwapCandidate)
                .GroupBy(o => (int)Math.Round(o.StartSec * 1000f)))
            {
                if (group.Count() != 2)
                    continue;
                bool? side = null;
                bool oneHand = true;
                foreach (var obj in group)
                {
                    bool left = config.IsLeftSide(obj.Lane);
                    if (side.HasValue && side.Value != left)
                    {
                        oneHand = false;
                        break;
                    }

                    side = left;
                }

                if (oneHand)
                    count++;
            }

            return count;
        }

        private static int CountHoldKeyOverlaps(List<OsuPlayObject> objects)
        {
            int overlaps = 0;
            for (int i = 0; i < objects.Count; i++)
            {
                var hold = objects[i];
                if (!hold.IsHold || hold.EndSec <= hold.StartSec + SameTimeEpsilon)
                    continue;
                for (int j = 0; j < objects.Count; j++)
                {
                    if (i == j)
                        continue;
                    var other = objects[j];
                    if (other.Lane != hold.Lane)
                        continue;

                    if (other.StartSec > hold.StartSec + SameTimeEpsilon
                        && other.StartSec < hold.EndSec - SameTimeEpsilon)
                    {
                        overlaps++;
                    }
                    else if (Math.Abs(other.StartSec - hold.StartSec) < SameTimeEpsilon)
                    {
                        overlaps++;
                    }
                    else if (other.IsHold
                        && other.StartSec < hold.EndSec - SameTimeEpsilon
                        && other.EndSec > hold.StartSec + SameTimeEpsilon)
                    {
                        overlaps++;
                    }
                }
            }

            return overlaps;
        }

        private static int CountLaneConflicts(List<OsuPlayObject> objects)
        {
            int conflicts = 0;
            foreach (var group in objects
                .OrderBy(o => o.Lane)
                .ThenBy(o => o.StartSec)
                .GroupBy(o => o.Lane))
            {
                var ordered = group.ToList();
                for (int i = 1; i < ordered.Count; i++)
                {
                    var previous = ordered[i - 1];
                    var current = ordered[i];
                    if (Math.Abs(current.StartSec - previous.StartSec) < SameTimeEpsilon
                        || previous.EndSec > current.StartSec + SameTimeEpsilon
                        || current.StartSec - previous.EndSec < HardMinGapSec - SameTimeEpsilon)
                    {
                        conflicts++;
                    }
                }
            }

            return conflicts;
        }

        private sealed class BoundaryChordOption
        {
            internal readonly int[] Indices;
            internal readonly int[] Lanes;
            internal readonly int BoundaryLane;

            internal BoundaryChordOption(int[] indices, int[] lanes, int boundaryLane)
            {
                Indices = indices;
                Lanes = lanes;
                BoundaryLane = boundaryLane;
            }

            private BoundaryChordOption(int boundaryLane)
            {
                Indices = Array.Empty<int>();
                Lanes = Array.Empty<int>();
                BoundaryLane = boundaryLane;
            }

            internal static BoundaryChordOption Fixed(int boundaryLane)
            {
                return new BoundaryChordOption(boundaryLane);
            }
        }

        private static int RepairShortGaps(List<OsuPlayObject> objects, PlayerConfig config)
        {
            var windows = FindShortGapWindows(objects, config);
            if (windows.Count == 0)
                return 0;

            var segments = BuildRepairSegments(objects, windows, config);

            int repaired = 0;
            foreach (var segment in segments)
            {
                if (TryRepairShortGapSegment(objects, segment, config))
                    repaired++;
            }

            return repaired;
        }

        private static List<RepairWindow> FindShortGapWindows(List<OsuPlayObject> objects, PlayerConfig config)
        {
            var windows = new List<RepairWindow>();
            var indexed = objects
                .Select((Obj, Index) => new IndexedObject(Index, Obj))
                .OrderBy(x => x.Obj.Lane)
                .ThenBy(x => x.Obj.StartSec)
                .ToList();

            foreach (var laneGroup in indexed.GroupBy(x => x.Obj.Lane))
            {
                var ordered = laneGroup.ToList();
                for (int i = 1; i < ordered.Count; i++)
                {
                    var previous = ordered[i - 1];
                    var current = ordered[i];
                    float gap = current.Obj.StartSec - previous.Obj.EndSec;
                    if (gap >= config.ShortGapTargetSec)
                        continue;
                    if (!previous.Obj.IsLocalSwapCandidate && !current.Obj.IsLocalSwapCandidate)
                        continue;

                    windows.Add(new RepairWindow(
                        Math.Min(previous.Obj.StartSec, current.Obj.StartSec),
                        Math.Max(previous.Obj.StartSec, current.Obj.StartSec)));
                }
            }

            return windows;
        }

        private static List<RepairSegment> BuildRepairSegments(List<OsuPlayObject> objects, List<RepairWindow> windows, PlayerConfig config)
        {
            var movable = objects
                .Select((Obj, Index) => new IndexedObject(Index, Obj))
                .Where(x => x.Obj.IsLocalSwapCandidate)
                .OrderBy(x => x.Obj.StartSec)
                .ThenBy(x => x.Index)
                .ToList();

            if (movable.Count < 2)
                return new List<RepairSegment>();

            const float maxSegmentSec = 3.0f;
            var raw = new List<RepairWindow>();
            foreach (var window in windows)
            {
                float start = window.StartSec - config.ShortGapSegmentPaddingSec;
                float end = window.EndSec + config.ShortGapSegmentPaddingSec;
                int first = movable.FindIndex(x => x.Obj.StartSec >= start);
                if (first < 0)
                    continue;

                int last = first;
                while (last + 1 < movable.Count && movable[last + 1].Obj.StartSec <= end)
                    last++;

                while (first > 0
                    && movable[first].Obj.StartSec - movable[first - 1].Obj.StartSec <= config.ShortGapSegmentBreakSec
                    && movable[last].Obj.StartSec - movable[first - 1].Obj.StartSec <= maxSegmentSec)
                {
                    first--;
                }

                while (last + 1 < movable.Count
                    && movable[last + 1].Obj.StartSec - movable[last].Obj.StartSec <= config.ShortGapSegmentBreakSec
                    && movable[last + 1].Obj.StartSec - movable[first].Obj.StartSec <= maxSegmentSec)
                {
                    last++;
                }

                raw.Add(new RepairWindow(movable[first].Obj.StartSec, movable[last].Obj.StartSec));
            }

            if (raw.Count == 0)
                return new List<RepairSegment>();

            raw.Sort((a, b) => a.StartSec.CompareTo(b.StartSec));
            var merged = new List<RepairWindow>();
            RepairWindow current = raw[0];
            for (int i = 1; i < raw.Count; i++)
            {
                var next = raw[i];
                if (next.StartSec <= current.EndSec + 0.05f)
                    current = new RepairWindow(current.StartSec, Math.Max(current.EndSec, next.EndSec));
                else
                {
                    merged.Add(current);
                    current = next;
                }
            }

            merged.Add(current);

            var segments = new List<RepairSegment>();
            foreach (var range in merged)
            {
                var indices = movable
                    .Where(x => x.Obj.StartSec >= range.StartSec - SameTimeEpsilon && x.Obj.StartSec <= range.EndSec + SameTimeEpsilon)
                    .Select(x => x.Index)
                    .Distinct()
                    .ToList();

                if (indices.Count >= 2)
                    segments.Add(new RepairSegment(range.StartSec, range.EndSec, indices));
            }

            return segments;
        }

        private static bool TryRepairShortGapSegment(List<OsuPlayObject> objects, RepairSegment segment, PlayerConfig config)
        {
            var baseline = EvaluateShortGapSegment(objects, null, segment, config);
            if (baseline.Valid && baseline.ShortGapCount == 0)
                return false;

            Dictionary<int, int> bestMap = null;
            ShortGapScore bestScore = default;
            bool hasBest = false;

            foreach (bool preferLeftTie in new[] { true, false })
            {
                if (!TryBuildShortGapCandidate(objects, segment, config, preferLeftTie, out var candidateMap))
                    continue;

                var candidateScore = EvaluateShortGapSegment(objects, candidateMap, segment, config);
                if (!IsBetterRepair(candidateScore, hasBest ? bestScore : baseline))
                    continue;

                bestMap = candidateMap;
                bestScore = candidateScore;
                hasBest = true;
            }

            if (!hasBest || !IsBetterRepair(bestScore, baseline))
                return false;

            foreach (var pair in bestMap)
            {
                if (objects[pair.Key].Lane != pair.Value)
                    objects[pair.Key] = objects[pair.Key].WithLane(pair.Value);
            }

            return true;
        }

        private static bool TryBuildShortGapCandidate(
            List<OsuPlayObject> objects,
            RepairSegment segment,
            PlayerConfig config,
            bool preferLeftTie,
            out Dictionary<int, int> map)
        {
            map = new Dictionary<int, int>();
            var movable = segment.Indices.ToHashSet();
            var activeMap = config.AllLaneIndexes.ToDictionary(lane => lane, lane => lane);
            var chords = BuildChordsForIndices(objects, segment.Indices, config.OptimizerChordWindowSec);

            foreach (var chord in chords)
            {
                var usedInChord = new HashSet<int>();
                var ordered = chord.Indices
                    .OrderByDescending(index => CurrentLanePressure(objects, index, config))
                    .ThenBy(index => objects[index].AllowsAnyPosture ? 1 : 0)
                    .ThenBy(index => objects[index].Lane)
                    .ToList();

                foreach (int index in ordered)
                {
                    var obj = objects[index];
                    int lane = ChooseShortGapLane(objects, obj, index, usedInChord, movable, map, activeMap, config, preferLeftTie);
                    if (lane <= 0)
                        return false;

                    map[index] = lane;
                    usedInChord.Add(lane);

                    if (!obj.AllowsAnyPosture)
                        ContinueSwap(activeMap, obj.Lane, lane);
                }
            }

            return map.Count > 0;
        }

        private static List<Chord> BuildChordsForIndices(List<OsuPlayObject> objects, List<int> indices, float windowSec)
        {
            var ordered = indices
                .OrderBy(index => objects[index].StartSec)
                .ThenBy(index => index)
                .ToList();

            var chords = new List<Chord>();
            Chord current = null;
            foreach (int index in ordered)
            {
                var obj = objects[index];
                if (current == null || obj.StartSec - current.TimeSec > windowSec)
                {
                    current = new Chord(obj.StartSec);
                    chords.Add(current);
                }

                current.Indices.Add(index);
            }

            return chords;
        }

        private static int ChooseShortGapLane(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            HashSet<int> usedInChord,
            HashSet<int> movable,
            Dictionary<int, int> map,
            Dictionary<int, int> activeMap,
            PlayerConfig config,
            bool preferLeftTie)
        {
            int activeLane = activeMap.TryGetValue(obj.Lane, out int mappedLane) ? mappedLane : obj.Lane;
            int[] laneOrder = ShortGapLaneCandidates(obj, activeLane, config);
            int bestLane = 0;
            double bestScore = double.NegativeInfinity;

            foreach (int lane in laneOrder)
            {
                if (!IsLaneAvailable(objects, obj, index, lane, usedInChord, movable, map, config))
                    continue;

                double score = ShortGapLaneScore(objects, obj, index, lane, movable, map, activeLane, config, preferLeftTie);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestLane = lane;
                }
            }

            return bestLane;
        }

        private static int[] ShortGapLaneCandidates(OsuPlayObject obj, int activeLane, PlayerConfig config)
        {
            IEnumerable<int> lanes = obj.AllowsAnyPosture
                ? config.AllLaneIndexes
                : config.AllLaneIndexes.Where(lane => config.IsAirLane(lane) == config.IsAirLane(obj.Lane));

            return lanes
                .OrderBy(lane => lane == activeLane ? 0 : 1)
                .ThenBy(lane => Math.Abs(config.LaneToX(lane) - config.LaneToX(activeLane)))
                .ThenBy(lane => config.LaneToX(lane))
                .ToArray();
        }

        private static double ShortGapLaneScore(
            List<OsuPlayObject> objects,
            OsuPlayObject obj,
            int index,
            int lane,
            HashSet<int> movable,
            Dictionary<int, int> map,
            int activeLane,
            PlayerConfig config,
            bool preferLeftTie)
        {
            float previousEnd = float.MinValue;
            float nextStart = float.MaxValue;
            for (int i = 0; i < objects.Count; i++)
            {
                if (i == index)
                    continue;
                if (movable.Contains(i) && !map.ContainsKey(i))
                    continue;

                var other = objects[i];
                if (FinalLane(other, i, map) != lane)
                    continue;

                if (other.EndSec <= obj.StartSec)
                    previousEnd = Math.Max(previousEnd, other.EndSec);
                if (other.StartSec >= obj.StartSec)
                    nextStart = Math.Min(nextStart, other.StartSec);
            }

            float previousGap = previousEnd == float.MinValue ? config.ShortGapTargetSec : obj.StartSec - previousEnd;
            float nextGap = nextStart == float.MaxValue ? config.ShortGapTargetSec : nextStart - obj.StartSec;
            float minGap = Math.Min(previousGap, nextGap);
            double score = Math.Min(minGap, config.ShortGapTargetSec) * 10.0;
            if (minGap < config.ShortGapTargetSec)
                score -= (config.ShortGapTargetSec - minGap) * 60.0;
            if (minGap < config.ShortGapHardMinSec)
                score -= 1000.0;
            if (lane == activeLane)
                score += 0.08;
            if (lane == obj.Lane)
                score += 0.02;
            if (config.IsLeftSide(lane) == preferLeftTie)
                score += 0.005;

            return score;
        }

        private static float CurrentLanePressure(List<OsuPlayObject> objects, int index, PlayerConfig config)
        {
            var obj = objects[index];
            float previousEnd = float.MinValue;
            float nextStart = float.MaxValue;
            for (int i = 0; i < objects.Count; i++)
            {
                if (i == index || objects[i].Lane != obj.Lane)
                    continue;

                if (objects[i].EndSec <= obj.StartSec)
                    previousEnd = Math.Max(previousEnd, objects[i].EndSec);
                if (objects[i].StartSec >= obj.StartSec)
                    nextStart = Math.Min(nextStart, objects[i].StartSec);
            }

            float previousGap = previousEnd == float.MinValue ? config.ShortGapTargetSec : obj.StartSec - previousEnd;
            float nextGap = nextStart == float.MaxValue ? config.ShortGapTargetSec : nextStart - obj.StartSec;
            return Math.Max(0, config.ShortGapTargetSec - Math.Min(previousGap, nextGap));
        }

        private static void ContinueSwap(Dictionary<int, int> activeMap, int originalLane, int chosenLane)
        {
            int currentLane = activeMap.TryGetValue(originalLane, out int current) ? current : originalLane;
            if (currentLane == chosenLane)
                return;

            int otherOriginal = 0;
            foreach (var pair in activeMap)
            {
                if (pair.Value == chosenLane)
                {
                    otherOriginal = pair.Key;
                    break;
                }
            }

            activeMap[originalLane] = chosenLane;
            if (otherOriginal > 0 && otherOriginal != originalLane)
                activeMap[otherOriginal] = currentLane;
        }

        private static ShortGapScore EvaluateShortGapSegment(List<OsuPlayObject> objects, Dictionary<int, int> map, RepairSegment segment, PlayerConfig config)
        {
            map ??= new Dictionary<int, int>();
            var segmentSet = segment.Indices.ToHashSet();
            float contextStart = segment.StartSec - config.ShortGapSegmentPaddingSec;
            float contextEnd = segment.EndSec + config.ShortGapSegmentPaddingSec;
            var contextObjects = objects
                .Select((Obj, Index) => new ArrangedObject(Index, Obj, FinalLane(Obj, Index, map)))
                .Where(x => x.Obj.EndSec >= contextStart && x.Obj.StartSec <= contextEnd)
                .ToList();

            foreach (var arranged in contextObjects)
            {
                if (arranged.Obj.IsLocalSwapCandidate
                    && !arranged.Obj.AllowsAnyPosture
                    && config.IsAirLane(arranged.Lane) != config.IsAirLane(arranged.Obj.Lane))
                {
                    return ShortGapScore.Invalid;
                }
            }

            for (int i = 0; i < contextObjects.Count; i++)
            {
                var a = contextObjects[i];
                for (int j = i + 1; j < contextObjects.Count; j++)
                {
                    var b = contextObjects[j];
                    if (a.Lane != b.Lane)
                        continue;

                    if (Math.Abs(a.Obj.StartSec - b.Obj.StartSec) < SameTimeEpsilon)
                        return ShortGapScore.Invalid;
                    if ((a.Obj.IsHold || b.Obj.IsHold) && RangesOverlap(a.Obj.StartSec, a.Obj.EndSec, b.Obj.StartSec, b.Obj.EndSec))
                        return ShortGapScore.Invalid;
                }
            }

            double score = 0;
            int shortGapCount = 0;
            float minGap = float.MaxValue;

            foreach (var laneGroup in contextObjects.GroupBy(x => x.Lane))
            {
                var ordered = laneGroup.OrderBy(x => x.Obj.StartSec).ToList();
                for (int i = 1; i < ordered.Count; i++)
                {
                    float gap = ordered[i].Obj.StartSec - ordered[i - 1].Obj.EndSec;
                    bool relevant = segmentSet.Contains(ordered[i].Index) || segmentSet.Contains(ordered[i - 1].Index);
                    if (!relevant)
                        continue;
                    if (gap < config.ShortGapHardMinSec - SameTimeEpsilon)
                        return ShortGapScore.Invalid;

                    minGap = Math.Min(minGap, gap);
                    score += Math.Min(gap, config.ShortGapTargetSec) * 12.0;
                    if (gap < config.ShortGapTargetSec)
                    {
                        shortGapCount++;
                        score -= (config.ShortGapTargetSec - gap) * 80.0;
                    }
                }
            }

            int left = 0;
            int right = 0;
            foreach (int index in segment.Indices)
            {
                if (config.IsLeftSide(FinalLane(objects[index], index, map)))
                    left++;
                else
                    right++;
            }

            score -= Math.Abs(left - right) * 0.08;
            foreach (var pair in map)
            {
                if (objects[pair.Key].Lane != pair.Value)
                    score -= 0.03;
            }

            if (minGap == float.MaxValue)
                minGap = config.ShortGapTargetSec;

            return new ShortGapScore(true, score, shortGapCount, minGap);
        }

        private static bool IsBetterRepair(ShortGapScore candidate, ShortGapScore baseline)
        {
            if (!candidate.Valid)
                return false;
            if (!baseline.Valid)
                return true;
            if (candidate.ShortGapCount < baseline.ShortGapCount)
                return candidate.Score >= baseline.Score - 1.0;
            if (candidate.ShortGapCount == baseline.ShortGapCount
                && candidate.MinGap > baseline.MinGap + 0.015f)
            {
                return candidate.Score > baseline.Score + 0.05;
            }

            return candidate.Score > baseline.Score + 0.35;
        }

        private readonly struct IndexedObject
        {
            internal readonly int Index;
            internal readonly OsuPlayObject Obj;

            internal IndexedObject(int index, OsuPlayObject obj)
            {
                Index = index;
                Obj = obj;
            }
        }

        private readonly struct ArrangedObject
        {
            internal readonly int Index;
            internal readonly OsuPlayObject Obj;
            internal readonly int Lane;

            internal ArrangedObject(int index, OsuPlayObject obj, int lane)
            {
                Index = index;
                Obj = obj;
                Lane = lane;
            }
        }

        private sealed class Chord
        {
            internal readonly float TimeSec;
            internal readonly List<int> Indices = new();

            internal Chord(float timeSec)
            {
                TimeSec = timeSec;
            }

            internal bool IsTrigger(PlayerConfig config)
            {
                return Indices.Count >= config.OptimizerMinTriggerChordCount;
            }
        }

        private readonly struct RepairWindow
        {
            internal readonly float StartSec;
            internal readonly float EndSec;

            internal RepairWindow(float startSec, float endSec)
            {
                StartSec = startSec;
                EndSec = endSec;
            }
        }

        private sealed class RepairSegment
        {
            internal readonly float StartSec;
            internal readonly float EndSec;
            internal readonly List<int> Indices;

            internal RepairSegment(float startSec, float endSec, List<int> indices)
            {
                StartSec = startSec;
                EndSec = endSec;
                Indices = indices;
            }
        }

        private readonly struct ShortGapScore
        {
            internal static readonly ShortGapScore Invalid = new(false, double.NegativeInfinity, int.MaxValue, 0);

            internal readonly bool Valid;
            internal readonly double Score;
            internal readonly int ShortGapCount;
            internal readonly float MinGap;

            internal ShortGapScore(bool valid, double score, int shortGapCount, float minGap)
            {
                Valid = valid;
                Score = score;
                ShortGapCount = shortGapCount;
                MinGap = minGap;
            }
        }
    }

    private readonly struct MultiPattern
    {
        private readonly int[] _leftLanes;
        private readonly int[] _rightLanes;

        internal MultiPattern(int[] leftLanes, int[] rightLanes)
        {
            _leftLanes = leftLanes ?? Array.Empty<int>();
            _rightLanes = rightLanes ?? Array.Empty<int>();
        }

        private int[] LeftLanes => _leftLanes ?? Array.Empty<int>();
        private int[] RightLanes => _rightLanes ?? Array.Empty<int>();

        internal bool IsUsable => LeftLanes.Length > 0 && RightLanes.Length > 0;
        internal int LaneCount => LeftLanes.Length + RightLanes.Length;

        internal int SlotsNeeded(int hitCount)
        {
            if (!IsUsable)
                return 0;

            int[] leftLanes = LeftLanes;
            int[] rightLanes = RightLanes;
            int remaining = hitCount;
            int slots = 0;
            while (remaining > 0)
            {
                int capacity = slots % 2 == 0 ? leftLanes.Length : rightLanes.Length;
                remaining -= Math.Min(remaining, capacity);
                slots++;
            }

            return slots;
        }

        internal double LaneLoadSpread(int hitCount)
        {
            if (!IsUsable)
                return double.PositiveInfinity;

            var laneHits = new Dictionary<int, int>();
            foreach (int lane in LeftLanes.Concat(RightLanes))
                laneHits[lane] = 0;

            int remaining = hitCount;
            int slot = 0;
            while (remaining > 0)
            {
                int[] lanes = LanesForSlot(slot, remaining);
                foreach (int lane in lanes)
                    laneHits[lane]++;

                remaining -= lanes.Length;
                slot++;
            }

            double average = laneHits.Values.Average();
            return laneHits.Values.Sum(v => Math.Abs(v - average));
        }

        internal int[] LanesForSlot(int slot, int count)
        {
            int[] source = slot % 2 == 0 ? LeftLanes : RightLanes;
            return source.Take(Math.Min(count, source.Length)).ToArray();
        }
    }

    private sealed class RuntimeLaneScheduler
    {
        private readonly List<OsuPlayObject> _objects;
        private readonly PlayerConfig _config;
        private const float SingleHandMemorySec = 0.5f;
        private bool _hasLastSingle;
        private bool _lastSingleLeft;
        private float _lastSingleStartSec;

        internal RuntimeLaneScheduler(List<OsuPlayObject> objects, PlayerConfig config)
        {
            _objects = objects;
            _config = config;
        }

        internal int LaneCount => _config.KeyCount;

        // 单侧（左/右）最多能放的轨道数，用于限制 multi 和弦大小。
        internal int MaxSideLaneCount
        {
            get
            {
                int left = 0;
                foreach (int lane in _config.AllLaneIndexes)
                    if (_config.IsLeftSide(lane))
                        left++;
                return Math.Max(left, _config.AllLaneIndexes.Length - left);
            }
        }

        internal void Add(int lane, float startSec, float endSec, OsuPlayObjectKind kind = OsuPlayObjectKind.RegularTap)
        {
            _objects.Add(new OsuPlayObject(lane, startSec, Math.Max(startSec, endSec), endSec > startSec, kind));
        }

        internal int ChooseLane(float startSec, float endSec, LanePosture posture, bool isSingleTap = false)
        {
            int[] lanes = _config.LaneIndexesFor(posture);
            if (lanes.Length == 0)
                lanes = _config.AllLaneIndexes;

            int bestLane = 0;
            if (isSingleTap
                && _hasLastSingle
                && startSec >= _lastSingleStartSec
                && startSec - _lastSingleStartSec <= SingleHandMemorySec)
            {
                // 连续单键优先换到另一只手：只要对侧还有符合当前姿态的空闲轨道，就不连续压在同一侧。
                // 对侧被长按或同时按键占住时，下面再回退到本侧；这正是“一只手按长按、另一只手按键”的允许情形。
                int[] oppositeLanes = lanes
                    .Where(lane => _config.IsLeftSide(lane) != _lastSingleLeft)
                    .ToArray();
                bestLane = PickBestLane(oppositeLanes, startSec, endSec);
            }

            if (bestLane <= 0)
                bestLane = PickBestLane(lanes, startSec, endSec);
            if (bestLane <= 0)
            {
                // 没有空闲轨道时沿用默认轨道（静默处理，不再刷日志）
                bestLane = lanes[0];
            }

            if (isSingleTap)
            {
                _hasLastSingle = true;
                _lastSingleLeft = _config.IsLeftSide(bestLane);
                _lastSingleStartSec = startSec;
            }

            return bestLane;
        }

        private int PickBestLane(int[] lanes, float startSec, float endSec)
        {
            if (lanes.Length == 0)
                return 0;

            int bestLane = lanes[0];
            double bestScore = double.NegativeInfinity;
            bool foundFreeLane = false;

            foreach (int lane in lanes)
            {
                if (HasObjectAt(lane, startSec) || HasHoldOverlap(lane, startSec, endSec))
                    continue;

                float previousEnd = LastEndBefore(lane, startSec);
                float gap = startSec - previousEnd;
                double shortGapPenalty = gap < PreferredMinGapSec ? (PreferredMinGapSec - gap) * 20.0 : 0;
                double score = gap - shortGapPenalty + BalanceScore(lane, startSec);
                if (score > bestScore)
                {
                    foundFreeLane = true;
                    bestScore = score;
                    bestLane = lane;
                }
            }

            return foundFreeLane ? bestLane : 0;
        }

        internal MultiPattern ChooseMultiPattern(float startSec, float endSec, int hitCount, float availableSec)
        {
            var leftAvailable = SideAvailableLanes(startSec, endSec, leftSide: true);
            var rightAvailable = SideAvailableLanes(startSec, endSec, leftSide: false);
            if (leftAvailable.Count == 0 || rightAvailable.Count == 0)
                return default;

            MultiPattern best = default;
            double bestScore = double.NegativeInfinity;
            for (int leftCount = 1; leftCount <= leftAvailable.Count; leftCount++)
            {
                int[] leftGroup = FindBestAdjacentGroup(startSec, endSec, leftSide: true, leftCount);
                if (leftGroup.Length != leftCount)
                    continue;

                for (int rightCount = 1; rightCount <= rightAvailable.Count; rightCount++)
                {
                    int[] rightGroup = FindBestAdjacentGroup(startSec, endSec, leftSide: false, rightCount);
                    if (rightGroup.Length != rightCount)
                        continue;

                    var pattern = new MultiPattern(leftGroup, rightGroup);
                    int slots = pattern.SlotsNeeded(hitCount);
                    if (slots <= 0)
                        continue;

                    double naturalGap = slots <= 1 ? availableSec : availableSec / (slots - 1);
                    if (slots > 1 && naturalGap < 0.1)
                        continue;

                    double score = ScoreMultiPattern(pattern, hitCount, slots, naturalGap, leftAvailable.Count + rightAvailable.Count);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = pattern;
                    }
                }
            }

            return best;
        }

        internal bool AreLanesFreeAt(int[] lanes, float timeSec)
        {
            return lanes.Length > 0
                && lanes.All(lane => !HasObjectAt(lane, timeSec) && !HasHoldOverlap(lane, timeSec, timeSec));
        }

        internal int[] ChooseMultiLanes(float timeSec, int count, int slot)
        {
            var available = _config.AllLaneIndexes
                .Where(lane => !HasObjectAt(lane, timeSec) && !HasHoldOverlap(lane, timeSec, timeSec))
                .OrderBy(lane => _config.LaneToX(lane))
                .ToList();

            if (available.Count == 0)
                return Array.Empty<int>();

            bool preferLeft = slot % 2 == 0;
            var primary = available
                .Where(lane => _config.IsLeftSide(lane) == preferLeft)
                .OrderBy(lane => Math.Abs(_config.LaneToX(lane) - 256))
                .ToList();
            var secondary = available
                .Where(lane => _config.IsLeftSide(lane) != preferLeft)
                .OrderBy(lane => Math.Abs(_config.LaneToX(lane) - 256))
                .ToList();

            var source = primary.Count > 0 ? primary : secondary;
            return source.Take(Math.Min(count, source.Count)).ToArray();
        }

        private List<int> SideAvailableLanes(float startSec, float endSec, bool leftSide)
        {
            return _config.AllLaneIndexes
                .Where(lane => _config.IsLeftSide(lane) == leftSide)
                .Where(lane => !HasHoldOverlap(lane, startSec, endSec))
                .OrderBy(lane => _config.LaneToX(lane))
                .ToList();
        }

        private int[] FindBestAdjacentGroup(float startSec, float endSec, bool leftSide, int count)
        {
            var candidates = SideAvailableLanes(startSec, endSec, leftSide);
            if (candidates.Count < count)
                return Array.Empty<int>();

            var candidateSet = candidates.ToHashSet();
            int[] orderedAll = _config.AllLaneIndexes.OrderBy(lane => _config.LaneToX(lane)).ToArray();
            int[] best = Array.Empty<int>();
            double bestScore = double.PositiveInfinity;

            for (int i = 0; i <= orderedAll.Length - count; i++)
            {
                int[] group = orderedAll.Skip(i).Take(count).ToArray();
                if (group.Any(lane => !candidateSet.Contains(lane)))
                    continue;

                double center = group.Average(lane => _config.LaneToX(lane));
                double score = Math.Abs(center - 256);
                if (score < bestScore)
                {
                    bestScore = score;
                    best = group;
                }
            }

            return best.Length == count
                ? best
                : candidates.OrderBy(lane => Math.Abs(_config.LaneToX(lane) - 256)).Take(count).ToArray();
        }

        private static double ScoreMultiPattern(MultiPattern pattern, int hitCount, int slots, double naturalGap, int availableLaneCount)
        {
            double gapScore;
            if (slots <= 1)
                gapScore = 0;
            else if (naturalGap <= 0.125)
                gapScore = 2.0 - Math.Abs(naturalGap - 0.1125) * 20.0;
            else
                gapScore = 1.0 - Math.Min(1.0, (naturalGap - 0.125) * 8.0);

            double usedLaneScore = pattern.LaneCount / (double)Math.Max(1, availableLaneCount);
            double spreadPenalty = pattern.LaneLoadSpread(hitCount) * 0.04;
            return gapScore + usedLaneScore - spreadPenalty;
        }

        private bool HasObjectAt(int lane, float timeSec)
        {
            return _objects.Any(o => o.Lane == lane && Math.Abs(o.StartSec - timeSec) < 0.0005f);
        }

        private bool HasHoldOverlap(int lane, float startSec, float endSec)
        {
            return _objects.Any(o => o.IsHold
                && o.Lane == lane
                && o.StartSec < Math.Max(startSec, endSec) + 0.0005f
                && o.EndSec > Math.Min(startSec, endSec) - 0.0005f);
        }

        private float LastEndBefore(int lane, float timeSec)
        {
            float lastEnd = 0;
            foreach (var obj in _objects)
            {
                if (obj.Lane == lane && obj.EndSec <= timeSec)
                    lastEnd = Math.Max(lastEnd, obj.EndSec);
            }

            return lastEnd;
        }

        private double BalanceScore(int lane, float startSec)
        {
            int left = 0;
            int right = 0;
            float begin = startSec - BalanceWindowSec;
            foreach (var obj in _objects)
            {
                if (obj.StartSec < begin || obj.StartSec > startSec)
                    continue;

                if (_config.IsLeftSide(obj.Lane))
                    left++;
                else
                    right++;
            }

            if (left == right)
                return 0;

            bool laneIsLeft = _config.IsLeftSide(lane);
            int diff = Math.Abs(left - right);
            return (left > right && !laneIsLeft) || (right > left && laneIsLeft)
                ? diff * 0.08
                : -diff * 0.08;
        }
    }
}

internal static class RuntimeOsuWriter
{
    private const string ExportDirectory = "UserData\\ManiaInMuse\\maps";
    private const string VersionMarker = "// ManiaInMuse.ModVersion=";
    private const string MapKeyMarker = "// ManiaInMuse.MapKey=";

    internal static string CurrentModVersion
    {
        get
        {
            Version version = typeof(RuntimeOsuWriter).Assembly.GetName().Version;
            return version == null
                ? "unknown"
                : $"{version.Major}.{version.Minor}.{version.Build}";
        }
    }

    internal static string ComputeMapKey(
        IReadOnlyList<NoteInfo> notes,
        float bpm,
        float runtimeBpm,
        string songName,
        string songTitle,
        PlayerConfig config)
    {
        var sb = new StringBuilder();
        AppendKeyPart(sb, "mod", CurrentModVersion);
        AppendKeyPart(sb, "bpm", bpm.ToString("R", CultureInfo.InvariantCulture));
        AppendKeyPart(sb, "runtimeBpm", runtimeBpm.ToString("R", CultureInfo.InvariantCulture));
        AppendKeyPart(sb, "song", songName ?? string.Empty);
        AppendKeyPart(sb, "title", songTitle ?? string.Empty);
        AppendKeyPart(sb, "keyCount", config.KeyCount.ToString(CultureInfo.InvariantCulture));
        foreach (LaneDefinition lane in config.Lanes)
        {
            AppendKeyPart(
                sb,
                "lane",
                $"{lane.Index},{lane.OsuX},{(config.IsAirLane(lane.Index) ? "A" : "G")},{(config.IsLeftSide(lane.Index) ? "L" : "R")}");
        }

        AppendKeyPart(sb, "optimizer", $"{config.EnableLocalSwapOptimizer},{config.OptimizerChordWindowMs},{config.OptimizerMinTriggerChordCount},{config.OptimizerMinConsecutiveChords}");
        AppendKeyPart(sb, "shortGap", $"{config.EnableShortGapRepair},{config.ShortGapTargetMs},{config.ShortGapHardMinMs},{config.ShortGapSegmentPaddingMs},{config.ShortGapSegmentBreakMs}");
        foreach (NoteInfo note in notes)
        {
            AppendKeyPart(
                sb,
                "note",
                $"{note.TimeSec.ToString("R", CultureInfo.InvariantCulture)},{note.EndTimeSec.ToString("R", CultureInfo.InvariantCulture)},{note.Type},{note.IsAir},{note.MultiLowThreshold},{note.MultiMidThreshold},{note.MultiHighThreshold},{note.MultiMaxHitCount},{note.MultiDurationSec.ToString("R", CultureInfo.InvariantCulture)}");
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hash);
    }

    private static void AppendKeyPart(StringBuilder sb, string name, string value)
    {
        sb.Append(name).Append('=').Append(value).Append('\n');
    }

    internal static bool TryLoadLatest(
        string modVersion,
        string mapKey,
        PlayerConfig config,
        out IReadOnlyList<OsuPlayObject> objects)
    {
        objects = Array.Empty<OsuPlayObject>();
        string path = Path.Combine(ExportDirectory, "latest.osu");
        if (!File.Exists(path))
            return false;

        string fileVersion = null;
        string fileKey = null;
        try
        {
            foreach (string line in File.ReadLines(path).Take(12))
            {
                string trimmed = line.Trim();
                if (trimmed.StartsWith(VersionMarker, StringComparison.Ordinal))
                    fileVersion = trimmed[VersionMarker.Length..].Trim();
                else if (trimmed.StartsWith(MapKeyMarker, StringComparison.Ordinal))
                    fileKey = trimmed[MapKeyMarker.Length..].Trim();
            }

            if (!string.Equals(fileVersion, modVersion, StringComparison.Ordinal)
                || !string.Equals(fileKey, mapKey, StringComparison.Ordinal))
            {
                return false;
            }

            var loaded = OsuPlayObjectReader.Read(path, config).ToList();
            if (loaded.Count == 0)
                return false;
            objects = loaded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static void SaveLatest(IReadOnlyList<OsuPlayObject> objects, float bpm, PlayerConfig config, string modVersion, string mapKey)
    {
        Directory.CreateDirectory(ExportDirectory);
        string path = Path.Combine(ExportDirectory, "latest.osu");
        var sb = new StringBuilder();
        sb.AppendLine("osu file format v14");
        sb.AppendLine(VersionMarker + modVersion);
        sb.AppendLine(MapKeyMarker + mapKey);
        sb.AppendLine();
        sb.AppendLine("[General]");
        sb.AppendLine("AudioFilename: audio.mp3");
        sb.AppendLine("Mode: 3");
        sb.AppendLine();
        sb.AppendLine("[Metadata]");
        sb.AppendLine("Title:ManiaInMuse Runtime");
        sb.AppendLine("Artist:PeroPeroGames");
        sb.AppendLine("Creator:ManiaInMuse");
        sb.AppendLine("Version:Runtime");
        sb.AppendLine();
        sb.AppendLine("[Difficulty]");
        sb.AppendLine($"CircleSize:{config.KeyCount}");
        sb.AppendLine("OverallDifficulty:8");
        sb.AppendLine();
        sb.AppendLine("[TimingPoints]");
        float beatLength = 60000f / Math.Max(1, bpm);
        sb.AppendLine($"0,{beatLength.ToString("0.############", CultureInfo.InvariantCulture)},4,2,1,60,1,0");
        sb.AppendLine();
        sb.AppendLine("[HitObjects]");

        foreach (var obj in objects.OrderBy(o => o.StartSec).ThenBy(o => o.Lane))
        {
            int x = config.LaneToX(obj.Lane);
            int startMs = ToMs(obj.StartSec);
            if (obj.IsHold)
                sb.AppendLine($"{x},192,{startMs},128,0,{ToMs(obj.EndSec)}:0:0:0:0:");
            else
                sb.AppendLine($"{x},192,{startMs},1,0,0:0:0:0:");
        }

        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
    }

    private static int ToMs(float seconds)
    {
        return (int)Math.Round(seconds * 1000f, MidpointRounding.AwayFromZero);
    }
}
