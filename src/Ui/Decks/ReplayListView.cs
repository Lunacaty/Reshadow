using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Godot;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Packs;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Decks;

/// <summary>
/// 对局回放列表页：浏览 replays/ 与 replays/league/ 下的全部 .replay.json 文件，
/// 支持来源筛选（全部 / 本地 / 联赛）与卡组关键词搜索，点击即进入战场回放/随时接管。
/// </summary>
public partial class ReplayListView : Control
{
    public event Action OnBack;
    public event Action<BattleReplayFile> OnOpenReplay;

    private sealed record ReplayIndexEntry(
        string FullPath, string FileName, string Source, DateTime WriteTime,
        string Player0, string Player1, string Clan0, string Clan1,
        int Winner, int TurnCount, int StepCount);

    private GameSessionStore _store;
    private readonly List<ReplayIndexEntry> _all = new();
    private readonly Dictionary<string, string> _deckFpToName = new(StringComparer.Ordinal);
    private VBoxContainer _listBox;
    private LineEdit _searchEdit;
    private Label _countLabel;
    private string _sourceFilter = "all"; // "all" | "local" | "league"

    public void Boot(GameSessionStore store)
    {
        _store = store;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        var bg = new ColorRect { Color = new Color("0B0F1A") };
        bg.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(bg);

        var margin = new MarginContainer();
        margin.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        margin.AddThemeConstantOverride("margin_left", 36);
        margin.AddThemeConstantOverride("margin_right", 36);
        margin.AddThemeConstantOverride("margin_top", 24);
        margin.AddThemeConstantOverride("margin_bottom", 24);
        AddChild(margin);

        var root = new VBoxContainer();
        root.AddThemeConstantOverride("separation", 12);
        margin.AddChild(root);

        // 顶栏
        var top = new HBoxContainer();
        top.AddThemeConstantOverride("separation", 12);
        root.AddChild(top);

        var back = new Button { Text = "← 返回主菜单", CustomMinimumSize = new Vector2(130, 38) };
        SvWbTheme.StyleButton(back);
        back.Pressed += () => OnBack?.Invoke();
        top.AddChild(back);

        var title = new Label { Text = "对局回放与接管中心", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        title.AddThemeFontSizeOverride("font_size", 24);
        title.AddThemeColorOverride("font_color", SvWbTheme.AccentGold);
        top.AddChild(title);

        var refresh = new Button { Text = "↻ 刷新列表", CustomMinimumSize = new Vector2(110, 38) };
        SvWbTheme.StyleButton(refresh);
        refresh.Pressed += () => { ScanReplays(); RebuildList(); };
        top.AddChild(refresh);

        // 筛选栏
        var bar = new HBoxContainer();
        bar.AddThemeConstantOverride("separation", 10);
        root.AddChild(bar);

        var btnAll = MakeFilterBtn("全部", "all");
        var btnLocal = MakeFilterBtn("本地对战", "local");
        var btnLeague = MakeFilterBtn("联赛对局", "league");
        bar.AddChild(btnAll);
        bar.AddChild(btnLocal);
        bar.AddChild(btnLeague);

        _searchEdit = new LineEdit
        {
            PlaceholderText = "按卡组名 / 职业筛选（如：虫妖、造物鱼、中速皇）...",
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            CustomMinimumSize = new Vector2(260, 36),
        };
        _searchEdit.TextChanged += _ => RebuildList();
        bar.AddChild(_searchEdit);

        _countLabel = new Label { Text = "" };
        _countLabel.AddThemeFontSizeOverride("font_size", 13);
        _countLabel.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
        bar.AddChild(_countLabel);

        // 滚动列表
        var scroll = new ScrollContainer { SizeFlagsVertical = SizeFlags.ExpandFill };
        root.AddChild(scroll);

        _listBox = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        _listBox.AddThemeConstantOverride("separation", 8);
        scroll.AddChild(_listBox);

        ScanReplays();
        RebuildList();
    }

    private Button MakeFilterBtn(string text, string key)
    {
        var b = new Button { Text = text, CustomMinimumSize = new Vector2(96, 36) };
        SvWbTheme.StyleButton(b, isPrimary: key == "all");
        b.Pressed += () => { _sourceFilter = key; RebuildList(); };
        return b;
    }

    private void BuildDeckNameMap()
    {
        _deckFpToName.Clear();
        if (_store?.SavedDecks != null)
        {
            foreach (var d in _store.SavedDecks)
            {
                if (d == null || string.IsNullOrWhiteSpace(d.Name)) continue;
                string fp = Fingerprint(d.Cards?.Select(x => (x.cardId, x.count)));
                if (!string.IsNullOrEmpty(fp)) _deckFpToName[fp] = d.Name;
            }
        }
        string[] deckDirs =
        {
            Path.Combine(ContentPaths.Root, "decks", "ladder-sv2-01"),
            Path.Combine(ContentPaths.Root, "decks"),
        };
        foreach (var dir in deckDirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var f in Directory.EnumerateFiles(dir, "*.deck.json"))
            {
                try
                {
                    using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(f));
                    var root = doc.RootElement;
                    if (!root.TryGetProperty("name", out var nameEl)) continue;
                    string name = nameEl.GetString();
                    if (string.IsNullOrWhiteSpace(name) || !root.TryGetProperty("cards", out var cardsEl)) continue;
                    var pairs = new List<(int, int)>();
                    foreach (var item in cardsEl.EnumerateArray())
                    {
                        int cid = item.TryGetProperty("card_id", out var c1) ? c1.GetInt32()
                                : item.TryGetProperty("cardId", out var c2) ? c2.GetInt32() : 0;
                        int cnt = item.TryGetProperty("count", out var n1) ? n1.GetInt32() : 1;
                        if (cid > 0) pairs.Add((cid, cnt));
                    }
                    string fp = Fingerprint(pairs);
                    if (!string.IsNullOrEmpty(fp)) _deckFpToName[fp] = name;
                }
                catch { }
            }
        }
    }

    private static string Fingerprint(IEnumerable<(int cardId, int count)> cards)
    {
        if (cards == null) return "";
        var flat = new List<int>(40);
        foreach (var (cid, cnt) in cards)
            for (int k = 0; k < Math.Max(1, cnt); k++) flat.Add(cid);
        flat.Sort();
        return string.Join(",", flat);
    }

    private string ResolveLabel(string rawLabel, ReplayDeckSnapshot deck, string fallback)
    {
        if (deck?.Cards != null && deck.Cards.Count > 0)
        {
            string fp = Fingerprint(deck.Cards.Select(c => (c.CardId, c.Count)));
            if (_deckFpToName.TryGetValue(fp, out var realName) && !string.IsNullOrWhiteSpace(realName))
                return realName;
        }
        return !string.IsNullOrWhiteSpace(rawLabel) ? rawLabel : (deck?.Name ?? fallback);
    }

    private void ScanReplays()
    {
        _all.Clear();
        BuildDeckNameMap();
        string replayRoot = Path.Combine(ContentPaths.Root, "replays");
        if (!Directory.Exists(replayRoot)) return;

        var files = Directory.EnumerateFiles(replayRoot, "*.replay.json", SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .Take(600);

        foreach (var path in files)
        {
            try
            {
                var rf = BattleReplayFile.Load(path);
                string src = string.Equals(rf.Source, "league", StringComparison.OrdinalIgnoreCase)
                             || path.Contains(Path.DirectorySeparatorChar + "league" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                    ? "league" : "local";
                string p0 = ResolveLabel(rf.Player0Label, rf.Deck0, "玩家0");
                string p1 = ResolveLabel(rf.Player1Label, rf.Deck1, "玩家1");
                _all.Add(new ReplayIndexEntry(
                    path,
                    Path.GetFileName(path),
                    src,
                    File.GetLastWriteTime(path),
                    p0,
                    p1,
                    rf.Deck0?.LeaderClan ?? "",
                    rf.Deck1?.LeaderClan ?? "",
                    rf.Winner,
                    rf.TurnCount,
                    rf.Steps?.Count ?? 0));
            }
            catch
            {
                // 跳过损坏文件
            }
        }
    }

    private void RebuildList()
    {
        foreach (var ch in _listBox.GetChildren()) ch.QueueFree();

        string kw = _searchEdit?.Text?.Trim() ?? "";
        var filtered = _all.Where(e =>
        {
            if (_sourceFilter != "all" && e.Source != _sourceFilter) return false;
            if (!string.IsNullOrEmpty(kw))
            {
                bool hit = e.Player0.Contains(kw, StringComparison.OrdinalIgnoreCase)
                           || e.Player1.Contains(kw, StringComparison.OrdinalIgnoreCase)
                           || e.Clan0.Contains(kw, StringComparison.OrdinalIgnoreCase)
                           || e.Clan1.Contains(kw, StringComparison.OrdinalIgnoreCase)
                           || e.FileName.Contains(kw, StringComparison.OrdinalIgnoreCase);
                if (!hit) return false;
            }
            return true;
        }).ToList();

        _countLabel.Text = $"显示 {Math.Min(filtered.Count, 120)} / 共 {filtered.Count} 场";

        if (filtered.Count == 0)
        {
            var empty = new Label
            {
                Text = "暂无回放文件（对战结束后点「保存回放」，或运行联赛后将自动出现在此）",
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            empty.AddThemeFontSizeOverride("font_size", 15);
            empty.AddThemeColorOverride("font_color", SvWbTheme.TextMuted);
            _listBox.AddChild(empty);
            return;
        }

        foreach (var item in filtered.Take(120))
        {
            var card = new PanelContainer();
            card.AddThemeStyleboxOverride("panel", SvWbTheme.MakePanelBox(
                new Color(0.10f, 0.13f, 0.21f, 0.92f),
                item.Source == "league" ? new Color("38BDF8") : SvWbTheme.AccentGold,
                8, 1, 10));
            _listBox.AddChild(card);

            var row = new HBoxContainer();
            row.AddThemeConstantOverride("separation", 12);
            card.AddChild(row);

            string tag = item.Source == "league" ? "[联赛]" : "[本地]";
            string winStr = item.Winner == 0 ? $"{item.Player0} 胜"
                          : item.Winner == 1 ? $"{item.Player1} 胜"
                          : "平局/未完";

            var info = new Label
            {
                Text = $"{tag}  {item.Player0}（{item.Clan0}） vs  {item.Player1}（{item.Clan1}）   |   {winStr}   |   {item.TurnCount} 回合 / {item.StepCount} 步   |   {item.WriteTime:MM-dd HH:mm}",
                SizeFlagsHorizontal = SizeFlags.ExpandFill,
                ClipText = true,
            };
            info.AddThemeFontSizeOverride("font_size", 14);
            info.AddThemeColorOverride("font_color", Colors.White);
            row.AddChild(info);

            var playBtn = new Button { Text = "▶ 播放 / 接管", CustomMinimumSize = new Vector2(126, 34) };
            SvWbTheme.StyleButton(playBtn, isPrimary: true);
            string fullPath = item.FullPath;
            playBtn.Pressed += () =>
            {
                try
                {
                    var rf = BattleReplayFile.Load(fullPath);
                    rf.Player0Label = ResolveLabel(rf.Player0Label, rf.Deck0, "玩家0");
                    rf.Player1Label = ResolveLabel(rf.Player1Label, rf.Deck1, "玩家1");
                    if (rf.Deck0 != null) rf.Deck0.Name = rf.Player0Label;
                    if (rf.Deck1 != null) rf.Deck1.Name = rf.Player1Label;
                    OnOpenReplay?.Invoke(rf);
                }
                catch (Exception ex)
                {
                    GD.PrintErr("[Replay] 读取失败：" + ex.Message);
                }
            };
            row.AddChild(playBtn);
        }
    }
}
