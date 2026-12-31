using System;
using Godot;
using ShadowverseFan.KernelV3.Vm;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Live2D;
using ShadowverseFan.Ui.Spine;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 主战者勋章：半圆拱形立绘框 + 镶嵌式 EP/SEP 双进化球 + 右侧红盾生命。
///
/// 进化球直接镶在拱框左右两侧（原版设计），不是浮在别处 ——
/// 玩家的手会自然落在拱框两侧找「进化」。
/// </summary>
public partial class LeaderMedallionWidget : Control
{
    /// <summary>
    /// 主战者实例，**实时**从控制器读取。
    ///
    /// 193 号文档 BUG1 断链 A：早先只在 Setup() 里赋值一次，缓存了开局那个对象。
    /// 客机 ApplyRemoteSnapshot 会重建实体，UI 却仍指向旧对象 ——
    /// 于是主战者血量永远显示 20。改成动态属性后引用永不过期。
    /// </summary>
    public RuntimeEntity Leader => _ctrl?.Leader(_playerId);
    public bool IsEnemy { get; private set; }

    // Both portraits use identical display dimensions (enlarged to showcase dynamic leaders).
    public float DisplayScale => 1.58f;
    public Vector2 PortraitCenterInParent => Position + new Vector2(FrameCx,
        FlipY(FrameT + FrameH * .55f)) * DisplayScale;
    public float ScaledHalfWidth => FrameCx * DisplayScale;
    private const float OrbInsetY = 22f;
    // A 2-unit outline must never straddle the render-target border. Both
    // frames use the same safe inset, including at fractional DPI scaling.
    private const float FrameEdgeInset = 4f;
    internal Rect2 FrameInParent => new(Position + new Vector2(FrameL, FrameT) * DisplayScale,
        new Vector2(FrameW, FrameH) * DisplayScale);

    internal void PlaceAtViewportEdge(float centerX, float viewportHeight)
    {
        float top = IsEnemy ? FrameEdgeInset : viewportHeight - FrameEdgeInset - FrameH * DisplayScale;
        Position = new Vector2(centerX - FrameCx * DisplayScale, top - FrameT * DisplayScale);
    }

    public event Action OnLeaderClicked;
    public event Action<bool> OnEvolveOrbClicked;   // true = 超进化

    private BattleSessionController _ctrl;
    private int _playerId;

    private LeaderPortraitView _portraitView;
    internal SpineViewportWidget BattleSpine =>
        _portraitView != null && IsInstanceValid(_portraitView) ? _portraitView.BattleSpine : null;
    internal Rect2 PortraitRectInParent => _portraitView != null && IsInstanceValid(_portraitView)
        ? new Rect2(Position + _portraitView.Position * DisplayScale, _portraitView.Size * DisplayScale)
        : FrameInParent;
    private Control _fgOverlay;
    private LeaderTimelineEffectPlayer _exciteFx;
    private float _exciteElapsed;
    private string _loadedLeaderCharacterId = "";
    private bool _hiddenForCutIn;

    /// <summary>进化全屏演出期间暂时隐藏拱框内立绘，避免框内外双分身穿帮；收回时恢复显示（可选从下升起回框动画）。</summary>
    public void SetPortraitHiddenForCutIn(bool hidden, bool animateReturn = false)
    {
        if (_hiddenForCutIn == hidden) return;
        _hiddenForCutIn = hidden;
        if (_portraitView != null && IsInstanceValid(_portraitView))
        {
            _portraitView.Visible = !hidden && _portraitView.IsShowingPortrait;
            if (!hidden && animateReturn && _portraitView.IsShowingPortrait)
                _portraitView.PlayReturnFromBottom(0.52f);
            else
                _portraitView.ResetReturnVisual();
        }
        QueueRedraw();
    }

    /// <summary>触发拱框内主战的轻度微动反应（如非 Spine 主战进化时同步点头/微笑）。</summary>
    public void TriggerEvolveReaction()
    {
        _portraitView?.TriggerTapReaction();
    }

    /// <summary>在拱形裁剪框内原位播放进化动画（敌方 10_extra_b1..b3），返回动画参考时长。</summary>
    internal float PlayGen1Request(ShadowverseFan.Ui.Spine.Gen1LeaderMotionPolicy.MotionRequest request,bool commitEvolved)
        => _portraitView?.PlayGen1Request(request,commitEvolved)??0f;

    internal void MarkGen1SkinEvolved() => _portraitView?.MarkGen1SkinEvolved();

    public float PlayInPlaceEvolveMotion(int evoIndex)
    {
        return _portraitView != null && IsInstanceValid(_portraitView)
            ? _portraitView.PlayInPlaceEvolveMotion(IsEnemy, evoIndex)
            : 0f;
    }

    private bool _isCandidate;

    private bool _isAttackLegal;
    private bool _isAttackHovered;
    private string _attackDenyReason;

    /// <summary>
    /// 拖拽攻击时的目标态。主战者与随从走同一套反馈：
    /// 合法亮绯红呼吸框，非法悬停画红叉并给出原因（例如「敌方有守护随从」）。
    /// </summary>
    public void SetAttackTargetState(bool isLegal, bool isHovered, string denyReason = null)
    {
        if (_isAttackLegal == isLegal && _isAttackHovered == isHovered
            && _attackDenyReason == denyReason) return;
        _isAttackLegal = isLegal;
        _isAttackHovered = isHovered;
        _attackDenyReason = denyReason;
        QueueRedraw();
    }
    private bool _dimmed;
    private float _pulseTime;

    /// <summary>挂起选择时的候选态（金色呼吸圈）/ 压暗态。</summary>
    public void SetChoiceState(bool isCandidate, bool dimmed)
    {
        _isCandidate = isCandidate;
        _dimmed = dimmed;
        QueueRedraw();
    }

    public override void _ExitTree()
    {
        _exciteFx?.Stop();
        _exciteFx = null;
        base._ExitTree();
    }

    public override void _Process(double delta)
    {
        if (_exciteFx != null)
        {
            _exciteElapsed += (float)delta;
            if (_exciteFx.IsFinished(_exciteElapsed))
            {
                _exciteFx.Stop();
                _exciteFx = null;
            }
            else
            {
                var origin = new Vector2(FrameCx, FlipY(FrameT + FrameH * 0.52f));
                _exciteFx.Draw(_exciteElapsed, origin, FrameH * 0.36f);
            }
        }

        // 攻击瞄准态同样需要呼吸动画：
        // 用突进随从指着敌方主战者、或敌方有守护随从时，主战者头像上
        // 也要有准星/红叉的脉动反馈，不能只在候选态才动。
        if (!_isCandidate && !_isAttackLegal && !_isAttackHovered) return;
        _pulseTime += (float)delta;
        QueueRedraw();
        _fgOverlay?.QueueRedraw();
    }

    // 紧贴拱框左右肩部（拱框 l=34, w=172 -> 左肩 36 / 右肩 202），
    // 早先写 -34 会让进化球脱离拱框飞到沙地上。
    private static readonly Vector2 EpOrbOffset = new(2f, 0f);
    private static readonly Vector2 SepOrbOffset = new(168f, 0f);
    private const float OrbRadius = 18.5f;

    public void Setup(BattleSessionController ctrl, int playerId, bool isEnemy, bool evolved = false)
    {
        _ctrl = ctrl;
        _playerId = playerId;
        IsEnemy = isEnemy;
        // 不再缓存 Leader 引用（见 Leader 属性注释）。

        CustomMinimumSize = new Vector2(224, 126);
        Size = new Vector2(224, 126);
        PivotOffset = Vector2.Zero;
        Scale = Vector2.One * DisplayScale;
        MouseFilter = MouseFilterEnum.Stop;
        MouseDefaultCursorShape = CursorShape.PointingHand;

        EnsurePortraitLayers();
        SyncLeaderPortrait();
        if (evolved) MarkGen1SkinEvolved();
        QueueRedraw();
        _fgOverlay?.QueueRedraw();
    }

    private void OnPortraitExciteStarted(string classId)
    {
        _exciteFx?.Stop();
        _exciteFx = null;
        _exciteElapsed = 0f;
        if (string.IsNullOrWhiteSpace(classId)) return;
        _exciteFx = LeaderTimelineEffectPlayer.TryCreate(this, classId, null, mode: "excite");
    }

    private void EnsurePortraitLayers()
    {
        if (_portraitView == null || !IsInstanceValid(_portraitView))
        {
            _portraitView = new LeaderPortraitView
            {
                MouseFilter = MouseFilterEnum.Ignore,
                Position = new Vector2(FrameL + 5f, FrameT + 4f),
                Size = new Vector2(FrameW - 10f, FrameH - 8f),
                ZIndex = 0,
            };
            _portraitView.OnExciteAnimationStarted += OnPortraitExciteStarted;
            AddChild(_portraitView);
        }

        if (_fgOverlay == null || !IsInstanceValid(_fgOverlay))
        {
            _fgOverlay = new MedallionForegroundOverlay(this)
            {
                MouseFilter = MouseFilterEnum.Ignore,
                Position = Vector2.Zero,
                Size = new Vector2(224, 126),
                ZIndex = 0,
            };
            AddChild(_fgOverlay);
        }
    }

    private void SyncLeaderPortrait()
    {
        if (_portraitView == null || !IsInstanceValid(_portraitView)) return;
        string charId = _ctrl?.LeaderCharacterIdOf(_playerId) ?? "";
        _loadedLeaderCharacterId = charId;
        _portraitView.SetCharacter(
            charId,
            LeaderPortraitView.FramingMode.Medallion,
            invertArchVertically: IsEnemy,
            allowLive2D: true,
            ownerId: _playerId);
    }

    private sealed partial class MedallionForegroundOverlay : Control
    {
        private readonly LeaderMedallionWidget _owner;
        public MedallionForegroundOverlay(LeaderMedallionWidget owner) => _owner = owner;
        public override void _Draw() => _owner?.DrawForeground(this);
    }

    // 拱框几何（唯一真相：下面所有球与盾都从这几个常量推出来，
    // 不再各自写死坐标 —— 之前 EP 球跑到 x=2、SEP 在 x=168，
    // 距中线差了 118 与 48，肉眼一看就是歪的）。
    private const float FrameL = 46f;
    private const float FrameW = 148f;
    // 拱框在控件内的上边距。
    // 控件高 150，拱框 108 高 -> 余量 42。
    // 我方贴窗口底部时拱框要往下压、敌方贴顶部时要往上抬，
    // 否则贴边后框会被窗口边缘切掉。
    private const float FrameT = 4f;
    private const float FrameH = 108f;
    private const float FrameR = FrameL + FrameW;           // 194
    private const float FrameCx = FrameL + FrameW * 0.5f;   // 120 —— 拱框中线

    /// <summary>拱顶在控件内的 y（翻转前）。</summary>
    /// <summary>
    /// 视觉血量补偿：后端已扣血但受击动画还没播时，
    /// 盾牌显示受击前的数值，命中那一帧才跳变。
    /// </summary>
    public int VisualLifeOffset
    {
        get => _visualLifeOffset;
        set
        {
            if (_visualLifeOffset == value) return;
            _visualLifeOffset = value;
            // 与 BoardUnitWidget 同理：控件不是每帧重绘的，
            // setter 里不主动 QueueRedraw 的话，
            // 受击销账把值归零时盾牌数字会一直停在旧值上。
            QueueRedraw();
        }
    }

    private int _visualLifeOffset;

    public const float DomeTopY = FrameT;

    /// <summary>平直边在控件内的 y（翻转前）。</summary>
    public const float FlatEdgeY = FrameT + FrameH;

    /// <summary>
    /// 拱顶朝上画（我方），或垂直翻转画（敌方）。
    ///
    /// 原版里敌方主战者是从自己视角摆在下方，所以拱顶朝下 ——
    /// 直接复制我方的形状会让两个人的框看起来「一个正一个倒」却没倒。
    /// </summary>
    private float FlipY(float y) => IsEnemy ? (FrameT + FrameH - (y - FrameT)) : y;

    public override void _Draw()
    {
        // Leader 是实时属性（每次访问都会查控制器）。
        // 一次 _Draw 里读多遍会重复查询、且极端情况下前后可能拿到不同实例，
        // 所以开头取一次存进局部变量，本帧统一用它。
        var leader = Leader;
        if (leader?.Def == null) return;

        // 若外部修改了牌组主战角色或切换了视角，自动同步立绘/Live2D
        string curCharId = _ctrl?.LeaderCharacterIdOf(_playerId) ?? "";
        if (!string.Equals(curCharId, _loadedLeaderCharacterId, StringComparison.OrdinalIgnoreCase))
            SyncLeaderPortrait();

        var font = ThemeDB.FallbackFont;
        var clanCol = SvWbTheme.ClanColor(leader.Clan.IsValid ? leader.Clan.Name : null);

        float l = FrameL, w = FrameW, t = FrameT, h = FrameH;

        // 半圆拱形框：敌方把拱顶翻到下方
        Vector2[] arch =
        {
            new(l, FlipY(t + h)),
            new(l, FlipY(t + 42f)),
            new(l + w * 0.16f, FlipY(t + 12f)),
            new(l + w * 0.5f, FlipY(t)),
            new(l + w * 0.84f, FlipY(t + 12f)),
            new(l + w, FlipY(t + 42f)),
            new(l + w, FlipY(t + h)),
        };
        DrawPolygon(arch, [SunCourt.Bronze, SunCourt.Gold, SunCourt.Light, SunCourt.Gold,
            SunCourt.Light, SunCourt.Gold, SunCourt.Bronze]);
        DrawPolyline([..arch, arch[0]], SunCourt.Ink, 2, true);

        // 内层轮廓：把外轮廓的每个顶点向形状中心收缩。
        // 不能拿「翻转后的基点」去做仿射 —— arch 已经是翻转坐标，
        // 再减一次翻转基点会把比例算反，敌方框会缩成一条缝。
        Vector2 shapeCenter = new(FrameCx, FlipY(t + h * 0.5f));
        Vector2[] inner = new Vector2[arch.Length];
        for (int i = 0; i < arch.Length; i++)
            inner[i] = shapeCenter + (arch[i] - shapeCenter) * 0.92f;
        DrawColoredPolygon(inner, new Color("321B18"));
        DrawPolyline([..inner, inner[0]], SunCourt.Bronze, 1.5f, true);

        bool hasPortrait = _portraitView != null && IsInstanceValid(_portraitView) && _portraitView.IsShowingPortrait;
        if (!hasPortrait)
        {
            Vector2 c = new(l + w * 0.5f, FlipY(t + h * 0.55f));
            var crest = SunCourt.FlowArt("04_leader_crest");
            if (crest != null)
            {
                // Keep the live clan color and glyph inside the open portrait frame.
                DrawCircle(c, 31f, clanCol.Darkened(.56f));
                const float half = 47f;
                // Mirror the ornate bezel with the arch, but keep the clan glyph upright.
                if (IsEnemy)
                {
                    DrawSetTransform(c, 0, new Vector2(1, -1));
                    DrawTextureRect(crest, new Rect2(-Vector2.One * half, Vector2.One * (2f * half)), false);
                    DrawSetTransform(Vector2.Zero, 0, Vector2.One);
                }
                else DrawTextureRect(crest, new Rect2(c - Vector2.One * half, Vector2.One * (2f * half)), false);
            }
            else
            {
                for (int i = 0; i < 24; i++)
                {
                    var v = Vector2.Right.Rotated(i * Mathf.Tau / 24);
                    DrawLine(c + v * 31, c + v * (i % 3 == 0 ? 42 : 36), SunCourt.Gold, 1, true);
                }
                SunCourt.Disc(this, c, 32, clanCol.Darkened(.56f), SunCourt.Gold);
            }
            string initial = SvWbTheme.ClanDisplayZh(leader.Clan.IsValid ? leader.Clan.Name : null);
            if (initial.Length > 1) initial = initial.Substring(0, 1);
            var isz = font.GetStringSize(initial, HorizontalAlignment.Left, -1, 30);
            // 职业汉字纹章整句渐变（190 号文档 问题 3 ③）。
            SvWbTheme.DrawGradientString(this, font,
                new Vector2(c.X - isz.X * 0.5f, c.Y + 10f), initial,
                30, SvWbTheme.GradGold.Light, SvWbTheme.GradGold.Main);
        }

        // 前景元素（血盾、进化球、高亮准星、护盾徽章）交由 _fgOverlay 画在立绘之上
        _fgOverlay?.QueueRedraw();
    }

    private void DrawForeground(Control canvas)
    {
        var leader = Leader;
        if (leader?.Def == null) return;
        var font = ThemeDB.FallbackFont;
        float l = FrameL, w = FrameW, t = FrameT, h = FrameH;

        // 若有主战立绘/Live2D，在立绘上补描一圈拱形金边，使立绘严丝合缝嵌在框内
        if (_portraitView != null && IsInstanceValid(_portraitView) && _portraitView.IsShowingPortrait)
        {
            Vector2[] arch =
            {
                new(l, FlipY(t + h)),
                new(l, FlipY(t + 42f)),
                new(l + w * 0.16f, FlipY(t + 12f)),
                new(l + w * 0.5f, FlipY(t)),
                new(l + w * 0.84f, FlipY(t + 12f)),
                new(l + w, FlipY(t + 42f)),
                new(l + w, FlipY(t + h)),
            };
            Vector2 shapeCenter = new(FrameCx, FlipY(t + h * 0.5f));
            Vector2[] inner = new Vector2[arch.Length];
            for (int i = 0; i < arch.Length; i++)
                inner[i] = shapeCenter + (arch[i] - shapeCenter) * 0.92f;
            canvas.DrawPolyline([..inner, inner[0]], SunCourt.Gold, 1.8f, true);
        }

        // 生命红盾（右侧，垂直位置同样跟随翻转）
        Vector2 shield = new(FrameR - 4f, FlipY(t + 76f));
        Vector2[] sp =
        {
            new(shield.X, shield.Y - 26f), new(shield.X + 22f, shield.Y - 18f),
            new(shield.X + 21f, shield.Y + 6f), new(shield.X + 12f, shield.Y + 22f),
            new(shield.X, shield.Y + 30f), new(shield.X - 12f, shield.Y + 22f),
            new(shield.X - 21f, shield.Y + 6f), new(shield.X - 22f, shield.Y - 18f),
        };
        if (IsEnemy)
            for (int i = 0; i < sp.Length; i++)
                sp[i].Y = 2f * shield.Y - sp[i].Y;
        canvas.DrawColoredPolygon(sp, new Color("D97706"));
        var spi = new Vector2[sp.Length];
        for (int i = 0; i < sp.Length; i++) spi[i] = shield + (sp[i] - shield) * 0.82f;
        canvas.DrawColoredPolygon(spi, new Color("991B1B"));

        int shownLife = Math.Max(0, leader.Life + VisualLifeOffset);
        string life = shownLife.ToString();
        var lsz = font.GetStringSize(life, HorizontalAlignment.Left, -1, 22);
        canvas.DrawString(font, new Vector2(shield.X - lsz.X * 0.5f, shield.Y + 8f), life,
                   HorizontalAlignment.Left, -1, 22, Colors.White);

        if (_ctrl == null) return;

        int ep = _ctrl.ReadCounter(_playerId, "ep");
        float orbY = FlipY(t + OrbInsetY);
        float orbDx = FrameW * 0.5f - 14f;
        DrawEvolutionOrb(canvas, new Vector2(FrameCx - orbDx, orbY), ep,
                         new Color("F59E0B"));
        if (_ctrl.State.Rules.SuperEvolutionEnabled)
            DrawEvolutionOrb(canvas, new Vector2(FrameCx + orbDx, orbY), _ctrl.ReadCounter(_playerId, "sep"),
                             new Color("A855F7"));

        if (_isCandidate)
        {
            float pulse = 0.55f + 0.45f * Mathf.Sin(_pulseTime * 4f);
            var gold = new Color(0.98f, 0.85f, 0.28f, pulse);
            canvas.DrawRect(new Rect2(FrameL - 8f, FrameT - 8f, FrameW + 16f, FrameH + 16f),
                     gold, false, 3f);
            canvas.DrawRect(new Rect2(FrameL - 13f, FrameT - 13f, FrameW + 26f, FrameH + 26f),
                     new Color(0.98f, 0.85f, 0.28f, pulse * 0.32f), false, 1.5f);
        }

        if (_isAttackLegal)
        {
            float ap = 0.55f + 0.45f * Mathf.Sin(_pulseTime * 5f);
            var crimson = new Color(0.98f, 0.30f, 0.35f, ap);
            canvas.DrawRect(new Rect2(FrameL - 8f, FrameT - 8f, FrameW + 16f, FrameH + 16f),
                     crimson, false, 3f);
            if (_isAttackHovered)
            {
                var ctr = new Vector2(FrameCx, FrameT + FrameH * 0.5f);
                canvas.DrawArc(ctr, 34f, 0, Mathf.Tau, 32, crimson, 2.5f);
                canvas.DrawArc(ctr, 26f, 0, Mathf.Tau, 32, new Color(1f, 0.85f, 0.35f, ap), 1.5f);
                canvas.DrawLine(ctr + new Vector2(-40, 0), ctr + new Vector2(-22, 0), crimson, 2f);
                canvas.DrawLine(ctr + new Vector2(22, 0), ctr + new Vector2(40, 0), crimson, 2f);
                canvas.DrawLine(ctr + new Vector2(0, -40), ctr + new Vector2(0, -22), crimson, 2f);
                canvas.DrawLine(ctr + new Vector2(0, 22), ctr + new Vector2(0, 40), crimson, 2f);
            }
        }
        else if (_isAttackHovered)
        {
            var deny = new Color(0.92f, 0.25f, 0.25f, 0.95f);
            canvas.DrawLine(new Vector2(FrameL - 6f, FrameT - 6f),
                     new Vector2(FrameL + FrameW + 6f, FrameT + FrameH + 6f), deny, 3.5f);
            canvas.DrawLine(new Vector2(FrameL + FrameW + 6f, FrameT - 6f),
                     new Vector2(FrameL - 6f, FrameT + FrameH + 6f), deny, 3.5f);
            if (!string.IsNullOrEmpty(_attackDenyReason))
            {
                var fs = ThemeDB.FallbackFont;
                var sz = fs.GetStringSize(_attackDenyReason, HorizontalAlignment.Left, -1, 11);
                var bp = new Vector2(FrameCx - sz.X * 0.5f - 4f, FrameT - 24f);
                canvas.DrawRect(new Rect2(bp, new Vector2(sz.X + 8f, 18f)), new Color(0.10f, 0.02f, 0.02f, 0.92f));
                canvas.DrawString(fs, bp + new Vector2(4f, 13f), _attackDenyReason,
                           HorizontalAlignment.Left, -1, 11, new Color(1f, 0.75f, 0.75f));
            }
        }

        if (_dimmed)
            canvas.DrawRect(new Rect2(0, 0, Size.X, Size.Y), new Color(0.02f, 0.03f, 0.06f, 0.62f));
        DrawAuraShieldBadge(canvas);
    }

    private void DrawEvolutionOrb(Control canvas, Vector2 c, int count, Color tint)
    {
        bool usable = count > 0;
        canvas.DrawCircle(c + new Vector2(1.5f, IsEnemy ? -2f : 2f), OrbRadius + 2f, new Color(0, 0, 0, 0.55f));
        canvas.DrawCircle(c, OrbRadius + 2f, new Color("92400E"));
        canvas.DrawCircle(c, OrbRadius, usable ? tint.Darkened(0.35f) : SunCourt.Ink);
        canvas.DrawArc(c, OrbRadius, 0, Mathf.Tau, 28,
                usable ? new Color("FEF08A") : SunCourt.Bronze, 2f);

        int shown = Math.Min(count, 3);
        for (int i = 0; i < shown; i++)
        {
            Vector2 d = c + new Vector2((i - (shown - 1) * .5f) * 16.5f / DisplayScale, 0f);
            DrawEvolutionCrystal(canvas, d);
        }
    }

    private void DrawEvolutionCrystal(Control canvas, Vector2 p)
    {
        float w = 5f / DisplayScale, h = 9f / DisplayScale, stroke = 1.0f / DisplayScale;
        Vector2 top = p + new Vector2(0, -h), upperR = p + new Vector2(w, -h * .38f);
        Vector2 lowerR = p + new Vector2(w * .64f, h * .48f), bottom = p + new Vector2(0, h);
        Vector2 lowerL = p + new Vector2(-w * .64f, h * .48f), upperL = p + new Vector2(-w, -h * .38f);
        Vector2 mid = p + new Vector2(-w * .16f, -h * .1f);
        canvas.DrawColoredPolygon([top, upperR, lowerR, bottom, lowerL, upperL], new Color("BC742E"));
        canvas.DrawColoredPolygon([top, upperL, mid], new Color("FFF7CE"));
        canvas.DrawColoredPolygon([top, mid, upperR], new Color("F5CD73"));
        canvas.DrawColoredPolygon([upperL, lowerL, bottom, mid], new Color("E6AA4D"));
        canvas.DrawColoredPolygon([mid, bottom, lowerR, upperR], new Color("B96A22"));
        canvas.DrawColoredPolygon([top, mid, bottom, lowerL], new Color("FFDF83"));
        canvas.DrawPolyline([top, upperR, lowerR, bottom, lowerL, upperL, top], new Color("FFF3B9"), stroke, true);
        canvas.DrawLine(top, mid, new Color("FFFDF0"), stroke * .8f, true);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is not InputEventMouseButton mb || !mb.Pressed) return;
        if (mb.ButtonIndex != MouseButton.Left) return;

        // 与绘制用同一套推导，避免「看到的球」和「点得到的球」错位。
        float orbY = FlipY(FrameT + OrbInsetY);
        float orbDx = FrameW * 0.5f - 14f;
        var epC = new Vector2(FrameCx - orbDx, orbY);
        var sepC = new Vector2(FrameCx + orbDx, orbY);

        if (_ctrl?.State.Rules.SuperEvolutionEnabled == true && mb.Position.DistanceTo(sepC) <= OrbRadius + 3f)
        { OnEvolveOrbClicked?.Invoke(true); AcceptEvent(); }
        else if (mb.Position.DistanceTo(epC) <= OrbRadius + 3f) { OnEvolveOrbClicked?.Invoke(false); AcceptEvent(); }
        else { _portraitView?.TriggerTapReaction(); OnLeaderClicked?.Invoke(); AcceptEvent(); }
    }

    /// <summary>主战者挂着减伤/上限光环时，在红盾上方挂一枚护盾徽章。</summary>
    private void DrawAuraShieldBadge(Control canvas)
    {
        var st = BoardUnitWidget.CurrentController?.State;
        var e = Leader;
        if (st == null || e == null) return;

        ShadowverseFan.KernelV3.Ast.DamageModifierNode first = null;
        int amt = 0;
        var eval = new ShadowverseFan.KernelV3.Vm.VmEval(st);
        foreach (var pair in st.QueryDamageModifiers(e))
        {
            first = pair.Node;
            try { amt = eval.EvalNum(pair.Node.Amount, pair.Scope); } catch { amt = 0; }
            break;
        }
        if (first == null) return;

        var tex = KeywordSvgAtlas.Get("badge_shield");
        if (tex == null) return;
        var pos = new Vector2(Size.X + 2f, 4f);
        canvas.DrawTextureRect(tex, new Rect2(pos, new Vector2(22, 22)), false);

        // 数值必须显示：只挂图标看不出是 -1 还是 -5，也分不清减伤与上限。
        string tip = first.Kind == ShadowverseFan.KernelV3.Ast.DamageAuraKind.TakenCap
            ? "<=" + amt
            : (first.IsReduction ? "-" : "+") + amt;
        canvas.DrawString(ThemeDB.FallbackFont, pos + new Vector2(-12, 30), tip,
                   HorizontalAlignment.Center, 34, 10,
                   new Color(1f, 0.92f, 0.55f));
    }
}
