using System;
using Godot;
using ShadowverseFan.Ui.Spine;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// 统一的主战角色视图组件：
///   · 若所选主战已配置 Live2D 模型（如罗赛尔）且 Cubism Core 可用，则渲染实时 Live2D（待机呼吸/眨眼/物理/视线跟随）；
///   · 若尚未制作 Live2D 或运行时不可用，则平滑回退到该角色的静态透明立绘；
///   · 若未选主战（characterId 为空），则保持隐藏，由外层显示默认职业纹章。
/// </summary>
public partial class LeaderPortraitView : Control
{
    public enum FramingMode
    {
        Medallion,  // 战斗主战拱形勋章（聚焦上半身/脸部，拱形裁剪）
        Preview,    // 选人/预览窗口（大半身/全身预览，不裁拱）
        Thumbnail,  // 小卡片头像缩略（静态立绘优先，零开销）
    }

    private string _currentId = "";
    private FramingMode _mode = FramingMode.Medallion;
    private bool _invertArchVertically;
    private bool _allowLive2D = true;

    private Live2DViewportWidget _live2D;
    private SpineViewportWidget _spine;
    private Control _staticHost;
    private TextureRect _staticRect;
    private int _ownerId = -1;
    private bool _returnAnimating; // Static portrait fallback only.
    private float _returnElapsed;
    private float _returnDuration = 0.52f;

    public event Action<string> OnExciteAnimationStarted;

    // Live2D moves the model inside its fixed arch. Only flat artwork slides the texture.
    public void PlayReturnFromBottom(float duration = 0.52f)
    {
        if (IsShowingSpine) return;
        if (IsShowingLive2D)
        {
            _returnAnimating = false;
            _live2D.TriggerEvolveReturnMotion(duration);
            return;
        }
        _returnDuration = MathF.Max(0.16f, duration);
        _returnElapsed = 0f;
        _returnAnimating = true;
        ApplyStaticReturn(0.95f, 0f);
        SetProcess(true);
    }

    public void ResetReturnVisual()
    {
        _returnAnimating = false;
        _returnElapsed = 0f;
        if (IsShowingLive2D) _live2D.CancelEvolveReturnMotion();
        ApplyStaticReturn(0f, 1f);
    }

    public override void _Process(double delta)
    {
        if (!_returnAnimating) return;
        _returnElapsed += Math.Clamp((float)delta, 0f, 0.06f);
        float u = Math.Clamp(_returnElapsed / _returnDuration, 0f, 1f);

        // 三段式弹性惯性升起：0..0.46 冲起并向上过冲(-0.075) → 0.46..0.78 惯性回落(+0.022) → 0.78..1.0 稳停归零
        float slideY;
        if (u < 0.46f)
        {
            float p = u / 0.46f;
            float ease = 1f - MathF.Pow(1f - p, 3f);
            slideY = Mathf.Lerp(0.95f, -0.075f, ease);
        }
        else if (u < 0.78f)
        {
            float p = (u - 0.46f) / 0.32f;
            float ease = p * p * (3f - 2f * p); // SmoothStep
            slideY = Mathf.Lerp(-0.075f, 0.022f, ease);
        }
        else
        {
            float p = (u - 0.78f) / 0.22f;
            float ease = p * p * (3f - 2f * p);
            slideY = Mathf.Lerp(0.022f, 0f, ease);
        }

        float fadeAlpha = Math.Clamp(u / 0.26f, 0f, 1f);
        ApplyStaticReturn(slideY, fadeAlpha);
        if (u >= 1f)
        {
            _returnAnimating = false;
            ApplyStaticReturn(0f, 1f);
        }
    }

    private void ApplyStaticReturn(float slideY, float fadeAlpha)
    {
        if (_staticRect != null && IsInstanceValid(_staticRect) && _staticRect.Material is ShaderMaterial sm)
        {
            // 静态立绘同样禁止向上过冲露底边黑缝
            sm.SetShaderParameter("slide_y", MathF.Max(0f, slideY));
            sm.SetShaderParameter("fade_alpha", fadeAlpha);
        }
    }

    public bool IsShowingPortrait { get; private set; }
    public bool IsShowingLive2D => _live2D != null && IsInstanceValid(_live2D) && _live2D.IsLoaded;
    public bool IsShowingSpine => _spine != null && IsInstanceValid(_spine) && _spine.IsLoaded;
    internal SpineViewportWidget BattleSpine => IsShowingSpine ? _spine : null;
    public string ActiveSpineIdleAnim => IsShowingSpine ? _spine.ActiveIdleAnimation : "";

    public void SetCharacter(string characterId, FramingMode mode, bool invertArchVertically = false,
        bool allowLive2D = true, int ownerId = -1)
    {
        string norm = characterId?.Trim() ?? "";
        if (string.Equals(_currentId, norm, StringComparison.OrdinalIgnoreCase)
            && _ownerId == ownerId
            && _mode == mode
            && _invertArchVertically == invertArchVertically
            && _allowLive2D == allowLive2D
            && (IsShowingPortrait || string.IsNullOrEmpty(norm)))
        {
            return;
        }

        _currentId = norm;
        _ownerId = ownerId;
        _mode = mode;
        _invertArchVertically = invertArchVertically;
        _allowLive2D = allowLive2D;
        RebuildVisual();
    }

    public void TriggerTapReaction()
    {
        if (IsShowingLive2D)
            _live2D.TriggerTapReaction();
        else if (IsShowingSpine)
            _spine.TriggerTapReaction();
    }

    public float PlayInPlaceEvolveMotion(bool isEnemy, int evoIndex)
    {
        if (IsShowingSpine)
            return _spine.PlayInPlaceEvolveMotion(isEnemy, evoIndex);
        if (IsShowingLive2D)
            _live2D.TriggerTapReaction();
        return 0f;
    }

    internal float PlayGen1Request(Gen1LeaderMotionPolicy.MotionRequest request,bool commitEvolved)
        => IsShowingSpine ? _spine.PlayGen1Request(request,commitEvolved) : 0f;

    internal void MarkGen1SkinEvolved()
    {
        if(IsShowingSpine)_spine.MarkGen1SkinEvolved();
    }

    private void ClearChildren()
    {
        _returnAnimating = false;
        if (_live2D != null && IsInstanceValid(_live2D))
        {
            _live2D.UnloadModel();
            _live2D.QueueFree();
        }
        _live2D = null;

        if (_spine != null && IsInstanceValid(_spine))
        {
            _spine.UnloadModel();
            _spine.QueueFree();
        }
        _spine = null;

        if (_staticHost != null && IsInstanceValid(_staticHost))
            _staticHost.QueueFree();
        _staticHost = null;
        _staticRect = null;
        IsShowingPortrait = false;
    }

    private void RebuildVisual()
    {
        ClearChildren();
        MouseFilter = MouseFilterEnum.Ignore;
        ClipContents = true;

        var def = LeaderPortraitRegistry.Find(_currentId);
        if (def == null)
        {
            Visible = false;
            return;
        }

        Visible = true;

        // 1) 若允许 Live2D 且该角色有可用模型，优先加载 Live2D
        bool tryLive2D = _allowLive2D && _mode != FramingMode.Thumbnail && def.HasLive2DModel;
        if (tryLive2D)
        {
            string modelPath = LeaderPortraitRegistry.ResolveLive2DModelPath(def.Id);
            if (!string.IsNullOrEmpty(modelPath))
            {
                var widget = new Live2DViewportWidget();
                widget.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
                widget.MouseFilter = MouseFilterEnum.Ignore;

                if (_mode == FramingMode.Medallion)
                {
                    // 严格匹配 _portraitView 宽高比 138:100 = 1.38:1（690×500，2× 超采样），确保拱形裁剪 UV 1:1 零错位且线稿纤毫毕现
                    widget.ConfigureFraming(
                        new Vector2I(690, 500),
                        def.MedallionZoom,
                        def.MedallionOffsetY,
                        clipToArch: true,
                        invertArchVertically: _invertArchVertically,
                        mouseLookEnabled: true,
                        targetFps: 30f);
                }
                else
                {
                    widget.ConfigureFraming(
                        new Vector2I(448, 560),
                        def.PreviewZoom,
                        def.PreviewOffsetY,
                        clipToArch: false,
                        invertArchVertically: false,
                        mouseLookEnabled: true,
                        targetFps: 45f);
                }

                AddChild(widget);
                if (widget.LoadModel(modelPath))
                {
                    _live2D = widget;
                    IsShowingPortrait = true;
                    return;
                }
                widget.QueueFree();
            }
        }

        // 2) 若该角色配置了 Spine 4.2 模型，优先加载 Spine 实时渲染
        bool trySpine = _allowLive2D && _mode != FramingMode.Thumbnail && def.HasSpineModel;
        if (trySpine)
        {
            var spWidget = new SpineViewportWidget();
            spWidget.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            spWidget.MouseFilter = MouseFilterEnum.Ignore;
            spWidget.OnExciteAnimationStarted += id => OnExciteAnimationStarted?.Invoke(id);

            if (_mode == FramingMode.Medallion)
            {
                // 严格匹配 _portraitView 宽高比 138:100 = 1.38:1（690×500，2× 超采样），确保拱形裁剪 UV 1:1 零错位且线稿纤毫毕现
                spWidget.ConfigureFraming(
                    new Vector2I(690, 500),
                    medallionFraming: true,
                    clipToArch: true,
                    invertArchVertically: _invertArchVertically,
                    targetFps: 30f);
            }
            else
            {
                spWidget.ConfigureFraming(
                    new Vector2I(448, 560),
                    medallionFraming: false,
                    clipToArch: false,
                    invertArchVertically: false,
                    targetFps: 45f);
            }

            AddChild(spWidget);
            bool foe = _mode == FramingMode.Medallion && _invertArchVertically;
            if (foe && SpineLeaderCatalog.OpponentModel(def.Id) is { } basis
                && LeaderPortraitRegistry.Find(basis.Id) is { HasSpineModel: true } opponent)
            {
                GD.Print($"[leader-motion] role=enemy variant={def.Id} base={basis.Id} missing=b");
                def = opponent;
            }
            bool flipGen1 = def.IsGen1Spine && foe && def.BattleSkinReverse;
            if (spWidget.LoadModel(def.SpineSkelPath, def.SpineAtlasPath, isGen1: def.IsGen1Spine,
                flipX: flipGen1, isGen1EvolveSkin: def.IsEvolveSkin,
                initialSkin: def.IsGen1Spine ? def.Gen1InitialSkinName : null,
                backSkelPath: def.SpineBgSkelPath, backAtlasPath: def.SpineBgAtlasPath,
                gen1OpponentReverse: def.IsGen1Spine && foe && def.IsOpponentReverse,
                gen1Prefab: def.Gen1BattlePrefab))
            {
                _spine = spWidget;
                IsShowingPortrait = true;
                return;
            }
            spWidget.QueueFree();
        }

        // 3) 平滑回退到静态立绘
        var tex = LeaderPortraitRegistry.GetStaticPortrait(def.Id);
        if (tex == null)
        {
            Visible = false;
            return;
        }

        _staticHost = new Control
        {
            ClipContents = true,
            MouseFilter = MouseFilterEnum.Ignore,
        };
        _staticHost.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        AddChild(_staticHost);

        _staticRect = new TextureRect
        {
            Texture = tex,
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = _mode == FramingMode.Preview
                ? TextureRect.StretchModeEnum.KeepAspectCentered
                : (_mode == FramingMode.Medallion
                    ? TextureRect.StretchModeEnum.Scale
                    : TextureRect.StretchModeEnum.KeepAspectCovered),
            MouseFilter = MouseFilterEnum.Ignore,
        };

        if (_mode == FramingMode.Medallion)
        {
            // 静态立绘在勋章框内放大并聚焦上半身/脸部，使用 Scale 保持 UV∈[0,1]×[0,1] 与 7 顶点拱形严丝合缝
            _staticRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            var mat = new ShaderMaterial { Shader = GetStaticArchPortraitShader() };
            mat.SetShaderParameter("invert_y", _invertArchVertically);
            mat.SetShaderParameter("zoom", def.StaticZoom);
            mat.SetShaderParameter("focus_y", def.StaticFocusY);
            mat.SetShaderParameter("tex_aspect", (float)tex.GetWidth() / MathF.Max(1f, tex.GetHeight()));
            _staticRect.Material = mat;
        }
        else if (_mode == FramingMode.Thumbnail)
        {
            _staticRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            var mat = new ShaderMaterial { Shader = GetStaticThumbPortraitShader() };
            mat.SetShaderParameter("zoom", 1.35f);
            mat.SetShaderParameter("focus_y", 0.14f);
            _staticRect.Material = mat;
        }
        else
        {
            _staticRect.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }

        _staticHost.AddChild(_staticRect);
        IsShowingPortrait = true;
    }

    private static Shader _staticArchShader;
    private static Shader _staticThumbShader;

    private static Shader GetStaticArchPortraitShader() => _staticArchShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode unshaded;
            uniform bool invert_y = false;
            uniform float zoom = 1.40;
            uniform float focus_y = 0.15;
            uniform float tex_aspect = 1.0;
            uniform float slide_y = 0.0;
            uniform float fade_alpha = 1.0;
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                vec2 uv = UV;
                float dir = invert_y ? -1.0 : 1.0;
                float shifted_y = uv.y - dir * slide_y;
                // 在 138:100 (1.38) 框内按贴图真实宽高比等比取样，聚焦角色头部/上半身，零拉伸变形
                float span_x = 1.0 / max(zoom, 0.5);
                float span_y = span_x * (tex_aspect / 1.38);
                vec4 c = vec4(0.0);
                if (shifted_y >= 0.0 && shifted_y <= 1.0) {
                    vec2 sample_uv = vec2(
                        0.5 + (uv.x - 0.5) * span_x,
                        clamp(focus_y * 0.25 + shifted_y * span_y, 0.0, 1.0)
                    );
                    if (sample_uv.x >= 0.0 && sample_uv.x <= 1.0 && sample_uv.y >= 0.0 && sample_uv.y <= 1.0) {
                        c = texture(TEXTURE, sample_uv) * v_color;
                    }
                }
                // 严格对齐 LeaderMedallionWidget 内拱 7 顶点多边形（138×100 局部像素空间）
                float sx = abs(UV.x - 0.5) * 138.0;
                float sy = (invert_y ? (1.0 - UV.y) : UV.y) * 100.0;
                float sd_side   = sx - 68.08;
                float sd_bot    = sy - 99.68;
                float sd_slope1 = dot(vec2(sx, sy - 0.32), vec2(0.231969, -0.972723));
                float sd_slope2 = dot(vec2(sx - 46.2944, sy - 11.36), vec2(0.784936, -0.619576));
                float sd = max(max(sd_side, sd_bot), max(sd_slope1, sd_slope2));
                float mask = 1.0 - smoothstep(-0.7, 0.3, sd);
                c.a *= mask * fade_alpha;
                COLOR = c;
            }
            """
    };

    private static Shader GetStaticThumbPortraitShader() => _staticThumbShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode unshaded;
            uniform float zoom = 1.35;
            uniform float focus_y = 0.14;
            varying vec4 v_color;
            void vertex() {
                v_color = COLOR;
            }
            void fragment() {
                float span = 1.0 / max(zoom, 0.5);
                vec2 sample_uv = vec2(
                    0.5 + (UV.x - 0.5) * span,
                    clamp(focus_y + UV.y * span * 0.80, 0.0, 1.0)
                );
                if (sample_uv.x >= 0.0 && sample_uv.x <= 1.0 && sample_uv.y >= 0.0 && sample_uv.y <= 1.0) {
                    COLOR = texture(TEXTURE, sample_uv) * v_color;
                } else {
                    COLOR = vec4(0.0);
                }
            }
            """
    };
}
