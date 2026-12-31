using System;
using System.Collections.Generic;
using Godot;
using ShadowverseFan.KernelV3.Core;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 战斗视觉特效导演（全程序化几何光效，零外部贴图依赖）。
///
/// 挂载在 BattleScreenRoot 最顶层（ZIndex=80），MouseFilter=Ignore。
/// 它不改内核一行代码：动作产生的 EventLog 由根节点喂进来，
/// 这里只负责把「发生了什么」翻译成「看起来怎样」。
///
/// 九类演出：
///   1 交战冲撞  2 伤害飘字  3 屏障抵消  4 治疗圣光  5 破坏碎裂
///   6 消失漩涡  7 入场法阵  8 变身棱镜  9 进化光柱
/// </summary>
public partial class BattleVfxDirector : Control
{
    private sealed class ActiveFx
    {
        public string Kind;
        public Vector2 Pos;
        public string Text;
        public Color PrimaryColor;
        public float Elapsed;
        public float Duration;
    }

    private readonly List<ActiveFx> _effects = new();
    private sealed class AbilityDamageFx
    {
        public Vector2 Center;
        public int Amount;
        public float Elapsed, Duration;
        public bool Dominant;
    }
    private readonly List<AbilityDamageFx> _abilityDamage = new();

    internal void DisplayAbilityDamage(Vector2 center, int amount, bool dominant)
    {
        if (_abilityDamage.Count >= 48) _abilityDamage.RemoveAt(0);
        _abilityDamage.Add(new AbilityDamageFx { Center = center, Amount = amount,
            Duration = AbilityDamageFxLibrary.Duration(amount), Dominant = dominant });
        SyncGpu();
        QueueRedraw();
    }

    private VfxPolishCanvas _polish;
    private GpuVfxSamples _gpuSamples;
    private bool _perfProbe;
    private readonly List<double> _perfFrames = new();
    private long _perfStart, _perfLast;
    private double _perfCpu;
    private long _perfWs;
    private int _perfMaxSlots;
    private string _perfLabel;
    private bool _timingLegacyFixture, _timingTraceFixture;
    private float _lastTimingTraceRaw = -1f;
    private string _lastTimingTraceTemplate;

    // Raw animation time remains owned by the existing combat FIFO. Only
    // presentation is retimed: all GPU and procedural fallback layers share
    // the same family clock, with exact .65 contact and 1.0 tail endpoints.
    private (AttackFxProfile? profile, float phase) RenderedAttack()
    {
        if (_profiledAttack is not {} profile || _timingLegacyFixture)
            return (_profiledAttack, _attackProgress);
        var (phase, impactScale) = AttackMotionTiming.Sample(profile.Template, _attackProgress);
        return (profile with { Strength = profile.Strength * impactScale }, phase);
    }

    private void SyncGpu()
    {
        if (_gpuSamples?.IsUsable != true) return;
        var (rendered, phase) = RenderedAttack();
        if (_timingTraceFixture && rendered is {} traced &&
            (_lastTimingTraceRaw != _attackProgress || _lastTimingTraceTemplate != traced.Template))
        {
            _lastTimingTraceRaw = _attackProgress;
            _lastTimingTraceTemplate = traced.Template;
            GD.Print($"[attack-timing] template={traced.Template} frame={Engine.GetProcessFrames()} raw={_attackProgress:F4} phase={phase:F4} strength={traced.Strength:F4} legacy={_timingLegacyFixture}");
        }
        _gpuSamples.SetAttack(rendered, _attackSource, _attackTarget, phase);
        _gpuSamples.SetLocals(_localEntries);
        int n=Math.Min(_abilityDamage.Count,6);
        for(int i=0;i<n;i++)
        {
            var damage=_abilityDamage[i];
            _gpuSamples.SetDamage(i,damage.Center,damage.Amount,
                Mathf.Clamp(damage.Elapsed/damage.Duration,0f,1f),damage.Dominant);
        }
        _gpuSamples.FinishDamage(n);
    }

    private void PerfTick()
    {
        if (!_perfProbe) return;
        bool active=_profiledAttack!=null || _localEntries.Count>0 || _abilityDamage.Count>0;
        long now=System.Diagnostics.Stopwatch.GetTimestamp();
        if(active)
        {
            if(_perfStart==0)
            {
                _perfStart=_perfLast=now;
                _perfFrames.Clear();
                _perfLabel=_profiledAttack?.Template ?? (_localEntries.Count>0?_localEntries[0].profile.Template:"ability");
                using var p=System.Diagnostics.Process.GetCurrentProcess();
                _perfCpu=p.TotalProcessorTime.TotalSeconds;_perfWs=p.WorkingSet64;_perfMaxSlots=0;
            }
            else
            {
                _perfFrames.Add((now-_perfLast)*1000.0/System.Diagnostics.Stopwatch.Frequency);
                _perfLast=now;
            }
            _perfMaxSlots=Math.Max(_perfMaxSlots,_gpuSamples?.ActiveSlots??0);
            return;
        }
        if(_perfStart==0)return;
        double elapsed=(now-_perfStart)/(double)System.Diagnostics.Stopwatch.Frequency;
        if(_perfFrames.Count>0)
        {
            _perfFrames.Sort();
            double q= _perfFrames[Math.Clamp((int)Math.Ceiling(.95*_perfFrames.Count)-1,0,_perfFrames.Count-1)];
            using var p=System.Diagnostics.Process.GetCurrentProcess();
            GD.Print(FormattableString.Invariant($"[vfx-perf] template={_perfLabel} gpu={(_gpuSamples?.IsUsable==true)} slots={_perfMaxSlots} frames={_perfFrames.Count} seconds={elapsed:F4} fps={_perfFrames.Count/elapsed:F2} p95Ms={q:F3} cpuCores={(p.TotalProcessorTime.TotalSeconds-_perfCpu)/elapsed:F3} workingStart={_perfWs} workingEnd={p.WorkingSet64}"));
        }
        _perfStart=0;
    }
    private AttackFxProfile? _profiledAttack;
    private Vector2 _attackSource, _attackTarget;
    private float _attackProgress;
    private bool _attackTail;
    private Action _attackTailDone;
    internal bool HasProfiledAttack => _profiledAttack.HasValue;
    private IReadOnlyList<(EntryFxProfile profile, Vector2 center, float progress)> _localEntries =
        Array.Empty<(EntryFxProfile, Vector2, float)>();

    internal void DisplayAttack(AttackFxProfile profile, Vector2 source, Vector2 target, float progress)
    {
        if (_profiledAttack == null) _lastTimingTraceRaw = -1f;
        _profiledAttack = profile;
        _attackSource = source;
        _attackTarget = target;
        _attackProgress = Mathf.Clamp(progress, 0f, 1f);
        _attackTail = false;
        SyncGpu();
        _polish?.QueueRedraw();
        QueueRedraw();
    }

    internal void FinishAttackImpact(Action onTailDone)
    {
        // Keep the raw contact boundary and independent tail clock. The
        // combat queue presents real results only after both full casts.
        if (_profiledAttack == null) { onTailDone?.Invoke(); return; }
        _attackProgress = .65f;
        _attackTail = true;
        _attackTailDone = onTailDone;
        SyncGpu();
    }

    internal void DisplayLocalEntries(IReadOnlyList<(EntryFxProfile profile, Vector2 center, float progress)> entries)
    {
        _localEntries = entries ?? Array.Empty<(EntryFxProfile, Vector2, float)>();
        SyncGpu();
        _polish?.QueueRedraw();
        QueueRedraw();
    }

    public void ClearProfileEffects()
    {
        _profiledAttack = null;
        _attackTail = false;
        _attackTailDone = null;
        _localEntries = Array.Empty<(EntryFxProfile, Vector2, float)>();
        _abilityDamage.Clear();
        SyncGpu();
        _polish?.QueueRedraw();
        QueueRedraw();
    }

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        ZIndex = 80;
        // Additive highlights sit below our original numerals and board damage labels.
        _polish = new VfxPolishCanvas { ZIndex = -1, Paint = canvas =>
        {
            var (rendered, phase) = RenderedAttack();
            if (rendered is { } a && _gpuSamples?.HandlesAttack(a.Template) != true)
                VfxDetailOverlay.Attack(canvas, a.Template, _attackSource, _attackTarget,
                    a.Primary, a.Secondary, phase, a.Strength);
            for(int i=0;i<_localEntries.Count;i++)
            {
                var entry=_localEntries[i];
                if(_gpuSamples?.HandlesLocal(i,entry.profile.Template)!=true)
                    VfxDetailOverlay.Local(canvas, entry.profile.Template, entry.center,
                        entry.profile.Primary, entry.profile.Secondary, entry.progress, entry.profile.Strength);
            }
            foreach (var damage in _abilityDamage)
                AbilityDamageFxLibrary.DrawImpactGlow(canvas, damage.Center, damage.Amount,
                    Mathf.Clamp(damage.Elapsed / damage.Duration, 0f, 1f), damage.Dominant);
        }};
        AddChild(_polish);
        _gpuSamples=new GpuVfxSamples { ZIndex=-1 };
        AddChild(_gpuSamples);
        var args = OS.GetCmdlineUserArgs();
        _perfProbe=Array.Exists(args,a=>a=="--vfx-perf");
        bool fixture = Array.Exists(args,a=>a.StartsWith("--shot=",StringComparison.Ordinal))
            && Array.Exists(args,a=>a.StartsWith("--vfx-shot=",StringComparison.Ordinal));
        _timingLegacyFixture=fixture && Array.Exists(args,a=>a=="--legacy-vfx-timing");
        _timingTraceFixture=fixture && Array.Exists(args,a=>a=="--vfx-timing-trace");
    }

    public int ActiveEffectCount => _effects.Count + (_profiledAttack != null ? 1 : 0) + _localEntries.Count + _abilityDamage.Count;

    public override void _Process(double delta)
    {
        PerfTick();
        if (_effects.Count == 0 && _abilityDamage.Count == 0 && !_attackTail) return;
        float dt = (float)delta;
        if (_attackTail && _profiledAttack is { } attack)
        {
            _attackProgress += dt / Mathf.Max(.1f, attack.Duration);
            if (_attackProgress >= 1f)
            {
                _profiledAttack = null;
                _attackTail = false;
                var done = _attackTailDone;
                _attackTailDone = null;
                done?.Invoke();
            }
        }
        for (int i = _abilityDamage.Count - 1; i >= 0; i--)
        {
            _abilityDamage[i].Elapsed += dt;
            if (_abilityDamage[i].Elapsed >= _abilityDamage[i].Duration) _abilityDamage.RemoveAt(i);
        }
        for (int i = _effects.Count - 1; i >= 0; i--)
        {
            _effects[i].Elapsed += dt;
            if (_effects[i].Elapsed >= _effects[i].Duration) _effects.RemoveAt(i);
        }
        SyncGpu();
        _polish?.QueueRedraw();
        QueueRedraw();
    }

    private void Push(string kind, Vector2 pos, Color col, float dur, string text = null)
    {
        _effects.Add(new ActiveFx
        {
            Kind = kind, Pos = pos, PrimaryColor = col, Duration = dur, Text = text,
        });
        QueueRedraw();
    }

    // ---------------------------------------------------------------- 触发接口

    public void PlayAttackLunge(Control attackerWidget, Vector2 attackerCenter, Vector2 defenderCenter)
    {
        // 棋子本体的位移**不在这里做**。
        //
        // 早先用 Godot Tween 直接推 attackerWidget.Position，但攻击结算
        // 紧接着就 Rebuild()，那个控件当场被 QueueFree ——
        // Tween 绑在失效节点上，一帧都不会播。
        // 位移改由 BattleScreenRoot 通过 BoardAnimDirector 驱动
        // （按 EntityId 存，重建后能接上）。
        //
        // 这里只负责「命中闪光」这一层纯特效，它与控件生命周期无关。
        Push("slash", defenderCenter, new Color("FDE047"), 0.35f);
    }

    public void PlayDamage(Vector2 targetCenter, int amount, Control targetWidget = null)
    {
        if (targetWidget != null && IsInstanceValid(targetWidget))
        {
            var tw = CreateTween();
            tw.TweenProperty(targetWidget, "modulate", new Color(2.2f, 0.45f, 0.45f), 0.06f);
            tw.TweenProperty(targetWidget, "modulate", Colors.White, 0.18f);
        }
        Push(amount > 0 ? "damage" : "barrier", targetCenter,
             amount > 0 ? new Color("EF4444") : new Color("38BDF8"), 0.75f,
             amount > 0 ? $"-{amount}" : "✦ 屏障 0");
    }

    public void PlayHeal(Vector2 targetCenter, int amount)
        => Push("heal", targetCenter, new Color("10B981"), 0.75f, $"+{amount}");

    /// <summary>回合开始/结束横幅：暗金半透明光带从屏幕中央划过。</summary>
    public void PlayTurnBanner(string title, string subtitle, Color accent, float duration = 0.76f)
        => Push("turn_banner", Vector2.Zero, accent, duration, $"{title}\n{subtitle}");

    /// <summary>赋予屏障：青蓝蜂巢护盾展开 + 扩散光环。</summary>
    public void PlayBarrierGrant(Vector2 targetCenter)
    {
        Push("barrier", targetCenter, new Color("38BDF8"), 0.68f, "✦ 屏障");
        Push("summon", targetCenter, new Color("7DD3FC"), 0.48f);
    }

    /// <summary>屏障抵消伤害。</summary>
    public void PlayBarrierBreak(Vector2 targetCenter)
        => Push("barrier", targetCenter, new Color("38BDF8"), 0.58f, "✦ 屏障抵消");

    /// <summary>监听效果发动：底部绿色小旗子外扩光环。</summary>
    public void PlayFlagGlow(Vector2 flagCenter)
        => Push("summon", flagCenter, new Color("22C55E"), 0.48f);

    public void PlayDestroy(Vector2 unitCenter, string cardName = "")
        => Push("destroy", unitCenter, new Color("DC2626"), 0.48f,
                string.IsNullOrEmpty(cardName) ? "破坏" : $"💀 {cardName}");

    public void PlayBanish(Vector2 unitCenter, string cardName = "")
        => Push("banish", unitCenter, new Color("38BDF8"), 0.48f, "🌀 消失");

    public void PlayEnterField(Vector2 unitCenter, Control unitWidget = null)
    {
        if (unitWidget != null && IsInstanceValid(unitWidget))
        {
            unitWidget.PivotOffset = unitWidget.Size * 0.5f;
            unitWidget.Scale = new Vector2(1.30f, 1.30f);
            var tw = CreateTween();
            tw.TweenProperty(unitWidget, "scale", Vector2.One, 0.22f)
              .SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.Out);
        }
        Push("summon", unitCenter, new Color("FBBF24"), 0.40f);
    }

    /// <summary>身材增益：脚下金绿光环 + 向上光柱 + 飘字。</summary>
    /// <summary>扩散光环（复用 summon 的环形绘制）。</summary>
    private void PlayRing(Vector2 center, Color col, float dur)
        => Push("summon", center, col, dur);

    /// <summary>飘字（复用 damage 的文本绘制）。</summary>
    private void PlayFloatText(Vector2 center, string text, Color col)
        => Push("damage", center, col, 0.75f, text);

    /// <summary>把一张贴图从 1.8x 缩到 1.0x 镶进棋子。</summary>
    private void PlayStampTexture(Vector2 center, Texture2D tex)
    {
        var spr = new TextureRect
        {
            Texture = tex,
            Size = new Vector2(26, 26),
            PivotOffset = new Vector2(13, 13),
            Position = center - new Vector2(13, 13),
            MouseFilter = MouseFilterEnum.Ignore,
        };
        AddChild(spr);
        var tw = CreateTween();
        tw.TweenProperty(spr, "scale", Vector2.One, 0.22f)
          .From(Vector2.One * 1.8f)
          .SetTrans(Tween.TransitionType.Back).SetEase(Tween.EaseType.Out);
        tw.TweenInterval(0.35f);
        tw.TweenProperty(spr, "modulate", new Color(1, 1, 1, 0f), 0.25f);
        tw.TweenCallback(Callable.From(() => { if (IsInstanceValid(spr)) spr.QueueFree(); }));
    }

    public void PlayBuff(Vector2 center, string text = "")
    {
        PlayRing(center, new Color(0.35f, 1f, 0.62f), 0.55f);
        if (!string.IsNullOrEmpty(text)) PlayFloatText(center, text, new Color(0.55f, 1f, 0.72f));
    }

    /// <summary>身材减益：暗紫红收缩环 + 下沉飘字。</summary>
    public void PlayDebuff(Vector2 center, string text = "")
    {
        PlayRing(center, new Color(0.72f, 0.28f, 0.55f), 0.42f);
        if (!string.IsNullOrEmpty(text)) PlayFloatText(center, text, new Color(0.95f, 0.45f, 0.55f));
    }

    /// <summary>关键词赋予：徽章从 1.8x 缩到 1.0x 镶进棋子。</summary>
    public void PlayKeywordGrant(Vector2 center, string svgKey)
    {
        var tex = KeywordSvgAtlas.Get(svgKey);
        if (tex != null) PlayStampTexture(center, tex);
        PlayRing(center, new Color(1f, 0.86f, 0.35f), 0.38f);
    }

    /// <summary>沉默：一圈灰白震动环。</summary>
    public void PlaySilence(Vector2 center)
    {
        PlayRing(center, new Color(0.78f, 0.80f, 0.86f), 0.50f);
        PlayFloatText(center, "沉默", new Color(0.85f, 0.87f, 0.92f));
    }

    public void PlayEvolve(Vector2 unitCenter, bool isSuper)
        => Push("evolve", unitCenter,
                isSuper ? new Color("C084FC") : new Color("F59E0B"), 0.65f,
                isSuper ? "★ 超进化!" : "✦ 进化!");

    /// <summary>手动超进化滞空蓄力紫金能量收缩环。</summary>
    public void PlaySuperEvolveCharge(Vector2 airCenter, float duration = 0.30f)
        => Push("evolve_charge_super", airCenter, new Color("C084FC"), Mathf.Clamp(duration, 0.16f, 0.42f));

    /// <summary>
    /// 随从进化猛砸落地冲击特效（无灰尘烟雾，三档清晰区分）：
    ///   · 能力进化：轻量单环光效 + 微星；
    ///   · 手动普通进化：金色双环透视冲击波 + 金色火星；
    ///   · 手动超进化：三层紫金/虹白/耀金冲击波纹 + 地面放射状紫金裂纹残影 + 紫金十字星芒。
    /// </summary>
    public void PlayEvolveSlamImpact(Vector2 unitBottomCenter, bool isManual, bool isSuper)
    {
        string kind = isManual
            ? (isSuper ? "evolve_slam_super" : "evolve_slam_manual")
            : (isSuper ? "evolve_slam_ability_super" : "evolve_slam_ability");
        float dur = isManual ? (isSuper ? 0.72f : 0.56f) : 0.36f;
        Color col = isSuper ? new Color("C084FC") : new Color("F59E0B");
        Push(kind, unitBottomCenter, col, dur);
    }

    public void PlayTransform(Vector2 unitCenter)
        => Push("transform", unitCenter, new Color("22D3EE"), 0.48f, "❖ 变身");

    /// <summary>瞬念召唤：金色星环光柱 + 飘字。</summary>
    public void PlayInvoke(Vector2 unitCenter)
    {
        Push("evolve", unitCenter, new Color("38BDF8"), 0.65f, "✦ 瞬念召唤!");
        PlayRing(unitCenter, new Color("FDE047"), 0.55f);
    }

    /// <summary>已有全屏施法电影时，只反馈真实额外回合数量，无第二套门特效。</summary>
    public void PlayExtraTurnNotice(Vector2 leaderCenter, int count)
        => PlayFloatText(leaderCenter - new Vector2(0, 22f), $"额外回合 +{count}", new Color("FDE047"));

    /// <summary>葬送：冥紫幽火吞噬漩涡 + 飘字。</summary>
    public void PlayBurialRite(Vector2 pos)
    {
        Push("banish", pos, new Color("A855F7"), 0.55f);
        PlayFloatText(pos, "✦ 葬送", new Color("C084FC"));
    }

    /// <summary>合体：青金双色汇聚光环 + 飘字。</summary>
    public void PlayBoardMerge(Vector2 pos)
    {
        PlayRing(pos, new Color("22D3EE"), 0.55f);
        PlayRing(pos, new Color("FDE047"), 0.42f);
        PlayFloatText(pos, "❖ 合体!", new Color("FEF08A"));
    }

    /// <summary>载具搭乘：机械蓝金锁定环 + 飘字。</summary>
    public void PlayManeuver(Vector2 pos)
    {
        PlayRing(pos, new Color("38BDF8"), 0.48f);
        PlayFloatText(pos, "⚙ 搭乘", new Color("7DD3FC"));
    }

    /// <summary>Local result notice, after the serialized victory movie.</summary>
    public void PlaySpecialWinNotice(Vector2 leaderCenter)
        => PlayFloatText(leaderCenter - new Vector2(0,22f), "特殊胜利", new Color("FACC15"));

    /// <summary>替换牌组：紫红魔典重塑漩涡 + 飘字。</summary>
    public void PlayReplaceDeck(Vector2 center)
    {
        Push("banish", center, new Color("F43F5E"), 0.72f);
        PlayRing(center, new Color("A855F7"), 0.65f);
        PlayFloatText(center, "✦ 牌组替换!", new Color("FDA4AF"));
    }

    /// <summary>重置攻击：耀金剑气双环再充能 + 飘字。</summary>
    public void PlayResetAttack(Vector2 center)
    {
        PlayRing(center, new Color("FACC15"), 0.48f);
        PlayFloatText(center, "⚔ 再次攻击", new Color("FEF08A"));
    }

    /// <summary>费用变动：减费星青光 / 增费赤红光 + 飘字。</summary>
    public void PlayCostModify(Vector2 center, int delta)
    {
        bool cheaper = delta < 0;
        Color col = cheaper ? new Color("38BDF8") : new Color("F87171");
        string txt = cheaper ? $"费用 {delta}" : $"费用 +{delta}";
        PlayRing(center, col, 0.36f);
        PlayFloatText(center, txt, col);
    }

    /// <summary>主战者生命上限变动：耀金光环 + 上限飘字。</summary>
    public void PlayMaxLifeChange(Vector2 leaderCenter, int delta)
    {
        string txt = "♥ 上限 " + (delta >= 0 ? "+" : "") + delta;
        Color col = delta >= 0 ? new Color("FDE047") : new Color("F87171");
        PlayRing(leaderCenter, col, 0.58f);
        PlayFloatText(leaderCenter, txt, col);
    }

    // ---------------------------------------------------------------- 绘制

    public override void _Draw()
    {
        var (rendered, phase) = RenderedAttack();
        if (rendered is { } attack && _gpuSamples?.HandlesAttack(attack.Template)!=true)
            AttackFxLibrary.Draw(this, attack.Template, _attackSource, _attackTarget,
                attack.Primary, attack.Secondary, phase, attack.Strength);
        for(int i=0;i<_localEntries.Count;i++)
        {
            var entry=_localEntries[i];
            if(_gpuSamples?.HandlesLocal(i,entry.profile.Template)!=true)
                EntryFxLibrary.DrawLocal(this, entry.profile.Template, entry.center,
                    entry.profile.Primary, entry.profile.Secondary, entry.progress, entry.profile.Strength);
        }
        foreach (var damage in _abilityDamage)
            AbilityDamageFxLibrary.Draw(this, damage.Center, damage.Amount,
                Mathf.Clamp(damage.Elapsed / damage.Duration, 0f, 1f), damage.Dominant);
        if (_effects.Count == 0) return;
        var font = ThemeDB.FallbackFont;

        foreach (var fx in _effects)
        {
            float t = Mathf.Clamp(fx.Elapsed / fx.Duration, 0f, 1f);
            float alpha = 1f - t;

            switch (fx.Kind)
            {
                case "slash":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    // 三层弧形剑光 + 十字爆心星芒 + 火花短线
                    float r = 22f + e * 54f;
                    DrawArc(fx.Pos, r, -2.35f + e * 0.4f, 0.35f + e * 0.4f, 28,
                            new Color(1f, 0.78f, 0.18f, alpha * 0.55f), 11f * (1f - t * 0.6f));
                    DrawArc(fx.Pos, r * 0.96f, -2.2f + e * 0.4f, 0.2f + e * 0.4f, 28,
                            new Color(1f, 0.98f, 0.85f, alpha), 4.5f * (1f - t * 0.5f));
                    Vector2 d1 = new Vector2(1, -0.85f).Normalized() * (44f * (0.35f + e * 0.85f));
                    Vector2 d2 = new Vector2(1, 0.85f).Normalized() * (34f * (0.35f + e * 0.75f));
                    DrawLine(fx.Pos - d1, fx.Pos + d1, new Color(1f, 0.85f, 0.25f, alpha * 0.6f), 8f * (1f - t * 0.5f));
                    DrawLine(fx.Pos - d1, fx.Pos + d1, new Color(1f, 1f, 1f, alpha), 3.2f);
                    DrawLine(fx.Pos - d2, fx.Pos + d2, new Color(1f, 0.92f, 0.45f, alpha * 0.85f), 2.8f);
                    DrawCircle(fx.Pos, 16f * (1f - t), new Color(1f, 0.98f, 0.85f, alpha * 0.8f));
                    for (int s = 0; s < 8; s++)
                    {
                        float a = s * Mathf.Tau / 8f + 0.25f;
                        Vector2 dir = new(Mathf.Cos(a), Mathf.Sin(a));
                        DrawLine(fx.Pos + dir * (10f + e * 26f), fx.Pos + dir * (22f + e * 48f),
                                 new Color(1f, 0.90f, 0.40f, alpha * 0.85f), 2.0f);
                    }
                    break;
                }
                case "damage":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    float r = 16f + e * 52f;
                    DrawCircle(fx.Pos, r * 0.52f, fx.PrimaryColor with { A = alpha * 0.32f });
                    DrawArc(fx.Pos, r, 0, Mathf.Tau, 36, fx.PrimaryColor with { A = alpha * 0.92f }, 4.0f * (1f - t * 0.4f));
                    DrawArc(fx.Pos, r * 0.68f, 0, Mathf.Tau, 28, new Color(1f, 0.85f, 0.85f, alpha * 0.7f), 2.0f);
                    for (int k = 0; k < 6; k++)
                    {
                        float a = k * Mathf.Tau / 6f + 0.4f;
                        Vector2 dir = new(Mathf.Cos(a), Mathf.Sin(a));
                        DrawLine(fx.Pos + dir * (r * 0.45f), fx.Pos + dir * (r * 1.12f),
                                 fx.PrimaryColor.Lightened(0.25f) with { A = alpha * 0.8f }, 2.2f);
                    }
                    // 非数字短文本（如「✦ 葬送」「♥ 上限 +2」「沉默」等）走带阴影飘字
                    if (!string.IsNullOrEmpty(fx.Text) && !fx.Text.StartsWith("-", StringComparison.Ordinal))
                    {
                        Vector2 p = fx.Pos + new Vector2(-36f, -14f - e * 34f);
                        DrawString(font, p + new Vector2(1.8f, 1.8f), fx.Text,
                                   HorizontalAlignment.Left, -1, 19, new Color(0, 0, 0, alpha * 0.85f));
                        DrawString(font, p, fx.Text, HorizontalAlignment.Left, -1, 19,
                                   fx.PrimaryColor.Lightened(0.20f) with { A = alpha });
                    }
                    break;
                }
                case "barrier":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    float r = 24f + e * 38f;
                    // 发光六边形蜂巢护盾
                    var hex = new Vector2[7];
                    for (int i = 0; i < 7; i++)
                    {
                        float a = i * Mathf.Tau / 6f - Mathf.Pi * 0.5f;
                        hex[i] = fx.Pos + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;
                    }
                    DrawColoredPolygon(hex[..6], new Color(0.22f, 0.75f, 1f, alpha * 0.22f));
                    DrawPolyline(hex, new Color(0.55f, 0.92f, 1f, alpha * 0.95f), 3.2f, antialiased: true);
                    DrawArc(fx.Pos, r * 0.72f, 0, Mathf.Tau, 32, new Color(1f, 1f, 1f, alpha * 0.65f), 1.8f);
                    if (!string.IsNullOrEmpty(fx.Text))
                    {
                        Vector2 p = fx.Pos + new Vector2(-34f, -14f - e * 32f);
                        DrawString(font, p + new Vector2(2f, 2f), fx.Text,
                                   HorizontalAlignment.Left, -1, 21, new Color(0, 0, 0, alpha));
                        DrawString(font, p, fx.Text, HorizontalAlignment.Left, -1, 21,
                                   new Color(0.75f, 0.95f, 1f, alpha));
                    }
                    break;
                }
                case "heal":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    float r = 18f + e * 44f;
                    DrawCircle(fx.Pos, r * 0.65f, new Color(0.20f, 0.92f, 0.55f, alpha * 0.24f));
                    DrawArc(fx.Pos, r, 0, Mathf.Tau, 36, new Color(0.32f, 0.98f, 0.62f, alpha * 0.9f), 3.0f);
                    DrawArc(fx.Pos, r * 0.62f, 0, Mathf.Tau, 28, new Color(0.85f, 1f, 0.90f, alpha * 0.75f), 1.8f);
                    // 5 枚飘浮上升的十字圣光星芒
                    for (int i = 0; i < 5; i++)
                    {
                        float ox = (i - 2) * 14f + Mathf.Sin(t * 6f + i) * 4f;
                        float oy = 16f - e * (44f + (i % 3) * 14f);
                        Vector2 sp = fx.Pos + new Vector2(ox, oy);
                        DrawLine(sp + new Vector2(-5, 0), sp + new Vector2(5, 0), new Color(0.75f, 1f, 0.85f, alpha), 2.0f);
                        DrawLine(sp + new Vector2(0, -5), sp + new Vector2(0, 5), new Color(0.75f, 1f, 0.85f, alpha), 2.0f);
                    }
                    break;
                }
                case "destroy":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    float r = 14f + e * 62f;
                    DrawCircle(fx.Pos, r * 0.55f, new Color(0.65f, 0.06f, 0.10f, alpha * 0.45f));
                    DrawArc(fx.Pos, r, 0, Mathf.Tau, 32, new Color(1f, 0.26f, 0.22f, alpha * 0.92f), 3.5f);
                    // 8 片旋转飞散的菱形碎片
                    for (int i = 0; i < 8; i++)
                    {
                        float a = i * Mathf.Tau / 8f + 0.2f;
                        Vector2 dir = new(Mathf.Cos(a), Mathf.Sin(a));
                        Vector2 perp = new(-dir.Y, dir.X);
                        Vector2 c = fx.Pos + dir * (12f + e * 54f);
                        float sz = 7.5f * (1f - t * 0.45f);
                        var shard = new[] { c + dir * sz * 1.4f, c + perp * sz * 0.6f, c - dir * sz, c - perp * sz * 0.6f };
                        DrawColoredPolygon(shard, (i % 2 == 0)
                            ? new Color(1f, 0.32f, 0.24f, alpha)
                            : new Color(1f, 0.78f, 0.28f, alpha * 0.9f));
                    }
                    break;
                }
                case "banish":
                {
                    float r = Mathf.Max(2f, 58f * (1f - t));
                    DrawCircle(fx.Pos, r * 0.45f, new Color(0.10f, 0.04f, 0.22f, alpha * 0.55f));
                    DrawArc(fx.Pos, r, t * 7f, t * 7f + Mathf.Pi * 1.65f, 32,
                            fx.PrimaryColor with { A = alpha }, 3.8f);
                    DrawArc(fx.Pos, r * 0.68f, -t * 9f, -t * 9f + Mathf.Pi * 1.5f, 28,
                            new Color(0.78f, 0.55f, 1f, alpha * 0.92f), 2.8f);
                    DrawArc(fx.Pos, r * 0.36f, t * 12f, t * 12f + Mathf.Pi * 1.4f, 20,
                            new Color(1f, 1f, 1f, alpha * 0.85f), 2.0f);
                    for (int i = 0; i < 6; i++)
                    {
                        float a = i * Mathf.Tau / 6f + t * 5.5f;
                        Vector2 sp = fx.Pos + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * (r * 0.95f);
                        DrawCircle(sp, 3.0f * (1f - t * 0.5f), new Color(0.75f, 0.95f, 1f, alpha));
                    }
                    break;
                }
                case "summon":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    float r = 20f + e * 48f;
                    DrawCircle(fx.Pos, r * 0.55f, fx.PrimaryColor with { A = alpha * 0.18f });
                    DrawArc(fx.Pos, r, 0, Mathf.Tau, 40, fx.PrimaryColor with { A = alpha * 0.92f }, 2.8f);
                    DrawArc(fx.Pos, r * 0.74f, 0, Mathf.Tau, 32, Colors.White with { A = alpha * 0.72f }, 1.6f);
                    // 旋转六芒星法阵（双反向三角形）
                    float sr = r * 0.72f;
                    for (int tri = 0; tri < 2; tri++)
                    {
                        float baseA = (tri == 0 ? t * 1.8f : -t * 1.8f + Mathf.Pi / 3f);
                        var pts = new Vector2[4];
                        for (int k = 0; k < 4; k++)
                        {
                            float a = baseA + k * Mathf.Tau / 3f;
                            pts[k] = fx.Pos + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * sr;
                        }
                        DrawPolyline(pts, fx.PrimaryColor.Lightened(0.2f) with { A = alpha * 0.7f }, 1.6f, antialiased: true);
                    }
                    break;
                }
                case "transform":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    float r = 18f + e * 52f;
                    // 旋转棱镜双菱形 + 折射星芒
                    for (int k = 0; k < 2; k++)
                    {
                        float rot = (k == 0 ? t * 3.2f : -t * 2.4f + Mathf.Pi * 0.25f);
                        float dr = k == 0 ? r : r * 0.68f;
                        var pts = new Vector2[5];
                        for (int i = 0; i < 5; i++)
                        {
                            float a = rot + i * Mathf.Pi * 0.5f;
                            pts[i] = fx.Pos + new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * dr;
                        }
                        DrawPolyline(pts, (k == 0 ? new Color(0.22f, 0.90f, 1f, alpha) : new Color(0.82f, 0.62f, 1f, alpha)), 2.8f, antialiased: true);
                    }
                    DrawCircle(fx.Pos, 14f * (1f - t), new Color(1f, 1f, 1f, alpha * 0.9f));
                    break;
                }
                case "evolve":
                {
                    float e = 1f - Mathf.Pow(1f - t, 3f);
                    // 三层渐变天降进化光柱
                    float outerW = 86f * (1f - t * 0.45f);
                    float midW = 50f * (1f - t * 0.55f);
                    float coreW = 20f * (1f - t * 0.65f);
                    DrawRect(new Rect2(fx.Pos.X - outerW * 0.5f, fx.Pos.Y - 190f, outerW, 240f),
                             fx.PrimaryColor with { A = alpha * 0.22f });
                    DrawRect(new Rect2(fx.Pos.X - midW * 0.5f, fx.Pos.Y - 190f, midW, 240f),
                             fx.PrimaryColor with { A = alpha * 0.45f });
                    DrawRect(new Rect2(fx.Pos.X - coreW * 0.5f, fx.Pos.Y - 190f, coreW, 240f),
                             new Color(1f, 0.98f, 0.85f, alpha * 0.72f));
                    // 底部双层扩散星环 + 8 道上升光羽
                    DrawArc(fx.Pos, 24f + e * 72f, 0, Mathf.Tau, 44, fx.PrimaryColor with { A = alpha }, 3.8f);
                    DrawArc(fx.Pos, 14f + e * 48f, 0, Mathf.Tau, 32, new Color(1f, 0.96f, 0.78f, alpha), 2.4f);
                    for (int i = 0; i < 8; i++)
                    {
                        float ox = (i - 3.5f) * 12f;
                        float oy = 20f - e * (110f + (i % 3) * 30f);
                        DrawLine(fx.Pos + new Vector2(ox, oy), fx.Pos + new Vector2(ox, oy + 16f),
                                 new Color(1f, 0.95f, 0.72f, alpha * 0.85f), 2.2f);
                    }
                    if (!string.IsNullOrEmpty(fx.Text))
                    {
                        Vector2 tp = fx.Pos + new Vector2(-42f, -34f - e * 32f);
                        DrawString(font, tp + new Vector2(2, 2), fx.Text,
                                   HorizontalAlignment.Left, -1, 22, new Color(0.08f, 0.02f, 0.16f, alpha));
                        DrawString(font, tp, fx.Text,
                                   HorizontalAlignment.Left, -1, 22, new Color(1f, 0.96f, 0.72f, alpha));
                    }
                    break;
                }
                case "evolve_charge_super":
                {
                    // 手动超进化滞空蓄力：紫金能量环向随从中心高速收缩聚能 + 内收能量线
                    float eIn = t * t;
                    float vis = t < 0.82f ? Mathf.Clamp(t * 4f, 0f, 1f) : (1f - (t - 0.82f) / 0.18f);
                    float rOuter = Mathf.Lerp(118f, 24f, eIn);
                    float rInner = Mathf.Lerp(82f, 16f, t);
                    DrawArc(fx.Pos, rOuter, 0f, Mathf.Tau, 48, new Color(0.76f, 0.46f, 1f, vis * 0.88f), 4.2f, antialiased: true);
                    DrawArc(fx.Pos, rInner, 0f, Mathf.Tau, 40, new Color(1f, 0.90f, 0.48f, vis * 0.82f), 2.6f, antialiased: true);
                    for (int i = 0; i < 10; i++)
                    {
                        float a = i * Mathf.Tau / 10f + t * 1.8f;
                        Vector2 dir = new(Mathf.Cos(a), Mathf.Sin(a));
                        DrawLine(fx.Pos + dir * (rOuter + 14f), fx.Pos + dir * Mathf.Max(14f, rOuter - 14f),
                                 i % 2 == 0 ? new Color(0.86f, 0.62f, 1f, vis * 0.85f) : new Color(1f, 0.94f, 0.65f, vis * 0.85f),
                                 2.4f);
                    }
                    break;
                }
                case "evolve_slam_manual":
                case "evolve_slam_super":
                case "evolve_slam_ability":
                case "evolve_slam_ability_super":
                {
                    bool isManualSlam = fx.Kind is "evolve_slam_manual" or "evolve_slam_super";
                    bool isSuperSlam = fx.Kind is "evolve_slam_super" or "evolve_slam_ability_super";
                    float eOut = 1f - Mathf.Pow(1f - t, 3f);
                    float eFast = 1f - Mathf.Pow(1f - t, 4f);

                    // 1) 手动超进化专属：地面短暂放射状紫金能量裂纹与残影光晕
                    if (isManualSlam && isSuperSlam)
                    {
                        float crackFade = t < 0.10f ? (t / 0.10f) : Mathf.Pow(1f - (t - 0.10f) / 0.90f, 1.25f);
                        DrawSetTransform(fx.Pos, 0f, new Vector2(1f, 0.38f));
                        DrawCircle(Vector2.Zero, 78f + eOut * 48f, new Color(0.62f, 0.28f, 0.96f, crackFade * 0.28f));
                        for (int c = 0; c < 10; c++)
                        {
                            float ca = c * Mathf.Tau / 10f + 0.15f;
                            float len = (68f + (c % 3) * 26f) * Mathf.Clamp(t * 6f, 0.25f, 1f);
                            Vector2 d = new(Mathf.Cos(ca), Mathf.Sin(ca));
                            Vector2 perp = new(-d.Y, d.X);
                            Vector2 pMid = d * (len * 0.52f) + perp * ((c % 2 == 0 ? 1f : -1f) * 8f);
                            Vector2 pEnd = d * len;
                            DrawLine(Vector2.Zero, pMid, new Color(0.16f, 0.05f, 0.28f, crackFade * 0.85f), 5.2f);
                            DrawLine(pMid, pEnd, new Color(0.16f, 0.05f, 0.28f, crackFade * 0.72f), 3.2f);
                            DrawLine(Vector2.Zero, pMid, new Color(0.92f, 0.72f, 1f, crackFade * 0.95f), 2.4f);
                            DrawLine(pMid, pEnd, new Color(1f, 0.94f, 0.65f, crackFade * 0.85f), 1.5f);
                        }
                        DrawSetTransform(fx.Pos, 0f, Vector2.One);
                    }

                    // 2) 砸地瞬间地面中心爆闪
                    if (t < 0.22f)
                    {
                        float fl = 1f - t / 0.22f;
                        float flSq = fl * fl;
                        float flashRx = (isManualSlam ? (isSuperSlam ? 112f : 82f) : 42f) * (0.45f + 0.55f * (1f - fl));
                        DrawSetTransform(fx.Pos, 0f, new Vector2(1f, 0.40f));
                        DrawCircle(Vector2.Zero, flashRx, fx.PrimaryColor with { A = flSq * (isManualSlam ? 0.54f : 0.26f) });
                        DrawCircle(Vector2.Zero, flashRx * 0.56f, new Color(1f, 0.98f, 0.88f, flSq * (isManualSlam ? 0.88f : 0.42f)));
                        DrawSetTransform(fx.Pos, 0f, Vector2.One);
                    }

                    // 3) 地面透视椭圆冲击波纹（暗底衬托 + 主环；手动超进化双层紫金+虹白波纹）
                    float ringA = Mathf.Pow(1f - t, 1.3f);
                    float rx1 = isManualSlam ? (isSuperSlam ? 38f + eFast * 168f : 30f + eFast * 126f) : 18f + eFast * 60f;
                    DrawSetTransform(fx.Pos, 0f, new Vector2(1f, 0.36f));
                    if (isManualSlam)
                    {
                        DrawArc(Vector2.Zero, rx1, 0f, Mathf.Tau, 48,
                                new Color(0.14f, 0.10f, 0.06f, ringA * 0.58f),
                                (isSuperSlam ? 12f : 9f) * (1f - t * 0.45f), antialiased: true);
                    }
                    DrawArc(Vector2.Zero, rx1, 0f, Mathf.Tau, 48,
                            fx.PrimaryColor with { A = ringA * (isManualSlam ? 0.96f : 0.62f) },
                            (isManualSlam ? (isSuperSlam ? 7.2f : 5.2f) : 2.6f) * (1f - t * 0.50f), antialiased: true);
                    if (isManualSlam)
                    {
                        float rx2 = 20f + eOut * (isSuperSlam ? 128f : 88f);
                        Color ring2Col = isSuperSlam
                            ? new Color(1f, 0.97f, 0.92f, ringA * 0.94f)
                            : new Color(1f, 0.95f, 0.76f, ringA * 0.86f);
                        DrawArc(Vector2.Zero, rx2, 0f, Mathf.Tau, 44, ring2Col,
                                (isSuperSlam ? 4.4f : 3.2f) * (1f - t * 0.45f), antialiased: true);
                        if (isSuperSlam)
                        {
                            float rx3 = 14f + eOut * 92f;
                            DrawArc(Vector2.Zero, rx3, 0f, Mathf.Tau, 36,
                                    new Color(1f, 0.86f, 0.36f, ringA * 0.82f), 2.8f * (1f - t * 0.45f), antialiased: true);
                        }
                    }
                    DrawSetTransform(fx.Pos, 0f, Vector2.One);

                    // 4) 飞溅金色火星与超进化紫金十字星芒（已移除全部灰尘/烟雾粒子）
                    int sparkCount = isManualSlam ? (isSuperSlam ? 22 : 14) : 5;
                    for (int i = 0; i < sparkCount; i++)
                    {
                        float side = (i % 2 == 0 ? 1f : -1f);
                        float spread = 0.28f + ((i * 53) % 100) / 100f * 0.88f;
                        float vx = side * (isManualSlam ? (isSuperSlam ? 175f : 142f) : 64f) * spread;
                        float vy = -(isManualSlam ? (isSuperSlam ? 122f : 92f) : 42f) * (0.45f + ((i * 29) % 100) / 100f * 0.75f);
                        float grav = isManualSlam ? 260f : 160f;
                        Vector2 sp = fx.Pos + new Vector2(vx * t, vy * t + 0.5f * grav * t * t);
                        float sFade = Mathf.Clamp(1f - t * 1.12f, 0f, 1f);
                        if (sFade <= 0.01f) continue;

                        if (isManualSlam && isSuperSlam && i % 3 == 0)
                        {
                            // 紫金十字星芒
                            float star = 8.5f * (1f - t * 0.45f);
                            Color sc = i % 6 == 0 ? new Color(1f, 0.94f, 0.62f, sFade) : new Color(0.88f, 0.64f, 1f, sFade);
                            DrawLine(sp + new Vector2(-star, 0), sp + new Vector2(star, 0), sc, 2.2f);
                            DrawLine(sp + new Vector2(0, -star), sp + new Vector2(0, star), sc, 2.2f);
                        }
                        else
                        {
                            Vector2 velDir = new Vector2(vx, vy + grav * t).Normalized();
                            Color sc = (isSuperSlam && i % 2 == 1)
                                ? new Color(0.86f, 0.56f, 1f, sFade * 0.96f)
                                : new Color(1f, 0.88f, 0.40f, sFade * 0.96f);
                            DrawLine(sp, sp - velDir * (isManualSlam ? (isSuperSlam ? 14f : 11f) : 5.5f), sc, isManualSlam ? 2.8f : 1.7f);
                        }
                    }
                    break;
                }
                case "special_win":
                {
                    float fadeIn = Mathf.Clamp(t / 0.15f, 0f, 1f);
                    float fadeOut = t > 0.75f ? Mathf.Clamp((1f - t) / 0.25f, 0f, 1f) : 1f;
                    float vis = fadeIn * fadeOut;
                    DrawRect(new Rect2(Vector2.Zero, Size), new Color(0.18f, 0.12f, 0.02f, 0.42f * vis));
                    float beamW = 90f + t * 220f;
                    DrawRect(new Rect2(fx.Pos.X - beamW * 0.5f, 0f, beamW, Size.Y),
                             new Color(1f, 0.92f, 0.45f, 0.38f * vis));
                    DrawCircle(fx.Pos, 60f + t * 180f, new Color(1f, 0.97f, 0.78f, 0.50f * vis));
                    for (int rIdx = 0; rIdx < 12; rIdx++)
                    {
                        float ra = rIdx * Mathf.Tau / 12f + t * 0.8f;
                        DrawLine(fx.Pos, fx.Pos + new Vector2(Mathf.Cos(ra), Mathf.Sin(ra)) * (140f + t * 240f),
                                 new Color(1f, 0.90f, 0.38f, 0.78f * vis), 3.5f);
                    }
                    if (!string.IsNullOrEmpty(fx.Text))
                        DrawString(font, fx.Pos + new Vector2(-105f, 10f - t * 20f), fx.Text,
                                   HorizontalAlignment.Left, -1, 30, new Color(1f, 0.98f, 0.76f, vis));
                    break;
                }
                case "dimension_gate":
                {
                    float fadeIn = Mathf.Clamp(t / 0.12f, 0f, 1f);
                    float fadeOut = t > 0.78f ? Mathf.Clamp((1f - t) / 0.22f, 0f, 1f) : 1f;
                    float vis = fadeIn * fadeOut;

                    // 1) 全屏深空紫蓝时空幕布
                    DrawRect(new Rect2(Vector2.Zero, Size), new Color(0.05f, 0.03f, 0.14f, 0.58f * vis));

                    // 2) 双层反向旋转星象时钟魔法阵
                    float ringR = 175f + t * 35f;
                    DrawArc(fx.Pos, ringR, 0f, Mathf.Tau, 64, new Color(0.56f, 0.78f, 1f, 0.72f * vis), 3.0f);
                    DrawArc(fx.Pos, ringR * 0.84f, 0f, Mathf.Tau, 56, new Color(0.98f, 0.84f, 0.36f, 0.85f * vis), 2.2f);
                    for (int k = 0; k < 12; k++)
                    {
                        float ang = k * Mathf.Tau / 12f + t * 1.4f;
                        Vector2 p1 = fx.Pos + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * (ringR * 0.84f);
                        Vector2 p2 = fx.Pos + new Vector2(Mathf.Cos(ang), Mathf.Sin(ang)) * ringR;
                        DrawLine(p1, p2, new Color(1f, 0.92f, 0.55f, 0.9f * vis), 2.4f);
                    }

                    // 3) 门体开启进度（OutCubic 缓动双开）
                    float openRaw = Mathf.Clamp((t - 0.18f) / 0.54f, 0f, 1f);
                    float open = 1f - Mathf.Pow(1f - openRaw, 3f);
                    float gateH = 310f;
                    float doorW = 105f;
                    float gap = open * 150f;

                    // 4) 门内喷涌出的时空核心与 16 道放射光束
                    if (open > 0.01f)
                    {
                        DrawRect(new Rect2(fx.Pos.X - gap, fx.Pos.Y - gateH * 0.5f, gap * 2f, gateH),
                                 new Color(0.55f, 0.85f, 1f, (0.35f + 0.45f * open) * vis));
                        DrawCircle(fx.Pos, 45f + open * 110f, new Color(0.90f, 0.96f, 1f, 0.45f * open * vis));
                        DrawCircle(fx.Pos, 24f + open * 55f, new Color(1f, 0.98f, 0.85f, 0.82f * open * vis));
                        for (int rIdx = 0; rIdx < 16; rIdx++)
                        {
                            float ra = rIdx * Mathf.Tau / 16f - t * 0.9f;
                            float rayLen = 80f + open * 260f;
                            Color rc = (rIdx % 2 == 0)
                                ? new Color(0.42f, 0.88f, 1f, 0.65f * open * vis)
                                : new Color(0.82f, 0.55f, 1f, 0.60f * open * vis);
                            DrawLine(fx.Pos, fx.Pos + new Vector2(Mathf.Cos(ra), Mathf.Sin(ra)) * rayLen, rc, 3.2f);
                        }
                    }

                    // 5) 左右两扇带金色雕纹边框的次元巨门（透视收窄模拟旋转开启）
                    float perspW = doorW * (1f - open * 0.42f);
                    var leftDoor = new Rect2(fx.Pos.X - gap - perspW, fx.Pos.Y - gateH * 0.5f, perspW, gateH);
                    var rightDoor = new Rect2(fx.Pos.X + gap, fx.Pos.Y - gateH * 0.5f, perspW, gateH);
                    var doorFill = new Color(0.11f, 0.09f, 0.24f, 0.96f * vis);
                    var goldBorder = new Color(0.98f, 0.82f, 0.34f, 0.95f * vis);
                    var innerRune = new Color(0.38f, 0.85f, 1f, 0.80f * vis);

                    foreach (var dr in new[] { leftDoor, rightDoor })
                    {
                        DrawRect(dr, doorFill);
                        DrawRect(dr, goldBorder, filled: false, width: 3.5f);
                        var inset = dr.Grow(-10f);
                        if (inset.Size.X > 6f)
                        {
                            DrawRect(inset, innerRune, filled: false, width: 1.8f);
                            DrawLine(new Vector2(inset.Position.X + inset.Size.X * 0.5f, inset.Position.Y + 12f),
                                     new Vector2(inset.Position.X + inset.Size.X * 0.5f, inset.End.Y - 12f),
                                     goldBorder, 1.8f);
                        }
                    }

                    // 6) 中央艺术标题浮现
                    if (open > 0.25f && !string.IsNullOrEmpty(fx.Text))
                    {
                        float textA = Mathf.Clamp((open - 0.25f) / 0.35f, 0f, 1f) * vis;
                        Vector2 textPos = fx.Pos + new Vector2(-155f, 12f - open * 16f);
                        DrawString(font, textPos + new Vector2(2, 2), fx.Text,
                                   HorizontalAlignment.Left, -1, 26, new Color(0.12f, 0.04f, 0.28f, textA));
                        DrawString(font, textPos, fx.Text,
                                   HorizontalAlignment.Left, -1, 26, new Color(1f, 0.95f, 0.72f, textA));
                    }
                    break;
                }

                case "turn_banner":
                {
                    Vector2 sz = Size;
                    if (sz.X <= 0 || sz.Y <= 0) break;
                    // 0..0.22 滑入, 0.22..0.76 稳定展示, 0.76..1.0 滑出淡隐
                    float banAlpha;
                    float slideX;
                    if (t < 0.22f)
                    {
                        float k = t / 0.22f;
                        float e = 1f - MathF.Pow(1f - k, 3f);
                        banAlpha = e;
                        slideX = Mathf.Lerp(-sz.X * 0.28f, 0f, e);
                    }
                    else if (t < 0.76f)
                    {
                        banAlpha = 1f;
                        slideX = Mathf.Lerp(0f, 10f, (t - 0.22f) / 0.54f);
                    }
                    else
                    {
                        float k = (t - 0.76f) / 0.24f;
                        float e = k * k;
                        banAlpha = 1f - e;
                        slideX = Mathf.Lerp(10f, sz.X * 0.28f, e);
                    }

                    float cy = sz.Y * 0.48f;
                    float bandH = 74f;
                    float bandTop = cy - bandH * 0.5f;

                    // 暗曜石底带 + 左右渐隐层次
                    DrawRect(new Rect2(0f, bandTop, sz.X, bandH),
                             new Color(0.04f, 0.06f, 0.11f, 0.80f * banAlpha));
                    DrawRect(new Rect2(sz.X * 0.12f, bandTop + 4f, sz.X * 0.76f, bandH - 8f),
                             new Color(fx.PrimaryColor.R, fx.PrimaryColor.G, fx.PrimaryColor.B, 0.12f * banAlpha));

                    // 上下鎏金/流光细线
                    var lineCol = new Color(fx.PrimaryColor.R, fx.PrimaryColor.G, fx.PrimaryColor.B, 0.92f * banAlpha);
                    DrawLine(new Vector2(0f, bandTop), new Vector2(sz.X, bandTop), lineCol, 2.2f);
                    DrawLine(new Vector2(0f, bandTop + bandH), new Vector2(sz.X, bandTop + bandH), lineCol, 2.2f);

                    // 中央菱形星徽装饰
                    float cx = sz.X * 0.5f + slideX;
                    var parts = (fx.Text ?? "").Split('\n');
                    string mainTxt = parts.Length > 0 ? parts[0] : "";
                    string subTxt = parts.Length > 1 ? parts[1] : "";

                    DrawString(font, new Vector2(cx - 260f, cy - 2f), mainTxt,
                               HorizontalAlignment.Center, 520f, 28,
                               new Color(0.02f, 0.02f, 0.05f, 0.85f * banAlpha));
                    DrawString(font, new Vector2(cx - 262f, cy - 4f), mainTxt,
                               HorizontalAlignment.Center, 520f, 28,
                               new Color(1f, 0.96f, 0.82f, banAlpha));
                    if (!string.IsNullOrEmpty(subTxt))
                    {
                        DrawString(font, new Vector2(cx - 260f, cy + 24f), subTxt,
                                   HorizontalAlignment.Center, 520f, 15,
                                   new Color(fx.PrimaryColor.R, fx.PrimaryColor.G, fx.PrimaryColor.B, 0.95f * banAlpha));
                    }
                    break;
                }
            }
        }
    }
}

// All 24 attack templates route by the existing four template prefixes.
// Piecewise monotone phase curves preserve the renderer's .65 actual contact
// convention and total length. The brief contact dwell is intentional: a
// fast strike needs a readable impact pose, then an initially fast dispersal
// and a gradually decelerating fade rather than uniform motion.
internal static class AttackMotionTiming
{
    private static float U(float t,float from,float to)=>Mathf.Clamp((t-from)/(to-from),0f,1f);
    private static float In(float u,float power)=>Mathf.Pow(u,power);
    private static float Out(float u,float power)=>1f-Mathf.Pow(1f-u,power);
    private static float Smooth(float u)=>u*u*(3f-2f*u);
    private static float Mix(float a,float b,float u)=>Mathf.Lerp(a,b,u);

    internal static (float phase,float impactScale) Sample(string template,float raw)
    {
        float t=Mathf.Clamp(raw,0f,1f), phase=t, pulse=0f, dwell=.72f, spread=.86f, reach=.90f;
        if(template.StartsWith("throw_",StringComparison.Ordinal))
        {
            // Visible draw-back, then projectile rapidly accelerates in flight.
            if(t<.29f) { float u=U(t,0f,.29f); phase=.20f*(.35f*u+.65f*In(u,2f)); }
            else if(t<.65f) { float u=U(t,.29f,.65f);phase=Mix(.20f,.65f,.12f*u+.88f*In(u,1.8f)); }
            pulse=.20f;
        }
        else if(template.StartsWith("arc_",StringComparison.Ordinal))
        {
            // Short coil, fast curved cut through its middle, taper to the tip.
            if(t<.23f) { float u=U(t,0f,.23f);phase=.18f*(.25f*u+.75f*Smooth(u)); }
            else if(t<.55f) phase=Mix(.18f,.62f,Smooth(U(t,.23f,.55f)));
            else if(t<.65f) phase=Mix(.62f,.65f,Out(U(t,.55f,.65f),1.8f));
            pulse=.23f;dwell=.70f;spread=.83f;reach=.89f;
        }
        else if(template.StartsWith("fall_",StringComparison.Ordinal))
        {
            // Target omen hangs momentarily, then gravity-like acceleration
            // drives the meteor/slash/pillar hard into the contact point.
            if(t<.34f) { float u=U(t,0f,.34f);phase=.24f*(.30f*u+.70f*Smooth(u)); }
            else if(t<.65f) {float u=U(t,.34f,.65f);phase=Mix(.24f,.65f,.10f*u+.90f*In(u,2.3f));}
            pulse=.29f;dwell=.73f;spread=.84f;reach=.91f;
        }
        else if(template.StartsWith("beam_",StringComparison.Ordinal))
        {
            // Concentrate before firing, establish the core very quickly, then
            // a sustained energy stream instead of treating it like a projectile.
            if(t<.22f) phase=.18f*In(U(t,0f,.22f),1.65f);
            else if(t<.34f) phase=Mix(.18f,.40f,Out(U(t,.22f,.34f),2.6f));
            else if(t<.65f) {float u=U(t,.34f,.65f);phase=Mix(.40f,.65f,.68f*u+.32f*Smooth(u));}
            pulse=.15f;dwell=.74f;spread=.87f;reach=.89f;
        }
        else return (t,1f);
        if(t>=.65f)
        {
            if(t<dwell) phase=Mix(.65f,.675f,Out(U(t,.65f,dwell),1.65f));
            else if(t<spread) phase=Mix(.675f,reach,Out(U(t,dwell,spread),2.25f));
            else phase=Mix(reach,1f,Out(U(t,spread,1f),2f));
        }
        // Local impact grows after contact, never makes the chess pieces lunge
        // or changes board geometry; the short bloom disappears with its tail.
        float hit=Smooth(U(t,.64f,.69f))*(1f-Smooth(U(t,dwell,.86f)));
        return (Mathf.Clamp(phase,0f,1f),1f+pulse*hit);
    }
}
