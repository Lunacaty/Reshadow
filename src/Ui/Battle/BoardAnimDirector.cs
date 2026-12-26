using System;
using System.Collections.Generic;
using Godot;

namespace ShadowverseFan.Ui.Battle;

/// <summary>棋子当前的动画变换（全部由 BoardAnimDirector 驱动）。</summary>
public struct UnitMotion
{
    public Vector2 Offset;

    /// <summary>
    /// 布局重排偏移：与 Offset 分开一通道，因为两者语义不同。
    /// Offset 是攻击/受击等一次性演出，LayoutOffset 是「我还钉在旧槽位」的残留位移。
    /// 混用一个通道会让攻击动画把布板位移冲掉。
    /// </summary>
    public Vector2 LayoutOffset;

    public float Scale;
    public float FlipX;
    public float Alpha;
    public float TriggerGlow;

    public static UnitMotion Idle => new()
    {
        Offset = Vector2.Zero,
        LayoutOffset = Vector2.Zero,
        Scale = 1f,
        FlipX = 0f,
        Alpha = 1f,
        TriggerGlow = 0f,
    };

    public bool IsIdle => Offset == Vector2.Zero
                         && LayoutOffset == Vector2.Zero
                         && Mathf.IsEqualApprox(Scale, 1f)
                         && Mathf.IsEqualApprox(FlipX, 0f)
                         && Mathf.IsEqualApprox(Alpha, 1f)
                         && Mathf.IsEqualApprox(TriggerGlow, 0f);
}

/// <summary>
/// 战场棋子动画调度器（按 EntityId 存储轨道状态，跨 Rebuild 存活）。
/// </summary>
public sealed class BoardAnimDirector
{
    private sealed class Track
    {
        public UnitMotion Motion = UnitMotion.Idle;
        public readonly List<Anim> Running = new();
        /// <summary>独立的布局重排补间通道，避免被攻击/受击/离场动画的 Running.Clear 误杀，也避免多次 Rebuild 叠加互相抢写。</summary>
        public Anim LayoutAnim;
        public Vector2 LayoutStart, LayoutTarget;
        public bool HoldingAim;
    }

    /// <summary>
    /// 动画结束复位 Motion，但**始终保留 LayoutOffset**。
    ///
    /// LayoutOffset 专属于 PinAtOldSlot / PlayLayoutReflow / PlayEnter / PlayEvolve 管理，
    /// 任何一次性演出（受击抖动、攻防弹跳、攻击冲锋）结束都绝不清空它，
    /// 否则处于「钉在旧槽位等待合拢」的棋子在受击或操作瞬间就会瞬移到后端新坐标。
    /// </summary>
    private static void ResetKeepLayout(Track t)
    {
        if (t == null) return;
        var keep = t.Motion.LayoutOffset;
        t.Motion = UnitMotion.Idle;
        t.Motion.LayoutOffset = keep;
    }

    private readonly Dictionary<long, Track> _tracks = new();

    private long _aimingEntity = -1;
    private float _aimPhase;
    internal Func<long, float, float, (float lift, float scale)> SafeAimPose;
    private void ApplyAimPose(long id, Track track, float lift, float scale)
    {
        var pose = SafeAimPose?.Invoke(id, lift, scale) ?? (lift, scale);
        track.Motion.Offset = new Vector2(0f, -pose.Item1);
        track.Motion.Scale = pose.Item2;
    }

    /// <summary>
    /// 无条件动画：玩家按住随从准备攻击选目标时，随从立即上浮并呼吸浮动。
    ///
    /// 必须调用 TrackOf 确保轨道存在 —— 早先只写了 _aimingEntity，
    /// 而 Step 里用 TryGetValue 查轨道；随从入场动画播完后轨道会被清掉，
    /// TryGetValue 恒为 false，浮动偏移一行都没执行过。
    /// </summary>
    public void SetAiming(long entityId)
    {
        if (_aimingEntity == entityId) return;
        ClearAiming();
        _aimingEntity = entityId;
        _aimPhase = 0f;
        var t = TrackOf(entityId);
        ApplyAimPose(entityId, t, 9f, 1.025f);
        t.Motion.Alpha = 1f;
    }

    public void ClearAiming()
    {
        if (_aimingEntity >= 0 && _tracks.TryGetValue(_aimingEntity, out var t))
        {
            // 放下瞄准态时绝不能调用 ResetKeepLayout 误清 LayoutOffset：
            // 当棋子正钉在旧槽位等待前方离场/入场动画结束后 TriggerBoardReflow 时，
            // 清零 LayoutOffset 会导致玩家松开鼠标的瞬间棋子瞬移到结算位置！
            if (t.Running.Count == 0)
            {
                t.Motion.Offset = Vector2.Zero;
                t.Motion.Scale = 1f;
                t.Motion.FlipX = 0f;
                t.Motion.Alpha = 1f;
            }
        }
        _aimingEntity = -1;
    }

    /// <summary>
    /// 确认攻击松手后，将棋子定格在浮空最高点（保持 LayoutOffset），
    /// 直到攻击冲锋动画真正播完后再平滑过渡回常态，避免松手瞬间向下瞬移。
    /// </summary>
    public void HoldAimingPeak(long entityId)
    {
        _aimingEntity = -1;
        var t = TrackOf(entityId);
        t.HoldingAim = true;
        ApplyAimPose(entityId, t, 12f, 1.035f);
        t.Motion.Alpha = 1f;
    }

    /// <summary>浮层接管攻击时清除原棋子的瞄准偏移，保留布局轨道。</summary>
    public void ClearAimingPeak(long entityId)
    {
        if (_tracks.TryGetValue(entityId, out var t))
        {
            t.HoldingAim = false;
            t.Motion.Offset = Vector2.Zero;
            t.Motion.Scale = 1f;
            t.Motion.FlipX = 0f;
            t.Motion.Alpha = 1f;
        }
    }

    // 攻击中断时从浮层的最后一帧接回原棋子，或由离场动画直接接管。
    public void ReleaseHover(long id, Vector2 offset, float scale, bool leaving)
    {
        var t = TrackOf(id);
        t.Motion.Offset = offset;
        t.Motion.Scale = scale;
        if (leaving) return;
        Play(id, new Anim(0.14f, Ease.OutCubic, v =>
        {
            t.Motion.Offset = offset * (1f - v);
            t.Motion.Scale = Mathf.Lerp(scale, 1f, v);
        }));
    }

    /// <summary>取消拖拽时平滑落回，保留布局轨道。</summary>
    public void ReleaseAimingSmooth()
    {
        long eid = _aimingEntity;
        _aimingEntity = -1;
        if (eid < 0 || !_tracks.TryGetValue(eid, out var t)) return;
        if (t.Running.Count > 0) return;
        Vector2 startOff = t.Motion.Offset;
        float startScale = t.Motion.Scale;
        Play(eid, new Anim(0.14f, Ease.OutCubic, v =>
        {
            t.Motion.Offset = startOff * (1f - v);
            t.Motion.Scale = Mathf.Lerp(startScale, 1f, v);
        }, () =>
        {
            t.Motion.Offset = Vector2.Zero;
            t.Motion.Scale = 1f;
        }));
    }

    private Track TrackOf(long id)
    {
        if (!_tracks.TryGetValue(id, out var t))
        {
            t = new Track();
            _tracks[id] = t;
        }
        return t;
    }

    public UnitMotion MotionOf(long entityId)
        => _tracks.TryGetValue(entityId, out var t) ? t.Motion : UnitMotion.Idle;

    public bool IsAnimating(long entityId)
        => entityId == _aimingEntity
        || (_tracks.TryGetValue(entityId, out var t) && (t.Running.Count > 0 || t.LayoutAnim != null || !t.Motion.IsIdle));

    public void Clear(long entityId) => _tracks.Remove(entityId);

    public void ClearAll()
    {
        _tracks.Clear();
        _aimingEntity = -1;
    }


    /// <summary>容器重建换了坐标原点，整条轨道平移，保留当前补间进度。</summary>
    public void RebaseLayout(long entityId, Vector2 delta)
    {
        var t = TrackOf(entityId);
        t.Motion.LayoutOffset += delta;
        t.LayoutStart += delta;
        t.LayoutTarget += delta;
    }

    /// <summary>
    /// 把随从**视觉上钉在旧槽位**：控件已经在新槽位，用 LayoutOffset 把它拉回去。
    ///
    /// 用于「有随从阵亡但离场动画还没播完」的窗口期 ——
    /// 这时候幸存者绝不能提前补位，否则碎裂动画还没演完，人已经被别人顶走了。
    /// </summary>
    public void PinAtOldSlot(long entityId, Vector2 oldTopLeft, Vector2 newTopLeft)
    {
        var t = TrackOf(entityId);
        if (t == null) return;
        t.LayoutAnim = null;
        t.Motion.LayoutOffset = oldTopLeft - newTopLeft;
    }

    /// <summary>只有布局轨道写入 LayoutOffset，入场、进化、瞄准等动作均叠加在它上面。</summary>
    public void PlayLayoutReflowTo(Dictionary<long, Vector2> targetOffsets, float duration = 0.22f)
    {
        foreach (var (id, target) in targetOffsets)
        {
            var t = TrackOf(id);
            if (t.LayoutAnim != null && t.LayoutTarget == target) continue;
            Vector2 start = t.Motion.LayoutOffset;
            t.LayoutStart = start;
            t.LayoutTarget = target;
            if (start.IsEqualApprox(target))
            {
                t.LayoutAnim = null;
                t.Motion.LayoutOffset = target;
                continue;
            }

            t.LayoutAnim = new Anim(duration, Ease.OutCubic,
                v => t.Motion.LayoutOffset = t.LayoutStart.Lerp(t.LayoutTarget, v),
                () => t.Motion.LayoutOffset = t.LayoutTarget);
        }
    }

    public void Play(long entityId, Anim anim)
    {
        if (anim == null) return;
        var t = TrackOf(entityId);
        t.Running.Add(anim);
    }

    public void Step(float dt)
    {
        // 无条件动画：选目标浮动独立于事件队列，每帧实时更新
        if (_aimingEntity >= 0)
        {
            var aiming = TrackOf(_aimingEntity);
            _aimPhase += dt;
            float bob = Mathf.Sin(_aimPhase * 6.5f) * 1.5f;
            ApplyAimPose(_aimingEntity, aiming, 9f - bob, 1.025f);
            aiming.Motion.Alpha = 1f;
        }

        if (_tracks.Count == 0) return;

        List<long> finished = null;

        foreach (var kv in _tracks)
        {
            var t = kv.Value;
            if (t.LayoutAnim != null)
            {
                if (!t.LayoutAnim.Step(dt))
                    t.LayoutAnim = null;
            }
            if (t.Running.Count > 0)
            {
                for (int i = t.Running.Count - 1; i >= 0; i--)
                {
                    if (!t.Running[i].Step(dt))
                        t.Running.RemoveAt(i);
                }
            }

            // 预操作可能发生在入场或受击途中。其他轨道的收尾不能让已松手的棋子提前落下。
            if (t.HoldingAim)
            {
                ApplyAimPose(kv.Key, t, 12f, 1.035f);
            }
            if (t.Running.Count == 0 && t.LayoutAnim == null && t.Motion.IsIdle && kv.Key != _aimingEntity)
            {
                (finished ??= new List<long>()).Add(kv.Key);
            }
        }

        if (finished != null)
            foreach (var id in finished) _tracks.Remove(id);
    }

    // ---------------------------------------------------------------- 预设动画

    /// <summary>
    /// 预备入场：随从在后端已入场、但入场动画还在队列中排队时，
    /// 先设为隐身沉底，防止「第 1 张还在入场、第 3 张已经站在场上」。
    /// </summary>
    public void PrepareEnter(long entityId, float height = 124f)
    {
        var t = TrackOf(entityId);
        t.Running.Clear();
        t.Motion = new UnitMotion
        {
            LayoutOffset = t.Motion.LayoutOffset,
            Offset = new Vector2(0f, height),
            Scale = 1f,
            FlipX = 0f,
            Alpha = 0f,
        };
    }

    /// <summary>身材增益/减益弹跳：buff 时向上膨胀发光，否则下压收缩。</summary>
    public void PlayStatPulse(long entityId, bool isBuff)
    {
        var t = TrackOf(entityId);
        if (t == null) return;
        float peak = isBuff ? 0.24f : -0.16f;
        float lift = isBuff ? -12f : 8f;
        Play(entityId, new Anim(0.28f, Ease.OutBack, v =>
        {
            float wave = Mathf.Sin(v * Mathf.Pi);
            t.Motion.Scale = 1f + peak * wave;
            t.Motion.Offset = new Vector2(0f, lift * wave);
        }, () => { ResetKeepLayout(t); }));
    }

    public void PlayEnter(long entityId, float height = 124f)
    {
        var t = TrackOf(entityId);
        t.Running.Clear();

        Play(entityId, new Anim(0.28f, Ease.OutBack, v =>
        {
            if (_aimingEntity == entityId) return;
            t.Motion.Offset = new Vector2(0f, height * (1f - v));
            t.Motion.Alpha = Mathf.Clamp(v * 2.0f, 0f, 1f);
            t.Motion.Scale = 1f;
        }, () =>
        {
            if (_aimingEntity != entityId) ResetKeepLayout(t);
        }));
    }

    /// <summary>让离场动作本身占用队列时间，最后一帧才可以释放槽位。</summary>
    public Anim CreateDeparture(long entityId, bool knock, Func<Vector2> travel)
    {
        bool started = false;
        Vector2 offset = default, delta = default;
        float scale = 1f;
        return new Anim(knock ? 0.36f : 0.26f, knock ? Ease.InQuad : Ease.InCubic, v =>
        {
            var t = TrackOf(entityId);
            if (!started)
            {
                started = true;
                t.Running.Clear();
                offset = t.Motion.Offset;
                scale = t.Motion.Scale;
                delta = travel();
            }
            t.Motion.Offset = offset + delta * v;
            t.Motion.Scale = Mathf.Lerp(scale, knock ? 0.8f : 0.25f, v);
            t.Motion.FlipX = knock ? v * 0.25f : 0f;
            t.Motion.Alpha = knock ? Mathf.Clamp((1f - v) / 0.15f, 0f, 1f) : 1f - v;
        });
    }

    /// <summary>进化 / 超进化（阻塞性）：升空 → 顶点翻面 → 砸落。</summary>
    public bool IsTrackRunning(long entityId)
        => _tracks.TryGetValue(entityId, out var t) && t.Running.Count > 0;

    public void PlayEvolve(long entityId, bool super, float duration = 0.72f,
                           Action onFlipMidpoint = null, Action onFinished = null)
    {
        var t = TrackOf(entityId);
        t.Running.Clear();

        float dur = Mathf.Max(0.58f, duration);
        float rise = super ? 112f : 92f;
        float peakScale = super ? 1.28f : 1.22f;
        bool midFired = false;

        Play(entityId, new Anim(dur, Ease.Linear, v =>
        {
            t.Motion.Alpha = 1f;

            // 三段同步节奏：
            //   [0.00 ~ 0.30] 上浮并蓄力放大（仍显示未进化态），与主战出框同步；
            //   [0.30 ~ 0.62] 高空高速翻转，在正中侧身瞬间 (v=0.46) 切换为进化态 + 爆发进化光效；
            //   [0.62 ~ 1.00] 展示进化新姿并平滑落下着陆，与主战收回拱框同帧完成！
            if (v < 0.30f)
            {
                float k = Ease.OutCubic(v / 0.30f);
                t.Motion.Offset = new Vector2(0f, -rise * k);
                t.Motion.FlipX = 0f;
                t.Motion.Scale = 1f + (peakScale - 1f) * k;
            }
            else if (v < 0.62f)
            {
                float k = (v - 0.30f) / 0.32f;
                t.Motion.Offset = new Vector2(0f, -rise - 8f * Mathf.Sin(k * Mathf.Pi));
                t.Motion.FlipX = Ease.InOutCubic(k);
                t.Motion.Scale = peakScale + 0.08f * Mathf.Sin(k * Mathf.Pi);
                if (!midFired && k >= 0.50f)
                {
                    midFired = true;
                    onFlipMidpoint?.Invoke();
                }
            }
            else
            {
                if (!midFired)
                {
                    midFired = true;
                    onFlipMidpoint?.Invoke();
                }
                float k = (v - 0.62f) / 0.38f;
                // 前 35% 空中短暂定格展示进化形态，后 65% 平滑加速落下着陆
                float fall = k < 0.35f ? 0f : Ease.InCubic((k - 0.35f) / 0.65f);
                t.Motion.Offset = new Vector2(0f, -rise * (1f - fall));
                t.Motion.FlipX = 0f;
                t.Motion.Scale = Mathf.Lerp(peakScale, 1f, fall);
            }
        }, () =>
        {
            if (!midFired)
            {
                midFired = true;
                onFlipMidpoint?.Invoke();
            }
            ResetKeepLayout(t);
            onFinished?.Invoke();
        }));
    }

    /// <summary>攻击冲锋：撞向目标再弹回原位。</summary>
    public void PlayLunge(long entityId, Vector2 targetOffset, Action onHit = null)
    {
        var t = TrackOf(entityId);
        t.Running.Clear();
        bool hitFired = false;

        Play(entityId, new Anim(0.28f, Ease.Linear, v =>
        {
            t.Motion.Alpha = 1f;
            if (v < 0.45f)
            {
                t.Motion.Offset = targetOffset * Ease.InQuad(v / 0.45f) * 0.82f;
            }
            else
            {
                if (!hitFired)
                {
                    hitFired = true;
                    onHit?.Invoke();
                }
                float k = (v - 0.45f) / 0.55f;
                t.Motion.Offset = targetOffset * 0.82f * (1f - Ease.OutQuad(k));
            }
        }, () =>
        {
            if (!hitFired) onHit?.Invoke();
            ResetKeepLayout(t);
        }));
    }

    /// <summary>受击抖动。</summary>
    public void PlayHitShake(long entityId)
    {
        var t = TrackOf(entityId);
        Play(entityId, new Anim(0.18f, Ease.Linear, v =>
        {
            float amp = 7f * (1f - v);
            t.Motion.Offset = new Vector2(Mathf.Sin(v * 48f) * amp, 0f);
        }, () =>
        {
            if (_aimingEntity != entityId) ResetKeepLayout(t);
        }));
    }

    /// <summary>监听类能力发动：底部绿色小旗子发出一圈光环（不打断位移/其他动画）。</summary>
    public void PlayTriggerGlow(long entityId, float duration = 0.55f)
    {
        var t = TrackOf(entityId);
        t.Motion.TriggerGlow = 1f;
        Play(entityId, new Anim(duration, Ease.Linear, v =>
        {
            t.Motion.TriggerGlow = 1f - v;
        }, () =>
        {
            t.Motion.TriggerGlow = 0f;
        }));
    }
}