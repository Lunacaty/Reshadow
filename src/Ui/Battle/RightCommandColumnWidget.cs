using System;
using Godot;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 右侧垂直指挥列：
///   [能量点+1] → [敌方能量点] → (大圆回合按钮) → [我方能量点和宝石]。
/// </summary>
public partial class RightCommandColumnWidget : Control
{
    public event Action OnEndTurnClicked;
    public event Action OnExtraPpClicked;

    private BattleSessionController _ctrl;
    private bool _turnBtnHovered;

    /// <summary>敌方后手时的 Extra PP 框（画在敌方能量牌上方，**不可点**）。</summary>
    private static readonly Rect2 FoeExtraPpRect = new(10, 0, 196, 42);
    /// <summary>我方后手时的 Extra PP 框（画在我方能量牌下方，唯一可点的那个）。</summary>
    private static readonly Rect2 AllyExtraPpRect = new(10, 374, 196, 42);
    private static readonly Rect2 EnemyPpRect = new(14, 52, 188, 62);
    private static readonly Vector2 TurnBtnCenter = new(108, 198);
    private const float TurnBtnRadius = 68f;
    private static readonly Rect2 AllyPpRect = new(10, 282, 196, 86);

    public void Setup(BattleSessionController ctrl)
    {
        _ctrl = ctrl;
        // 高 420：下方 Extra PP 框底边在 374+42=416，
        // 控件只有 380 高的话那块会落在控件外，鼠标事件根本收不到。
        CustomMinimumSize = new Vector2(216, 420);
        Size = new Vector2(216, 420);
        MouseFilter = MouseFilterEnum.Stop;
        QueueRedraw();
    }

    // 视角会在换人和撤销时改变，能量点与额外能量点必须来自同一名玩家。
    private (int Player, int Pp, int MaxPp, bool Second) ReadSide(bool ally)
    {
        int id = ally ? _ctrl.MyPlayerId : 1 - _ctrl.MyPlayerId;
        return (id, _ctrl.ReadCounter(id, "pp") + _ctrl.State.Players[id].BonusPp,
                _ctrl.ReadCounter(id, "max_pp"), _ctrl.IsSecondPlayer(id));
    }

    private bool CanAct => _ctrl != null && _ctrl.IsMyTurn && !_ctrl.IsInMulligan
                           && !_ctrl.IsWaitingForInput && !_ctrl.IsFinished;

    public override void _Draw()
    {
        if (_ctrl?.State == null) return;
        var font = ThemeDB.FallbackFont;

        // 1. 能量点 +1 —— 只有「后手那一侧」才画。
        //    我方后手 -> 画在我方 PP 牌下方；敌方后手 -> 画在敌方 PP 牌上方。
        var (foe, foePp, foeMax, foeIsSecond) = ReadSide(ally: false);
        var (me, myPp, myMax, allyIsSecond) = ReadSide(ally: true);
        if (foeIsSecond) DrawExtraPpBox(FoeExtraPpRect, foe, font);
        if (allyIsSecond) DrawExtraPpBox(AllyExtraPpRect, me, font);

        DrawPp(EnemyPpRect, foePp, foeMax, false);
        DrawPp(AllyPpRect, myPp, myMax, true);
        var p = TurnBtnCenter;
        bool active = CanAct;
        Color fill = active ? (_turnBtnHovered ? new Color("C3482C") : SunCourt.Wine) : new Color("49342D");
        var seal = SunCourt.FlowArt("02_turn_seal");
        if (seal != null)
        {
            // Only the bezel is illustrated; the live command state owns the center.
            DrawCircle(p, TurnBtnRadius - 2f, fill);
            const float half = TurnBtnRadius + 7f; // Includes the art's transparent margin.
            DrawTextureRect(seal, new Rect2(p - Vector2.One * half, Vector2.One * (2f * half)), false);
        }
        else
        {
            SunCourt.Disc(this, p, TurnBtnRadius + 4, fill, SunCourt.Gold);
            for (int i = 0; i < 36; i++)
            {
                var v = Vector2.Right.Rotated(i * Mathf.Tau / 36);
                DrawLine(p + v * 63, p + v * (i % 3 == 0 ? 69 : 66), SunCourt.Gold, 1.4f, true);
            }
        }
        foreach (int side in new[] { -1, 1 })
        {
            if (seal == null) SunCourt.Gem(this, p + Vector2.Right * 68 * side, 10, 7, SunCourt.Gold);
            var q = p + Vector2.Down * 30 * side;
            DrawLine(q - Vector2.Right * 25, q + Vector2.Right * 25, SunCourt.Gold, 1);
            SunCourt.Gem(this, q, 5, 5, SunCourt.Gold);
        }
        string label = _ctrl.IsInMulligan ? "起手换牌" : active ? "回合结束" :
            _ctrl.IsFinished ? "对局结束" : _ctrl.IsWaitingForInput ? "选择中" : "敌方回合";
        SunCourt.Center(this, SunCourt.Display, label, p, 23, SunCourt.Light, 3);
    }

    private void DrawPp(Rect2 r, int pp, int max, bool ally)
    {
        var c = r.GetCenter() - Vector2.Down * (ally ? 10 : 0);
        SunCourt.Plaque(this, r, new Color("35201AF5"), SunCourt.Gold, 16);
        SunCourt.Plaque(this, r.Grow(-4), new Color("32211DF2"), SunCourt.Bronze, 14);
        SunCourt.Gem(this, c - Vector2.Right * 71, 5, 9, new Color("52CF96"));
        SunCourt.Center(this, ThemeDB.FallbackFont, "能量点", c - Vector2.Right * 36, 15, SunCourt.Gold);
        SunCourt.Center(this, ThemeDB.FallbackFont, pp.ToString(), c + Vector2.Right * 15, 26, SunCourt.Light);
        SunCourt.Center(this, ThemeDB.FallbackFont, "/ " + max, c + Vector2.Right * 54, 17, SvWbTheme.TextSecondary);
        if (!ally) return;
        int cap = Math.Clamp(_ctrl.State.Rules.MaxPpCap, 1, 12);
        for (int i = 0; i < cap; ++i)
        {
            var pos = new Vector2(r.Position.X + 18 + (i + .5f) * 160 / cap, r.Position.Y + 62);
            if (i < pp) SunCourt.Gem(this, pos, 5, 7, new Color("27C28C"));
            else DrawArc(pos, 4.5f, 0, Mathf.Tau, 12, i < max ? SunCourt.Light : new Color("816147"), 1, true);
        }
    }

    private void DrawExtraPpBox(Rect2 r, int playerId, Font font)
    {
        bool activated = _ctrl.State.Players[playerId].BonusPp > 0;
        bool avail = activated || _ctrl.IsExtraPpAvailableInPhase(playerId);
        bool canUse = !activated && avail && CanAct && playerId == _ctrl.MyPlayerId;
        SunCourt.Plaque(this, r, canUse ? new Color("8F401E") : new Color("443026"),
            avail ? SunCourt.Gold : SvWbTheme.BorderSubtle, 14);
        SunCourt.Gem(this, r.GetCenter() - Vector2.Right * 68, 6, 10, avail ? SunCourt.Gold : SunCourt.Bronze);
        SunCourt.Center(this, font, activated ? "能量点已启用" : "能量点 +1", r.GetCenter(),
            16, avail ? SunCourt.Light : SvWbTheme.TextMuted);
    }

    public override void _GuiInput(InputEvent @event)
    {
        if (@event is InputEventMouseMotion mm)
        {
            bool hov = mm.Position.DistanceTo(TurnBtnCenter) <= TurnBtnRadius;
            MouseDefaultCursorShape = CanAct && (hov || (AllyExtraPpRect.HasPoint(mm.Position)
                && _ctrl.IsSecondPlayer(_ctrl.MyPlayerId) && _ctrl.IsExtraPpAvailableInPhase(_ctrl.MyPlayerId)))
                ? CursorShape.PointingHand : CursorShape.Arrow;
            if (hov != _turnBtnHovered) { _turnBtnHovered = hov; QueueRedraw(); }
        }
        else if (@event is InputEventMouseButton mb && mb.Pressed && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Position.DistanceTo(TurnBtnCenter) <= TurnBtnRadius)
            {
                // 敌方回合时按钮画的是「敌方回合」，点击必须无效 ——
                // 原来这里无条件 Invoke，玩家能把 AI 的回合点掉。
                if (CanAct) OnEndTurnClicked?.Invoke();
                AcceptEvent();
            }
            // 只有「我方确为后手」且精准点在我方那块框上才算激活（179 号文档 暗坑一）。
            // 早先同时命中敌方的上方框（10,0），我方先手时点敌方框会误触发；
            // 我方后手时上方本就没画东西，却仍能隔着空白把我方额度用掉。
            else if (CanAct && _ctrl.IsSecondPlayer(_ctrl.MyPlayerId)
                     && AllyExtraPpRect.HasPoint(mb.Position))
            {
                OnExtraPpClicked?.Invoke();
                AcceptEvent();
            }
        }
    }
}
