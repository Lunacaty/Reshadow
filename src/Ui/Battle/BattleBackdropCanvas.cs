using System.Collections.Generic;
using Godot;
using ShadowverseFan.Ui.Theme;

namespace ShadowverseFan.Ui.Battle;

/// <summary>Pure visual background. Its random choice never consumes match RNG.</summary>
internal partial class BattleBackdropCanvas : Control
{
    private BattleAmbientFxLayer _ambient;
    private VideoStreamPlayer _video;
    private Texture2D _matchedStill;
    private bool _videoReady;
    // Camera-like impact on background pixels ONLY. Controls, aim endpoints,
    // hitboxes and video decoder stay at their existing exact positions.
    private const float DefaultImpactDuration=.22f;
    private float _impactDuration=DefaultImpactDuration;
    private float _impactElapsed=DefaultImpactDuration,_impactAmplitude;
    private Vector2 _impactOffset;
    internal int ImpactShakeCount {get;private set;}
    internal int LastImpactDamage {get;private set;}
    internal bool ImpactActive=>_impactElapsed<_impactDuration;
    internal Vector2 ImpactOffset=>_impactOffset;

    internal bool PlayDamageImpact(int resolvedDamage)
    {
        if(resolvedDamage<7)return false;
        // A single result beat, not a sum of targets; 7 is already weighty
        // while very large damage never creates an unbounded displacement.
        _impactDuration=DefaultImpactDuration;
        _impactAmplitude=Mathf.Min(9f,4.5f+(resolvedDamage-7)*.38f);
        _impactElapsed=0;
        LastImpactDamage=resolvedDamage;ImpactShakeCount++;
        UpdateImpact(0);
        return true;
    }

    /// <summary>进化猛砸落地专属屏震（不污染伤害屏震计数）。</summary>
    internal void PlayEvolveImpact(float amplitude, float duration)
    {
        if (amplitude <= 0.1f || duration <= 0.02f) return;
        _impactDuration = Mathf.Clamp(duration, 0.08f, 0.35f);
        _impactAmplitude = Mathf.Clamp(amplitude, 1f, 22f);
        _impactElapsed = 0f;
        UpdateImpact(0);
    }

    internal void ClearDamageImpact()
    {
        _impactDuration=DefaultImpactDuration;
        _impactElapsed=_impactDuration;_impactAmplitude=0;_impactOffset=Vector2.Zero;
        QueueRedraw();
    }

    private void UpdateImpact(float dt)
    {
        if(_impactElapsed>=_impactDuration)return;
        _impactElapsed=Mathf.Min(_impactDuration,_impactElapsed+Mathf.Max(0,dt));
        float t=_impactElapsed/_impactDuration, decay=(1-t)*(1-t);
        // Immediate impulse, short alternating recoil, eased settle.
        _impactOffset=new Vector2(Mathf.Cos(t*15f)*_impactAmplitude,
            Mathf.Sin(t*19f+.6f)*_impactAmplitude*.46f)*decay;
        QueueRedraw();
    }

    private Rect2 ImpactRect(Rect2 rect,Vector2 viewport)
    {
        if(_impactElapsed>=_impactDuration)return rect;
        // Overscan only during impact, by the actual displacement, so even
        // tightly fitted profiles cannot expose a viewport edge.
        Vector2 offset=_impactOffset*new Vector2(viewport.X/1280f,viewport.Y/720f);
        float margin=Mathf.Max(Mathf.Abs(offset.X),Mathf.Abs(offset.Y))+1f;
        var extra=new Vector2(margin,margin);
        return new Rect2(rect.Position-extra+offset,rect.Size+2f*extra);
    }
    private static bool _sessionMotion = true;
    public bool MotionEnabled { get; private set; }
    internal bool VideoReady => _videoReady && _video != null && _video.IsPlaying();
    internal double VideoPosition => _video?.StreamPosition ?? 0;
    internal Texture2D VideoFrame => VideoReady ? _video.GetVideoTexture() : null;

    private void StartVideo()
    {
        using var frameTrace = BattleFrameTrace.Measure("bg.startVideo");
        StopVideo();
        if (!MotionEnabled || !IsVisibleInTree()) return;
        string path = SunCourt.BattleVideoPath(Profile);
        if (!ResourceLoader.Exists(path)) return;
        try
        {
            var stream = ResourceLoader.Load<VideoStream>(path);
            if (stream == null) return;
            _video ??= new VideoStreamPlayer { Expand = true, Loop = true, VolumeDb = -80f,
                MouseFilter = MouseFilterEnum.Ignore, SelfModulate = new Color(1,1,1,0) };
            if (_video.GetParent() == null)
            {
                AddChild(_video);
                _video.Position = new Vector2(-8,-8);
                _video.Size = Vector2.One;
            }
            _video.Stream = stream;
            // Encoded at 12 fps / 16 sec, retaining the 192 original frames.
            // No duplicate frames, audio, second decoder, or runtime resampling.
            _video.Play();
        }
        catch(System.Exception ex) { GD.PushWarning($"Battle video {Profile} unavailable: {ex.Message}"); }
    }

    private void StopVideo()
    {
        using var frameTrace = BattleFrameTrace.Measure("bg.stopVideo");
        _videoReady = false;
        if (_video != null)
        {
            _video.Stop();
            _video.Stream = null;
        }
        QueueRedraw();
    }

    internal void SetMotionEnabled(bool enabled, bool persist = true)
    {
        if (persist) _sessionMotion = enabled;
        if (MotionEnabled == enabled) return;
        MotionEnabled = enabled;
        if (enabled) StartVideo(); else StopVideo();
    }

    private void LoadProfile()
    {
        using var frameTrace = BattleFrameTrace.Measure("bg.loadProfile");
        _matchedStill = SunCourt.BattleMotionStill(Profile);
        if (MotionEnabled) StartVideo(); else StopVideo();
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        using var frameTrace = BattleFrameTrace.Measure("bg.process");
        UpdateImpact((float)delta);
        if (!MotionEnabled || _video == null)
        {
            if (BattleFrameTrace.IsEnabled) BattleFrameTrace.VideoSample(Profile, false, false, 0);
            return;
        }
        bool ready = _video.IsPlaying() && (_videoReady || _video.StreamPosition > .04)
            && _video.GetVideoTexture() is Texture2D frame && frame.GetWidth() > 0 && frame.GetHeight() > 0;
        if (ready != _videoReady)
        {
            _videoReady = ready;
            QueueRedraw();
        }
        if (BattleFrameTrace.IsEnabled) BattleFrameTrace.VideoSample(Profile, true, ready, _video.StreamPosition);
    }

    public int Profile { get; private set; }

    public override void _Ready()
    {
        MouseFilter = MouseFilterEnum.Ignore;
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        TextureFilter = TextureFilterEnum.LinearWithMipmaps;
        Resized += QueueRedraw;
        var available = new List<int>();
        for (int i = 0; i < SunCourt.BattlePaintingCount; i++)
            if (SunCourt.HasBattlePainting(i)) available.Add(i);
        Profile = available[System.Security.Cryptography.RandomNumberGenerator.GetInt32(available.Count)];
        _ambient = new BattleAmbientFxLayer();
        _ambient.Configure(Profile, System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue));
        AddChild(_ambient);
        MotionEnabled = _sessionMotion && !System.Array.Exists(OS.GetCmdlineUserArgs(), a => a == "--static-battle-bg");
        LoadProfile();
        VisibilityChanged += () => { if (MotionEnabled && IsVisibleInTree()) StartVideo(); else StopVideo(); };
    }

    internal bool SelectForShot(int profile)
    {
        if (!SunCourt.HasBattlePainting(profile) || _ambient == null) return false;
        Profile = profile;
        _ambient.Configure(profile, 242024);
        LoadProfile();
        return true;
    }

    public override void _Draw()
    {
        var sz = Size;
        if (sz.X <= 0 || sz.Y <= 0) return;
        float sx = sz.X / 1280f, sy = sz.Y / 720f;
        var arena = new Vector2(BattlefieldCanvas.ArenaCenter.X * sx, BattlefieldCanvas.ArenaCenter.Y * sy);
        var videoFrame = VideoFrame;
        var texture = videoFrame ?? _matchedStill ?? SunCourt.BattlePainting(Profile);
        // New supplied animations and their exact first-frame static counterparts
        // use the same geometry. Keep the old profile-0 framing exactly; the other
        // three new media have genuinely centered rings, unlike the legacy stills.
        if (Profile == 0)
        {
            var artSize = new Vector2(1392f * sx, 766f * sy);
            DrawTextureRect(texture, ImpactRect(new Rect2(arena - artSize * .5f, artSize),sz), false);
        }
        else
        {
            var imageSize = texture.GetSize();
            var focus = (videoFrame != null || _matchedStill != null) ? Vector2.One * .5f : Profile switch
            {
                1 => new Vector2(.419f, .485f), 2 => new Vector2(.424f, .489f),
                3 => new Vector2(.420f, .480f), _ => Vector2.One * .5f
            };
            var center = imageSize * focus;
            float cover = Mathf.Max(Mathf.Max(arena.X / center.X, (sz.X - arena.X) / (imageSize.X - center.X)),
                                    Mathf.Max(arena.Y / center.Y, (sz.Y - arena.Y) / (imageSize.Y - center.Y)));
            DrawTextureRect(texture, ImpactRect(new Rect2(arena - center * cover, imageSize * cover),sz), false);
        }
        var shade = Profile switch { 1 => new Color("10243AB0"), 2 => new Color("12251BB0"),
                                      3 => new Color("1B1433B0"), _ => new Color("210D09B0") };
        var clear = Profile == 0 ? SunCourt.Clear : new Color(shade, 0f);
        SunCourt.Fade(this, new Rect2(0, 0, sz.X, 166 * sy), shade, clear);
        SunCourt.Fade(this, new Rect2(0, sz.Y - 215 * sy, sz.X, 215 * sy), clear, shade);
        SunCourt.Fade(this, new Rect2(sz.X - 308 * sx, 0, 308 * sx, sz.Y), clear, shade, true);
        // The screen edges echo the same single decay envelope, behind UI.
        if(ImpactActive)
        {
            float t=_impactElapsed/_impactDuration,fade=(1f-t)*(1f-t);
            var edge=new Color(.94f,.81f,.56f,.28f*fade);
            var transparent=new Color(edge,0f);
            float width=(12f+_impactAmplitude)*sx;
            float height=(7f+_impactAmplitude*.6f)*sy;
            SunCourt.Fade(this,new Rect2(0,0,width,sz.Y),edge,transparent,true);
            SunCourt.Fade(this,new Rect2(sz.X-width,0,width,sz.Y),transparent,edge,true);
            SunCourt.Fade(this,new Rect2(0,0,sz.X,height),edge,transparent);
            SunCourt.Fade(this,new Rect2(0,sz.Y-height,sz.X,height),transparent,edge);
        }
    }
}
