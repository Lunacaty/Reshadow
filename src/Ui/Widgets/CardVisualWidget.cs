using System;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Lang;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Widgets;

/// <summary>
/// 《影之诗：超凡世界》原版级卡牌视觉组件（基准尺寸 192×268）。
///
/// 严格还原原版卡面结构：
///   1. 卡面绝不印效果小字 —— 内部 100% 是全画幅立绘区；
///   2. 顶部拱形金属卡框 + 深酒红镶边卡名横幅；
///   3. 左上角：翡翠绿宝石 + 双层耀金圈费用宝珠（微凸出卡框）；
///   4. 左下角：蓝剑镶金攻击力徽章（仅随从，多边形立体剑身）；
///   5. 右下角：红盾镶金防御力徽章（仅随从，多边形立体骑士盾）；
///   6. 底部中央：金属雕花横梁 + 菱形宝石；
///   7. 卡框正下方独立底座：投入张数点（● ● ○）。
///
/// 效果文本不在卡面上 —— 由 CardHoverTooltip 与 CardInspectorModal 承载。
/// </summary>
public partial class CardVisualWidget : Control
{
    public CardDef Card { get; private set; }
    public event Action<CardDef> OnLeftClick;
    public event Action<CardDef> OnRightClick;
    public event Action<CardDef, Control> OnHoverEntered;
    public event Action<CardDef> OnHoverExited;

    private int _inDeckCount;
    private int _maxCopyLimit = 3;
    private bool _locked;
    private bool _hovered;

    private bool _isCandidate;
    private bool _isPicked;
    private float _candPulse;

    /// <summary>
    /// 「可选目标」候选态。
    ///
    /// 效果要求从手牌里选牌时，手牌也必须参与候选高亮 ——
    /// 早先只高亮了战场与主战者，玩家不知道该点手牌。
    /// </summary>
    public void SetCandidate(bool isCandidate, bool isPicked = false)
    {
        if (_isCandidate == isCandidate && _isPicked == isPicked) return;
        _isCandidate = isCandidate;
        _isPicked = isPicked;
        QueueRedraw();
    }

    // ---- 手牌呈现状态（专题二）：由 BattleScreenRoot 按 PP 实时刷新 ----
    private ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode _playMode =
        ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Unplayable;
    private int? _overrideDisplayCost;
    private float _glowPulse;

    /// <summary>设置手牌可打出形态与显示费用（决定光圈颜色与费用球）。</summary>
    public void SetHandPlayState(ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode mode, int displayCost)
    {
        if (_playMode == mode && _overrideDisplayCost == displayCost) return;
        _playMode = mode;
        _overrideDisplayCost = displayCost;
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        // 光圈呼吸动画只在可打出时走，不可打出时绝不空转重绘。
        if (_playMode != ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Unplayable)
        {
            _glowPulse += (float)delta * 3.8f;
            QueueRedraw();
        }
    }
    private Texture2D _artTexture;
    private bool _showCopyPips = true;

    public bool IsLocked => _locked;

    /// <summary>运行时实体（手牌卡才有）。用于显示实时费用/身材与公开标记。</summary>
    private ShadowverseFan.KernelV3.Vm.RuntimeEntity _runtimeEntity;

    /// <summary>绑定运行时实体：手牌被减费、被 Buff 后要显示实时值而非印刷值。</summary>
    public void BindRuntimeEntity(ShadowverseFan.KernelV3.Vm.RuntimeEntity rt)
    {
        _runtimeEntity = rt;
        QueueRedraw();
    }

    /// <summary>清空外部订阅。控件复用时先清再接，避免回调叠加。</summary>
    public void ClearClickHandlers()
    {
        OnLeftClick = null;
        OnRightClick = null;
        OnHoverEntered = null;
        OnHoverExited = null;
    }

    public override void _Ready()
    {
        MouseEntered += () => { _hovered = true; QueueRedraw(); OnHoverEntered?.Invoke(Card, this); };
        MouseExited += () => { _hovered = false; QueueRedraw(); OnHoverExited?.Invoke(Card); };
    }

    /// <summary>
    /// 复用同一个实例换绑另一张卡：只换数据，不重建节点。
    ///
    /// 手牌展开/收起时若每帧 QueueFree + new，0.15 秒内会造出上百个控件；
    /// 手牌区的控件数量本来就跟手牌数一致，换绑即可。
    /// </summary>
    /// <summary>卡面文本打印器（留存用于兵种等中文映射）。</summary>
    private ChineseCardPrinter _cardPrinter;

    /// <summary>把一个兵种英文名转成卡面显示用的中文名。</summary>
    private string TraitDisplayName(string en)
    {
        if (string.IsNullOrEmpty(en)) return "";
        try { return _cardPrinter?.TraitZh(en) ?? en; }
        catch { return en; }
    }

    public void Rebind(CardDef def, ShadowverseFan.KernelV3.Vm.RuntimeEntity rt, ChineseCardPrinter printer, bool showCopyPips = false)
    {
        if (def == null) return;
        Setup(def, printer, _inDeckCount, _maxCopyLimit, showCopyPips);
        BindRuntimeEntity(rt);
    }

    public void Setup(
        CardDef def, ChineseCardPrinter printer,
        int inDeckCount = 0, int maxCopyLimit = 3, bool showCopyPips = true)
    {
        Card = def;
        _cardPrinter = printer ?? throw new ArgumentNullException(nameof(def));
        _inDeckCount = inDeckCount;
        _maxCopyLimit = Math.Max(1, maxCopyLimit);
        _showCopyPips = showCopyPips;

        // 基准尺寸只是默认值。要缩略显示必须调 SetCardSize ——
        // 只改 Size 不写 CustomMinimumSize 的话，容器会把控件重新撑回 192x254，
        // 手牌叠放的计算就全错了（右侧溢出屏幕就是这么来的）。
        CustomMinimumSize = new Vector2(192, showCopyPips ? 252 : 230);
        MouseFilter = MouseFilterEnum.Stop;
        MouseDefaultCursorShape = CursorShape.PointingHand;

        foreach (var child in GetChildren()) child.QueueFree();

        // 立绘是热加载内容：优先按 ArtCardId + PackId 从所属卡包 cards/ 读取，避免跨包串图。
        int artId = def.ArtCardId > 0 ? def.ArtCardId : def.CardId;
        _artTexture = CardArtLoader.Load(artId, def.PackId);

        // 悬停订阅放在 _Ready 里只做一次。
        // Setup 可能在同一实例上被反复调用（手牌控件复用），
        // 写在这里会让每次调用多叠一层订阅，悬停回调指数增长。

        QueueRedraw();
    }

    /// <summary>
    /// 显式设定显示尺寸（缩略手牌、牌组托盘都用它）。
    /// 必须同时改 CustomMinimumSize 与 Size，否则容器会把控件撑回基准尺寸。
    /// </summary>
    /// <summary>仅刷新本卡的立绘纹理（切换异画时局部刷新，免去整张图鉴网格重建）。</summary>
    public void RefreshArt()
    {
        if (Card == null) return;
        int artId = Card.ArtCardId > 0 ? Card.ArtCardId : Card.CardId;
        _artTexture = CardArtLoader.Load(artId, Card.PackId);
        QueueRedraw();
    }

    public void SetCardSize(float w, float h)
    {
        // Control 进普通父节点时，Size 会被父级布局覆盖。
        // 必须先把锚点钉死在左上角、清掉 offset 拉伸，再写 Size ——
        // 否则改完 CustomMinimumSize 后 Size 仍停在基准值 192x254。
        SetAnchorsPreset(LayoutPreset.TopLeft);
        CustomMinimumSize = new Vector2(w, h);
        Size = new Vector2(w, h);
        OffsetRight = w;
        OffsetBottom = h;
        QueueRedraw();
    }

    public void UpdateDeckCopyState(int inDeckCount, int maxCopyLimit)
    {
        _inDeckCount = inDeckCount;
        _maxCopyLimit = Math.Max(1, maxCopyLimit);
        QueueRedraw();
    }

    public void SetLocked(bool locked)
    {
        _locked = locked;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (Card == null) return;

        // 全部绘制都在 192 x (254+pips) 的基准空间里完成，
        // 最后靠变换矩阵整体等比缩放。
        // 少了这一步，控件被压到 88x116 时费用球与刀盾会挤成一团 ——
        // 因为它们是按基准尺寸写死的像素坐标。
        const float BaseW = 192f;
        const float BaseH = 254f;
        float pipsH0 = _showCopyPips ? 22f : 0f;
        float baseTotalH = BaseH + pipsH0;
        if (Size.X < 20 || Size.Y < 20) return;

        float scale = Mathf.Min(Size.X / BaseW, Size.Y / baseTotalH);
        Vector2 offset = new((Size.X - BaseW * scale) * 0.5f,
                             (Size.Y - baseTotalH * scale) * 0.5f);
        DrawSetTransform(offset, 0f, new Vector2(scale, scale));

        float w = BaseW;
        float h = BaseH;
        float pipsH = pipsH0;

        var font = ThemeDB.FallbackFont;
        Color clanCol = SvWbTheme.ClanColor(Card.Clan.IsValid ? Card.Clan.Name : null);

        float frameL = 14f;
        float frameR = w - 14f;
        float frameT = 12f;
        float frameB = h - 14f;
        float frameW = frameR - frameL;
        float frameH = frameB - frameT;

        DrawCardShadowAndGlow(frameL, frameT, frameW, frameH, clanCol);
        DrawOrnateOuterFrame(frameL, frameT, frameW, frameH, clanCol);

        Rect2 artRect = new(frameL + 7f, frameT + 18f, frameW - 14f, frameH - 22f);
        DrawFullBleedArtwork(artRect, clanCol, font);

        DrawTopNameBanner(frameL, frameT, frameW, font);
        DrawBottomOrnamentAndGem(frameL, frameB, frameW, clanCol);
        // 实时费用：爆能/激奏/结晶时显示对应档位费，其余按实时身材。
        int shownCost = _overrideDisplayCost ?? _runtimeEntity?.Cost ?? Card.BaseCost;
        Color costColor = _playMode == ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Enhance ? new Color("FDE047")
                        : (_playMode == ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Accelerate
                           || _playMode == ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Crystallize) ? new Color("7DD3FC")
                        : shownCost < Card.BaseCost ? new Color("4ADE80")
                        : shownCost > Card.BaseCost ? new Color("F87171") : Colors.White;
        DrawEmeraldCostOrb(new Vector2(frameL + 14f, frameT + 24f), 21f, shownCost, font, costColor);

        if (Card.Kind == CardKind.Follower)
        {
            // 实时攻防：被 Buff/减益后手牌也要跟着变，否则玩家看到的还是印刷值。
            int shownAtk = _runtimeEntity?.Attack ?? Card.BaseAttack;
            int shownLife = _runtimeEntity?.Life ?? Card.BaseLife;
            Color atkCol = shownAtk > Card.BaseAttack ? new Color("4ADE80")
                         : shownAtk < Card.BaseAttack ? new Color("F87171") : Colors.White;
            Color lifeCol = shownLife > Card.BaseLife ? new Color("4ADE80")
                          : shownLife < Card.BaseLife ? new Color("F87171") : Colors.White;
            DrawBlueSwordAttackBadge(new Vector2(frameL + 12f, frameB - 14f), shownAtk, font, atkCol);
            DrawRedShieldLifeBadge(new Vector2(frameR - 12f, frameB - 14f), shownLife, font, lifeCol);

            // 已公开标记：「时空掌握者」抽到时公开，手牌上要能看出来。
            if (_runtimeEntity?.IsRevealed == true)
            {
                Rect2 revPill = new(frameR - 54f, frameT + 14f, 48f, 18f);
                DrawRect(revPill, new Color(0.08f, 0.12f, 0.22f, 0.92f));
                DrawRect(revPill, new Color("FDE047"), false, 1.2f);
                DrawString(font, new Vector2(revPill.Position.X + 6f, revPill.Position.Y + 13f),
                           "公开", HorizontalAlignment.Left, -1, 10, new Color("FEF08A"));
            }
        }
        else
        {
            DrawNonFollowerKindBadge(new Vector2(w * 0.5f, frameB - 20f), font);
        }

        DrawMechanicBadges(frameR, frameT, font);

        if (_locked)
            DrawRect(new Rect2(frameL, frameT, frameW, frameH), new Color(0.03f, 0.04f, 0.08f, 0.62f));

        if (_showCopyPips)
            DrawCopyPipsBar(new Rect2(frameL + 16f, h + 2f, frameW - 32f, pipsH - 4f), font);
    }

    private void DrawCardShadowAndGlow(float l, float t, float w, float h, Color clanCol)
    {
        DrawRect(new Rect2(l + 4f, t + 6f, w, h), new Color(0, 0, 0, 0.55f));

        // 四态呼吸光圈：绿=可按本体出，金=爆能强化，蓝=激奏/结晶。
        if (_playMode != ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Unplayable)
        {
            Color glowCol = _playMode switch
            {
                ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Normal => new Color("22C55E"),
                ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Enhance => new Color("FACC15"),
                ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Accelerate => new Color("38BDF8"),
                ShadowverseFan.KernelV3.Battle.TurnRunner.HandPlayMode.Crystallize => new Color("38BDF8"),
                _ => Colors.Transparent,
            };
            float pulse = 0.60f + 0.35f * Mathf.Sin(_glowPulse);
            // 外层发散光晕 + 内层高亮流光框。
            DrawRect(new Rect2(l - 7f, t - 7f, w + 14f, h + 14f), glowCol with { A = pulse * 0.28f });
            DrawRect(new Rect2(l - 4f, t - 4f, w + 8f, h + 8f), glowCol with { A = pulse * 0.65f }, false, 3.2f);
            DrawRect(new Rect2(l - 1.5f, t - 1.5f, w + 3f, h + 3f), Colors.White with { A = pulse * 0.85f }, false, 1.5f);
        }

        if (_hovered)
            DrawRect(new Rect2(l - 3f, t - 3f, w + 6f, h + 6f), new Color(1.0f, 0.84f, 0.35f, 0.45f));

        // 候选态：金色呼吸外框 + 顶部箭头标牌；已选改为翡翠绿对勾。
        // 效果要求从手牌里选牌时，手牌也必须参与候选高亮 ——
        // 早先只高亮了战场与主战者，玩家不知道该点手牌。
        if (_isCandidate)
        {
            _candPulse += 0.06f;
            float p = 0.55f + 0.45f * Mathf.Sin(_candPulse);
            var col = _isPicked
                ? new Color(0.20f, 0.83f, 0.60f, p)
                : new Color(0.98f, 0.85f, 0.28f, p);
            DrawRect(new Rect2(l - 4f, t - 4f, w + 8f, h + 8f), col, false, 3f);
            string tag = _isPicked ? "✔ 已选" : "▼ 可选目标";
            var fs = ThemeDB.FallbackFont;
            var sz = fs.GetStringSize(tag, HorizontalAlignment.Left, -1, 11);
            var bp = new Vector2(l + (w - sz.X) * 0.5f - 4f, t - 20f);
            DrawRect(new Rect2(bp, new Vector2(sz.X + 8f, 17f)), new Color(0.05f, 0.05f, 0.08f, 0.92f));
            DrawString(fs, bp + new Vector2(4f, 12.5f), tag, HorizontalAlignment.Left, -1, 11, col);
        }
    }

    /// <summary>
    /// 稀有度配色：1=青铜 2=白银 3=黄金 4=虹彩，0=未标注按青铜处理。
    ///
    /// Rim  = 最外圈高光边（也是外框底色）
    /// Metal= 第二层金属带（会与职业色轻微混合，保留职业辨识）
    /// Gem  = 顶部宝石与铭牌色
    /// </summary>
    private static (Color rim, Color metal, Color gem) RarityPalette(int rarity) => rarity switch
    {
        // 青铜：暖棕金，压得比白银暗一档，避免和黄金混淆
        1 => (new Color("B07A4A"), new Color("8A5F38"), new Color("D9A066")),
        // 白银：冷灰白，四档里明度居中
        2 => (new Color("C8D0DC"), new Color("8E99AB"), new Color("E8EEF7")),
        // 黄金：明亮金黄，最扎眼的一档
        3 => (new Color("E6B23C"), new Color("B8862A"), new Color("FFE79A")),
        // 虹彩：紫粉为底，另加一圈彩虹色描边（下方 DrawRainbowEdge）
        4 => (new Color("C77DFF"), new Color("7D4BA8"), new Color("FFD1FA")),
        _ => (new Color("B07A4A"), new Color("8A5F38"), new Color("D9A066")),
    };

    private void DrawOrnateOuterFrame(float l, float t, float w, float h, Color clanCol)
    {
        Vector2[] outerPoly = BuildArchedFramePolygon(l, t, w, h, 0f);
        Vector2[] midPoly   = BuildArchedFramePolygon(l, t, w, h, 2.5f);
        Vector2[] innerPoly = BuildArchedFramePolygon(l, t, w, h, 6.5f);

        var (rim, metal, gem) = RarityPalette(Card.Rarity);
        int rarity = Card.Rarity;

        Color rimColor = _hovered ? rim.Lerp(Colors.White, 0.45f) : rim;
        DrawColoredPolygon(outerPoly, rimColor);

        // 金属带仍混一点职业色：稀有度决定「贵气」，职业决定「是谁」
        float clanMix = rarity >= 4 ? 0.18f : 0.30f;
        Color frameMetal = metal.Lerp(clanCol, clanMix);
        DrawColoredPolygon(midPoly, frameMetal);
        DrawColoredPolygon(innerPoly, new Color("141020"));

        float cx = l + w * 0.5f;
        float crownY = t + 7f;
        Vector2[] crownDiamond =
        {
            new(cx, crownY - 5f),
            new(cx + 7f, crownY),
            new(cx, crownY + 5f),
            new(cx - 7f, crownY),
        };
        DrawColoredPolygon(crownDiamond, gem);
        Color wingCol = gem.Lerp(Colors.White, 0.35f);
        DrawLine(new Vector2(cx - 32f, crownY), new Vector2(cx - 9f, crownY), wingCol, 1.5f);
        DrawLine(new Vector2(cx + 9f, crownY), new Vector2(cx + 32f, crownY), wingCol, 1.5f);

        // 虹彩专属：外圈一道流动彩色描边，四档里唯一带渐变的一档
        if (rarity >= 4)
        {
            DrawRainbowEdge(outerPoly);
        }
        else
        {
            DrawPolyline(ClosePoly(outerPoly), _hovered ? SvWbTheme.AccentGold : rim.Lerp(Colors.White, 0.55f), 1.5f);
        }
    }

    /// <summary>
    /// 虹彩卡的彩色描边：沿外框多边形逐段换色，凑成一圈渐变。
    /// 用逐段上色而不是真渐变，是因为 CanvasItem 没有直接的描边渐变 API。
    /// </summary>
    private void DrawRainbowEdge(Vector2[] poly)
    {
        Color[] spectrum =
        {
            new("FF6B9D"), new("C77DFF"), new("7B9EFF"),
            new("4ADE80"), new("FDE047"), new("FB923C"),
        };
        int seg = poly.Length;
        for (int i = 0; i < seg; i++)
        {
            Color c = spectrum[i % spectrum.Length];
            DrawLine(poly[i], poly[(i + 1) % seg], c, 1.8f);
        }
    }

    private static Vector2[] BuildArchedFramePolygon(float l, float t, float w, float h, float inset)
    {
        float il = l + inset;
        float ir = l + w - inset;
        float it = t + inset;
        float ib = t + h - inset;
        float cx = l + w * 0.5f;
        float archRise = 10f;

        return new Vector2[]
        {
            new(il, it + archRise),
            new(il + w * 0.18f, it + archRise * 0.35f),
            new(cx, it - 2f),
            new(ir - w * 0.18f, it + archRise * 0.35f),
            new(ir, it + archRise),
            new(ir, ib - 6f),
            new(ir - 6f, ib),
            new(il + 6f, ib),
            new(il, ib - 6f),
        };
    }

    private void DrawFullBleedArtwork(Rect2 r, Color clanCol, Font font)
    {
        if (_artTexture != null)
        {
            // 等比居中裁切（188 号文档 缺陷三 ①）：
            // 官图比例与 artRect 并不一致，直接 DrawTextureRect 会宽高比挤压变形。
            // 按「填满盒子」取最大等比子矩形，纵向偏移 0.35 让头部多留一点。
            Vector2 ts = _artTexture.GetSize();
            float boxAspect = r.Size.X / Mathf.Max(1f, r.Size.Y);
            float texAspect = ts.X / Mathf.Max(1f, ts.Y);
            Rect2 src = texAspect > boxAspect
                ? new Rect2((ts.X - ts.Y * boxAspect) * 0.5f, 0f, ts.Y * boxAspect, ts.Y)
                : new Rect2(0f, (ts.Y - ts.X / boxAspect) * 0.35f, ts.X, ts.X / boxAspect);
            DrawTextureRectRegion(_artTexture, r, src);
        }
        else
        {
            // 立绘区整体压暗：原版卡面是深色插画，不是亮白底。
            Color bgTop = clanCol.Darkened(0.78f).Lerp(new Color("0B0A1F"), 0.55f);
            Color bgMid = clanCol.Darkened(0.62f).Lerp(new Color("141020"), 0.50f);
            Color bgBot = clanCol.Darkened(0.72f).Lerp(new Color("070A14"), 0.60f);

            DrawRect(r, bgMid);
            DrawRect(new Rect2(r.Position.X, r.Position.Y, r.Size.X, r.Size.Y * 0.45f), bgTop);
            DrawRect(new Rect2(r.Position.X, r.Position.Y + r.Size.Y * 0.65f, r.Size.X, r.Size.Y * 0.35f),
                     new Color(bgBot.R, bgBot.G, bgBot.B, 0.55f));

            Vector2 mc = new(r.Position.X + r.Size.X * 0.5f, r.Position.Y + r.Size.Y * 0.48f);
            Color ringCol = new(0.92f, 0.96f, 1.0f, 0.13f);
            Color glowCol = clanCol.Lightened(0.45f);
            glowCol.A = 0.08f;

            DrawCircle(mc, r.Size.X * 0.42f, glowCol);
            DrawArc(mc, r.Size.X * 0.43f, 0, Mathf.Tau, 48, ringCol, 1.5f);
            DrawArc(mc, r.Size.X * 0.36f, 0, Mathf.Tau, 48, ringCol, 1.0f);
            DrawArc(mc, r.Size.X * 0.22f, 0, Mathf.Tau, 36, ringCol, 1.0f);

            float rad = r.Size.X * 0.35f;
            for (int i = 0; i < 6; i++)
            {
                float a1 = i * Mathf.Tau / 6f - Mathf.Pi * 0.5f;
                float a2 = ((i + 2) % 6) * Mathf.Tau / 6f - Mathf.Pi * 0.5f;
                Vector2 p1 = mc + new Vector2(Mathf.Cos(a1), Mathf.Sin(a1)) * rad;
                Vector2 p2 = mc + new Vector2(Mathf.Cos(a2), Mathf.Sin(a2)) * rad;
                DrawLine(p1, p2, ringCol, 1.0f);
            }

            string emblem = Card.Kind switch
            {
                CardKind.Follower => "⚔",
                CardKind.Spell    => "✦",
                CardKind.Amulet   => "⛩",
                _                 => "❖",
            };
            Vector2 embSize = font.GetStringSize(emblem, HorizontalAlignment.Left, -1, 44);
            DrawString(font, new Vector2(mc.X - embSize.X * 0.5f, mc.Y + 14f),
                       emblem, HorizontalAlignment.Left, -1, 44, new Color(1f, 1f, 1f, 0.26f));
        }

        // 无论是否加载立绘，只要卡牌持有兵种（含运行期动态赋予的兵种，如「亡者」），
        // 均在立绘区下方居中渲染半透明兵种铭牌，确保手牌/一览/构筑/预览都能一眼看清兵种。
        System.Collections.Generic.IEnumerable<ShadowverseFan.KernelV3.Core.SymbolId<ShadowverseFan.KernelV3.Core.TraitTag>> traitsSrc =
            (_runtimeEntity?.Traits is { Count: > 0 } rtTraits)
                ? rtTraits
                : (System.Collections.Generic.IEnumerable<ShadowverseFan.KernelV3.Core.SymbolId<ShadowverseFan.KernelV3.Core.TraitTag>>)Card.Traits;
        if (traitsSrc != null)
        {
            string trName = string.Join("·",
                traitsSrc.Select(t => TraitDisplayName(t.Name))
                         .Where(x => !string.IsNullOrEmpty(x))
                         .Distinct());
            if (!string.IsNullOrEmpty(trName))
            {
                int fs = r.Size.X < 130f ? 9 : 11;
                Vector2 ts = font.GetStringSize(trName, HorizontalAlignment.Left, -1, fs);
                float pillW = Mathf.Min(r.Size.X - 10f, ts.X + 12f);
                float pillH = fs + 6f;
                float pillX = r.Position.X + (r.Size.X - pillW) * 0.5f;
                float pillY = r.Position.Y + r.Size.Y * 0.78f - pillH * 0.5f;
                DrawRect(new Rect2(pillX, pillY, pillW, pillH), new Color(0.05f, 0.07f, 0.14f, 0.80f));
                DrawRect(new Rect2(pillX, pillY, pillW, pillH), clanCol.Lightened(0.25f) with { A = 0.70f }, filled: false, width: 1.0f);
                float textX = r.Position.X + (r.Size.X - Mathf.Min(ts.X, pillW - 6f)) * 0.5f;
                DrawString(font, new Vector2(textX, pillY + pillH - 4f),
                           trName, HorizontalAlignment.Left, pillW - 6f, fs, new Color("F1F5F9"));
            }
        }

        DrawRect(r, new Color("8E86A8") { A = 0.35f }, filled: false, width: 1.2f);
    }

    private void DrawTopNameBanner(float frameL, float frameT, float frameW, Font font)
    {
        float bannerL = frameL + 18f;
        float bannerR = frameL + frameW - 6f;
        float bannerT = frameT + 11f;
        float bannerB = bannerT + 26f;
        float bannerMidY = (bannerT + bannerB) * 0.5f;

        Vector2[] plaque =
        {
            new(bannerL, bannerT),
            new(bannerR - 6f, bannerT),
            new(bannerR, bannerMidY),
            new(bannerR - 6f, bannerB),
            new(bannerL, bannerB),
        };

        DrawColoredPolygon(plaque, new Color("4C1D28"));
        Vector2[] topSheen =
        {
            new(bannerL, bannerT),
            new(bannerR - 6f, bannerT),
            new(bannerR - 3f, bannerMidY),
            new(bannerL, bannerMidY),
        };
        DrawColoredPolygon(topSheen, new Color(1f, 0.85f, 0.88f, 0.08f));
        DrawPolyline(ClosePoly(plaque), new Color("D8C8E8"), 1.8f);

        string displayName = !string.IsNullOrWhiteSpace(Card.NameChs) ? Card.NameChs : Card.Name;
        float availW = (bannerR - 10f) - (bannerL + 22f);
        int fontSize = 13;
        while (fontSize > 9 && font.GetStringSize(displayName, HorizontalAlignment.Left, -1, fontSize).X > availW)
            fontSize--;

        Vector2 textSize = font.GetStringSize(displayName, HorizontalAlignment.Left, -1, fontSize);
        float textX = bannerL + 20f + Math.Max(0f, (availW - textSize.X) * 0.5f);
        float textY = bannerMidY + fontSize * 0.36f;

        // 卡名整句渐变（奶白 #FFF3CF -> 鎏金 #E3BD63）。
        // 这是玩家看得最多的文字，之前一直是素白（188 号文档 缺陷二 ②）。
        // DrawGradientString 内部已做深色描边，衬在酒红铭牌上依然清晰。
        SvWbTheme.DrawGradientString(this, font, new Vector2(textX, textY), displayName,
            fontSize, SvWbTheme.GradGold.Light, SvWbTheme.GradGold.Main);
    }

    private void DrawEmeraldCostOrb(Vector2 center, float radius, int cost, Font font, Color numCol)
    {
        DrawCircle(center + new Vector2(1.5f, 2.5f), radius + 2f, new Color(0, 0, 0, 0.6f));
        DrawCircle(center, radius + 2.5f, new Color("92400E"));
        DrawCircle(center, radius + 1.0f, new Color("FBBF24"));
        DrawArc(center, radius + 1.5f, Mathf.Pi * 1.1f, Mathf.Pi * 1.9f, 24, new Color("FEF08A"), 2.0f);

        DrawCircle(center, radius - 2.0f, new Color("14532D"));
        DrawCircle(center + new Vector2(-1f, -1f), radius - 4.0f, new Color("15803D"));
        DrawCircle(center + new Vector2(-3f, -4f), radius * 0.55f, new Color("22C55E"));
        DrawCircle(center + new Vector2(-6f, -7f), radius * 0.22f, new Color(0.85f, 1.0f, 0.9f, 0.65f));

        string txt = cost.ToString();
        int fs = 22;
        Vector2 sz = font.GetStringSize(txt, HorizontalAlignment.Left, -1, fs);
        Vector2 pos = new(center.X - sz.X * 0.5f, center.Y + fs * 0.36f);
        DrawOutlinedNumber(font, pos, txt, fs, numCol, new Color("052E16"));
    }

    private void DrawBlueSwordAttackBadge(Vector2 center, int attack, Font font, Color numCol)
    {
        float cx = center.X;
        float cy = center.Y;
        Vector2[] swordOuter =
        {
            new(cx,        cy - 30f),
            new(cx + 19f,  cy + 3f),
            new(cx + 10f,  cy + 9f),
            new(cx + 15f,  cy + 16f),
            new(cx + 6f,   cy + 24f),
            new(cx - 6f,   cy + 24f),
            new(cx - 15f,  cy + 16f),
            new(cx - 10f,  cy + 9f),
            new(cx - 19f,  cy + 3f),
        };

        Vector2[] swordInner = ScalePolygon(swordOuter, center, 0.84f);
        DrawColoredPolygon(swordOuter, new Color("D97706"));
        DrawColoredPolygon(swordInner, new Color("1D4ED8"));

        Vector2[] leftFacet =
        {
            new(cx,       cy - 25f),
            new(cx,       cy + 20f),
            new(cx - 5f,  cy + 20f),
            new(cx - 12f, cy + 14f),
            new(cx - 8f,  cy + 8f),
            new(cx - 16f, cy + 3f),
        };
        DrawColoredPolygon(leftFacet, new Color("0284C7"));
        DrawPolyline(ClosePoly(swordOuter), new Color("FDE047"), 2.0f);

        string txt = attack.ToString();
        int fs = 22;
        Vector2 sz = font.GetStringSize(txt, HorizontalAlignment.Left, -1, fs);
        Vector2 pos = new(cx - sz.X * 0.5f, cy + 10f);
        DrawOutlinedNumber(font, pos, txt, fs, numCol, new Color("0F172A"));
    }

    private void DrawRedShieldLifeBadge(Vector2 center, int life, Font font, Color numCol)
    {
        float cx = center.X;
        float cy = center.Y;
        Vector2[] shieldOuter =
        {
            new(cx,        cy - 24f),
            new(cx + 20f,  cy - 19f),
            new(cx + 19f,  cy + 1f),
            new(cx + 12f,  cy + 14f),
            new(cx,        cy + 24f),
            new(cx - 12f,  cy + 14f),
            new(cx - 19f,  cy + 1f),
            new(cx - 20f,  cy - 19f),
        };

        Vector2[] shieldInner = ScalePolygon(shieldOuter, center, 0.84f);
        DrawColoredPolygon(shieldOuter, new Color("D97706"));
        DrawColoredPolygon(shieldInner, new Color("991B1B"));

        Vector2[] leftFacet =
        {
            new(cx,       cy - 20f),
            new(cx,       cy + 20f),
            new(cx - 10f, cy + 12f),
            new(cx - 16f, cy + 1f),
            new(cx - 16f, cy - 16f),
        };
        DrawColoredPolygon(leftFacet, new Color("DC2626"));
        DrawPolyline(ClosePoly(shieldOuter), new Color("FDE047"), 2.0f);

        string txt = life.ToString();
        int fs = 22;
        Vector2 sz = font.GetStringSize(txt, HorizontalAlignment.Left, -1, fs);
        Vector2 pos = new(cx - sz.X * 0.5f, cy + 8f);
        DrawOutlinedNumber(font, pos, txt, fs, numCol, new Color("450A0A"));
    }

    private void DrawBottomOrnamentAndGem(float frameL, float frameB, float frameW, Color clanCol)
    {
        float cx = frameL + frameW * 0.5f;
        float cy = frameB - 7f;

        Vector2[] bar =
        {
            new(cx - 42f, frameB),
            new(cx - 28f, cy - 5f),
            new(cx + 28f, cy - 5f),
            new(cx + 42f, frameB),
        };
        DrawColoredPolygon(bar, new Color("CBD5E1").Lerp(clanCol, 0.25f));
        DrawPolyline(ClosePoly(bar), new Color("F8FAFC"), 1.2f);

        Vector2[] gemSetting =
        {
            new(cx, cy - 9f),
            new(cx + 9f, cy),
            new(cx, cy + 9f),
            new(cx - 9f, cy),
        };
        Vector2[] gemCore =
        {
            new(cx, cy - 6.5f),
            new(cx + 6.5f, cy),
            new(cx, cy + 6.5f),
            new(cx - 6.5f, cy),
        };
        DrawColoredPolygon(gemSetting, new Color("FBBF24"));
        DrawColoredPolygon(gemCore, new Color("E11D48").Lerp(clanCol, 0.35f));
    }

    private void DrawNonFollowerKindBadge(Vector2 center, Font font)
    {
        string label = Card.Kind == CardKind.Spell ? "✦ 法 术 ✦" : "⛩ 护 符 ⛩";
        int fs = 11;
        Vector2 sz = font.GetStringSize(label, HorizontalAlignment.Left, -1, fs);
        Rect2 pill = new(center.X - sz.X * 0.5f - 10f, center.Y - 10f, sz.X + 20f, 18f);
        DrawRect(pill, new Color(0.08f, 0.10f, 0.18f, 0.88f));
        DrawRect(pill, new Color("FDE68A"), filled: false, width: 1.2f);
        // 卡种铭牌同样走整句渐变（188 号文档 缺陷二 ③）。
        SvWbTheme.DrawGradientString(this, font,
            new Vector2(center.X - sz.X * 0.5f, center.Y + 3f), label, fs,
            new Color("FEF9C3"), new Color("FBBF24"));
    }

    private void DrawMechanicBadges(float frameR, float frameT, Font font)
    {
        bool hasMod = Card.DeckModifiers != null && Card.DeckModifiers.Count > 0;
        if (!hasMod && !Card.HasFuse && Card.AccelerateDefs.Count == 0 && Card.CrystallizeDef == null)
            return;

        string tag = hasMod ? "★构筑规则"
                   : Card.HasFuse ? "◆融合"
                   : Card.AccelerateDefs.Count > 0 ? "⚡激奏" : "❖结晶";
        Color tagBg = hasMod ? new Color("7E22CE") : new Color("0369A1");

        int fs = 10;
        Vector2 sz = font.GetStringSize(tag, HorizontalAlignment.Left, -1, fs);
        Rect2 r = new(frameR - sz.X - 18f, frameT + 42f, sz.X + 10f, 16f);
        DrawRect(r, tagBg);
        DrawRect(r, new Color("FDE047"), filled: false, width: 1f);
        DrawString(font, new Vector2(r.Position.X + 5f, r.Position.Y + 12f),
                   tag, HorizontalAlignment.Left, -1, fs, Colors.White);
    }

    private void DrawCopyPipsBar(Rect2 rect, Font font)
    {
        DrawRect(rect, new Color(0.07f, 0.09f, 0.16f, 0.90f));
        DrawRect(rect, new Color("475569"), filled: false, width: 1f);

        int cap = Math.Max(1, _maxCopyLimit);
        float cy = rect.Position.Y + rect.Size.Y * 0.5f;
        float cx = rect.Position.X + rect.Size.X * 0.5f;

        if (cap <= 5)
        {
            float spacing = 14f;
            float startX = cx - (cap - 1) * spacing * 0.5f;
            for (int i = 0; i < cap; i++)
            {
                Vector2 p = new(startX + i * spacing, cy);
                bool filled = i < _inDeckCount;
                DrawCircle(p, 4.5f, filled ? new Color("FBBF24") : new Color("1E293B"));
                DrawArc(p, 4.5f, 0, Mathf.Tau, 16, filled ? new Color("FEF08A") : new Color("64748B"), 1.2f);
            }
        }
        else
        {
            string txt = $"{_inDeckCount} / {cap}";
            Vector2 sz = font.GetStringSize(txt, HorizontalAlignment.Left, -1, 11);
            DrawString(font, new Vector2(cx - sz.X * 0.5f, cy + 4f),
                       txt, HorizontalAlignment.Left, -1, 11,
                       _inDeckCount >= cap ? SvWbTheme.AccentGold : SvWbTheme.AccentCyan);
        }
    }

    private void DrawOutlinedNumber(Font font, Vector2 pos, string text, int fontSize, Color fg, Color outline)
    {
        Vector2[] offsets = { new(-1.5f, 0), new(1.5f, 0), new(0, -1.5f), new(0, 1.5f), new(1.5f, 1.5f) };
        foreach (var off in offsets)
            DrawString(font, pos + off, text, HorizontalAlignment.Left, -1, fontSize, outline);
        DrawString(font, pos, text, HorizontalAlignment.Left, -1, fontSize, fg);
    }

    private static Vector2[] ScalePolygon(Vector2[] poly, Vector2 pivot, float scale)
    {
        var res = new Vector2[poly.Length];
        for (int i = 0; i < poly.Length; i++)
            res[i] = pivot + (poly[i] - pivot) * scale;
        return res;
    }

    private static Vector2[] ClosePoly(Vector2[] poly)
    {
        var res = new Vector2[poly.Length + 1];
        Array.Copy(poly, res, poly.Length);
        res[^1] = poly[0];
        return res;
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is not InputEventMouseButton mb || !mb.Pressed) return;
        if (mb.ButtonIndex == MouseButton.Left)
        {
            OnLeftClick?.Invoke(Card);
            AcceptEvent();
        }
        else if (mb.ButtonIndex == MouseButton.Right)
        {
            OnRightClick?.Invoke(Card);
            AcceptEvent();
        }
    }
}
