using System;
using Godot;
using ShadowverseFan.Ui.Bridge;
using ShadowverseFan.Ui.Theme;
using ShadowverseFan.Ui.Widgets;

namespace ShadowverseFan.Ui;

/// <summary>大厅的视觉和导航共用一套 1280 × 720 参考布局。</summary>
public partial class MainMenuView : Control
{
    public event Action OnStartBattle;
    public event Action OnLanBattle;
    public event Action OnReplayCenter;
    public event Action OnDirectorStudio;
    public event Action OnDeckManagement;
    public event Action OnDiyWorkshop;
    public event Action OnPackManager;
    public event Action OnCardGallery;
    public event Action OnSettings;
    public event Action OnQuit;

    /// <summary>启动参数 --join-local=&lt;卡池&gt;：第二实例自动以 127.0.0.1 进入加入态。</summary>
    public event Action<string> OnAutoJoinLocal;

    private GameSessionStore _store;
    private string _autoJoinPoolId;

    public void Boot(GameSessionStore store)
    {
        _store = store;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);

        BuildMenu();
        Resized += Arrange;
        Arrange();

        // 「本机双开」的第二实例带 --join-local=<卡池>。
        // Godot 把命令行 "--" 之后的自定义参数原样透传，GetCmdlineArgs() 可读；
        // 用 Uri 转义是为了卡池 id 含中文/空格时仍能在命令行里完整传递。
        // 解析结果延迟一帧发出：上层先订阅事件，再把大厅切出来。
        foreach (var arg in OS.GetCmdlineArgs())
        {
            if (!arg.StartsWith("--join-local=", StringComparison.Ordinal)) continue;
            _autoJoinPoolId = Uri.UnescapeDataString(arg.Substring("--join-local=".Length));
            CallDeferred(MethodName.EmitAutoJoinLocal);
            break;
        }
    }

    private void EmitAutoJoinLocal() => OnAutoJoinLocal?.Invoke(_autoJoinPoolId);

    private readonly Control _nav = new() { MouseFilter = MouseFilterEnum.Ignore };
    private readonly MenuMotes _motes = new();
    private static readonly Vector2 WallpaperFocus = new(.5f, .5f);
    private const float HoldTime = 8.0f, FadeTime = 1.2f;
    private int _current, _next;
    private float _age, _fade;
    private float _scale;
    private Vector2 _origin;

    // Two decoder slots only: one active scene and one optional crossfade scene.
    // The player controls are offscreen; their current frames are painted with the
    // same cover/focus and UI veil as the existing still images.
    private sealed class VideoSlot
    {
        public VideoStreamPlayer Player;
        public int Scene = -1;
        public bool Ready;
        public Texture2D Frame => Ready && Player.IsPlaying() ? Player.GetVideoTexture() : null;
    }

    private VideoSlot _videoCurrent, _videoNext;

    private VideoSlot NewVideoSlot()
    {
        var player = new VideoStreamPlayer
        {
            Expand = true, Loop = true, VolumeDb = -80f, MouseFilter = MouseFilterEnum.Ignore,
            SelfModulate = new Color(1, 1, 1, 0),
        };
        AddChild(player);
        player.Position = new Vector2(-8, -8);
        player.Size = Vector2.One;
        return new VideoSlot { Player = player };
    }

    private static void StopVideo(VideoSlot slot)
    {
        if (slot == null) return;
        slot.Player.Stop();
        slot.Player.Stream = null;
        slot.Scene = -1;
        slot.Ready = false;
    }

    private void StartVideo(VideoSlot slot, int scene)
    {
        StopVideo(slot);
        slot.Scene = scene;
        var path = SunCourt.MenuVideoPath(scene);
        try
        {
            VideoStream stream = null;
            if (!path.StartsWith("res://", StringComparison.OrdinalIgnoreCase))
            {
                if (!System.IO.File.Exists(path)) return;
                stream = new VideoStreamTheora { File = path };
            }
            else if (ResourceLoader.Exists(path))
            {
                stream = ResourceLoader.Load<VideoStream>(path);
            }
            if (stream == null) return;
            slot.Player.Stream = stream;
            slot.Player.Play();
        }
        catch (Exception ex) { GD.PushWarning($"Menu video {scene} unavailable; using still: {ex.Message}"); }
    }

    private bool PollVideo(VideoSlot slot)
    {
        if (slot == null || slot.Scene < 0) return false;
        bool ready = slot.Player.IsPlaying() && (slot.Ready || slot.Player.StreamPosition > .04)
            && slot.Player.GetVideoTexture() is Texture2D frame && frame.GetWidth() > 0 && frame.GetHeight() > 0;
        bool changed = ready != slot.Ready;
        slot.Ready = ready;
        return changed;
    }

    private void PromoteVideo()
    {
        (_videoCurrent, _videoNext) = (_videoNext, _videoCurrent);
        StopVideo(_videoNext);
    }

    private static Texture2D SceneFrame(VideoSlot slot, int scene)
        => slot?.Scene == scene && slot.Frame != null ? slot.Frame : SunCourt.MenuPainting(scene);


    private static int PickRandomNext(int exclude)
    {
        int n = SunCourt.MenuSceneCount;
        if (n <= 1) return 0;
        if (exclude < 0 || exclude >= n) return Random.Shared.Next(n);
        int pick = Random.Shared.Next(n - 1);
        return pick >= exclude ? pick + 1 : pick;
    }

    private void BuildMenu()
    {
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        _current = _next = _motes.Scene = PickRandomNext(-1);
        _videoCurrent = NewVideoSlot();
        _videoNext = NewVideoSlot();
        StartVideo(_videoCurrent, _current);
        AddChild(_motes);
        AddChild(_nav);
        _nav.Size = new Vector2(476, 720);

        void Entry(MenuSymbol symbol, string label, float x, float y, float w, float h, Action open)
        {
            var button = new CourtMenuButton
            {
                Symbol = symbol, Caption = label, AccessibilityName = label,
                Position = new Vector2(x, y), Size = new Vector2(w, h),
                MouseDefaultCursorShape = CursorShape.PointingHand,
            };
            button.Pressed += open;
            _nav.AddChild(button);
        }

        Entry(MenuSymbol.Battle, "开始对战", 51, 189, 374, 76, () => OnStartBattle?.Invoke());
        Entry(MenuSymbol.Lan, "局域网联机", 73, 282, 330, 54, () => OnLanBattle?.Invoke());
        Entry(MenuSymbol.Deck, "牌组管理", 73, 338, 330, 54, () => OnDeckManagement?.Invoke());
        Entry(MenuSymbol.Book, "卡片一览", 73, 394, 330, 54, () => OnCardGallery?.Invoke());
        Entry(MenuSymbol.Replay, "对局回放", 62, 487, 170, 46, () => OnReplayCenter?.Invoke());
        Entry(MenuSymbol.Director, "导演编排", 244, 487, 170, 46, () => OnDirectorStudio?.Invoke());
        Entry(MenuSymbol.Quill, "造卡工坊", 62, 538, 170, 46, () => OnDiyWorkshop?.Invoke());
        Entry(MenuSymbol.Pack, "卡包管理", 244, 538, 170, 46, () => OnPackManager?.Invoke());
        Entry(MenuSymbol.Exit, "退出游戏", 4, 645, 130, 44, () => OnQuit?.Invoke());
        Entry(MenuSymbol.Settings, "游戏设置", 140, 645, 130, 44, () => OnSettings?.Invoke());
        _nav.Modulate = new Color(1, 1, 1, 0);
        CreateTween().TweenProperty(_nav, "modulate:a", 1f, .32).SetTrans(Tween.TransitionType.Sine);
    }

    internal void SelectSceneForShot(int id)
    {
        if ((uint)id >= (uint)SunCourt.MenuSceneCount) return;
        _current = _next = id; _age = 0; _fade = 1;
        StopVideo(_videoNext);
        StartVideo(_videoCurrent, id);
        _motes.Blend(id, id, 1);
        QueueRedraw();
    }

    private void SelectScene(int id)
    {
        _age = 0;
        if (_next == id) return;
        if (_current != _next && _fade > .5f)
        {
            _current = _next;
            PromoteVideo();
        }
        _next = id;
        if (_current == _next) StopVideo(_videoNext);
        else StartVideo(_videoNext, _next);
        _motes.Blend(_current, _next, 0);
        _fade = 0;
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (!IsVisibleInTree()) return;
        if (PollVideo(_videoCurrent) | PollVideo(_videoNext)) QueueRedraw();
        if (_current == _next)
        {
            if ((_age += (float)delta) >= HoldTime)
                SelectScene(PickRandomNext(_current));
            return;
        }
        _fade = Mathf.Min(1, _fade + (float)delta / FadeTime);
        _motes.Blend(_current, _next, _fade);
        if (_fade >= 1)
        {
            _current = _next;
            PromoteVideo();
        }
        QueueRedraw();
    }

    private void Arrange()
    {
        _scale = Mathf.Min(Size.X / 1280f, Size.Y / 720f);
        _origin = new Vector2(Size.X * .215f - 238 * _scale, (Size.Y - 720 * _scale) * .5f).Round();
        _nav.Scale = Vector2.One * _scale;
        _nav.Position = _origin;
        QueueRedraw();
    }

    public override void _Draw()
    {
        if (_scale <= 0) return;
        SunCourt.Cover(this, SceneFrame(_videoCurrent, _current), WallpaperFocus);
        if (_next != _current)
            SunCourt.Cover(this, SceneFrame(_videoNext, _next), WallpaperFocus,
                new Color(Colors.White, Mathf.SmoothStep(0, 1, _fade)));
        float x = _origin.X + 280 * _scale;
        var veil = new Color("21100DE0");
        DrawRect(new Rect2(0, 0, x, Size.Y), veil);
        SunCourt.Fade(this, new Rect2(x, 0, _scale * 345, Size.Y), veil, SunCourt.Clear, true);
        SunCourt.Fade(this, new Rect2(0, Size.Y - 112 * _scale, Size.X, 112 * _scale),
            SunCourt.Clear, new Color("170906A0"));

        DrawSetTransform(_origin, 0, Vector2.One * _scale);
        Vector2 sun = new(238, 61);
        for (int i = 0; i < 24; ++i)
        {
            var v = Vector2.Right.Rotated(i * Mathf.Tau / 24);
            DrawLine(sun + v * 15, sun + v * (i % 3 == 0 ? 28 : 19), SunCourt.Gold, 1.1f, true);
        }
        DrawArc(sun, 12, 0, Mathf.Tau, 42, SunCourt.Gold, 1.4f, true);
        SunCourt.Star(this, sun, 11, SunCourt.Light);
        Rule(61, 34, 121);
        Rule(158, 10, 158);
        SunCourt.Gem(this, new(238, 158), 6, 5, SunCourt.Wine);
        var title = SunCourt.Roman;
        const string word = "RESHADOW";
        int fs = 72;
        while (fs > 42 && title.GetStringSize(word, HorizontalAlignment.Left, -1, fs).X > 418) fs--;
        SunCourt.Center(this, title, word, new(238, 115), fs, SunCourt.Bronze, 5);
        SunCourt.Center(this, title, word, new(238, 112), fs, SunCourt.Light);
        Rule(468, 8, 181);
        SunCourt.Star(this, new(238, 468), 6, SunCourt.Gold);
        DrawLine(new(238, 497), new(238, 574), new Color("F1CB805C"), 1);

        int cards = _store?.Catalog?.AllCards?.Count ?? 0;
        int decks = _store?.SavedDecks?.Count ?? 0;
        SunCourt.Center(this, ThemeDB.FallbackFont, $"{cards} 张卡  ·  {decks} 副牌组", new(382, 667),
            14, new Color("DBC3A2"), 2);
    }


    internal async void RunMenuVideoForShot()
    {
        void Check(bool ok, string reason) { if (!ok) throw new InvalidOperationException(reason); }
        async System.Threading.Tasks.Task Frames(int n)
        {
            for (int i=0;i<n;i++) await ToSignal(GetTree(), SceneTree.SignalName.ProcessFrame);
        }
        string TextureHash()
        {
            var frame = _videoCurrent.Frame;
            Check(frame != null && frame.GetWidth() == 1280 && frame.GetHeight() == 720, "live texture dimensions");
            using var img = frame.GetImage();
            Check(img != null && !img.IsEmpty(), "decoded video texture unavailable");
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(img.GetData()));
        }
        async System.Threading.Tasks.Task WaitForScene(int scene)
        {
            for (int i=0;i<230;i++)
            {
                if (_current==scene && _next==scene && _videoCurrent.Scene==scene && _videoCurrent.Ready)
                {
                    Check(_videoNext.Scene == -1, "old decoder remains active");
                    return;
                }
                await Frames(1);
            }
            throw new InvalidOperationException($"scene {scene} never became active");
        }
        void Snapshot(string tag)
        {
            var arg = Array.Find(OS.GetCmdlineUserArgs(), a => a.StartsWith("--shot="));
            if (arg == null) return;
            string f = arg.Substring(7);
            string dest = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(f) ?? "",
                System.IO.Path.GetFileNameWithoutExtension(f)+"-"+tag+".png");
            Check(GetViewport().GetTexture().GetImage().SavePng(dest)==Error.Ok, "screenshot failed");
        }
        async System.Threading.Tasks.Task CheckMotion(int scene)
        {
            await WaitForScene(scene);
            await Frames(28);
            var a=TextureHash();
            double pos=_videoCurrent.Player.StreamPosition;
            Snapshot($"scene{scene+1}-a");
            await Frames(34);
            var b=TextureHash();
            Check(a!=b, $"scene {scene} decoded texture did not change");
            Check(_videoCurrent.Player.StreamPosition > pos, $"scene {scene} playhead stalled");
            GD.Print($"[menu-video] motion scene={scene+1} time={pos:F3}->{_videoCurrent.Player.StreamPosition:F3} hashes={a[..10]}/{b[..10]}");
            Snapshot($"scene{scene+1}-b");
        }
        try
        {
            int first = _current;
            await CheckMotion(first);
            for (int n=0;n<640 && (_current==first && _next==first);n++) await Frames(1);
            int second = _next;
            Check(second != first, "automatic random transition did not pick another scene");
            await WaitForScene(second);
            GD.Print($"[menu-video] automatic random transition {first+1} -> {second+1}");
            for (int i=0;i<SunCourt.MenuSceneCount;i++)
            {
                SelectScene(i);
                await CheckMotion(i);
            }
            GD.Print("[menu-video] PASS all 8 leader wallpapers decoded and random 8s transition verified");
            StopVideo(_videoCurrent);
            Check(ReferenceEquals(SceneFrame(_videoCurrent,_current),SunCourt.MenuPainting(_current)), "static fallback missing");
            QueueRedraw(); await Frames(3); Snapshot("fallback");
            GD.Print("[menu-video] PASS static fallback frame present");
            GetTree().Quit(0);
        }
        catch(Exception ex) { GD.PushError("[menu-video] FAIL "+ex.Message); GetTree().Quit(3); }
    }

    private void Rule(float y, float gap, float width)
    {
        foreach (int side in new[] { -1, 1 })
        {
            var a = new Vector2(238 + gap * side, y);
            var b = new Vector2(238 + width * side, y);
            DrawLine(a, b, new Color("E8B876B0"), 1, true);
            SunCourt.Gem(this, b, 3, 3, SunCourt.Gold);
        }
    }
}
