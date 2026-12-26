using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Live2D;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui;

/// <summary>
/// 对战选择窗：先挑赛制卡池 → 再挑我方牌组 → 再挑 AI 牌组 → 开打。
///
/// 卡池放最前是因为牌组按 PoolId 过滤：先定赛制，后面的列表才有意义。
/// 三栏都只列**该卡池下可出战**的牌组，避免选到一半被校验拦下来。
/// </summary>
public partial class BattleSelectDialog : Control
{
    public event Action<ConstructedDeck, ConstructedDeck, int, OpponentAiMode> OnStart;
    public event Action OnCancelled;

    private GameSessionStore _store;
    private string _poolId;
    private ConstructedDeck _myDeck;
    private ConstructedDeck _foeDeck;
    private string _myLeaderId = "";
    private string _foeLeaderId = "";

    public string SelectedMyLeaderId => _myLeaderId;
    public string SelectedFoeLeaderId => _foeLeaderId;

    private VBoxContainer _poolCol;
    private VBoxContainer _myCol;
    private VBoxContainer _foeCol;
    private Button _myLeaderBtn;
    private Button _foeLeaderBtn;
    private Button _startBtn;
    private Label _status;
    private VBoxContainer _firstCol;
    private int _firstPlayer = 0;   // 0 = 我方先手，1 = AI 先手
    private OpponentAiMode _aiMode = OpponentAiMode.V10PureNeural;

    public void Boot(GameSessionStore store, ConstructedDeck presetMine = null)
    {
        _store = store;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 90;

        var dim = new ColorRect { Color = new Color(0, 0, 0, 0.74f) };
        dim.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(dim);

        var panel = new PanelContainer();
        AddChild(panel);
        panel.SetAnchorsPreset(LayoutPreset.TopLeft);
        // 宽度必须容得下四列最小宽 + 间距 + 内边距，否则子容器会把面板
        // 强行撑出视口右缘：KeepCentered 仍按旧宽算左起点，右边缘直接飞出屏幕。
        //
        //   210 + 340 + 340 + 190 = 1080（四列）
        //   + 16×3 = 48（列间距） + 12×2 = 24（面板内边距）= 1152 <= 1180 ✓
        SvWbTheme.KeepCentered(this, panel, new Vector2(1180, 620));
        panel.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
            SvWbTheme.BgPanel, SvWbTheme.AccentGold, 14, 2, 20));

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 14);
        panel.AddChild(root);

        var title = new Label { Text = "⚔  开 始 对 战" };
        title.AddThemeFontSizeOverride("font_size", 26);
        title.AddThemeColorOverride("font_color", new Color("FDE68A"));
        root.AddChild(title);

        var hint = new Label { Text = "先选赛制卡池，再选我方牌组与对手牌组。" };
        hint.AddThemeFontSizeOverride("font_size", 12);
        hint.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        root.AddChild(hint);

        var cols = new HBoxContainer();
        cols.AddThemeConstantOverride("separation", 16);
        cols.SizeFlagsVertical = SizeFlags.ExpandFill;
        root.AddChild(cols);

        _poolCol = AddColumn(cols, "① 赛制卡池", 210, 1.0f);
        _myCol = AddColumn(cols, "② 我方牌组", 340, 1.6f);
        _foeCol = AddColumn(cols, "③ 对手（AI）牌组", 340, 1.6f);
        _firstCol = AddColumn(cols, "④ 先后手 / AI", 190, 0.9f);
        RefreshFirstPlayer();

        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 12);
        root.AddChild(bar);

        _status = new Label
        {
            Text = "",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            ClipText = true,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
        };
        _status.AddThemeFontSizeOverride("font_size", 12);
        _status.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        bar.AddChild(_status);

        var cancel = new Button { Text = "取消", CustomMinimumSize = new Vector2(100, 44) };
        SvWbTheme.StyleButton(cancel);
        cancel.Pressed += () => OnCancelled?.Invoke();
        bar.AddChild(cancel);

        _myLeaderBtn = new Button { Text = "我方主战：纹章", CustomMinimumSize = new Vector2(150, 44) };
        SvWbTheme.StyleButton(_myLeaderBtn, customAccent: SvWbTheme.AccentCyan);
        _myLeaderBtn.Pressed += () => OpenLeaderPicker(isMine: true);
        bar.AddChild(_myLeaderBtn);

        _foeLeaderBtn = new Button { Text = "对手主战：纹章", CustomMinimumSize = new Vector2(150, 44) };
        SvWbTheme.StyleButton(_foeLeaderBtn, customAccent: SvWbTheme.StatusDanger);
        _foeLeaderBtn.Pressed += () => OpenLeaderPicker(isMine: false);
        bar.AddChild(_foeLeaderBtn);

        _startBtn = new Button { Text = "⚔  出 战", CustomMinimumSize = new Vector2(180, 44) };
        SvWbTheme.StyleButton(_startBtn, isPrimary: true, customAccent: SvWbTheme.AccentGold);
        _startBtn.Pressed += () =>
        {
            if (_myDeck != null && _foeDeck != null) OnStart?.Invoke(_myDeck, _foeDeck, _firstPlayer, _aiMode);
        };
        bar.AddChild(_startBtn);

        // 默认选中第一个卡池
        var first = presetMine != null ? presetMine.PoolId
            : _store.PoolConfigs.Keys.OrderBy(x => x, StringComparer.Ordinal).FirstOrDefault();
        SelectPool(first);
        if (presetMine != null)
        {
            _myDeck = presetMine;
            _myLeaderId = presetMine.LeaderCharacterId ?? "";
            RefreshDeckColumns();
            UpdateStatus();
        }
    }

    private static VBoxContainer AddColumn(HBoxContainer host, string title, int width,
                                           float stretchRatio = 1f)
    {
        // 既受最小宽度保护，又能随窗口弹性伸缩。
        // ClipContents 防止长牌组名把列撑破、进而把整个面板推出屏幕。
        var wrap = new VBoxContainer
        {
            CustomMinimumSize = new Vector2(width, 0),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            SizeFlagsStretchRatio = stretchRatio,
            ClipContents = true,
        };
        wrap.AddThemeConstantOverride("separation", 8);
        host.AddChild(wrap);

        var lbl = new Label { Text = title };
        lbl.AddThemeFontSizeOverride("font_size", 14);
        lbl.AddThemeColorOverride("font_color", SvWbTheme.AccentCyan);
        wrap.AddChild(lbl);

        var scroll = new ScrollContainer();
        scroll.SizeFlagsVertical = SizeFlags.ExpandFill;
        scroll.HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled;
        wrap.AddChild(scroll);
        SvWbTheme.StyleScroll(scroll);

        var col = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        col.AddThemeConstantOverride("separation", 6);
        scroll.AddChild(col);
        return col;
    }

    private void Clear(VBoxContainer col)
    {
        foreach (var c in col.GetChildren()) c.QueueFree();
    }

    private void SelectPool(string poolId)
    {
        _poolId = poolId;
        _myDeck = null;
        _foeDeck = null;
        RefreshPools();
        RefreshDeckColumns();
        UpdateStatus();
    }

    private void RefreshPools()
    {
        Clear(_poolCol);
        foreach (var kv in _store.PoolConfigs.OrderBy(k => k.Key, StringComparer.Ordinal))
        {
            string pid = kv.Key;
            bool on = pid == _poolId;
            _poolCol.AddChild(MakePickButton(
                (kv.Value.Name ?? pid) + "  (" + CountOf(pid) + " 副)",
                on, SvWbTheme.AccentCyan,
                () => SelectPool(pid)));
        }
    }

    private int CountOf(string poolId)
        => _store.SavedDecks.Count(d => string.Equals(d.PoolId, poolId, StringComparison.OrdinalIgnoreCase));

    private void RefreshDeckColumns()
    {
        Clear(_myCol);
        Clear(_foeCol);

        var decks = _store.SavedDecks
            .Where(d => string.Equals(d.PoolId, _poolId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(d => d.Cards.Count).ToList();

        if (decks.Count == 0)
        {
            var none = new Label { Text = "（该卡池下没有牌组）", AutowrapMode = TextServer.AutowrapMode.WordSmart };
            none.AddThemeFontSizeOverride("font_size", 12);
            none.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
            _myCol.AddChild(none);
            var none2 = new Label { Text = "（该卡池下没有牌组）" };
            none2.AddThemeFontSizeOverride("font_size", 12);
            none2.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
            _foeCol.AddChild(none2);
            return;
        }

        // 已选的牌组可能不属于当前卡池（刚切过池）—— 那种情况下必须重选，
        // 否则「我方」栏会保留上一次卡池的牌组，而列表里根本没有它，
        // 出战按钮亮着、点下去却拿另一套卡池的牌组开局。
        if (_myDeck != null && !decks.Any(d => ReferenceEquals(d, _myDeck))) _myDeck = null;
        if (_foeDeck != null && !decks.Any(d => ReferenceEquals(d, _foeDeck))) _foeDeck = null;

        // 默认：我方选第一副，AI 选第二副（没有就同一副），各自独立初始化主战
        if (_myDeck == null)
        {
            _myDeck = decks[0];
            _myLeaderId = _myDeck.LeaderCharacterId ?? "";
        }
        if (_foeDeck == null)
        {
            _foeDeck = decks.Count > 1 ? decks[1] : decks[0];
            _foeLeaderId = _foeDeck.LeaderCharacterId ?? "";
        }

        foreach (var d in decks)
        {
            var capture = d;
            _myCol.AddChild(MakePickButton(DeckLabel(d), ReferenceEquals(d, _myDeck), SvWbTheme.AccentGold,
                () => { _myDeck = capture; _myLeaderId = capture.LeaderCharacterId ?? ""; RefreshDeckColumns(); UpdateStatus(); }));
            _foeCol.AddChild(MakePickButton(DeckLabel(d), ReferenceEquals(d, _foeDeck), SvWbTheme.StatusDanger,
                () => { _foeDeck = capture; _foeLeaderId = capture.LeaderCharacterId ?? ""; RefreshDeckColumns(); UpdateStatus(); }));
        }
    }

    private static string DeckLabel(ConstructedDeck d)
    {
        int n = d.Cards?.Sum(x => x.count) ?? 0;
        string leaderTag = string.IsNullOrWhiteSpace(d.LeaderCharacterId)
            ? ""
            : " · 默认:" + LeaderPortraitRegistry.DisplayNameOf(d.LeaderCharacterId);
        return d.Name + "\n" + n + " 张 · " + (d.LeaderClan ?? "中立") + leaderTag;
    }

    private void OpenLeaderPicker(bool isMine)
    {
        var target = isMine ? _myDeck : _foeDeck;
        if (target == null) return;

        string currentId = isMine ? _myLeaderId : _foeLeaderId;
        var modal = new LeaderPickerModal();
        modal.Setup(currentId,
            isMine ? $"选择本局我方主战（{target.Name}，仅影响我方）" : $"选择本局对手主战（{target.Name}，仅影响对手）");
        modal.OnConfirmed += chosenId =>
        {
            // 仅更新本局对应一方的独立主战，不修改共享 ConstructedDeck，避免双方选同一套牌时串扰
            if (isMine) _myLeaderId = chosenId ?? "";
            else _foeLeaderId = chosenId ?? "";
            UpdateStatus();
        };
        AddChild(modal);
    }

    private static Button MakePickButton(string text, bool active, Color accent, Action onPressed)
    {
        var b = new Button
        {
            Text = text,
            Alignment = HorizontalAlignment.Left,
            CustomMinimumSize = new Vector2(0, 52),
        };
        b.AddThemeFontSizeOverride("font_size", 13);
        if (active)
        {
            // 选中态：深底 + 该强调色的边光与辉光，文字同色提亮。
            // 不再用「accent 分通道乘 0.25」那种算法 —— 它会把金色压成污浊橄榄褐。
            var accentLit = SvWbTheme.Brighten(accent, 1.15f);
            var box = SvWbTheme.ButtonBox(SvWbTheme.BgHover, accentLit, 2, 5, accentLit);
            b.AddThemeStyleboxOverride("normal", box);
            b.AddThemeStyleboxOverride("hover", box);
            b.AddThemeStyleboxOverride("pressed", box);
            b.AddThemeStyleboxOverride("focus", box);
            b.AddThemeColorOverride("font_color", SvWbTheme.Brighten(accent, 2.0f));
            b.AddThemeColorOverride("font_hover_color", Colors.White);
            b.MouseDefaultCursorShape = CursorShape.PointingHand;
        }
        else
        {
            SvWbTheme.StyleButton(b);
        }
        b.Pressed += onPressed;
        return b;
    }

    /// <summary>先后手与 AI 模式选择：默认我方先手 + V10 u800 纯神经。</summary>
    private void RefreshFirstPlayer()
    {
        if (_firstCol == null) return;
        Clear(_firstCol);
        var hint = new Label
        {
            Text = "后手可获额外能量点、进化/超进化更早解锁。",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        hint.AddThemeFontSizeOverride("font_size", 11);
        hint.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        _firstCol.AddChild(hint);

        _firstCol.AddChild(MakePickButton("① 我方先手", _firstPlayer == 0, SvWbTheme.AccentGold,
            () => { _firstPlayer = 0; RefreshFirstPlayer(); UpdateStatus(); }));
        _firstCol.AddChild(MakePickButton("② 我方后手", _firstPlayer == 1, SvWbTheme.AccentCyan,
            () => { _firstPlayer = 1; RefreshFirstPlayer(); UpdateStatus(); }));

        var aiHeader = new Label
        {
            Text = "AI 引擎（默认 V10 u800）",
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
        };
        aiHeader.AddThemeFontSizeOverride("font_size", 11);
        aiHeader.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        _firstCol.AddChild(aiHeader);

        _firstCol.AddChild(MakePickButton("V10 u800\n纯神经（0搜索）", _aiMode == OpponentAiMode.V10PureNeural, SvWbTheme.AccentGold,
            () => { _aiMode = OpponentAiMode.V10PureNeural; RefreshFirstPlayer(); UpdateStatus(); }));
        _firstCol.AddChild(MakePickButton("V10 u800\n+必杀求解", _aiMode == OpponentAiMode.V10LethalAssist, SvWbTheme.StatusDanger,
            () => { _aiMode = OpponentAiMode.V10LethalAssist; RefreshFirstPlayer(); UpdateStatus(); }));
        _firstCol.AddChild(MakePickButton("内置基础 AI\n（原版规则）", _aiMode == OpponentAiMode.BuiltInLegacy, SvWbTheme.AccentCyan,
            () => { _aiMode = OpponentAiMode.BuiltInLegacy; RefreshFirstPlayer(); UpdateStatus(); }));
    }

    private void UpdateStatus()
    {
        if (_startBtn == null) return;
        bool ready = _myDeck != null && _foeDeck != null;
        _startBtn.Disabled = !ready;

        if (_myLeaderBtn != null)
            _myLeaderBtn.Text = "我方主战：" + LeaderPortraitRegistry.DisplayNameOf(_myLeaderId);
        if (_foeLeaderBtn != null)
            _foeLeaderBtn.Text = "对手主战：" + LeaderPortraitRegistry.DisplayNameOf(_foeLeaderId);

        if (_status != null)
        {
            string aiText = OmegaBattleAiProvider.ModeDisplayName(_aiMode);
            if (_aiMode is OpponentAiMode.V10PureNeural or OpponentAiMode.V10LethalAssist)
            {
                if (!V10BattleAgent.IsAvailable(out string v10Reason))
                    aiText += "（V10 未就绪将回退基础AI：" + v10Reason + "）";
            }

            _status.Text = ready
                ? "我方：" + _myDeck.Name + "　vs　AI：" + _foeDeck.Name
                  + "　·　" + (_firstPlayer == 0 ? "我方先手" : "我方后手")
                  + "　·　" + aiText
                : "请先选择卡池与双方牌组";
        }
    }
}