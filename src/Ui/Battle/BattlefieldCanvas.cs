using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Core;
using ShadowverseFan.KernelV3.Vm;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 日照石庭、纹章槽、双方区域计数和拖放提示。
/// </summary>
public partial class BattlefieldCanvas : Control
{
    public BattleSessionController Controller { get; set; }

    public bool IsDraggingPlayCard { get; set; }
    public bool IsDraggingAttack { get; set; }
    public Vector2 AttackDragStart { get; set; }
    public Vector2 AttackDragCurrent { get; set; }

    /// <summary>挂了 SelectTarget 时是否要画「底部中央 → 鼠标」的金色虚线瞄准线。</summary>
    public bool IsAiming { get; set; }

    /// <summary>鼠标当前位置（瞄准线终点）。</summary>
    public Vector2 AimTarget { get; set; }

    public event Action<RuntimeEntity> OnCrestClicked;

    public const float CrestHitRadius = 24f;
    private readonly Dictionary<(long id, int entry), float> _crestPulses = new();

    public void PulseCrest(EntityRef source)
    {
        _crestPulses[(source.EntityId, source.EntrySerial)] = 1f;
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (_crestPulses.Count == 0) return;
        foreach (var key in _crestPulses.Keys.ToArray())
        {
            float value = _crestPulses[key] - (float)delta / .68f;
            if (value <= 0f) _crestPulses.Remove(key);
            else _crestPulses[key] = value;
        }
        QueueRedraw();
    }

    // 敌方右上 5 个纹章圆槽（上 3 下 2）
    public static readonly Vector2[] EnemyCrestCenters =
    {
        new(902, 42), new(956, 42), new(1010, 42),
        new(929, 92), new(983, 92),
    };

    // 我方左下 5 个纹章圆槽（上 2 下 3）
    public static readonly Vector2[] AllyCrestCenters =
    {
        new(124, 566), new(178, 566),
        new(97, 618), new(151, 618), new(205, 618),
    };

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Pass;
    }

    /// <summary>
    /// 中央竞技场椭圆的中心与半轴（设计基准 1280x720 下的局部坐标）。
    ///
    /// 布局必须引用这组数字 —— 棋盘、主战者都要对齐到竞技场，
    /// 而不是对齐到「屏幕正中」。竞技场中心是 (595,352)，
    /// 屏幕中心却是 (640,360)，差 45px；按屏幕中心摆棋子，
    /// 整排随从就会偏右、且与椭圆对不上。
    /// </summary>
    /// <summary>
    /// 我方左下 5 个纹章圆槽：**距窗口底部距离恒定**（上层 154px、下层 102px）。
    ///
    /// 早先写死 y=566/618，那是 720p 下的绝对值 —— 窗口一高，
    /// 纹章区就浮到半空；窗口一矮就被切掉。改用 sz.Y - 常量。
    /// </summary>
    public static Vector2[] GetAllyCrestCenters(Vector2 sz)
    {
        float h = sz.Y > 0f ? sz.Y : 720f;
        return new Vector2[]
        {
            new(124f, h - 154f), new(178f, h - 154f),
            new(97f,  h - 102f), new(151f, h - 102f), new(205f, h - 102f),
        };
    }

    /// <summary>敌方右上 5 个纹章圆槽：距窗口右缘与顶边距离恒定。</summary>
    public static Vector2[] GetEnemyCrestCenters(Vector2 sz)
    {
        float w = sz.X > 0f ? sz.X : 1280f;
        float dx = w - 1280f;
        return new Vector2[]
        {
            new(902f + dx, 42f), new(956f + dx, 42f), new(1010f + dx, 42f),
            new(929f + dx, 92f), new(983f + dx, 92f),
        };
    }

    public static readonly Vector2 ArenaCenter = new(595f, 352f);
    public const float ArenaRadiusX = 368f;
    public const float ArenaRadiusY = 208f;

    public override void _Draw()
    {
        Vector2 sz = Size;
        if (sz.X <= 0 || sz.Y <= 0) return;
        var font = ThemeDB.FallbackFont;

        float sx = sz.X / 1280f;
        float sy = sz.Y / 720f;
        Vector2 arena = new(ArenaCenter.X * sx, ArenaCenter.Y * sy);
        // 对齐场地的日轮与两排随从，边缘渐暗让手牌和指挥列更清楚。
        // The dedicated backdrop sibling paints the art and ambient particles.
        // This canvas remains above it for crests, hit targets and card backs.

        if (IsDraggingPlayCard)
        {
            float top = arena.Y - 177f * sy;
            float bottom = BattleScreenRoot.PlayLineYFor(sz.Y);
            var dropZone = new Rect2(arena.X - 345f * sx, top,
                                     700f * sx, Mathf.Max(1f, bottom - top));
            SunCourt.Plaque(this, dropZone, new Color("FFE59E33"), new Color("FFF1AC"), 26);
            SunCourt.Star(this, dropZone.Position, 9, SunCourt.Light);
            SunCourt.Star(this, dropZone.End, 9, SunCourt.Light);
        }

        if (Controller?.State == null) return;

        int me = Controller.MyPlayerId, foe = 1 - me;
        DrawCrestCluster(foe, GetEnemyCrestCenters(sz), font);
        DrawCrestCluster(me, GetAllyCrestCenters(sz), font);

        // 敌方信息栏固定右上角；我方信息栏固定在距窗口底部 54px 处，两侧均显示 手牌 / 牌库 / 墓场
        DrawZoneCounterBar(foe, new Rect2(sz.X - 238f, 18f, 218f, 34f), true, font);
        DrawZoneCounterBar(me, new Rect2(68f, sz.Y - 54f, 218f, 34f), true, font);

        DrawEnemyHandBacks(Controller.Hand(foe).Count, new Vector2(265f, 4f), font);

        // 3. 攻击瞄准箭头（最上层）
        if (IsDraggingAttack)
            DrawAttackArrow(AttackDragStart, AttackDragCurrent);

        // 4. SelectTarget 瞄准虚线：从底部中央指向鼠标。
        //    原版在「请选择目标」时会从玩家侧拉出一条虚线，
        //    让人一眼知道「现在这一下点击会作用到哪」。
        if (IsAiming)
            DrawAimDashedLine(AimTarget);
    }

    /// <summary>
    /// 从底部中央向我方鼠标位置画一条金色虚线瞄准线，末端带小箭头。
    ///
    /// 用「分段 draw」而不是引擎的虚线 API：Godot 4 没有内置虚线绘制，
    /// 手工按固定步长切段反而更可控（步长与间隙都能按需调）。
    /// </summary>
    private void DrawAimDashedLine(Vector2 target)
    {
        Vector2 start = new(Size.X * 0.5f, Size.Y - 40f);
        Vector2 delta = target - start;
        float dist = delta.Length();
        if (dist < 24f) return;

        Vector2 dir = delta / dist;
        const float dash = 14f, gap = 9f;
        var col = new Color(0.98f, 0.85f, 0.28f, 0.80f);

        for (float d = 0; d < dist - 12f; d += dash + gap)
        {
            float e = Mathf.Min(d + dash, dist - 12f);
            DrawLine(start + dir * d, start + dir * e, col, 2.5f);
        }

        // 末端箭头
        Vector2 perp = new(-dir.Y, dir.X);
        Vector2 tip = target;
        var head = new[]
        {
            tip,
            tip - dir * 18f + perp * 9f,
            tip - dir * 18f - perp * 9f,
        };
        DrawColoredPolygon(head, new Color(0.98f, 0.85f, 0.28f, 0.9f));
    }

    private void DrawAttackArrow(Vector2 from, Vector2 to)
    {
        if (from.DistanceTo(to) < 8f) return;
        DrawLine(from, to, new Color("FDE047") { A = 0.85f }, 5f);
        DrawLine(from, to, new Color(1f, 1f, 1f, 0.55f), 2f);

        Vector2 dir = (to - from).Normalized();
        Vector2 perp = new(-dir.Y, dir.X);
        var head = new[]
        {
            to,
            to - dir * 22f + perp * 11f,
            to - dir * 22f - perp * 11f,
        };
        DrawColoredPolygon(head, new Color("FDE047"));
    }

    private void DrawCrestCluster(int playerId, Vector2[] centers, Font font)
    {
        var crests = Controller.Crests(playerId);

        for (int i = 0; i < centers.Length; i++)
        {
            Vector2 c = centers[i];
            DrawCircle(c + new Vector2(0, 2), 25f, new Color("160B08D0"), true, -1, true);
            DrawCircle(c, 24f, new Color("5C3825"), true, -1, true);
            DrawArc(c, 24f, 0, Mathf.Tau, 48, new Color("DBB579B0"), 1.5f, true);
            DrawCircle(c, 21f, new Color("2A1715A8"), true, -1, true);
            DrawArc(c, 20f, 0, Mathf.Tau, 48, new Color("9C7047A4"), 1f, true);
            for (int q = 0; q < 4; q++)
                SunCourt.Gem(this, c + Vector2.Up.Rotated(q * Mathf.Pi / 2f) * 23, 1.6f, 2.2f, new Color("DBB57999"));
            if (i >= crests.Count)
            {
                SunCourt.Star(this, c, 5, new Color("F9E2B360"));
                continue;
            }
            var ent = crests[i];
            if (ent == null) continue;

            // 圆槽底色先铺满：立绘加载失败时它就是兜底外观，不会露出透明洞。
            DrawCircle(c, 21f, new Color("0284C7"));

            // 纹章 / 信仰圆槽改用**卡面立绘的中心圆形**填充（取代原先的卡名首字）。
            // 首字（「炽」「守」）信息量低且和卡面对不上，立绘一眼就能认出来。
            // 纹章 / 信仰与主人卡是同一张卡：它们的 CardId 是自身定义号，
            // 立绘要取 ArtCardId（指向主人卡）。少了这一层，信仰会去找
            // 一个根本不存在的 11514120.png，圆槽就退回卡名首字。
            int artId = ent.Def?.ArtCardId ?? 0;
            if (artId <= 0) artId = ent.Def?.CardId ?? 0;

            var art = artId > 0
                ? ShadowverseFan.Ui.CardArtLoader.LoadCircleCenter(artId)
                : null;
            if (art != null)
                DrawTextureRect(art, new Rect2(c - new Vector2(21f, 21f), new Vector2(42f, 42f)), false);
            else
            {
                // 没有立绘才退回首字，保证圆槽永远不为空。
                string full = DeckEditorViewModel.DisplayName(ent.Def);
                string nm = full.Length > 0 ? full.Substring(0, 1) : "?";
                Vector2 tw = font.GetStringSize(nm, HorizontalAlignment.Left, -1, 15);
                SvWbTheme.DrawGradientString(this, font,
                    new Vector2(c.X - tw.X * 0.5f, c.Y + 6f), nm,
                    15, SvWbTheme.GradGold.Light, SvWbTheme.GradGold.Main);
            }

            bool faithOutline = ent.IsFaith || ent.Def?.Kind == ShadowverseFan.KernelV3.Ast.CardKind.Faith;
            Color accent = faithOutline ? new Color("CBB4F5") : SunCourt.Gold;
            DrawArc(c, 21.8f, 0, Mathf.Tau, 48, accent, 2.2f, true);
            DrawArc(c, 23.6f, -Mathf.Pi * .9f, -.15f, 24, SunCourt.Light, 1.5f, true);
            SunCourt.Gem(this, c + Vector2.Up * 23, 3.5f, 3.3f, accent);
            if (_crestPulses.TryGetValue((ent.EntityId, ent.EntrySerial), out float pulse))
            {
                float age = 1f - pulse;
                float glow = pulse * (.68f + .32f * Mathf.Cos(age * Mathf.Tau * 2));
                DrawCircle(c, 28f, new Color(accent, glow * .14f), true, -1, true);
                DrawArc(c, 25f + age * 7f, 0, Mathf.Tau, 48, new Color(SunCourt.Light, pulse), 3.5f, true);
                DrawArc(c, 23f, 0, Mathf.Tau, 48, new Color(accent, glow), 4f, true);
                for (int q = 0; q < 4; q++)
                    SunCourt.Star(this, c + Vector2.Up.Rotated(q * Mathf.Pi / 2f + age) * (25 + age * 6), 3f, new Color(SunCourt.Light, glow));
            }

            // 右下角数值角标：吟唱倒计时或信仰值
            int badgeVal = 0;
            bool isFaith = ent.IsFaith
                           || ent.Def?.Kind == ShadowverseFan.KernelV3.Ast.CardKind.Faith;
            bool showBadge = false;
            try
            {
                if (isFaith)
                {
                    // 信仰是整局永驻资源：值为 0 也必须常驻显示角标，
                    // 否则玩家会以为信仰图标丢了。
                    var faKey = Controller.Schema.Counter("faith");
                    if (ent.Counters != null) ent.Counters.TryGetValue(faKey, out badgeVal);
                    showBadge = true;
                }
                else
                {
                    var cdKey = Controller.Schema.Counter("countdown");
                    if (ent.Counters != null
                        && ent.Counters.TryGetValue(cdKey, out int cdv) && cdv > 0)
                    {
                        badgeVal = cdv;
                        showBadge = true;
                    }
                }
            }
            catch { }

            if (showBadge)
            {
                Vector2 bc = new(c.X + 14f, c.Y + 14f);
                DrawCircle(bc, 9f, isFaith ? new Color("6D28D9") : new Color("B45309"));
                DrawArc(bc, 9f, 0, Mathf.Tau, 18, new Color("FDE047"), 1.2f);
                string bs = badgeVal.ToString();
                Vector2 bsz = font.GetStringSize(bs, HorizontalAlignment.Left, -1, 11);
                DrawString(font, new Vector2(bc.X - bsz.X * 0.5f, bc.Y + 4f), bs,
                           HorizontalAlignment.Left, -1, 11, Colors.White);
            }
        }
    }

    private void DrawZoneCounterBar(int playerId, Rect2 r, bool showHand, Font font)
    {
        SunCourt.Plaque(this, r, new Color("301918ED"), SunCourt.Gold);
        SunCourt.Gem(this, new Vector2(r.End.X - 15, r.GetCenter().Y), 3, 5, SunCourt.Gold);

        // 直接读列表长度：EnumerateZone 会建枚举器 + LINQ Count，
        // _Draw 每帧跑两次，属于纯开销。
        int deck = Controller.State.Players[playerId].Deck.Count;
        int grave = Controller.State.Players[playerId].Cemetery.Count;
        int crest = Controller.Crests(playerId).Count;

        // 193 号文档 问题 1：不再用 Emoji 图标。
        //
        // 📦(U+1F4E6) / 🪦(U+1FAA6) / 🃏(U+1F0CF) 是 BMP 之外的 4 字节字符，
        // 在 UTF-16 里占两个 char。早先 DrawGradientString 按 text[i] 逐 char 切分，
        // 把代理对劈成两半传给 Godot，任何字体都判为非法码元 → 画成两个「」。
        // 即使不劈开，FallbackFont 在部分平台也没有 🪦 的字形。
        // 改用简中标签，字形 100% 存在，语义还更清楚。
        int firstVal = showHand ? Controller.Hand(playerId).Count : crest;
        string firstLabel = showHand ? "手牌" : "纹章";
        string txt = $"{firstLabel} {firstVal}   牌库 {deck}   墓场 {grave}";

        // 计数栏整句渐变（190 号文档 问题 3 ①）。
        SvWbTheme.DrawGradientString(this, font, r.Position + new Vector2(10f, 23f), txt,
            13, SvWbTheme.GradGold.Light, SvWbTheme.GradGold.Main);
    }

    private void DrawEnemyHandBacks(int count, Vector2 origin, Font font)
    {
        // 标准卡牌比例 52x72（不是 24x82 的细长蓝条）。
        // 牌多时自适应收紧间距，绝不向右/向上溢出。
        int n = Math.Min(count, 9);
        const float cw = 52f, ch = 72f;
        float step = n <= 1 ? cw : Math.Min(cw - 6f, (420f - cw) / (n - 1));

        for (int i = 0; i < n; i++)
        {
            float x = origin.X + i * step;
            var r = new Rect2(x, origin.Y, cw, ch);

            if (SunCourt.FlowArt("03_card_back") is {} back)
            {
                DrawTextureRect(back, r, false);
                continue;
            }
            SunCourt.Plaque(this, r, SunCourt.Ink, SunCourt.Bronze, 4);
            SunCourt.Plaque(this, r.Grow(-3), new Color("69212B"), SunCourt.Gold, 7);
            Vector2 c = r.GetCenter();
            DrawArc(c, 14, 0, Mathf.Tau, 32, SunCourt.Gold, 1, true);
            DrawArc(c, 11, 0, Mathf.Tau, 32, SunCourt.Bronze, 1, true);
            SunCourt.Star(this, c, 10, SunCourt.Gold);
            SunCourt.Gem(this, c + Vector2.Up * 21, 3, 5, SunCourt.Gold);
            SunCourt.Gem(this, c + Vector2.Down * 21, 3, 5, SunCourt.Gold);
        }

        if (count > 9)
            DrawString(font, new Vector2(origin.X + 9 * step + 4f, origin.Y + 40f),
                       "+" + (count - 9), HorizontalAlignment.Left, -1, 13,
                       new Color("FCD34D"));
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is not InputEventMouseButton mb || !mb.Pressed) return;
        if (mb.ButtonIndex != MouseButton.Left) return;

        // 命中判定必须用与绘制同一套动态坐标。
        //
        // 早先 _Draw 走 GetAllyCrestCenters(sz)（贴窗口底部），
        // 而这里还是写死的 AllyCrestCenters（y=566/618）——
        // 窗口一拉高，纹章画在底部、判定却留在半空，点上去毫无反应。
        Vector2 sz = Size;
        if (sz.X <= 0 || sz.Y <= 0) return;

        if (Controller == null) return;
        if (TryHitCrest(mb.Position, GetAllyCrestCenters(sz), Controller.MyPlayerId)) return;
        TryHitCrest(mb.Position, GetEnemyCrestCenters(sz), 1 - Controller.MyPlayerId);
    }

    /// <summary>命中某个纹章圆槽就派发事件并吃掉这次点击。</summary>
    private bool TryHitCrest(Vector2 at, Vector2[] centers, int playerId)
    {
        for (int i = 0; i < centers.Length; i++)
        {
            if (at.DistanceTo(centers[i]) > CrestHitRadius) continue;

            var crests = Controller?.Crests(playerId);
            if (crests != null && i < crests.Count && crests[i] != null)
            {
                OnCrestClicked?.Invoke(crests[i]);
                AcceptEvent();
                return true;
            }
        }
        return false;
    }
}