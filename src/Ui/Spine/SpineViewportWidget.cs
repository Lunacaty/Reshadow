using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Spine;
using ShadowverseFan.Ui.Live2D;

namespace ShadowverseFan.Ui.Spine;

/// <summary>
/// Godot 4.7 原生 Spine 4.2 渲染控件：
///   · 使用官方纯 C# spine-csharp 4.2 运行时加载 .skel + .atlas + .png（零原生 DLL 依赖）
///   · 在透明 SubViewport 中实时驱动骨骼动画、网格变形、物理约束、裁剪多边形与 Premultiplied Alpha 混合
///   · 自动测算角色首帧包围盒，支持「选人全身预览」与「战斗拱形勋章上半身特写（含拱形抗锯齿裁剪）」
///   · 支持点击主战触发互动动画并平滑混回待机循环
/// </summary>
public partial class SpineViewportWidget : Control
{
    private SkeletonData _skeletonData;
    private Skeleton _skeleton;
    private AnimationState _animState;
    private Skeleton _backSkeleton;
    private AnimationState _backState;
    private SpineRenderNode _backRenderNode;
    private string _backIdle;
    private bool _showBack;
    private bool _mainUseClipping = true;
    private bool _backUseClipping = true;
    private float _backScale = 1f;
    private Gen1BattlePrefabParam _gen1Prefab;
    private bool _gen1OpponentReverse;
    private string _idleAnimName;
    private readonly List<string> _tapAnimNames = new();
    private readonly Random _rng = new();

    private SubViewport _mainViewport;
    private SpineRenderNode _renderNode;
    private TextureRect _displayRect;

    private Vector2I _renderResolution = new(384, 384);
    private bool _medallionFraming;
    private bool _clipToArch;
    private bool _invertArchVertically;
    private float _targetStep = 1f / 30f;
    private float _frameAccum;
    private bool _firstFrame;

    // 自动包围盒（Spine 坐标系：Y 向上）
    // _bounds*     = 可见非特效主体的包围盒（供全身预览）
    // _bodyBounds* = 排除武器/翅膀/披风等外伸部件后的核心躯干包围盒（供勋章特写缩放与防偏）
    private float _boundsX, _boundsY, _boundsW = 1000f, _boundsH = 1000f;
    private float _bodyBoundsX, _bodyBoundsY, _bodyBoundsW = 1000f, _bodyBoundsH = 1000f;
    private bool _hasHeadAnchor;
    private float _headX, _headY;

    private static Shader _pmaNormalShader;
    private static Shader _pmaTintBlackShader;
    private static Shader _pmaMulShader;

    public bool IsLoaded => _skeleton != null && _animState != null;
    public string ActiveIdleAnimation => _idleAnimName ?? "";
    public Image CaptureViewportImage()
        => _mainViewport != null && IsInstanceValid(_mainViewport) ? _mainViewport.GetTexture()?.GetImage() : null;
    public event Action<string> OnVoiceEvent;

    private string _skelBaseName = "";
    private string _assetKey;
    private TrackEntry _returnedTrack;
    private float _backVisibleUntil;
    private bool _isGen1;
    private bool _isGen1EvolveSkin;
    private bool _gen1Evolved;
    private bool _gen1FaceResetPending;
    private float _gen1IdleFaceHold;
    private bool _flipX;
    private SpineParamCatalog.LeaderSpineParam _leaderParam;
    private Gen2NativePrefabCatalog.Prefab _nativeGen2;
    private Gen2NativePrefabCatalog.Rig _nativeMain,_nativeBack;
    private Gen2NativePrefabCatalog.Host _nativeHost;

    public void ConfigureFraming(Vector2I resolution, bool medallionFraming,
                                 bool clipToArch = false, bool invertArchVertically = false,
                                 float targetFps = 30f)
    {
        _renderResolution = new Vector2I(Math.Max(64, resolution.X), Math.Max(64, resolution.Y));
        _medallionFraming = medallionFraming;
        _clipToArch = clipToArch;
        _invertArchVertically = invertArchVertically;
        _targetStep = 1f / Math.Clamp(targetFps, 15f, 60f);

        if (_mainViewport != null && IsInstanceValid(_mainViewport))
            _mainViewport.Size = _renderResolution;
        ApplyDisplayMaterial();
    }

    public bool LoadModel(string skelPath, string atlasPath, bool isGen1 = false, bool flipX = false, bool isGen1EvolveSkin = false, string initialSkin = null, string backSkelPath = null, string backAtlasPath = null, bool gen1OpponentReverse = false, Gen1BattlePrefabParam gen1Prefab = null)
    {
        UnloadModel();
        var cached = SpineAssetCache.GetOrLoad(skelPath, atlasPath);
        if (cached == null) return false;

        try
        {
            _skelBaseName = Path.GetFileNameWithoutExtension(skelPath) ?? "";
            _assetKey = cached.Key;
            _isGen1 = isGen1;
            _isGen1EvolveSkin = isGen1EvolveSkin;
            _gen1Evolved = false;
            _gen1FaceResetPending = false;
            _gen1IdleFaceHold = 0f;
            _gen1Prefab = gen1Prefab;
            _gen1OpponentReverse = gen1OpponentReverse;
            _flipX = flipX;
            _leaderParam = isGen1 ? null : SpineParamCatalog.Find(_skelBaseName, Path.GetDirectoryName(skelPath));
            _nativeGen2=isGen1?null:Gen2NativePrefabCatalog.Find(_skelBaseName);
            _nativeMain=Gen2NativePrefabCatalog.Bind(_nativeGen2?.Front,skelPath);
            _nativeBack=Gen2NativePrefabCatalog.Bind(_nativeGen2?.Back,backSkelPath);
            _nativeHost=_nativeMain!=null&&_medallionFraming?Gen2NativePrefabCatalog.GetHost(_invertArchVertically,_skelBaseName):null;
            if(!isGen1 && _nativeMain!=null)GD.Print($"[leader-native-prefab] {_skelBaseName} front={_nativeMain.FileName} scale={_nativeMain.ScaleXY()} back={_nativeBack?.FileName??"-"}");
            _skeletonData = cached.SkeletonData;
            _skeleton = new Skeleton(_skeletonData);
            ApplyPreferredSkin(_skeleton, _skeletonData, initialSkin ?? _nativeMain?.Skin ?? _leaderParam?.InitialSkinName,
                isGen1 || initialSkin != null ? null : _skelBaseName);
            bool mirror = flipX ^ ((_nativeMain?.FlipX ?? _leaderParam?.MainInitialFlipX) == true);
            _skeleton.ScaleX = mirror ? -1f : 1f;
            _skeleton.ScaleY = (_nativeMain?.FlipY ?? _leaderParam?.MainInitialFlipY) == true ? -1f : 1f;
            // The original one exceptional Gen1 preset uses a 180-degree local rotation.
            if (gen1OpponentReverse) { _skeleton.ScaleX *= -1f; _skeleton.ScaleY *= -1f; }
            if (isGen1 && _medallionFraming && _invertArchVertically) _skeleton.ScaleX *= 0.934f;
            _mainUseClipping = _nativeMain?.UseClipping ?? _leaderParam?.MainUseClipping ?? true;
            _skeleton.SetToSetupPose();

            // 按 docs/274 §1.2 & docs/275：优先读取全量 leader_params_all.json 中该主战的 defaultMix（默认 0.2）
            float defaultMix = _nativeMain?.DefaultMix ?? _leaderParam?.DefaultMix ?? .2f;
            var stateData = new AnimationStateData(_skeletonData) { DefaultMix = defaultMix };
            _animState = new AnimationState(stateData);
            float authoredTime=_nativeMain?.TimeScale ?? _leaderParam?.TimeScale ?? 1f;
            if(authoredTime>.01f)_animState.TimeScale=authoredTime;
            _animState.Event += OnSpineAnimationEvent;

            PickAnimations();
            if (!string.IsNullOrEmpty(_idleAnimName))
                _animState.SetAnimation(0, _idleAnimName, true);

            _animState.Update(0f);
            _animState.Apply(_skeleton);
            _skeleton.Update(0f);
            _skeleton.UpdateWorldTransform(Skeleton.Physics.Reset);

            ComputeAutoBounds();
            LoadBackModel(backSkelPath, backAtlasPath, flipX, gen1OpponentReverse, gen1Prefab);
            BuildSceneGraph();
            return true;
        }
        catch (Exception ex)
        {
            GD.PushWarning($"[Spine] 加载模型失败 ({skelPath}): {ex.Message}");
            UnloadModel();
            return false;
        }
    }

    // All paired Gen1 prefab front/back Mecanim scales and positions are identical.
    // Gen2 back uses the separately authored SkeletonDataAsset scale; BOTH draw in one camera.
    private void LoadBackModel(string path, string atlas, bool flipX, bool reverse, Gen1BattlePrefabParam gen1Prefab)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(atlas)) return;
        if(_nativeMain!=null && _nativeBack==null)
        {
            if(_nativeGen2?.HasBackRole==true)GD.Print($"[leader-native-prefab] {_skelBaseName} original back unavailable; cannot bind current asset");
            return;
        }
        var asset = SpineAssetCache.GetOrLoad(path, atlas);
        if (asset == null) return;
        _backSkeleton = new Skeleton(asset.SkeletonData);
        ApplyPreferredSkin(_backSkeleton, asset.SkeletonData, _isGen1 ? "" : _nativeBack?.Skin ?? _leaderParam?.BgInitialSkinName);
        _backSkeleton.ScaleX = (flipX ^ ((_nativeBack?.FlipX ?? _leaderParam?.BgInitialFlipX) == true)) ? -1f : 1f;
        _backSkeleton.ScaleY = (_nativeBack?.FlipY ?? _leaderParam?.BgInitialFlipY) == true ? -1f : 1f;
        if (reverse) { _backSkeleton.ScaleX *= -1f; _backSkeleton.ScaleY *= -1f; }
        if (_isGen1 && _medallionFraming && _invertArchVertically) _backSkeleton.ScaleX *= 0.934f;
        _backSkeleton.SetToSetupPose();
        _backUseClipping = _nativeBack?.UseClipping ?? _leaderParam?.BgUseClipping ?? true;
        _backScale = _leaderParam != null && _leaderParam.MainScale > 0 ? _leaderParam.BgScale / _leaderParam.MainScale : 1f;
        if (_isGen1 && gen1Prefab?.FrontMecanim != null && gen1Prefab.BackMecanim != null && MathF.Abs(gen1Prefab.FrontMecanim.Scale.X) > 0.00001f)
            _backScale = MathF.Abs(gen1Prefab.BackMecanim.Scale.X / gen1Prefab.FrontMecanim.Scale.X);
        _backState = new AnimationState(new AnimationStateData(asset.SkeletonData) { DefaultMix = _nativeBack?.DefaultMix ?? _leaderParam?.BgDefaultMix ?? 0.2f });
        _backState.TimeScale = _nativeBack?.TimeScale ?? _leaderParam?.BgTimeScale ?? 1f;
        _backIdle = ResolveAnimation(asset.SkeletonData,_idleAnimName)?.Name ?? ResolveAnimation(asset.SkeletonData,"idle")?.Name;
        _showBack = _isGen1 || ShouldShowBack(_idleAnimName);
        if (_backIdle != null) _backState.SetAnimation(0, _backIdle, true);
        _backState.Update(0); _backState.Apply(_backSkeleton);
        _backSkeleton.UpdateWorldTransform(Skeleton.Physics.Reset);
    }

    private bool ShouldShowBack(string motion)
    {
        if (_isGen1) return true;
        if (string.IsNullOrEmpty(motion))return false;
        IReadOnlyList<string> list=_nativeMain!=null?_nativeGen2?.ShowBackSpineList:_leaderParam?.ShowBackSpineList;
        if(list==null)return false;
        foreach (var entry in list)
            if (!string.IsNullOrEmpty(entry) && motion.Contains(entry, StringComparison.Ordinal)) return true;
        return false;
    }

    private void SetBackMotion(string motion, bool loop)
    {
        if (_backState == null) return;
        _showBack = ShouldShowBack(motion);
        var clip = ResolveAnimation(_backSkeleton.Data,motion);
        if (clip == null) { if (!_isGen1) _showBack = false; return; }
        _backState.SetAnimation(0,clip.Name,loop);
        if (!loop && _backIdle != null) _backState.AddAnimation(0,_backIdle,true,0);
    }

    public void UnloadModel()
    {
        if (_mainViewport != null && IsInstanceValid(_mainViewport))
        {
            _mainViewport.QueueFree();
            _mainViewport = null;
        }
        _renderNode = null;
        _backRenderNode = null;
        _backSkeleton = null;
        _backState = null;
        _backIdle = null;
        _showBack = false;
        _nativeGen2=null;_nativeMain=null;_nativeBack=null;_nativeHost=null;

        if (_displayRect != null && IsInstanceValid(_displayRect))
        {
            _displayRect.QueueFree();
            _displayRect = null;
        }

        // Atlas 与贴图由 SpineAssetCache 统一管理复用，不在此销毁
        if (_animState != null)
            _animState.Event -= OnSpineAnimationEvent;
        _skeletonData = null;
        _assetKey = null;
        _returnedTrack = null;
        _backVisibleUntil = 0f;
        _skeleton = null;
        _animState = null;
        _frameAccum = 0f;
        _firstFrame = true;
        _idleAnimName = null;
        _skelBaseName = "";
        _tapAnimNames.Clear();
    }

    private void OnSpineAnimationEvent(TrackEntry entry, global::Spine.Event e)
    {
        if (e?.Data == null || string.IsNullOrEmpty(e.Data.Name)) return;
        // 按 docs/273 §5：事件名形如 dx_btl_* 或 1_JP/dx_home_*，取最后一段转发语音事件
        string raw = e.Data.Name;
        int slash = raw.LastIndexOf('/');
        string key = slash >= 0 && slash + 1 < raw.Length ? raw.Substring(slash + 1) : raw;
        if (!string.IsNullOrEmpty(key))
            OnVoiceEvent?.Invoke(key);
    }

    public bool HasAnimation(string motionName)
        => ResolveAnimation(motionName) != null;

    // Only an exact clip, or an unambiguous localized equivalent; never use another role/index.
    private global::Spine.Animation ResolveAnimation(string name)
    {
        return ResolveAnimation(_skeletonData,name);
    }
    private static global::Spine.Animation ResolveAnimation(SkeletonData data,string name)
    {
        if (string.IsNullOrEmpty(name) || data == null) return null;
        var exact = data.FindAnimation(name);
        if (exact != null) return exact;
        // The original JP prefix is the only alias accepted; do not pick another language or emote.
        string baseName = name.StartsWith("1_JP/", StringComparison.Ordinal) ? name[5..] : name;
        if (baseName.Contains('/')) return null;
        return data.FindAnimation("1_JP/" + baseName) ?? data.FindAnimation(baseName);
    }

    /// <summary>
    /// 按 docs/273 §2.1-2.2 规范播放指定动画：
    ///   · 先查 HasAnimation，缺失直接安全返回；
    ///   · isLoop 自动按 name.Contains("idle") || name.Contains("loop") 判定；
    ///   · 默认 mixDuration = 0.03s，播完非循环动作后自动混回 00_idle。
    /// </summary>
    public bool SetMotion(string motionName, float mixDuration = 0.03f, float normalizedTime = 0f, bool skipIfSame = false)
    {
        if (!IsLoaded || string.IsNullOrEmpty(motionName)) return false;

        var targetAnim = ResolveAnimation(motionName);
        if (targetAnim == null) return false;
        string resolved = targetAnim.Name;
        var current = _animState.GetCurrent(0);
        if (skipIfSame && current?.Animation != null
            && string.Equals(current.Animation.Name, resolved, StringComparison.Ordinal))
            return true;

        if (current?.Animation != null && mixDuration >= 0f)
            _animState.Data.SetMix(current.Animation.Name, resolved, mixDuration);

        bool isLoop = resolved.Contains("idle", StringComparison.OrdinalIgnoreCase)
                   || resolved.Contains("loop", StringComparison.OrdinalIgnoreCase);
        var entry = _animState.SetAnimation(0, resolved, isLoop);
        SetBackMotion(resolved,isLoop);
        if (normalizedTime > 0f && targetAnim.Duration > 0f)
            entry.TrackTime = Math.Clamp(normalizedTime, 0f, 1f) * targetAnim.Duration;

        if (!isLoop && !string.IsNullOrEmpty(_idleAnimName) && HasAnimation(_idleAnimName))
        {
            _animState.Data.SetMix(resolved, _idleAnimName, MathF.Max(mixDuration, 0.03f));
            _animState.AddAnimation(0, _idleAnimName, true, 0f);
        }
        return true;
    }

    public bool PlayDamageMotion(int index = 1)
        => SetMotion($"01_damage_{Math.Clamp(index, 1, 5)}", 0.03f)
        || SetMotion("damage", 0.03f);

    public bool PlayResultMotion(bool isWin)
    {
        if (!IsLoaded) return false;
        if (isWin)
        {
            if (SetMotion("11_result_win", 0.03f))
            {
                if (HasAnimation("11_result_win_loop"))
                    _animState.AddAnimation(0, "11_result_win_loop", true, 0f);
                return true;
            }
            return false;
        }
        string loseAnim = _skelBaseName.Contains("100000", StringComparison.OrdinalIgnoreCase)
            ? "00_idle"
            : "12_result_lose_loop";
        return SetMotion(loseAnim, 0.03f);
    }

    /// <summary>当点击互动播放 09_excite / 09_excite_b 表情动作时触发，供外部热加载 Excite 粒子特效同步播放。</summary>
    public event Action<string> OnExciteAnimationStarted;

    // The click is our UI convenience; the selected response is the actual
    // original character emotion row (motion + face), never a random clip.
    public void TriggerTapReaction()
    {
        if (!IsLoaded) return;
        if (_isGen1)
        {
            var candidates = new List<Gen1LeaderMotionPolicy.MotionRequest>();
            for(int id=1;id<=8;id++)
            {
                var request=Gen1LeaderMotionPolicy.ResolveEmote(_gen1Prefab,id,_invertArchVertically,_gen1Evolved);
                if(request!=null && HasAnimation(request.MotionName))candidates.Add(request);
            }
            if(candidates.Count>0) PlayGen1Request(candidates[_rng.Next(candidates.Count)],false,1.5f);
            return;
        }
        if (_tapAnimNames.Count == 0) return;
        string chosen = _tapAnimNames[_rng.Next(_tapAnimNames.Count)];
        SetMotion(chosen, mixDuration: 0.03f);
        if (chosen.StartsWith("09_excite", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(_skelBaseName))
            OnExciteAnimationStarted?.Invoke(_skelBaseName);
    }

    internal static bool ApplyExactGen1Face(Skeleton skeleton,string face)
    {
        if(skeleton==null || string.IsNullOrEmpty(face))return false;
        var skin=skeleton.Data.FindSkin(face);
        if(skin==null)return false;
        skeleton.SetSkin(skin);
        skeleton.SetSlotsToSetupPose();
        return true;
    }

    // Keep the exact cut-in pose and the unplayed portion of its track.
    // The portrait switches to idle only after the track's last key.
    internal void ResumeAfterCutIn(string assetKey, Skeleton front, AnimationState state,
        Skeleton back, AnimationState backState)
    {
        if (!IsLoaded || _assetKey != assetKey || string.IsNullOrEmpty(_idleAnimName)
            || state?.GetCurrent(0) is not { } track
            || front?.Data.FindAnimation(_idleAnimName) == null) return;
        _animState.Event -= OnSpineAnimationEvent;
        _skeleton = front;
        _skeletonData = front.Data;
        _animState = state;
        _animState.Event += OnSpineAnimationEvent;
        _returnedTrack = track;
        _backVisibleUntil = 0f;
        _gen1FaceResetPending = _isGen1;
        _gen1IdleFaceHold = 0f;
        _showBack = _isGen1 && _backSkeleton != null;
        if (_showBack && backState != null && !string.IsNullOrEmpty(_backIdle)
            && back?.Data.FindAnimation(_backIdle) != null)
        {
            _backSkeleton = back;
            _backState = backState;
            ReturnToIdle(_backState, _backIdle);
        }
        GD.Print($"[leader-return] {_skelBaseName} clip={track.Animation.Name} time={track.TrackTime:F3} duration={track.AnimationEnd:F3} idle={_idleAnimName}");
        ReturnToIdle(state, _idleAnimName);
        _frameAccum = 0f;
        QueuePortraitFrame();
    }

    private static void ReturnToIdle(AnimationState state, string idleName, float minTime = 0f)
    {
        var current = state.GetCurrent(0);
        if (current == null || string.IsNullOrEmpty(idleName)) return;
        state.Data.SetMix(current.Animation.Name, idleName, 0f);
        float release = MathF.Max(current.AnimationEnd, minTime);
        state.AddAnimation(0, idleName, true, release);
    }

    internal void MarkGen1SkinEvolved()
    {
        if(!_isGen1 || !_isGen1EvolveSkin || !IsLoaded)return;
        _gen1Evolved=true;
        if(HasAnimation("z_idle"))
        {
            _idleAnimName=ResolveAnimation("z_idle").Name;
            if(_backSkeleton!=null && ResolveAnimation(_backSkeleton.Data,"z_idle")!=null)
                _backIdle=ResolveAnimation(_backSkeleton.Data,"z_idle").Name;
            SetMotion(_idleAnimName,0f);
        }
        ApplyExactGen1Face(_skeleton,"skin_01");
        ApplyExactGen1Face(_backSkeleton,"skin_01");
        _gen1FaceResetPending=false;
        GD.Print($"[leader-motion] gen1 persistent evolved {_skelBaseName} idle={_idleAnimName}");
    }

    internal float PlayGen1Request(Gen1LeaderMotionPolicy.MotionRequest request,bool commitEvolved,float idleFaceHold=3f)
    {
        if(!_isGen1 || !IsLoaded || request==null)return 0f;
        var clip=ResolveAnimation(request.MotionName);
        if(clip==null)
        {
            GD.Print($"[leader-motion] gen1 missing authored motion {_skelBaseName} emotion={request.EmotionId} requested={request.MotionName}");
            return 0f;
        }
        if(commitEvolved && _isGen1EvolveSkin)
        {
            _gen1Evolved=true;
            if(HasAnimation(request.IdleAfterMotion))_idleAnimName=ResolveAnimation(request.IdleAfterMotion).Name;
            if(_backSkeleton!=null && ResolveAnimation(_backSkeleton.Data,request.IdleAfterMotion)!=null)
                _backIdle=ResolveAnimation(_backSkeleton.Data,request.IdleAfterMotion).Name;
        }
        bool applied=ApplyExactGen1Face(_skeleton,request.FaceName);
        ApplyExactGen1Face(_backSkeleton,request.FaceName);
        if(!SetMotion(clip.Name,0.03f))return 0f;
        _gen1FaceResetPending=true;
        _gen1IdleFaceHold=request.IsIdle?idleFaceHold:0f;
        float duration=request.IsIdle?idleFaceHold:clip.Duration/MathF.Max(.01f,_animState.TimeScale);
        if (!request.IsIdle && request.EmotionId is >= 17 and <= 19)
        {
            // AddAnimation(delay: 0) subtracts the mix duration. Evolution
            // tracks must reach the last key before the idle mix starts.
            if (_animState.GetCurrent(0)?.Next is { } idle) idle.Delay = clip.Duration;
            if (_backState?.GetCurrent(0) is { Next: { } backIdle } back && back.Animation.Name == clip.Name)
            {
                backIdle.Delay = back.AnimationEnd;
                duration = MathF.Max(duration, back.AnimationEnd / _backState.TimeScale);
            }
        }
        GD.Print($"[leader-motion] gen1 {_skelBaseName} emotion={request.EmotionId} motion={clip.Name} face={request.FaceName??"-"} faceApplied={applied} evolved={_gen1Evolved} duration={duration:F3}");
        return duration;
    }

    /// <summary>
    /// 按原版 OpponentEvolveVfx / BattleLeaderView.cs:328-344 规范在拱形框内原位播放进化动作（敌方 10_extra_b1..b3），
    /// 保留 7 顶点内拱裁剪遮罩，彻底避免 10_extra_b 内置背景贴片脱离拱框浮在棋盘上！
    /// </summary>
    public float PlayInPlaceEvolveMotion(bool isEnemy, int evoIndex)
    {
        if (!IsLoaded) return 0f;
        string chosen = null;
        bool degraded = false;
        int index = Math.Clamp(evoIndex, 1, 3);
        if (!_isGen1)
        {
            if (_leaderParam?.SkinType == 3) index = 1; // original Simple type
            string prefix = isEnemy ? "10_extra_b" : "10_extra_a";
            chosen = HasAnimation($"{prefix}{index}") ? $"{prefix}{index}" : null;
            // Some shipped resources have no allied evolution clip. In-place only, explicitly
            // degraded, never reuse the enemy motion as a full-screen allied cut-in.
            if (!isEnemy && chosen == null && !HasAnimation("10_extra_a1")
                && !HasAnimation("10_extra_a2") && !HasAnimation("10_extra_a3")
                && HasAnimation($"10_extra_b{index}"))
            {
                chosen = $"10_extra_b{index}";
                degraded = true;
            }
        }
        else
        {
            // This compatibility API is only used by older callers; the
            // overlay passes the actual authored request with cumulative count.
            return PlayGen1Request(Gen1LeaderMotionPolicy.ResolveEvolution(_gen1Prefab,index,isEnemy,_isGen1EvolveSkin,_gen1Evolved),_isGen1EvolveSkin);
        }
        if (chosen == null)
        {
            GD.Print($"[leader-motion] missing {_skelBaseName} role={(isEnemy ? "enemy" : "ally")} index={index}");
            return 0f;
        }
        var clip = ResolveAnimation(chosen);
        if (clip == null) return 0f;
        float duration = clip.Duration / MathF.Max(.01f, _animState.TimeScale);
        var (delay, _) = SpineParamCatalog.EvolutionTiming(_skelBaseName, _leaderParam, clip.Name, duration);
        _frameAccum = 0f;
        var entry = _animState.SetAnimation(0, clip, false);
        entry.MixDuration = 0f;
        entry.Delay = delay * _animState.TimeScale;
        _returnedTrack = entry;
        _backVisibleUntil = 0f;
        if (_backState != null && ShouldShowBack(clip.Name)
            && ResolveAnimation(_backSkeleton.Data, clip.Name) is { } back)
        {
            _backState.SetAnimation(0, back, false).MixDuration = 0f;
            float backDuration = back.Duration / _backState.TimeScale;
            duration = MathF.Max(duration, backDuration);
            _backVisibleUntil = backDuration * _animState.TimeScale;
            ReturnToIdle(_backState, _backIdle);
        }
        ReturnToIdle(_animState, _idleAnimName, duration * _animState.TimeScale);
        GD.Print($"[leader-motion] {_skelBaseName} role={(isEnemy ? "enemy" : "ally")} clip={clip.Name} degraded={degraded} duration={duration:F3} delay={delay:F3} backUntil={_backVisibleUntil:F3}");
        return delay + duration;
    }

    public override void _ExitTree()
    {
        UnloadModel();
        base._ExitTree();
    }

    private static readonly string[] OfficialEmoteMotions =
    {
        "03_hello", "04_thanks", "05_good", "09_excite", "07_shock", "08_think",
        "greet", "positive", "positive_2", "think", "shock",
        "tap_01", "tap_02", "tap_03", "tap_04"
    };

    private void PickAnimations()
    {
        _idleAnimName = null;
        _tapAnimNames.Clear();
        if (_skeletonData == null || _skeletonData.Animations.Count == 0) return;

        // 按 docs/273 §4：战斗主战者标准待机为 00_idle，对战页为 idle_1P/idle_2P，主页为 idle
        if (_skeletonData.FindAnimation("00_idle") != null)
            _idleAnimName = "00_idle";
        else if (_skeletonData.FindAnimation(_invertArchVertically ? "idle_2P" : "idle_1P") != null)
            _idleAnimName = _invertArchVertically ? "idle_2P" : "idle_1P";
        else if (_skeletonData.FindAnimation("idle") != null)
            _idleAnimName = "idle";
        else
        {
            // Never play an arbitrary first clip as idle. An unrecognized model stays in setup pose.
            foreach (var anim in _skeletonData.Animations)
            {
                string name = anim.Name ?? "";
                string low = name.ToLowerInvariant();
                if (low.Contains("idle") && !low.Contains("extra") && !low.Contains("result"))
                {
                    _idleAnimName = name;
                    break;
                }
            }
        }

        // 按 docs/273 §2.3 & §4：收集标准表情互动动作（优先 03_hello..09_excite，敌方支持 09_excite_b）
        foreach (var em in OfficialEmoteMotions)
        {
            string name = (em == "09_excite" && _invertArchVertically && _skeletonData.FindAnimation("09_excite_b") != null)
                ? "09_excite_b"
                : em;
            var anim = ResolveAnimation(name);
            if (anim != null && anim.Duration > 0.05f && !_tapAnimNames.Contains(anim.Name))
                _tapAnimNames.Add(anim.Name);
        }

    }

    private static readonly string[] FxSlotKeywords =
    {
        "ef_", "_ef", "eff", "effect", "aura", "light", "flare", "particle",
        "glow", "spark", "bg", "back_ef", "shadow", "mask", "screen",
        "smoke", "fog", "mist", "magic", "circle", "ring", "beam", "flash", "kira"
    };

    private static readonly string[] PeripheralSlotKeywords =
    {
        "weapon", "wing", "cape", "cloak", "mantle", "tail", "sword", "spear",
        "lance", "staff", "rod", "bow", "gun", "scythe", "shield", "throne", "chair"
    };

    private static bool IsFxSlot(Slot slot)
    {
        if (slot.Data.BlendMode is BlendMode.Additive or BlendMode.Screen) return true;
        string n = (slot.Data.Name ?? "").ToLowerInvariant();
        string an = (slot.Attachment?.Name ?? "").ToLowerInvariant();
        foreach (var kw in FxSlotKeywords)
            if (n.Contains(kw) || an.Contains(kw)) return true;
        return false;
    }

    private static bool IsPeripheralSlot(Slot slot)
    {
        string n = (slot.Data.Name ?? "").ToLowerInvariant();
        string an = (slot.Attachment?.Name ?? "").ToLowerInvariant();
        foreach (var kw in PeripheralSlotKeywords)
            if (n.Contains(kw) || an.Contains(kw)) return true;
        return false;
    }

    private static Bone FindHeadBone(Skeleton skel)
    {
        if (skel == null) return null;
        string[] exact = { "head", "Head", "HEAD", "face", "Face", "FACE", "head_all", "Head_all", "head1", "head_1", "kao", "Kao" };
        foreach (var name in exact)
        {
            var b = skel.FindBone(name);
            if (b != null && b.Active) return b;
        }
        foreach (var b in skel.Bones)
        {
            if (!b.Active) continue;
            string low = b.Data.Name.ToLowerInvariant();
            if ((low.Contains("face") || low.Contains("head"))
                && !low.Contains("hair") && !low.Contains("ef") && !low.Contains("shadow")
                && !low.Contains("hat") && !low.Contains("back") && !low.Contains("weapon") && !low.Contains("sub"))
                return b;
        }
        foreach (var b in skel.Bones)
        {
            if (!b.Active) continue;
            string low = b.Data.Name.ToLowerInvariant();
            if (low.Contains("eye") || low.Contains("neck") || low.Contains("mouth"))
                return b;
        }
        return null;
    }

    private void ComputeAutoBounds()
    {
        float[] temp = Array.Empty<float>();
        _skeleton.GetBounds(out float rawX, out float rawY, out float rawW, out float rawH, ref temp);

        float coreMinX = float.MaxValue, coreMaxX = float.MinValue, coreMinY = float.MaxValue, coreMaxY = float.MinValue;
        float bodyMinX = float.MaxValue, bodyMaxX = float.MinValue, bodyMinY = float.MaxValue, bodyMaxY = float.MinValue;
        float[] verts = new float[2048];

        var drawOrder = _skeleton.DrawOrder;
        for (int i = 0; i < drawOrder.Count; i++)
        {
            var sl = drawOrder.Items[i];
            if (!sl.Bone.Active || sl.Attachment == null) continue;

            int len;
            float attA;
            if (sl.Attachment is RegionAttachment ra)
            {
                len = 8;
                attA = ra.A;
                ra.ComputeWorldVertices(sl, verts, 0, 2);
            }
            else if (sl.Attachment is MeshAttachment ma)
            {
                len = ma.WorldVerticesLength;
                attA = ma.A;
                if (verts.Length < len) verts = new float[Math.Max(len, verts.Length * 2)];
                ma.ComputeWorldVertices(sl, 0, len, verts, 0, 2);
            }
            else continue;

            float finalA = _skeleton.A * sl.A * attA;
            if (finalA <= 0.02f) continue;
            if (IsFxSlot(sl)) continue;

            bool peripheral = IsPeripheralSlot(sl);
            for (int v = 0; v < len; v += 2)
            {
                float vx = verts[v], vy = verts[v + 1];
                if (vx < coreMinX) coreMinX = vx;
                if (vx > coreMaxX) coreMaxX = vx;
                if (vy < coreMinY) coreMinY = vy;
                if (vy > coreMaxY) coreMaxY = vy;

                if (!peripheral)
                {
                    if (vx < bodyMinX) bodyMinX = vx;
                    if (vx > bodyMaxX) bodyMaxX = vx;
                    if (vy < bodyMinY) bodyMinY = vy;
                    if (vy > bodyMaxY) bodyMaxY = vy;
                }
            }
        }

        // 1) 主体非特效包围盒（全为空时安全回退到 GetBounds）
        if (coreMaxX - coreMinX >= 20f && coreMaxY - coreMinY >= 20f)
        {
            _boundsX = coreMinX;
            _boundsY = coreMinY;
            _boundsW = coreMaxX - coreMinX;
            _boundsH = coreMaxY - coreMinY;
        }
        else if (rawW >= 10f && rawH >= 10f && !float.IsNaN(rawW) && !float.IsNaN(rawH))
        {
            _boundsX = rawX;
            _boundsY = rawY;
            _boundsW = rawW;
            _boundsH = rawH;
        }
        else
        {
            _boundsX = -500f;
            _boundsY = 0f;
            _boundsW = 1000f;
            _boundsH = 1200f;
        }

        // 2) 去外伸武器/翅膀后的核心躯干包围盒（避免单侧长矛/大翅膀把角色推偏或缩太小）
        if (bodyMaxX - bodyMinX >= 20f && bodyMaxY - bodyMinY >= _boundsH * 0.25f)
        {
            _bodyBoundsX = bodyMinX;
            _bodyBoundsY = bodyMinY;
            _bodyBoundsW = bodyMaxX - bodyMinX;
            _bodyBoundsH = bodyMaxY - bodyMinY;
        }
        else
        {
            _bodyBoundsX = _boundsX;
            _bodyBoundsY = _boundsY;
            _bodyBoundsW = _boundsW;
            _bodyBoundsH = _boundsH;
        }

        // 3) 头部/脸部骨骼精准对焦锚点
        var head = FindHeadBone(_skeleton);
        if (head != null
            && head.WorldX >= _boundsX - _boundsW * 0.15f
            && head.WorldX <= _boundsX + _boundsW * 1.15f
            && head.WorldY >= _boundsY - _boundsH * 0.15f
            && head.WorldY <= _boundsY + _boundsH * 1.15f)
        {
            _hasHeadAnchor = true;
            _headX = head.WorldX;
            _headY = head.WorldY;
        }
        else
        {
            _hasHeadAnchor = false;
        }
    }

    private void BuildSceneGraph()
    {
        if (!IsLoaded) return;
        MouseFilter = MouseFilterEnum.Ignore;

        _mainViewport = new SubViewport
        {
            Size = _renderResolution,
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
            Msaa2D = RenderingServer.GetCurrentRenderingMethod() == "gl_compatibility"
                ? Viewport.Msaa.Disabled : Viewport.Msaa.Msaa4X,
            CanvasItemDefaultTextureFilter = Viewport.DefaultCanvasItemTextureFilter.LinearWithMipmaps,
        };
        AddChild(_mainViewport);

        if (_backSkeleton != null)
        {
            _backRenderNode = new SpineRenderNode(this,true) { TextureFilter = TextureFilterEnum.LinearWithMipmapsAnisotropic };
            _mainViewport.AddChild(_backRenderNode);
        }
        _renderNode = new SpineRenderNode(this) { TextureFilter = TextureFilterEnum.LinearWithMipmapsAnisotropic };
        _mainViewport.AddChild(_renderNode);

        _displayRect = new TextureRect
        {
            Texture = _mainViewport.GetTexture(),
            TextureFilter = TextureFilterEnum.Linear,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = _clipToArch
                ? TextureRect.StretchModeEnum.Scale
                : TextureRect.StretchModeEnum.KeepAspectCovered,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _displayRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        ApplyDisplayMaterial();
        AddChild(_displayRect);
    }

    private void ApplyDisplayMaterial()
    {
        if (_displayRect == null || !IsInstanceValid(_displayRect)) return;
        _displayRect.StretchMode = _clipToArch
            ? TextureRect.StretchModeEnum.Scale
            : TextureRect.StretchModeEnum.KeepAspectCovered;
        if (_clipToArch)
        {
            var mat = new ShaderMaterial { Shader = GetSpineArchClipShader() };
            mat.SetShaderParameter("invert_y", _invertArchVertically);
            _displayRect.Material = mat;
        }
        else
        {
            _displayRect.Material = new ShaderMaterial { Shader = GetPmaDisplayShader() };
        }
    }

    internal static void ApplyPreferredSkin(Skeleton skeleton, SkeletonData data, string preferredSkinName = null,
        string gen2FrontId = null)
    {
        if (skeleton == null || data == null || data.Skins.Count <= 1) return;
        // LeaderSkinSpineObject.SetIsEnglish(false) runs after prefab setup on the front rig.
        // The local battle voice set is Japanese. Only the six special rigs retain default.
        // Both callers reset the slots with SetToSetupPose immediately after selecting a skin.
        if (gen2FrontId?.StartsWith("class_", StringComparison.OrdinalIgnoreCase) == true)
        {
            string skin = gen2FrontId.Contains("10000", StringComparison.Ordinal) ||
                          gen2FrontId is "class_1105" or "class_100012" ? "default" : "JP";
            if (data.FindSkin(skin) != null) preferredSkinName = skin;
        }
        if (preferredSkinName != null)
        {
            if (preferredSkinName.Length == 0) return;
            var authored = data.FindSkin(preferredSkinName);
            if (authored != null) skeleton.SetSkin(authored);
            return;
        }
        global::Spine.Skin chosen = data.FindSkin("JP") ?? data.FindSkin("ZH")
            ?? data.FindSkin("CN") ?? data.FindSkin("skin_01");
        if (chosen == null)
        {
            foreach (var sk in data.Skins)
            {
                if (!string.Equals(sk.Name, "default", StringComparison.OrdinalIgnoreCase))
                {
                    chosen = sk;
                    break;
                }
            }
        }
        if (chosen != null)
            skeleton.SetSkin(chosen);
    }

    public override void _Process(double delta)
    {
        if (!IsLoaded) return;
        if (!IsVisibleInTree())
        {
            if (_mainViewport != null && IsInstanceValid(_mainViewport))
                _mainViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            return;
        }

        // Match the cut-in clock while playing the remainder of an evolve
        // clip. Throttle idle portraits and model previews as usual.
        _frameAccum += Math.Clamp((float)delta, 0f, 0.08f);
        if (!_firstFrame && _returnedTrack == null && !_gen1FaceResetPending && _frameAccum < _targetStep) return;
        _firstFrame = false;
        float dt = _frameAccum;
        _frameAccum = 0f;

        UpdatePortrait(dt);
    }

    private void UpdatePortrait(float dt)
    {
        _animState.Update(dt);
        var current = _animState.GetCurrent(0);
        if (_returnedTrack != null && current != _returnedTrack)
        {
            GD.Print($"[leader-timeline] {_skelBaseName} resumed={current?.Animation?.Name} time={current?.TrackTime:F3}");
            _returnedTrack = null;
        }
        if(_gen1FaceResetPending)
        {
            _gen1IdleFaceHold=MathF.Max(0f,_gen1IdleFaceHold-dt);
            if(_gen1IdleFaceHold<=0f && _animState.GetCurrent(0)?.Animation?.Name==_idleAnimName)
            {
                ApplyExactGen1Face(_skeleton,"skin_01");
                ApplyExactGen1Face(_backSkeleton,"skin_01");
                _gen1FaceResetPending=false;
            }
        }
        _animState.Apply(_skeleton);
        _skeleton.Update(dt);
        _skeleton.UpdateWorldTransform(Skeleton.Physics.Update);
        if (_backState != null)
        {
            bool timedBack = !_isGen1 && _returnedTrack != null;
            _showBack = timedBack
                ? current.Delay <= 0 && current.TrackTime < _backVisibleUntil
                : ShouldShowBack(current?.Animation?.Name);
            if (_showBack)
            {
                float backDt = timedBack ? MathF.Min(dt, current.TrackTime / _animState.TimeScale) : dt;
                _backState.Update(backDt);
                _backState.Apply(_backSkeleton);
                _backSkeleton.Update(backDt);
                _backSkeleton.UpdateWorldTransform(Skeleton.Physics.Update);
            }
        }

        QueuePortraitFrame();
    }

    private void QueuePortraitFrame()
    {
        if (_mainViewport != null && IsInstanceValid(_mainViewport))
            _mainViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
        if (_backRenderNode != null)
        {
            _backRenderNode.Visible = _showBack;
            if (_showBack) _backRenderNode.SyncAndQueueRedraw();
        }
        _renderNode?.SyncAndQueueRedraw();
    }

    // The out-of-frame renderer starts and ends on this exact projection.
    internal (float Scale, Vector2 Origin) PortraitProjection(Rect2 area)
    {
        ComputeTransform(area.Size, out float scale, out float x, out float y);
        return (scale, area.Position + new Vector2(x, y));
    }

    internal Gen2NativePrefabCatalog.Projection? BattleProjection(Rect2 area)
    {
        if (_nativeHost == null || _nativeMain == null) return null;
        var p = _nativeHost.MakeProjection(_nativeMain, area.Size);
        return p with { Origin = area.Position + p.Origin };
    }

    /// <summary>计算 Spine 世界坐标到 SubViewport 像素坐标的仿射缩放与偏移。</summary>
    private void ComputeTransform(Vector2 vpSize, out float scale, out float offsetX, out float offsetY)
    {
        if (_isGen1 && _medallionFraming && _gen1Prefab?.FrontMecanim != null)
        {
            // Authored Gen1 local battle plane, adapted to our existing medallion shape.
            // All 380 real SkeletonDataAsset scales are .01. The native mask sprite
            // is 1024px at PPU=100, local .46; visible normal alpha height is 815px.
            // This is intentionally a flat custom-board projection, not Unity's 3D camera.
            var front = _gen1Prefab.FrontMecanim;
            bool foe = _invertArchVertically;
            float maskH = _skelBaseName == "class_3304" ? 4.0802f : 3.749f;
            float maskW = _skelBaseName == "class_3304" ? 4.2872f : 4.0572f;
            float maskCenterY = _skelBaseName == "class_3304" ? .0989f : .0667f;
            // The original Unity tilted camera is absent: calibrate one common custom-frame close-up, not per-model fits.
            // One close-up calibration for all Gen1 skins. Preserve each exact prefab ratio and common front/back projection. 
            float px = MathF.Min(vpSize.X/maskW,vpSize.Y/maskH)*4.18f;
            float rootScale = foe && !_flipX ? 1f : 1.003125f;
            float rootY = foe ? -.36f : -.02f;
            var local = _gen1OpponentReverse ? new Vector3(0,-.2f,0) : front.Position;
            float mirror = _flipX ? -.934f : foe ? .934f : 1f;
            float rotationSign = _gen1OpponentReverse ? -1f : 1f;
            float centerY = foe ? .04f-maskCenterY : .12f+maskCenterY;
            scale = px*.01f*MathF.Abs(front.Scale.X)*rootScale;
            offsetX = vpSize.X*.5f + local.X*rootScale*mirror*rotationSign*px;
            offsetY = vpSize.Y*.5f - (rootY+local.Y*rootScale*rotationSign-centerY)*px;
            // Our flat custom arch has a different camera than Unity. Measured on both seats; lift the shared camera, not individual skeletons.
            offsetY -= vpSize.Y*(foe?.29f:.16f);
            return;
        }
        if (_medallionFraming)
        {
            // 勋章半身特写：基于去武器/去特效的核心躯干尺寸定缩放，并以头部骨骼 X/Y 精准居中对焦，
            // 彻底解决单侧长矛（如菲琳 class_1204）或大翅膀/隐藏特效把人物推偏的问题。
            float refW = _bodyBoundsW;
            float refH = _bodyBoundsH;
            float topY = _bodyBoundsY + refH;
            float focusH = MathF.Max(refH * 0.48f, 120f);
            float focusW = MathF.Max(refW * 0.68f, 120f);
            scale = MathF.Min(vpSize.X / focusW, vpSize.Y / focusH);

            float anchorX = _hasHeadAnchor ? _headX : (_bodyBoundsX + refW * 0.5f);
            float focusCenterY;
            if (_hasHeadAnchor && _headY >= _bodyBoundsY + refH * 0.15f)
            {
                // 将头部骨骼置于拱框上部约 40% 处；若头顶有发饰/帽子则适度下移避裁切，
                // 但严格限制头部不超过拱框中线下方（<= 56%），防止超大光环/长冠把人脸挤出框底
                float desiredCenterY = _headY - (vpSize.Y * 0.10f) / scale;
                float minCenterYForTop = topY - (vpSize.Y * 0.46f) / scale;
                float maxCenterYForHead = _headY + (vpSize.Y * 0.06f) / scale;
                focusCenterY = MathF.Min(MathF.Max(desiredCenterY, minCenterYForTop), maxCenterYForHead);
            }
            else
            {
                focusCenterY = topY - focusH * 0.48f;
            }

            offsetX = vpSize.X * 0.5f - anchorX * scale;
            offsetY = vpSize.Y * 0.5f + focusCenterY * scale;
        }
        else
        {
            // 全身预览窗口：使用去隐藏特效后的主体包围盒，并在严重不对称武器场景下适度向头部居中收敛
            float padW = MathF.Max(_boundsW * 1.08f, 120f);
            float padH = MathF.Max(_boundsH * 1.08f, 120f);
            scale = MathF.Min(vpSize.X / padW, vpSize.Y / padH);

            float coreCx = _boundsX + _boundsW * 0.5f;
            float cx = _hasHeadAnchor ? Mathf.Lerp(coreCx, _headX, 0.55f) : coreCx;
            float cy = _boundsY + _boundsH * 0.5f;
            offsetX = vpSize.X * 0.5f - cx * scale;
            offsetY = vpSize.Y * 0.5f + cy * scale;
        }
    }

    /// <summary>
    /// 使用按混合模式分槽的子 CanvasItem 节点池高效绘制全部可见 Spine Slot，
    /// 支持 RegionAttachment、MeshAttachment、ClippingAttachment 及 Premultiplied Alpha。
    /// </summary>
    private sealed partial class SpineRenderNode : Node2D
    {
        private readonly SpineViewportWidget _owner;
        private readonly bool _isBack;
        private readonly SkeletonClipping _clipper = new();
        private readonly List<SlotBatchNode> _batchPool = new();
        private float[] _worldVerts = new float[1024];

        private static readonly int[] QuadTriangles = { 0, 1, 2, 2, 3, 0 };

        public SpineRenderNode(SpineViewportWidget owner,bool isBack=false) { _owner=owner; _isBack=isBack; }

        public void SyncAndQueueRedraw()
        {
            var skel = _isBack ? _owner._backSkeleton : _owner._skeleton;
            if (skel == null || _owner._mainViewport == null) return;

            Vector2 vpSize = _owner._mainViewport.Size;
            _owner.ComputeTransform(vpSize, out float scale, out float offX, out float offY);
            if (_isBack) scale *= _owner._backScale;
            var rig=_isBack?_owner._nativeBack:_owner._nativeMain;
            var host=_owner._nativeHost;
            Gen2NativePrefabCatalog.Projection? native=rig!=null&&host!=null?host.MakeProjection(rig,vpSize):null;
            // Original opponent host projection drops the face about 50px in our custom 720p arch. Correct only the common foe camera, on BOTH rigs; ally is already aligned.
            if(native.HasValue && _owner._invertArchVertically) native=native.Value with { Origin=native.Value.Origin-new Vector2(0f,vpSize.Y*.31f) };
            Vector2 Map(float x,float y)=>native?.Map(x,y)??new Vector2(offX+x*scale,offY-y*scale);

            int usedBatches = 0;
            SlotBatchNode curBatch = null;
            Texture2D curTex = null;
            BlendMode curBlend = BlendMode.Normal;
            bool curPma = true;
            bool curHasDark = false;
            Color curDark = Colors.Black;

            _clipper.ClipEnd();
            var drawOrder = skel.DrawOrder;
            int slotCount = drawOrder.Count;

            for (int i = 0; i < slotCount; i++)
            {
                var slot = drawOrder.Items[i];
                if (!slot.Bone.Active)
                {
                    _clipper.ClipEnd(slot);
                    continue;
                }

                var att = slot.Attachment;
                if (att == null)
                {
                    _clipper.ClipEnd(slot);
                    continue;
                }

                if (att is ClippingAttachment clip)
                {
                    if (_isBack ? _owner._backUseClipping : _owner._mainUseClipping) _clipper.ClipStart(slot, clip);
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
                    var atlasRegion = region.Region as AtlasRegion;
                    tex = atlasRegion?.page?.rendererObject as Texture2D;
                    if (tex == null) { _clipper.ClipEnd(slot); continue; }
                    pma = atlasRegion.page.pma;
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
                    var atlasRegion = mesh.Region as AtlasRegion;
                    tex = atlasRegion?.page?.rendererObject as Texture2D;
                    if (tex == null) { _clipper.ClipEnd(slot); continue; }
                    pma = atlasRegion.page.pma;
                    uvs = mesh.UVs;
                    triangles = mesh.Triangles;
                    r = mesh.R; g = mesh.G; b = mesh.B; a = mesh.A;
                }
                else
                {
                    _clipper.ClipEnd(slot);
                    continue;
                }

                float finalA = skel.A * slot.A * a;
                if (finalA <= 0.002f)
                {
                    _clipper.ClipEnd(slot);
                    continue;
                }

                float finalR = skel.R * slot.R * r;
                float finalG = skel.G * slot.G * g;
                float finalB = skel.B * slot.B * b;

                var blend = slot.Data.BlendMode;
                // 严格按 Spine 4.2 PMA 规范构造顶点色（无任何除法爆炸）：
                //   PMA Normal   : (r*a, g*a, b*a, a)   配合 blend_premul_alpha
                //   PMA Additive : (r*a, g*a, b*a, 0.0) 配合 blend_premul_alpha -> src.rgb + dst
                //   Non-PMA      : (r, g, b, a)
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

                // 若贴图、混合模式或双色着色变化，切换到下一个批次节点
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

            for (int i = 0; i < _batchPool.Count; i++)
            {
                var bNode = _batchPool[i];
                bool active = i < usedBatches && bNode.Indices.Count >= 3;
                bNode.Visible = active;
                if (active)
                {
                    bNode.ZIndex = i;
                    bNode.QueueRedraw();
                }
            }
        }

        private void EnsureVerts(int needed)
        {
            if (_worldVerts.Length < needed)
                _worldVerts = new float[Math.Max(needed, _worldVerts.Length * 2)];
        }

        private SlotBatchNode GetOrCreateBatch(int index, Texture2D tex, BlendMode blend, bool pma, bool hasDark, Color darkCol)
        {
            SlotBatchNode node;
            if (index < _batchPool.Count)
            {
                node = _batchPool[index];
            }
            else
            {
                node = new SlotBatchNode();
                AddChild(node);
                _batchPool.Add(node);
            }
            node.Reset(tex, blend, pma, hasDark, darkCol);
            return node;
        }
    }

    private sealed partial class SlotBatchNode : Node2D
    {
        public readonly List<Vector2> Points = new(256);
        public readonly List<Vector2> Uvs = new(256);
        public readonly List<Color> Colors = new(256);
        public readonly List<int> Indices = new(512);

        private Texture2D _texture;
        private BlendMode _appliedBlend = (BlendMode)(-1);
        private bool _appliedPma;
        private bool _appliedHasDark;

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
            // 复用定长数组，顶点/索引数不变时零堆分配，大幅降低录屏期间 GC 压力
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
                    // PMA Additive / Screen 在 blend_premul_alpha 下配合 vertColor.a=0 即为精确 src.rgb + dst
                    BlendMode.Multiply => new ShaderMaterial { Shader = GetPmaMulShader() },
                    _ => new ShaderMaterial { Shader = GetPmaNormalShader() },
                };
            }

            return blend switch
            {
                BlendMode.Additive => new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
                BlendMode.Multiply => StraightMultiplyMaterial(),
                BlendMode.Screen => new CanvasItemMaterial { BlendMode = CanvasItemMaterial.BlendModeEnum.Add },
                _ => null,
            };
        }
    }

    private sealed class GodotSpineTextureLoader : TextureLoader
    {
        public void Load(AtlasPage page, string path)
        {
            if (!File.Exists(path)) return;
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                using var img = new Image();
                if (img.LoadPngFromBuffer(bytes) != Error.Ok) return;
                // PMA 贴图不在预乘空间生成 mipmap，避免缩小采样产生黑边/偏暗
                if (!page.pma) img.GenerateMipmaps();
                var tex = ImageTexture.CreateFromImage(img);
                page.rendererObject = tex;
                page.width = img.GetWidth();
                page.height = img.GetHeight();
            }
            catch (Exception ex)
            {
                GD.PushWarning($"[Spine] 贴图加载失败 ({path}): {ex.Message}");
            }
        }

        public void Unload(object texture)
        {
            if (texture is ImageTexture it)
                it.Dispose();
        }
    }

    private static Shader _pmaDisplayShader;
    private static Shader _spineArchClipShader;

    private static Shader GetPmaNormalShader() => _pmaNormalShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_premul_alpha, unshaded;
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                // 精确 Spine PMA 混合：不做 rgb/a 除法，零极低 alpha 色块爆炸，零 rgb² 变黑！
                COLOR = texture(TEXTURE, UV) * v_color;
            }
            """
    };

    private static Shader GetPmaTintBlackShader() => _pmaTintBlackShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_premul_alpha, unshaded;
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
                COLOR = vec4(light + dark, t.a * v_color.a);
            }
            """
    };

    // The separate RGB and alpha atlases contain colour outside the mask.
    // With blend_mul, transparent pixels must multiply the destination by
    // white. COLOR in fragment already includes both slot and texture alpha.
    private static Shader _straightMultiply;
    internal static ShaderMaterial StraightMultiplyMaterial() => new()
    {
        Shader = _straightMultiply ??= new Shader
        {
            Code = """
                shader_type canvas_item;
                render_mode blend_mul, unshaded;
                void fragment() {
                    COLOR = vec4(mix(vec3(1.0), COLOR.rgb, COLOR.a), 1.0);
                }
                """
        }
    };

    private static Shader GetPmaMulShader() => _pmaMulShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_mul, unshaded;
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                vec4 t = texture(TEXTURE, UV);
                vec3 rgb = t.a > 0.001 ? clamp(t.rgb / t.a, 0.0, 1.0) : vec3(1.0);
                float a = clamp(t.a * v_color.a, 0.0, 1.0);
                COLOR = vec4(mix(vec3(1.0), rgb * v_color.rgb, a), 1.0);
            }
            """
    };

    private static Shader GetPmaDisplayShader() => _pmaDisplayShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_premul_alpha, unshaded;
            void fragment() {
                // SubViewport 离屏渲染输出已是 PMA，直接透传防止二次预乘黑边
                COLOR = texture(TEXTURE, UV);
            }
            """
    };

    private static Shader GetSpineArchClipShader() => _spineArchClipShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_premul_alpha, unshaded;
            uniform bool invert_y = false;
            void fragment() {
                vec4 c = texture(TEXTURE, UV);
                // 严格对齐 LeaderMedallionWidget 内拱 7 顶点多边形（_portraitView 局部尺寸 138×100）：
                // 顶点（右半边，以中线 sx=0 为对称轴，单位=局部像素）：
                //   顶峰 (0.0, 0.32) -> 上肩 (46.2944, 11.36) -> 侧肩 (68.08, 38.96) -> 底角 (68.08, 99.68)
                float sx = abs(UV.x - 0.5) * 138.0;
                float sy = (invert_y ? (1.0 - UV.y) : UV.y) * 100.0;
                float sd_side   = sx - 68.08;
                float sd_bot    = sy - 99.68;
                float sd_slope1 = dot(vec2(sx, sy - 0.32), vec2(0.231969, -0.972723));
                float sd_slope2 = dot(vec2(sx - 46.2944, sy - 11.36), vec2(0.784936, -0.619576));
                float sd = max(max(sd_side, sd_bot), max(sd_slope1, sd_slope2));
                float mask = 1.0 - smoothstep(-0.7, 0.3, sd);
                // PMA 下裁切透明必须同步乘 rgb 与 a
                COLOR = c * mask;
            }
            """
    };
}
