using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Spine;
using ShadowverseFan.Ui.Live2D;
using ShadowverseFan.Ui.Spine;

namespace ShadowverseFan.Ui.Battle;

/// <summary>
/// 战斗顶层全屏主战者进化演出层（无裁切、非阻塞，与随从进化动画完全并发同步播放）：
///   · 一代按情绪表和角色类型播放，二代按敌我侧选择 a/b，普通和超进化共用计数。
///     切回战场时将同一副骨架交回头像框，剩余动作在框内播完再转待机。
///   · 非 Spine 主战者（如罗赛尔 Live2D 或静态立绘）：附带轻度脱框放大与进化辉光，
///     并触发拱框内微动反应，安全兼容零报错。
///   · 敌方按原版在拱框内演出。
/// </summary>
public partial class LeaderEvolveOverlay : Control
{
    // 按 docs/274 §3.3 官方 30fps 进化时间表：
    //   startDelayFrame = 1/30s，回场 evolveEndTime 默认 0.5s（10000 系列 / class_1105 例外为 0.2s）
    private const float StartDelaySeconds = 1f / 30f;
    private const float PopInDuration = 0.22f;
    private const float DefaultRetractDuration = 0.50f;
    private const float VideoFadeInDuration = 0.20f;
    private const float VideoFadeOutDuration = 0.20f;
    private const float TailFadeOutDuration = 0.20f;
    private const float StaticCutInDuration = 0.96f;

    private float TailFadeAlpha => _totalDuration > 0f
        ? Math.Clamp((_totalDuration - _elapsed) / TailFadeOutDuration, 0f, 1f)
        : 1f;

    public event Action<string> OnVoiceEvent;

    // The director can switch seats between turns. Count by player, even
    // when the same skin is on both sides of the board.
    private readonly int[] _manualEvoCounts = new int[2];

    private bool _active;
    private bool _isSuper;
    private bool _isEnemy;
    private bool _isGen1CutIn;
    private Gen1BattlePrefabParam _gen1Prefab;
    private bool _gen1HighRank;
    private bool _gen1NoShift;
    private bool _commitGen1EvolutionOnEnd;
    private Gen2NativePrefabCatalog.Prefab _nativeGen2;
    private Gen2NativePrefabCatalog.Rig _nativeFront,_nativeBack;
    private float _elapsed;
    private float _totalDuration;
    private float _startDelay = StartDelaySeconds;
    private float _retractDuration = DefaultRetractDuration;
    private SpineParamCatalog.LeaderSpineParam _leaderParam;
    private SpineParamCatalog.BgControllerParam _bgCtrl;
    private LeaderMedallionWidget _sourceMedallion;

    // Spine 演出实例（主角色 + 可选伴生背景特效）
    private SpineCutInRig _mainRig;
    private SpineCutInRig _bgRig;
    private LeaderWaterImpact _waterImpact;
    private LeaderTimelineEffectPlayer _extraEffects;

    // 外置热加载进化视频（leaders/videos/<id>_evolve.ogv）
    private VideoStreamPlayer _videoPlayer;
    private bool _videoMode;
    private bool _videoFinished;

    // 非 Spine 且无进化视频时的兼容演出贴图
    private Texture2D _fallbackPortraitTex;

    // 供 Spine 绘制复用的 PMA 材质
    private static Shader _pmaNormalShader;
    private static Shader _pmaTintBlackShader;
    private static Shader _pmaMulShader;

    public bool IsPlaying => _active;
    internal bool HasManuallyEvolved(int playerId) => _manualEvoCounts[playerId] > 0;

    public override void _Ready()
    {
        SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = false;
        ZAsRelative = false;
        ZIndex = 95;
        Visible = false;
    }

    public override void _ExitTree()
    {
        StopAndCleanup();
        base._ExitTree();
    }

    /// <summary>
    /// 与随从进化动画同一帧并发触发主战者进化演出，并返回本次演出的精确总时长（秒）；
    /// 若该玩家未选主战角色（纯职业纹章），返回 0。
    /// </summary>
    public float Play(string leaderCharacterId, bool isSuper, int playerId, bool isEnemy,
        LeaderMedallionWidget sourceMedallion, bool commitEvolution = true)
    {
        StopAndCleanup();

        var def = LeaderPortraitRegistry.Find(leaderCharacterId);
        if (def == null) return 0f;

        _isSuper = isSuper;
        _isEnemy = isEnemy;
        _sourceMedallion = sourceMedallion;
        _elapsed = 0f;

        // 1) Spine 4.2 主战者：按原版 EvolveVfx / HighRankEvolveVfx / OpponentEvolveVfx 三条管线复刻
        if (def.HasSpineModel)
        {
            // 按原版 EvolveVfx.cs:1584：ManualEvoCount % 3 + 1 顺次轮播 10_extra_a1..a3 / 10_extra_b1..b3
            int cumulative = _manualEvoCounts[playerId] + 1;
            if (commitEvolution) _manualEvoCounts[playerId] = cumulative;
            int evoIndex = (cumulative - 1) % 3 + 1;
            string skelStem=Path.GetFileNameWithoutExtension(def.SpineSkelPath)??"";
            string skelDir=Path.GetDirectoryName(def.SpineSkelPath)??"";
            _leaderParam=def.IsGen1Spine?null:SpineParamCatalog.Find(skelStem,skelDir);
            _nativeGen2=def.IsGen1Spine?null:Gen2NativePrefabCatalog.Find(skelStem);
            _nativeFront=Gen2NativePrefabCatalog.Bind(_nativeGen2?.Front,def.SpineSkelPath);
            _nativeBack=Gen2NativePrefabCatalog.Bind(_nativeGen2?.Back,def.SpineBgSkelPath);
            // Native LeaderSkinType enum: Normal=0, HighRank=1,
            // UseSpecialFrame=2, Simple=3 (exact enum, no asset heuristic).
            if(_leaderParam?.SkinType==3)evoIndex=1;
            var gen1Request=def.IsGen1Spine?Gen1LeaderMotionPolicy.ResolveEvolution(def.Gen1BattlePrefab,cumulative,isEnemy,def.IsEvolveSkin,cumulative>1):null;
            if(def.IsGen1Spine)
            {
                evoIndex=Gen1LeaderMotionPolicy.ResolveEvolutionIndex(cumulative,def.IsEvolveSkin);
                if(gen1Request==null){GD.Print($"[leader-evolve] route=missing-authored-gen1 id={leaderCharacterId} index={evoIndex}");return 0f;}
            }

            // 按原版 BattleLeaderView.cs:328-344 & OpponentEvolveVfx.cs：
            // 敌方进化不脱框（MaskSprite 保持开启），直接在敌方拱框内原位播放 10_extra_b1..b3，
            // 彻底杜绝 10_extra_b 内置背景贴片脱离拱框浮在棋盘上露出矩形硬边！
            var asset=SpineAssetCache.GetOrLoad(def.SpineSkelPath,def.SpineAtlasPath);
            var data=asset?.SkeletonData;
            // Native enemy remains in-frame. A b-only ally has no verified
            // a override in imported metadata; keep its available b motion
            // in-frame as explicitly degraded compatibility, never a cut-in.
            bool bOnly=!def.IsGen1Spine&&data!=null&&
                data.FindAnimation("10_extra_a1")==null&&data.FindAnimation("10_extra_a2")==null&&
                data.FindAnimation("10_extra_a3")==null&&data.FindAnimation("10_extra_b1")!=null;
            if (isEnemy || bOnly || gen1Request?.IsIdle == true)
            {
                float duration=def.IsGen1Spine?(_sourceMedallion?.PlayGen1Request(gen1Request,commitEvolution&&def.IsEvolveSkin)??0f):(_sourceMedallion?.PlayInPlaceEvolveMotion(evoIndex)??0f);
                GD.Print($"[leader-evolve] route={(isEnemy?"opponent-in-place":bOnly?"degraded-b-only-in-place":"gen1-idle-emotion")} id={leaderCharacterId} index={evoIndex} duration={duration:F3}");
                return duration;
            }

            _isGen1CutIn = def.IsGen1Spine;
            _gen1Prefab = def.Gen1BattlePrefab;
            _gen1HighRank = def.IsGen1Spine && def.IsHighRank;
            _gen1NoShift = def.IsGen1Spine && !_gen1HighRank && def.IsNoEvolveShift;
            _bgCtrl = _leaderParam?.BgController;

            // Keep every batch of the background rig below the foreground.
            bool measureBounds = def.IsGen1Spine && (_gen1Prefab?.FrontMecanim == null || _sourceMedallion?.BattleSpine == null);
            var mainRig = SpineCutInRig.TryCreate(def.SpineSkelPath, def.SpineAtlasPath, isEnemy: false,
                evoIndex, zIndex: 2, OnVoiceEvent, def.IsGen1Spine, _leaderParam, def.Gen1InitialSkinName,
                gen1Request, _nativeFront, measureBounds);
            if (mainRig != null)
            {
                _mainRig = mainRig;
                AddChild(_mainRig.RootNode);

                if (!string.IsNullOrWhiteSpace(def.SpineBgSkelPath) && !string.IsNullOrWhiteSpace(def.SpineBgAtlasPath)
                    && (_nativeFront==null || _nativeBack!=null))
                {
                    var bgRig = SpineCutInRig.TryCreateCompanion(
                        def.SpineBgSkelPath, def.SpineBgAtlasPath,
                        mainRig.ChosenAnimName, skelStem, zIndex: 1,isGen1:def.IsGen1Spine,param:_leaderParam,gen1Face:gen1Request?.FaceName,native:_nativeBack);
                    if (bgRig != null)
                    {
                        _bgRig = bgRig;
                        AddChild(_bgRig.RootNode);
                    }
                }

                float duration = MathF.Max(mainRig.AnimDuration, _bgRig?.AnimDuration ?? 0f);
                if (duration <= 0f)
                {
                    // Some story-only prefabs contain a named clip with no keys.
                    GD.Print($"[leader-evolve] route=empty-clip id={leaderCharacterId} anim={mainRig.ChosenAnimName}");
                    StopAndCleanup();
                    return 0f;
                }
                if (def.IsGen1Spine)
                {
                    int delayFrames = Math.Max(0, def.EvolutionDelayFrame);
                    int fps = Engine.MaxFps is > 0 and <= 30 ? 30 : 60;
                    _startDelay = _gen1HighRank ? .04f : (float)delayFrames / fps;
                    _retractDuration = MathF.Min(duration, _gen1NoShift ? 0f : _gen1HighRank ? .24f : .30f);
                    GD.Print($"[leader-frame] {skelStem} high={_gen1HighRank} noShift={_gen1NoShift} outDelay={_startDelay:F3}");
                }
                else
                {
                    (_startDelay, _retractDuration) = SpineParamCatalog.EvolutionTiming(
                        skelStem, _leaderParam, mainRig.ChosenAnimName, duration);
                    if (_bgRig != null) mainRig.FindPortraitPose(_bgRig.AnimDuration);
                    // External hot-loaded leader particle/timeline effects (matched purely by external pack metadata, zero hardcoded class IDs).
                    if (_nativeGen2 != null)
                    {
                        _waterImpact = LeaderWaterImpact.TryCreate(this, _nativeGen2.ClassId, _nativeFront?.Sha256);
                        _extraEffects = LeaderTimelineEffectPlayer.TryCreate(this, _nativeGen2.ClassId, _nativeFront?.Sha256, mode: "evolve");
                    }
                }
                // A layered rig swaps the full-screen artwork for its portrait
                // before the Spine track ends. IntoFrameAsync restores the
                // mask and disables the backdrop at that point. The same
                // foreground track finishes in the medallion.
                _totalDuration = _startDelay + MathF.Min(duration, mainRig.PortraitCue);
                GD.Print($"[leader-evolve] route=cut-in id={leaderCharacterId} index={evoIndex} anim={mainRig.ChosenAnimName} back={_bgRig?.ChosenAnimName??"-"} delay={_startDelay:F3} front={mainRig.AnimDuration:F3} background={_bgRig?.AnimDuration ?? 0f:F3} return={_retractDuration:F3} total={_totalDuration:F3}");

                _commitGen1EvolutionOnEnd=commitEvolution&&def.IsGen1Spine&&def.IsEvolveSkin;
                _active = true;
                Visible = true;
                UpdateFrameVisual();
                return _totalDuration;
            }
            GD.Print($"[leader-evolve] route=missing-exact-role id={leaderCharacterId} index={evoIndex}");
            return 0f;
        }

        // 2) 外置热加载进化视频（<exe>/leaders/videos/<id>_evolve.ogv，优先于静态辉光回退）
        if (def.HasEvolveVideo && DisplayServer.GetName() != "headless")
        {
            try
            {
                var stream = new VideoStreamTheora { File = def.EvolveVideoPath };
                _videoPlayer = new VideoStreamPlayer
                {
                    Stream = stream,
                    Expand = true,
                    Loop = false,
                    VolumeDb = -80f,
                    MouseFilter = MouseFilterEnum.Ignore,
                    SelfModulate = new Color(1, 1, 1, 0),
                    Position = Vector2.Zero,
                    Size = Vector2.One,
                };
                _videoFinished = false;
                _videoPlayer.Finished += () => _videoFinished = true;
                AddChild(_videoPlayer);
                _videoPlayer.Play();

                double streamLen = _videoPlayer.GetStreamLength();
                float dur = (double.IsFinite(streamLen) && streamLen > 0.5)
                    ? (float)streamLen
                    : 5.0f;
                _totalDuration = Math.Clamp(dur, 2.8f, 6.0f);

                _videoMode = true;
                _sourceMedallion?.TriggerEvolveReaction();
                _sourceMedallion?.SetPortraitHiddenForCutIn(true);
                _active = true;
                Visible = true;
                QueueRedraw();
                return _totalDuration;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[EvolveVideo] 加载进化视频失败 ({def.EvolveVideoPath}): {ex.Message}");
                StopAndCleanup();
                _isSuper = isSuper;
                _isEnemy = isEnemy;
                _sourceMedallion = sourceMedallion;
                _elapsed = 0f;
            }
        }

        // 3) 非 Spine 且无进化视频（Live2D / 静态立绘）：轻度脱框放大 + 进化辉光兼容演出
        _sourceMedallion?.TriggerEvolveReaction();
        var staticTex = LeaderPortraitRegistry.GetStaticPortrait(def.Id);
        if (staticTex == null) return 0f;

        _fallbackPortraitTex = staticTex;
        _retractDuration = 0.26f;
        _totalDuration = StaticCutInDuration;
        _active = true;
        Visible = true;
        QueueRedraw();
        return _totalDuration;
    }

    public void StopAndCleanup() => Finish(false);

    private void Finish(bool completed)
    {
        if (_sourceMedallion != null && IsInstanceValid(_sourceMedallion))
        {
            if(_commitGen1EvolutionOnEnd)_sourceMedallion.MarkGen1SkinEvolved();
            _sourceMedallion.SetPortraitHiddenForCutIn(false, animateReturn: completed && _mainRig == null);
            if (completed) _mainRig?.ReturnToPortrait(_sourceMedallion.BattleSpine, _bgRig);
        }
        _commitGen1EvolutionOnEnd=false;
        _sourceMedallion = null;
        _waterImpact?.Stop();
        _waterImpact = null;
        _extraEffects?.Stop();
        _extraEffects = null;

        if (_mainRig != null)
        {
            _mainRig.Dispose();
            _mainRig = null;
        }
        if (_bgRig != null)
        {
            _bgRig.Dispose();
            _bgRig = null;
        }
        if (_videoPlayer != null && IsInstanceValid(_videoPlayer))
        {
            try { _videoPlayer.Stop(); } catch { }
            _videoPlayer.QueueFree();
        }
        _videoPlayer = null;
        _videoMode = false;
        _videoFinished = false;

        _fallbackPortraitTex = null;
        _leaderParam = null;
        _bgCtrl = null;
        _isGen1CutIn = false;
        _gen1Prefab = null;
        _gen1HighRank = false;
        _gen1NoShift = false;
        _nativeGen2=null;_nativeFront=null;_nativeBack=null;
        _startDelay = StartDelaySeconds;
        _active = false;
        _elapsed = 0f;
        _totalDuration = 0f;
        Visible = false;
        QueueRedraw();
    }

    public override void _Process(double delta)
    {
        if (!_active) return;

        float dt = Math.Clamp((float)delta, 0f, 0.06f);
        _elapsed += dt;

        if (_mainRig != null)
        {
            float seconds = MathF.Max(0f, _elapsed - _startDelay);
            // A value rounded just below a slot key would flash the previous
            // cinematic drawing in the portrait for one frame.
            if (_elapsed + .00001f >= _totalDuration && float.IsFinite(_mainRig.PortraitCue))
                seconds = MathF.Max(seconds, _mainRig.PortraitCue);
            _mainRig.AdvanceTo(seconds);
            _bgRig?.AdvanceTo(seconds);
        }

        // 若视频提前播完，加速进入平滑淡出收尾
        if (_videoMode && _videoFinished && _elapsed < _totalDuration - VideoFadeOutDuration)
            _totalDuration = _elapsed + VideoFadeOutDuration;

        if (_elapsed + .00001f >= _totalDuration)
        {
            Finish(true);
            return;
        }

        UpdateFrameVisual();
    }

    private void UpdateFrameVisual()
    {
        Vector2 vpSize = Size.X > 10f && Size.Y > 10f ? Size : GetViewportRect().Size;
        if (vpSize.X <= 10f || vpSize.Y <= 10f) vpSize = new Vector2(1280f, 720f);

        Vector2 startPos = GetMedallionAnchor(vpSize);
        // 我方全屏正中 (50%, 52%)；敌方轻量化偏上中 (50%, 46%) 保持正立清晰且不压满全场
        Vector2 focusPos = new(vpSize.X * 0.50f, _isEnemy ? vpSize.Y * 0.46f : vpSize.Y * 0.52f);

        ComputeMotionEnvelope(out float expandT, out float alpha);

        Vector2 curCenter = startPos.Lerp(focusPos, expandT);

        if (_mainRig != null)
        {
            // 按 docs/274 §3.3 + docs/275 EvolveVfxVariableSettings._startDelayFrame 推进骨骼动画
            bool started = _elapsed + .00001f >= _startDelay;
            _mainRig.RootNode.Visible=started;
            if(_bgRig!=null)_bgRig.RootNode.Visible=started;
            if(!started)return;
            _sourceMedallion?.SetPortraitHiddenForCutIn(true);

            if (_isGen1CutIn)
            {
                if (_gen1Prefab?.FrontMecanim != null && _sourceMedallion?.BattleSpine is { } portrait)
                {
                    // OutFrame opens the mask even if the entire movement was
                    // authored in the skeleton. In that case the root stays put.
                    var (scale, origin) = portrait.PortraitProjection(_sourceMedallion.PortraitRectInParent);
                    float sx = scale, sy = scale;
                    if (!_gen1NoShift)
                    {
                        var front = _gen1Prefab.FrontMecanim;
                        var anim = _gen1Prefab.AnimationTransform;
                        float px = MathF.Max(1f, _sourceMedallion.Size.Y / 3.749f);
                        float rootX = (_gen1HighRank ? 5.8f : 6.4f * 1.3f * MathF.Abs(anim?.Scale.X ?? 1f)) * 1.003125f;
                        float rootY = (_gen1HighRank ? 6.5f : 6.4f * 1.3f * 1.1207f * MathF.Abs(anim?.Scale.Y ?? 1f)) * 1.003125f;
                        var pos = _gen1HighRank ? new Vector3(0,-.02f,-.17f) : new Vector3(3,2,-6) + (anim?.Position ?? Vector3.Zero);
                        var target = startPos + new Vector2(pos.X + front.Position.X * rootX,
                            .1867f - pos.Y - front.Position.Y * rootY) * px;
                        // Project ordinary leaders' forward travel onto the flat board.
                        if (!_gen1HighRank) target.Y += pos.Z * px * Mathf.Sin(Mathf.DegToRad(29f));
                        origin = origin.Lerp(target, expandT);
                        sx = Mathf.Lerp(scale, px * .01f * MathF.Abs(front.Scale.X) * rootX, expandT);
                        sy = Mathf.Lerp(scale, px * .01f * MathF.Abs(front.Scale.Y) * rootY, expandT);
                    }
                    float tailFade = TailFadeAlpha;
                    _mainRig.RenderCurrentPose(sx, origin.X, origin.Y, tailFade, sy);
                    _bgRig?.RenderCurrentPose(sx, origin.X, origin.Y, tailFade, sy);
                }
                else
                {
                    float baseH = MathF.Max(_mainRig.IdleBoundsH, 120f);
                    float baseW = MathF.Max(_mainRig.IdleBoundsW, 120f);
                    float fullScale = MathF.Min((vpSize.Y * .72f)/baseH,(vpSize.X*.65f)/baseW);
                    float curScale = fullScale*Mathf.Lerp(.45f,1f,expandT);
                    float cx = _mainRig.IdleBoundsX+_mainRig.IdleBoundsW*.5f;
                    float cy = _mainRig.IdleBoundsY+_mainRig.IdleBoundsH*.5f;
                    float offX=curCenter.X-cx*curScale,offY=curCenter.Y+cy*curScale;
                    float rigAlpha = alpha * TailFadeAlpha;
                    _mainRig.RenderCurrentPose(curScale,offX,offY,rigAlpha);
                    _bgRig?.RenderCurrentPose(curScale,offX,offY,rigAlpha);
                }
            }
            else
            {
                DrawGen2Pose(vpSize, expandT);
            }
        }

        QueueRedraw();
    }

    private Vector2 GetMedallionAnchor(Vector2 vpSize)
    {
        if (_sourceMedallion != null && IsInstanceValid(_sourceMedallion))
            return _sourceMedallion.PortraitCenterInParent;
        return new Vector2(vpSize.X * 0.5f, _isEnemy ? 84f : vpSize.Y - 84f);
    }

    private void DrawGen2Pose(Vector2 viewport, float outside)
    {
        // The supplied AspectSetting defaults both Spine scales to 1. The
        // field/card camera push is separate from the leader's cut-in layer.
        // Use one vertical reference for both rigs, even on ultrawide boards.
        var rect = _sourceMedallion?.PortraitRectInParent ?? new Rect2();
        float stage = viewport.Y / 1080f;
        var origin = new Vector2(viewport.X * .5f, viewport.Y + rect.Size.Y * .5f);
        float pixels = stage / (.15f * .01f);
        var portrait = _sourceMedallion?.BattleSpine?.BattleProjection(rect);
        var front = Projection(_nativeFront);
        if (front is { } p && portrait is { } home && outside < 1f && !float.IsFinite(_mainRig.PortraitCue))
        {
            front = new(home.X.Lerp(p.X, outside), home.Y.Lerp(p.Y, outside), home.Origin.Lerp(p.Origin, outside));
        }
        float tailFade = TailFadeAlpha;
        _mainRig.RenderCurrentPose(stage, origin.X, origin.Y, tailFade, projection: front);
        _waterImpact?.Draw(_elapsed, origin, pixels);
        _extraEffects?.Draw(_elapsed, origin, pixels);
        if (_bgRig == null) return;

        float ratio = _leaderParam?.MainScale > 0f ? _leaderParam.BgScale / _leaderParam.MainScale : 1f;
        float wipe = _bgCtrl?.MaskScaleAt(_elapsed - _startDelay) ?? 0f;
        Vector4 mask = wipe > 0f ? new Vector4(_bgCtrl.MaskOffset.X, 1f - _bgCtrl.MaskOffset.Y,
            wipe * viewport.X / viewport.Y, wipe) : Vector4.Zero;
        Color edge = _bgCtrl?.UseEmissionColor == true ? _bgCtrl.EmissionColor * _bgCtrl.EmissionPower : Colors.Black;
        _bgRig.RenderCurrentPose(stage * ratio, origin.X, origin.Y, tailFade, projection: Projection(_nativeBack),
            mask: mask, edge: new Vector3(edge.R, edge.G, edge.B));

        Gen2NativePrefabCatalog.Projection? Projection(Gen2NativePrefabCatalog.Rig rig)
        {
            if (rig == null) return null;
            var matrix = rig.CutInTransform;
            var x = matrix.Basis.X;
            var y = matrix.Basis.Y;
            float units = rig.AssetScale * pixels;
            return new(new Vector2(x.X, -x.Y) * units, new Vector2(y.X, -y.Y) * units,
                origin + new Vector2(matrix.Origin.X, -matrix.Origin.Y) * pixels);
        }
    }

    /// <summary>
    /// 计算三段式运镜包络：
    ///   expandT ∈ [0, 1]：0=在拱框位置/大小，1=全屏放大演出位置/大小；
    ///   alpha   ∈ [0, 1]：进场淡入、演出期满不透明、收回末端平滑淡出。
    /// </summary>
    private void ComputeMotionEnvelope(out float expandT, out float alpha)
    {
        if (_isGen1CutIn)
        {
            float t = MathF.Max(0f, _elapsed - _startDelay);
            float remaining = _totalDuration - _elapsed;
            float into = _retractDuration - remaining;
            // SpineObject.OutFrame / WaitReturnFrame. Only the backdrop
            // dims here. The actor stays opaque across both mask changes.
            float duration = _gen1HighRank ? .24f : .30f;
            if (into >= duration) expandT = 0f;
            else if (into > 0f) expandT = 1f - MathF.Pow(2f, 10f * (into / duration - 1f));
            else expandT = t >= .30f ? 1f : 1f - MathF.Pow(2f, -10f * t / .30f);
            alpha = Math.Clamp(remaining / .15f, 0f, 1f);
            return;
        }
        if (_mainRig != null)
        {
            // Gen2 OutFrame applies its transform immediately. IntoFrameAsync
            // uses InExpo, restoring the mask and the default root at the end.
            float remaining = MathF.Max(0, _totalDuration - _elapsed);
            expandT = remaining >= _retractDuration ? 1f : 1f - MathF.Pow(2f, -10f * remaining / _retractDuration);
            alpha = 1f;
            return;
        }
        float motionElapsed = _elapsed;
        if (motionElapsed < PopInDuration)
        {
            float u = Math.Clamp(motionElapsed / PopInDuration, 0f, 1f);
            // EaseOutCubic
            expandT = 1f - MathF.Pow(1f - u, 3f);
            alpha = Math.Clamp(u * 3.5f, 0f, 1f);
            return;
        }

        float retractStart = MathF.Max(PopInDuration, _totalDuration - _retractDuration);
        if (_elapsed > retractStart)
        {
            float u = Math.Clamp((_elapsed - retractStart) / MathF.Max(_retractDuration, 0.01f), 0f, 1f);
            // EaseInOutCubic 收回至拱框
            float ease = u < 0.5f ? 4f * u * u * u : 1f - MathF.Pow(-2f * u + 2f, 3f) * 0.5f;
            expandT = 1f - ease;
            alpha = 1f - MathF.Pow(u, 1.6f);
            return;
        }

        expandT = 1f;
        alpha = 1f;
    }

    public override void _Draw()
    {
        if (!_active || (_mainRig != null && !_mainRig.RootNode.Visible)) return;

        Vector2 vpSize = Size.X > 10f && Size.Y > 10f ? Size : GetViewportRect().Size;
        ComputeMotionEnvelope(out float expandT, out float alpha);

        if (_mainRig != null)
        {
            // Original EvolveVfx field mask. Do not paint extra discs or
            // opaque letterbox bands over the authored layers.
            float t = Math.Clamp((_elapsed - _startDelay) / .15f, 0f, 1f);
            float exit = Math.Clamp((_totalDuration - _elapsed) / (_isGen1CutIn ? .30f : .70f), 0f, 1f);
            float opacity = (_isGen1CutIn ? .48f : .70f) * t * t * t * (1 - MathF.Pow(1 - exit, 3f));
            DrawRect(new Rect2(Vector2.Zero, vpSize), new Color(0f, 0f, 0f, opacity));
            return;
        }

        Color glowCol = (_bgCtrl != null && _bgCtrl.UseEmissionColor)
            ? _bgCtrl.EmissionColor
            : (_isSuper ? new Color("A855F7") : new Color("F59E0B"));
        Vector2 focusPos = new(vpSize.X * 0.50f, _isEnemy ? vpSize.Y * 0.46f : vpSize.Y * 0.52f);

        float tailFade = TailFadeAlpha;
        // 1) 复刻原版三条管线的战场压暗与柔和暗角（敌方轻量化不压暗全屏）
        if (!_isEnemy)
        {
            float dimIn = Math.Clamp(_elapsed / 0.15f, 0f, 1f);
            float maxDim = _bgRig != null ? 0.68f : 0.48f;
            float dimAlpha = maxDim * dimIn * alpha * tailFade;
            if (dimAlpha > 0.005f)
                DrawRect(new Rect2(Vector2.Zero, vpSize), new Color(0.02f, 0.02f, 0.05f, dimAlpha));

            // 柔和暗角（0.5s 淡入）
            float vigIn = Math.Clamp(_elapsed / 0.50f, 0f, 1f) * alpha * tailFade;
            if (vigIn > 0.005f)
            {
                float band = vpSize.Y * 0.14f;
                DrawRect(new Rect2(0, 0, vpSize.X, band), new Color(0f, 0f, 0f, 0.32f * vigIn));
                DrawRect(new Rect2(0, vpSize.Y - band, vpSize.X, band), new Color(0f, 0f, 0f, 0.38f * vigIn));
            }

        }

        // 轻度进化高光衬底（保证与随从进化动画同屏清晰可读）
        float bgAlpha = (_isEnemy ? 0.18f : 0.24f) * expandT * alpha * tailFade;
        if (bgAlpha > 0.005f)
        {
            DrawCircle(focusPos, vpSize.Y * 0.46f, new Color(glowCol.R, glowCol.G, glowCol.B, bgAlpha * 0.55f));
            DrawCircle(focusPos, vpSize.Y * 0.26f, new Color(1f, 0.96f, 0.82f, bgAlpha * 0.38f));
        }

        // 外置进化视频模式：全屏 Cover 绘制 + 柔和进出淡入淡出（始终位于进化随从 Z=110 之下）
        if (_videoMode && _videoPlayer != null && IsInstanceValid(_videoPlayer))
        {
            float vAlpha = 1f;
            if (_elapsed < VideoFadeInDuration)
                vAlpha = Math.Clamp(_elapsed / VideoFadeInDuration, 0f, 1f);
            else if (_elapsed > _totalDuration - VideoFadeOutDuration)
                vAlpha = Math.Clamp((_totalDuration - _elapsed) / VideoFadeOutDuration, 0f, 1f);

            var vTex = _videoPlayer.GetVideoTexture();
            if (vTex != null)
            {
                Vector2 src = vTex.GetSize();
                if (src.X > 1f && src.Y > 1f)
                {
                    float scale = MathF.Max(vpSize.X / src.X, vpSize.Y / src.Y);
                    Vector2 drawSz = src * scale;
                    Vector2 drawPos = (vpSize - drawSz) * 0.5f;
                    DrawTextureRect(vTex, new Rect2(drawPos, drawSz), false, new Color(1f, 1f, 1f, vAlpha * 0.92f));
                }
            }
            return;
        }

        // 非 Spine 且无进化视频（Live2D / 静态立绘）的轻度脱框放大兼容演出
        if (_mainRig == null && _fallbackPortraitTex != null)
        {
            Vector2 startPos = GetMedallionAnchor(vpSize);
            Vector2 curCenter = startPos.Lerp(focusPos, expandT);
            Vector2 texSz = _fallbackPortraitTex.GetSize();
            if (texSz.Y > 1f)
            {
                float h = Mathf.Lerp(vpSize.Y * 0.24f, vpSize.Y * 0.68f, expandT);
                float w = h * (texSz.X / texSz.Y);
                var rect = new Rect2(curCenter - new Vector2(w * 0.5f, h * 0.5f), new Vector2(w, h));
                DrawTextureRect(_fallbackPortraitTex, rect, false, new Color(1f, 1f, 1f, alpha * 0.95f));
            }
        }
    }

    /// <summary>单套无裁切全屏 Spine 进化演出实例（封装 Atlas/Skeleton/AnimationState 与批次节点池）。</summary>
    private sealed class SpineCutInRig : IDisposable
    {
        private SkeletonData _data;
        private string _assetKey;
        private AnimationState.TrackEntryEventDelegate _voiceHandler;
        private Skeleton _skeleton;
        private AnimationState _state;
        private bool _useClipping = true;
        private readonly SkeletonClipping _clipper = new();
        private readonly List<CutInBatchNode> _batches = new();
        private float[] _worldVerts = new float[1024];
        private static readonly int[] QuadTriangles = { 0, 1, 2, 2, 3, 0 };

        public Node2D RootNode { get; private set; }
        public string ChosenAnimName { get; private set; } = "";
        public float AnimDuration { get; private set; } = 2.0f;
        private float _portraitKey = float.PositiveInfinity;
        public float PortraitCue => _portraitKey / _state.TimeScale;

        public void FindPortraitPose(float backgroundDuration)
        {
            // The bulk slot change in the last third of the backdrop is
            // authored at different frames on different rigs. Keep the exact
            // Spine timestamp so the camera and slot change share a frame.
            // A full reset can key every slot several times (class_100000).
            // Prefer the key that removes more cinematic layers on a tie.
            var counts = new Dictionary<float, (int Total, int Hidden)>();
            float from = backgroundDuration * (2f / 3f) * _state.TimeScale;
            (int Total, int Hidden) peak = default;
            foreach (var timeline in _state.GetCurrent(0).Animation.Timelines)
            {
                if (timeline is not AttachmentTimeline slots) continue;
                for (int i = 0; i < slots.Frames.Length; ++i)
                {
                    float time = slots.Frames[i];
                    if (time < from) continue;
                    counts.TryGetValue(time, out var count);
                    count.Total++;
                    if (slots.AttachmentNames[i] == null) count.Hidden++;
                    counts[time] = count;
                    if (count.CompareTo(peak) <= 0) continue;
                    peak = count;
                    _portraitKey = time;
                }
            }
        }

        public float IdleBoundsX { get; private set; }
        public float IdleBoundsY { get; private set; }
        public float IdleBoundsW { get; private set; } = 1000f;
        public float IdleBoundsH { get; private set; } = 1200f;

        public static SpineCutInRig TryCreate(string skelPath, string atlasPath, bool isEnemy, int evoIndex,
            int zIndex, Action<string> onVoiceEvent, bool isGen1, SpineParamCatalog.LeaderSpineParam param,
            string gen1Skin, Gen1LeaderMotionPolicy.MotionRequest gen1Request, Gen2NativePrefabCatalog.Rig native,
            bool measureBounds)
        {
            var rig = LoadBase(skelPath, atlasPath, zIndex, onVoiceEvent, isGen1, false, param, gen1Skin, native, measureBounds);
            if (rig == null) return null;

            string animName = isGen1?gen1Request?.MotionName:PickEvolveAnimation(rig._data, isEnemy, evoIndex, false);
            if(animName!=null && rig._data.FindAnimation(animName)==null)animName=null;
            if(isGen1&&gen1Request!=null)
            {
                bool face=SpineViewportWidget.ApplyExactGen1Face(rig._skeleton,gen1Request.FaceName);
                GD.Print($"[leader-motion] gen1 cut-in emotion={gen1Request.EmotionId} motion={animName??"-"} face={gen1Request.FaceName??"-"} faceApplied={face}");
            }
            if (string.IsNullOrEmpty(animName))
            {
                rig.Dispose();
                return null;
            }

            rig.StartAnimation(animName);
            return rig;
        }

        public static SpineCutInRig TryCreateCompanion(string skelPath, string atlasPath, string preferredAnimName, string leaderStem, int zIndex,bool isGen1=false, SpineParamCatalog.LeaderSpineParam param=null,string gen1Face=null, Gen2NativePrefabCatalog.Rig native=null)
        {
            var rig = LoadBase(skelPath, atlasPath, zIndex, null, isGen1, true, param, isGen1 ? "" : null,native);
            if (rig == null) return null;

            string animName = null;
            if (!string.IsNullOrEmpty(preferredAnimName) && rig._data.FindAnimation(preferredAnimName) != null)
                animName = preferredAnimName;
            else if(!string.IsNullOrEmpty(preferredAnimName)&&
                (leaderStem.Contains("10000",StringComparison.OrdinalIgnoreCase)||leaderStem=="class_1105"))
            {
                // Native LeaderSkinSpineObject.SetMotionBack strips 1_JP/
                // only for this exact ID family.
                string normalized=preferredAnimName.Replace("1_JP/","");
                if(rig._data.FindAnimation(normalized)!=null)animName=normalized;
            }

            var anim = !string.IsNullOrEmpty(animName) ? rig._data.FindAnimation(animName) : null;
            if (anim == null || anim.Duration <= 0.05f)
            {
                rig.Dispose();
                return null;
            }

            if(isGen1)SpineViewportWidget.ApplyExactGen1Face(rig._skeleton,gen1Face);
            rig.StartAnimation(animName);
            return rig;
        }

        private static SpineCutInRig LoadBase(string skelPath, string atlasPath, int zIndex,
            Action<string> onVoiceEvent, bool isGen1, bool isBack, SpineParamCatalog.LeaderSpineParam param,
            string gen1Skin, Gen2NativePrefabCatalog.Rig native, bool measureBounds = false)
        {
            var cached = SpineAssetCache.GetOrLoad(skelPath, atlasPath);
            if (cached == null) return null;

            var rig = new SpineCutInRig();
            try
            {
                rig._data = cached.SkeletonData;
                rig._assetKey = cached.Key;
                rig._skeleton = new Skeleton(rig._data);
                SpineViewportWidget.ApplyPreferredSkin(rig._skeleton, rig._data,
                    isGen1 ? gen1Skin : native?.Skin ?? (isBack ? param?.BgInitialSkinName : param?.InitialSkinName),
                    isGen1 || isBack ? null : Path.GetFileNameWithoutExtension(skelPath));
                rig._skeleton.ScaleX = (native?.FlipX ?? (isBack ? param?.BgInitialFlipX : param?.MainInitialFlipX)) == true ? -1f : 1f;
                rig._skeleton.ScaleY = (native?.FlipY ?? (isBack ? param?.BgInitialFlipY : param?.MainInitialFlipY)) == true ? -1f : 1f;
                rig._useClipping = native?.UseClipping ?? (isBack ? param?.BgUseClipping : param?.MainUseClipping) ?? true;
                rig._skeleton.SetToSetupPose();
                rig._state = new AnimationState(new AnimationStateData(rig._data) { DefaultMix = native?.DefaultMix ?? (isBack ? param?.BgDefaultMix : param?.DefaultMix) ?? 0.2f });
                rig._state.TimeScale = MathF.Max(0.01f, native?.TimeScale ?? (isBack ? param?.BgTimeScale : param?.TimeScale) ?? 1f);
                if (onVoiceEvent != null)
                {
                    rig._voiceHandler = (_, e) =>
                    {
                        if (e?.Data == null || string.IsNullOrEmpty(e.Data.Name)) return;
                        string raw = e.Data.Name;
                        int slash = raw.LastIndexOf('/');
                        string key = slash >= 0 && slash + 1 < raw.Length ? raw.Substring(slash + 1) : raw;
                        if (!string.IsNullOrEmpty(key)) onVoiceEvent(key);
                    };
                    rig._state.Event += rig._voiceHandler;
                }
                rig.RootNode = new Node2D { ZIndex = zIndex };

                // Only a legacy leader with missing prefab data needs
                // measured bounds. Authored rigs start on their actual clip.
                if (!measureBounds) return rig;
                var idle = rig._data.FindAnimation("00_idle")
                        ?? rig._data.FindAnimation("idle")
                        ?? rig._data.FindAnimation("1_JP/00_idle");
                if (idle != null)
                {
                    rig._state.SetAnimation(0, idle.Name, false);
                    rig._state.Update(0f);
                    rig._state.Apply(rig._skeleton);
                    rig._skeleton.Update(0f);
                    rig._skeleton.UpdateWorldTransform(Skeleton.Physics.Reset);
                }

                float[] tmp = Array.Empty<float>();
                rig._skeleton.GetBounds(out float bx, out float by, out float bw, out float bh, ref tmp);
                if (bw >= 20f && bh >= 20f && !float.IsNaN(bw) && !float.IsNaN(bh))
                {
                    rig.IdleBoundsX = bx;
                    rig.IdleBoundsY = by;
                    rig.IdleBoundsW = bw;
                    rig.IdleBoundsH = bh;
                }

                return rig;
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[SpineEvolve] 加载进化演出模型失败 ({skelPath}): {ex.Message}");
                rig.Dispose();
                return null;
            }
        }

        public void AdvanceTo(float seconds)
        {
            // Resolve equality on the actual end key even at non-integral frame rates.
            // Each rig stops at its own endpoint while its companion continues.
            var track = _state.GetCurrent(0);
            float target = seconds + .00001f >= AnimDuration
                ? track.AnimationEnd : seconds * _state.TimeScale;
            float dt = (target - track.TrackTime) / _state.TimeScale;
            if (dt > 0f)
            {
                _state.Update(dt);
                track.TrackTime = target;
                _state.Apply(_skeleton);
                _skeleton.Update(dt);
                _skeleton.UpdateWorldTransform(Skeleton.Physics.Update);
            }
        }

        private void StartAnimation(string animName)
        {
            ChosenAnimName = animName;
            var anim = _data.FindAnimation(animName);
            AnimDuration = (anim?.Duration ?? 0f) / MathF.Max(0.01f,_state.TimeScale);

            _skeleton.SetToSetupPose();
            _state.ClearTracks();
            _state.SetAnimation(0, animName, false);
            _state.Update(0f);
            _state.Apply(_skeleton);
            _skeleton.Update(0f);
            _skeleton.UpdateWorldTransform(Skeleton.Physics.Reset);
        }

        private static string PickEvolveAnimation(SkeletonData data,bool isEnemy,int evoIndex,bool isGen1)
        {
            if(data==null)return null;
            int index=Math.Clamp(evoIndex,1,3);
            if(isGen1)
            {
                char suffix=(char)('a'+index-1);
                // Original enemy role maps extra->extra_2 and suffix
                // extra_1_{abc}->extra_2_{abc}. Single-motion skins use
                // their same-role generic animation, never another emote.
                string indexed=isEnemy?$"extra_2_{suffix}":$"extra_1_{suffix}";
                var motion=data.FindAnimation(indexed);
                if(motion!=null&&motion.Duration>.05f)return motion.Name;
                var generic=data.FindAnimation(isEnemy?"extra_2":"extra");
                return generic!=null&&generic.Duration>.05f?generic.Name:null;
            }
            string motionName=isEnemy?$"10_extra_b{index}":$"10_extra_a{index}";
            var exact=data.FindAnimation(motionName);
            return exact!=null&&exact.Duration>.05f?exact.Name:null;
        }

        public void RenderCurrentPose(float scale, float offX, float offY, float globalAlpha, float scaleY = -1f,
            Gen2NativePrefabCatalog.Projection? projection = null, Vector4 mask = default, Vector3 edge = default)
        {
            if(scaleY<=0f)scaleY=scale;
            Vector2 Map(float x,float y) => projection?.Map(x, y) ?? new Vector2(offX+x*scale,offY-y*scaleY);
            if (_skeleton == null || _state == null || RootNode == null || !GodotObject.IsInstanceValid(RootNode))
                return;

            int usedBatches = 0;
            CutInBatchNode curBatch = null;
            Texture2D curTex = null;
            BlendMode curBlend = BlendMode.Normal;
            bool curPma = true;
            bool curHasDark = false;
            Color curDark = Colors.Black;

            _clipper.ClipEnd();
            var drawOrder = _skeleton.DrawOrder;
            int slotCount = drawOrder.Count;

            for (int i = 0; i < slotCount; i++)
            {
                var slot = drawOrder.Items[i];
                if (!slot.Bone.Active) { _clipper.ClipEnd(slot); continue; }
                var att = slot.Attachment;
                if (att == null) { _clipper.ClipEnd(slot); continue; }

                if (att is ClippingAttachment clip)
                {
                    if (_useClipping) _clipper.ClipStart(slot, clip);
                    continue;
                }

                float[] uvs;
                int[] triangles;
                int worldVertsLen;
                Texture2D tex;
                bool pma;
                float r, g, b, a;

                // Spine resolves sequence frames and UVs in ComputeWorldVertices, before the texture lookup.
                if (att is RegionAttachment region)
                {
                    EnsureVerts(8);
                    region.ComputeWorldVertices(slot, _worldVerts, 0, 2);
                    var ar = region.Region as AtlasRegion;
                    tex = ar?.page?.rendererObject as Texture2D;
                    if (tex == null) { _clipper.ClipEnd(slot); continue; }
                    pma = ar.page.pma;
                    worldVertsLen = 8;
                    uvs = region.UVs;
                    triangles = QuadTriangles;
                    r = region.R; g = region.G; b = region.B; a = region.A;
                }
                else if (att is MeshAttachment mesh)
                {
                    worldVertsLen = mesh.WorldVerticesLength;
                    EnsureVerts(worldVertsLen);
                    mesh.ComputeWorldVertices(slot, 0, worldVertsLen, _worldVerts, 0, 2);
                    var ar = mesh.Region as AtlasRegion;
                    tex = ar?.page?.rendererObject as Texture2D;
                    if (tex == null) { _clipper.ClipEnd(slot); continue; }
                    pma = ar.page.pma;
                    uvs = mesh.UVs;
                    triangles = mesh.Triangles;
                    r = mesh.R; g = mesh.G; b = mesh.B; a = mesh.A;
                }
                else
                {
                    _clipper.ClipEnd(slot);
                    continue;
                }

                float finalA = _skeleton.A * slot.A * a * globalAlpha;
                if (finalA <= 0.002f) { _clipper.ClipEnd(slot); continue; }

                float finalR = _skeleton.R * slot.R * r;
                float finalG = _skeleton.G * slot.G * g;
                float finalB = _skeleton.B * slot.B * b;

                var blend = slot.Data.BlendMode;
                Color vertColor;
                if (pma)
                {
                    float outA = blend is BlendMode.Additive or BlendMode.Screen ? 0f : finalA;
                    vertColor = new Color(finalR * finalA, finalG * finalA, finalB * finalA, outA);
                }
                else
                {
                    vertColor = new Color(finalR, finalG, finalB, finalA);
                }
                bool hasDark = pma && slot.HasSecondColor && (slot.R2 > 0.004f || slot.G2 > 0.004f || slot.B2 > 0.004f);
                Color darkCol = hasDark ? new Color(slot.R2, slot.G2, slot.B2, finalA) : Colors.Black;

                if (curBatch == null || !ReferenceEquals(curTex, tex) || curBlend != blend || curPma != pma
                    || curHasDark != hasDark || (hasDark && curDark != darkCol))
                {
                    curBatch = GetOrCreateBatch(usedBatches++, tex, blend, pma, hasDark, darkCol);
                    curTex = tex;
                    curBlend = blend;
                    curPma = pma;
                    curHasDark = hasDark;
                    curDark = darkCol;
                }

                if (_clipper.IsClipping)
                {
                    _clipper.ClipTriangles(_worldVerts, triangles, triangles.Length, uvs);
                    var cVerts = _clipper.ClippedVertices.Items;
                    int cVertCount = _clipper.ClippedVertices.Count / 2;
                    var cUvs = _clipper.ClippedUVs.Items;
                    var cTris = _clipper.ClippedTriangles.Items;
                    int cTriCount = _clipper.ClippedTriangles.Count;

                    if (cVertCount >= 3 && cTriCount >= 3)
                    {
                        int baseIdx = curBatch.Points.Count;
                        for (int v = 0; v < cVertCount; v++)
                        {
                            curBatch.Points.Add(Map(cVerts[v*2],cVerts[v*2+1]));
                            curBatch.Uvs.Add(new Vector2(cUvs[v * 2], cUvs[v * 2 + 1]));
                            curBatch.Colors.Add(vertColor);
                        }
                        for (int t = 0; t < cTriCount; t++)
                            curBatch.Indices.Add(baseIdx + cTris[t]);
                    }
                }
                else
                {
                    int vCount = worldVertsLen / 2;
                    int baseIdx = curBatch.Points.Count;
                    for (int v = 0; v < vCount; v++)
                    {
                        curBatch.Points.Add(Map(_worldVerts[v*2],_worldVerts[v*2+1]));
                        curBatch.Uvs.Add(new Vector2(uvs[v * 2], uvs[v * 2 + 1]));
                        curBatch.Colors.Add(vertColor);
                    }
                    for (int t = 0; t < triangles.Length; t++)
                        curBatch.Indices.Add(baseIdx + triangles[t]);
                }

                _clipper.ClipEnd(slot);
            }
            _clipper.ClipEnd();

            for (int i = 0; i < _batches.Count; i++)
            {
                var bNode = _batches[i];
                bool active = i < usedBatches && bNode.Indices.Count >= 3;
                bNode.Visible = active;
                if (active)
                {
                    // 严格依赖 RootNode 子树顺序（ZIndex=0），彻底杜绝 _bgRig 批次累加 ZIndex 反超 _mainRig 遮挡角色！
                    bNode.ZIndex = 0;
                    bNode.SetWipe(mask, edge);
                    bNode.QueueRedraw();
                }
            }
        }

        private void EnsureVerts(int needed)
        {
            if (_worldVerts.Length < needed)
                _worldVerts = new float[Math.Max(needed, _worldVerts.Length * 2)];
        }

        private CutInBatchNode GetOrCreateBatch(int index, Texture2D tex, BlendMode blend, bool pma, bool hasDark, Color darkCol)
        {
            CutInBatchNode node;
            if (index < _batches.Count)
            {
                node = _batches[index];
            }
            else
            {
                node = new CutInBatchNode();
                RootNode.AddChild(node);
                _batches.Add(node);
            }
            node.Reset(tex, blend, pma, hasDark, darkCol);
            return node;
        }

        public void ReturnToPortrait(SpineViewportWidget portrait, SpineCutInRig back)
        {
            if (portrait == null) return;
            if (_voiceHandler != null) _state.Event -= _voiceHandler;
            portrait.ResumeAfterCutIn(_assetKey, _skeleton, _state, back?._skeleton, back?._state);
        }

        public void Dispose()
        {
            if (RootNode != null && GodotObject.IsInstanceValid(RootNode))
                RootNode.QueueFree();
            RootNode = null;
            _batches.Clear();
            // Atlas 与贴图由 SpineAssetCache 共享管理，不在此销毁
            _data = null;
            _skeleton = null;
            _state = null;
        }
    }

    private sealed partial class CutInBatchNode : Node2D
    {
        public readonly List<Vector2> Points = new(256);
        public readonly List<Vector2> Uvs = new(256);
        public readonly List<Color> Colors = new(256);
        public readonly List<int> Indices = new(512);

        private Texture2D _texture;
        private BlendMode _appliedBlend = (BlendMode)(-1);
        private bool _appliedPma;
        private bool _appliedHasDark;
        private Vector4 _lastWipe;

        public void SetWipe(Vector4 mask, Vector3 edge)
        {
            if (_lastWipe == mask || Material is not ShaderMaterial shader) return;
            if (_lastWipe == Vector4.Zero) shader.SetShaderParameter("edge_light", edge);
            shader.SetShaderParameter("battle_wipe", mask);
            _lastWipe = mask;
        }

        public void Reset(Texture2D tex, BlendMode blend, bool pma, bool hasDark, Color darkCol)
        {
            Points.Clear();
            Uvs.Clear();
            Colors.Clear();
            Indices.Clear();
            _texture = tex;

            if (_appliedBlend != blend || _appliedPma != pma || _appliedHasDark != hasDark)
            {
                _appliedBlend = blend;
                _appliedPma = pma;
                _appliedHasDark = hasDark;
                Material = ResolveMaterial(blend, pma, hasDark);
                _lastWipe = Vector4.Zero;
            }
            if (hasDark && Material is ShaderMaterial sm)
            {
                sm.SetShaderParameter("dark_color", new Vector3(darkCol.R, darkCol.G, darkCol.B));
                sm.SetShaderParameter("slot_alpha", darkCol.A);
            }
        }

        private int[] _idxBuf;
        private Vector2[] _ptBuf;
        private Color[] _colBuf;
        private Vector2[] _uvBuf;

        public override void _Draw()
        {
            int ic = Indices.Count, vc = Points.Count;
            if (_texture == null || ic < 3 || vc < 3) return;
            if (_idxBuf == null || _idxBuf.Length != ic) _idxBuf = new int[ic];
            if (_ptBuf == null || _ptBuf.Length != vc)
            {
                _ptBuf = new Vector2[vc];
                _colBuf = new Color[vc];
                _uvBuf = new Vector2[vc];
            }
            Indices.CopyTo(_idxBuf);
            Points.CopyTo(_ptBuf);
            Colors.CopyTo(_colBuf);
            Uvs.CopyTo(_uvBuf);

            RenderingServer.CanvasItemAddTriangleArray(
                GetCanvasItem(),
                _idxBuf,
                _ptBuf,
                _colBuf,
                _uvBuf,
                null,
                null,
                _texture.GetRid());
        }

        private static Material ResolveMaterial(BlendMode blend, bool pma, bool hasDark)
        {
            if (pma)
            {
                if (hasDark && blend != BlendMode.Multiply)
                    return new ShaderMaterial { Shader = GetPmaTintBlackShader() };
                return blend switch
                {
                    BlendMode.Multiply => new ShaderMaterial { Shader = GetPmaMulShader() },
                    _ => new ShaderMaterial { Shader = GetPmaNormalShader() },
                };
            }

            return blend switch
            {
                BlendMode.Additive => new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
                BlendMode.Multiply => SpineViewportWidget.StraightMultiplyMaterial(),
                BlendMode.Screen => new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
                _ => null,
            };
        }
    }

    private sealed class CutInTextureLoader : TextureLoader
    {
        public void Load(AtlasPage page, string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using var img = new Image();
                if (img.LoadPngFromBuffer(bytes) != Error.Ok) return;
                if (!page.pma) img.GenerateMipmaps();
                var tex = ImageTexture.CreateFromImage(img);
                page.rendererObject = tex;
                page.width = img.GetWidth();
                page.height = img.GetHeight();
            }
            catch { }
        }

        public void Unload(object texture)
        {
            if (texture is ImageTexture it)
                it.Dispose();
        }
    }

    // The Unity mask/noise texture IDs are not mapped in the exported
    // package. Use a soft aperture driven by the original center and curve.
    private const string WipeCode = """
            uniform vec4 battle_wipe = vec4(0.0);
            uniform vec3 edge_light = vec3(0.0);
            float cover(vec2 uv) {
                float d = length((uv - battle_wipe.xy) * battle_wipe.zw);
                return 1.0 - smoothstep(0.39, 0.61, d);
            }
            vec4 masked(vec4 c, vec2 uv) {
                if (battle_wipe.w <= 0.0) return c;
                float a = cover(uv);
                return vec4(c.rgb + c.a * edge_light * (1.0 - a), c.a) * a;
            }
            """;

    private static Shader GetPmaNormalShader() => _pmaNormalShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_premul_alpha, unshaded;
            """ + WipeCode + """
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                // 精确 Spine PMA 混合（Normal + Additive 均零除法爆炸、零色块、零变黑）
                COLOR = masked(texture(TEXTURE, UV) * v_color, SCREEN_UV);
            }
            """
    };

    private static Shader GetPmaTintBlackShader() => _pmaTintBlackShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_premul_alpha, unshaded;
            """ + WipeCode + """
            uniform vec3 dark_color = vec3(0.0);
            uniform float slot_alpha = 1.0;
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                vec4 t = texture(TEXTURE, UV);
                vec3 light = t.rgb * v_color.rgb;
                vec3 dark = max(vec3(0.0), vec3(t.a) - t.rgb) * dark_color * slot_alpha;
                COLOR = masked(vec4(light + dark, t.a * v_color.a), SCREEN_UV);
            }
            """
    };

    private static Shader GetPmaMulShader() => _pmaMulShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_mul, unshaded;
            """ + WipeCode + """
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                vec4 t = texture(TEXTURE, UV);
                vec3 rgb = t.a > 0.001 ? clamp(t.rgb / t.a, 0.0, 1.0) : vec3(1.0);
                float a = clamp(t.a * v_color.a, 0.0, 1.0) * cover(SCREEN_UV);
                COLOR = vec4(mix(vec3(1.0), rgb * v_color.rgb, a), 1.0);
            }
            """
    };
}
