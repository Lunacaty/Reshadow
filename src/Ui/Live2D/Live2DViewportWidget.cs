using System;
using System.Collections.Generic;
using Godot;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// Godot 4.7 原生 Live2D 渲染控件：
///   · 在内部透明 SubViewport 中实时渲染 CubismModelInstance（支持 Normal / Additive / Multiplicative 混合与 Clipping Mask 遮罩）
///   · 外部以 TextureRect 显示离屏 ViewportTexture，可选启用拱形裁剪 Shader（适配 LeaderMedallionWidget）
///   · 离开场景树时自动释放非托管 Cubism 内存
/// </summary>
public partial class Live2DViewportWidget : Control
{
    private CubismModelInstance _model;
    private SubViewport _mainViewport;
    private TextureRect _displayRect;
    private readonly List<DrawableCanvasNode> _drawableNodes = new();
    private int[] _sortedOrderIndices;
    private readonly Dictionary<string, MaskGroup> _maskGroups = new(StringComparer.Ordinal);

    private Vector2I _renderResolution = new(384, 384);
    private float _zoom = 1.15f;
    private float _offsetY = 0.08f;
    private LeaderReturnMotion _returnMotion;
    private bool _forcePose = true;
    private bool _clipToArch;
    private bool _invertArchVertically;
    private bool _mouseLookEnabled = true;
    private float _targetStep = 1f / 30f;
    private float _frameAccum;
    private static Shader _maskNormalShader;
    private static Shader _maskAddShader;
    private static Shader _maskMulShader;
    private static Shader _archClipShader;

    public bool IsLoaded => _model is { IsValid: true };
    public Image CaptureViewportImage()
        => _mainViewport != null && IsInstanceValid(_mainViewport) ? _mainViewport.GetTexture()?.GetImage() : null;

    public void ConfigureFraming(Vector2I resolution, float zoom, float offsetY,
                                 bool clipToArch = false, bool invertArchVertically = false,
                                 bool mouseLookEnabled = true, float targetFps = 30f)
    {
        _renderResolution = new Vector2I(Math.Max(64, resolution.X), Math.Max(64, resolution.Y));
        _zoom = zoom;
        _offsetY = offsetY;
        _clipToArch = clipToArch;
        _invertArchVertically = invertArchVertically;
        _mouseLookEnabled = mouseLookEnabled;
        _targetStep = 1f / Math.Clamp(targetFps, 15f, 60f);

        if (_mainViewport != null && IsInstanceValid(_mainViewport))
            _mainViewport.Size = _renderResolution;
        var maskSize = new Vector2I(Math.Max(64, _renderResolution.X / 2), Math.Max(64, _renderResolution.Y / 2));
        foreach (var mg in _maskGroups.Values)
        {
            if (mg.Viewport != null && IsInstanceValid(mg.Viewport))
                mg.Viewport.Size = maskSize;
        }
        foreach (var node in _drawableNodes)
        {
            if (node != null && IsInstanceValid(node) && node.Material is ShaderMaterial sm)
                sm.SetShaderParameter("vp_size", (Vector2)_renderResolution);
        }
        ApplyDisplayMaterial();
    }

    public bool LoadModel(string model3JsonPath)
    {
        UnloadModel();
        var inst = CubismModelInstance.TryLoad(model3JsonPath);
        if (inst == null) return false;
        _model = inst;
        _returnMotion = new LeaderReturnMotion(model3JsonPath);
        _forcePose = true;
        _frameAccum = 0f;
        BuildSceneGraph();
        return true;
    }

    public void UnloadModel()
    {
        foreach (var mg in _maskGroups.Values)
        {
            if (mg.Viewport != null && IsInstanceValid(mg.Viewport))
                mg.Viewport.QueueFree();
        }
        _maskGroups.Clear();
        _drawableNodes.Clear();

        if (_mainViewport != null && IsInstanceValid(_mainViewport))
        {
            _mainViewport.QueueFree();
            _mainViewport = null;
        }
        if (_displayRect != null && IsInstanceValid(_displayRect))
        {
            _displayRect.QueueFree();
            _displayRect = null;
        }

        _model?.Dispose();
        _model = null;
        _returnMotion = null;
    }

    public void TriggerTapReaction() => _model?.TriggerTapReaction();

    public void TriggerEvolveReturnMotion(float duration = 0.52f)
    {
        if (!IsLoaded) return;
        _returnMotion.Begin(duration);
        _model.PrepareForReturn(_returnMotion.Duration);
        _frameAccum = 0f;
        _forcePose = true;
        // Do not show the cached pre-cut-in texture before the first pose.
        _displayRect.Visible = false;
    }

    public void CancelEvolveReturnMotion()
    {
        if (_returnMotion?.Active != true) return;
        _returnMotion.Cancel();
        _displayRect.Visible = true;
        _forcePose = true;
    }
    public override void _ExitTree()
    {
        UnloadModel();
        base._ExitTree();
    }

    private unsafe void BuildSceneGraph()
    {
        if (!IsLoaded) return;

        MouseFilter = MouseFilterEnum.Ignore;

        _mainViewport = new SubViewport
        {
            Size = _renderResolution,
            TransparentBg = true,
            RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
            Msaa2D = Viewport.Msaa.Msaa4X,
            CanvasItemDefaultTextureFilter = Viewport.DefaultCanvasItemTextureFilter.LinearWithMipmaps,
        };
        AddChild(_mainViewport);

        int count = _model.DrawableCount;
        int* maskCounts = CubismCoreNative.csmGetDrawableMaskCounts(_model.ModelPtr);
        int** masks = CubismCoreNative.csmGetDrawableMasks(_model.ModelPtr);
        byte* constFlags = CubismCoreNative.csmGetDrawableConstantFlags(_model.ModelPtr);

        // 先为每组唯一 Clipping Mask 创建共享离屏遮罩 SubViewport
        for (int i = 0; i < count; i++)
        {
            int mc = maskCounts[i];
            if (mc <= 0) continue;

            int[] maskIds = new int[mc];
            for (int k = 0; k < mc; k++) maskIds[k] = masks[i][k];
            Array.Sort(maskIds);
            string key = string.Join(",", maskIds);

            if (!_maskGroups.ContainsKey(key))
            {
                var maskVp = new SubViewport
                {
                    Size = new Vector2I(Math.Max(64, _renderResolution.X / 2), Math.Max(64, _renderResolution.Y / 2)),
                    TransparentBg = true,
                    RenderTargetUpdateMode = SubViewport.UpdateMode.Once,
                    Msaa2D = Viewport.Msaa.Disabled,
                };
                // Child viewports render before their parent. Otherwise the iris can be
                // clipped by the previous frame's eyelid during fast vertical movement.
                _mainViewport.AddChild(maskVp);

                var group = new MaskGroup { Viewport = maskVp, MaskDrawableIndices = maskIds };
                foreach (int mid in maskIds)
                {
                    // 遮罩通道必须强制按不透明绘制（Cubism 官方规范：纯遮罩 ArtMesh 在主通道常为 opacity=0）
                    var mNode = new DrawableCanvasNode(_model, mid, maskVp, this, isMaskPass: true);
                    maskVp.AddChild(mNode);
                    group.Nodes.Add(mNode);
                }
                _maskGroups[key] = group;
            }
        }

        // 再为所有 Drawable 创建主渲染节点
        for (int i = 0; i < count; i++)
        {
            var node = new DrawableCanvasNode(_model, i, _mainViewport, this)
            {
                TextureFilter = TextureFilterEnum.LinearWithMipmapsAnisotropic
            };
            byte cf = constFlags[i];
            bool isAdd = (cf & CubismCoreNative.BlendAdditive) != 0;
            bool isMul = (cf & CubismCoreNative.BlendMultiplicative) != 0;
            bool isInvMask = (cf & CubismCoreNative.IsInvertedMask) != 0;

            int mc = maskCounts[i];
            if (mc > 0)
            {
                int[] maskIds = new int[mc];
                for (int k = 0; k < mc; k++) maskIds[k] = masks[i][k];
                Array.Sort(maskIds);
                string key = string.Join(",", maskIds);

                if (_maskGroups.TryGetValue(key, out var group))
                {
                    var sm = new ShaderMaterial
                    {
                        Shader = isAdd ? GetMaskAddShader()
                               : isMul ? GetMaskMulShader()
                               : GetMaskNormalShader()
                    };
                    sm.SetShaderParameter("mask_tex", group.Viewport.GetTexture());
                    sm.SetShaderParameter("invert_mask", isInvMask);
                    sm.SetShaderParameter("vp_size", (Vector2)_renderResolution);
                    node.Material = sm;
                }
            }
            else if (isAdd || isMul)
            {
                var cm = new CanvasItemMaterial
                {
                    BlendMode = isAdd
                        ? CanvasItemMaterial.BlendModeEnum.Add
                        : CanvasItemMaterial.BlendModeEnum.Mul,
                };
                node.Material = cm;
            }

            _mainViewport.AddChild(node);
            _drawableNodes.Add(node);
        }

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
            var mat = new ShaderMaterial { Shader = GetArchClipShader() };
            mat.SetShaderParameter("invert_y", _invertArchVertically);
            _displayRect.Material = mat;
        }
        else
        {
            _displayRect.Material = null;
        }
    }

    public override unsafe void _Process(double delta)
    {
        if (!IsLoaded) return;
        if (!IsVisibleInTree())
        {
            if (_mainViewport != null && IsInstanceValid(_mainViewport))
                _mainViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            foreach (var mg in _maskGroups.Values)
                if (mg.Viewport != null && IsInstanceValid(mg.Viewport))
                    mg.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Disabled;
            return;
        }

        // A forced redraw must not advance the simulation by a fictitious timestep.
        // During a return the root, native pose and both mask passes run on the same clock.
        _frameAccum += (float)Math.Max(delta, 0.0);
        if (!_forcePose && !_returnMotion.Active && _frameAccum + 1e-6f < _targetStep) return;
        float stepDt = _frameAccum;
        _frameAccum = 0f;
        _forcePose = false;
        if (_returnMotion.Active) _returnMotion.Advance(stepDt);
        // 柔和鼠标视线跟随（仅当光标位于窗口内时）
        if (_mouseLookEnabled)
        {
            var vp = GetViewport();
            if (vp != null)
            {
                Vector2 mPos = vp.GetMousePosition();
                Rect2 gr = GetGlobalRect();
                Vector2 center = gr.Position + gr.Size * 0.5f;
                Vector2 vpSize = vp.GetVisibleRect().Size;
                float scaleX = MathF.Max(220f, vpSize.X * 0.35f);
                float scaleY = MathF.Max(180f, vpSize.Y * 0.35f);
                float nx = Math.Clamp((mPos.X - center.X) / scaleX, -1f, 1f);
                float ny = Math.Clamp((center.Y - mPos.Y) / scaleY, -1f, 1f);
                _model.SetLookTarget(nx * 0.65f, ny * 0.55f);
            }
        }

        _model.Update(stepDt, _returnMotion.Active ? _returnMotion : null);
        _displayRect.Visible = true;

        // 按需单帧触发遮罩与主离屏 SubViewport 更新
        foreach (var mg in _maskGroups.Values)
        {
            if (mg.Viewport != null && IsInstanceValid(mg.Viewport))
                mg.Viewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;
            foreach (var mn in mg.Nodes)
                mn.QueueRedraw();
        }
        if (_mainViewport != null && IsInstanceValid(_mainViewport))
            _mainViewport.RenderTargetUpdateMode = SubViewport.UpdateMode.Once;

        // 按 (renderOrder, drawableIndex) 稳定双键排序分配严格递增的 ZIndex，杜绝同层 Z-fighting 闪烁
        int* renderOrders = CubismCoreNative.csmGetDrawableRenderOrders(_model.ModelPtr);
        byte* dynFlags = CubismCoreNative.csmGetDrawableDynamicFlags(_model.ModelPtr);
        float* opacities = CubismCoreNative.csmGetDrawableOpacities(_model.ModelPtr);

        int n = _drawableNodes.Count;
        if (_sortedOrderIndices == null || _sortedOrderIndices.Length != n)
            _sortedOrderIndices = new int[n];
        for (int i = 0; i < n; i++) _sortedOrderIndices[i] = i;

        Array.Sort(_sortedOrderIndices, (a, b) =>
        {
            int cmp = renderOrders[a].CompareTo(renderOrders[b]);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        for (int rank = 0; rank < n; rank++)
        {
            int idx = _sortedOrderIndices[rank];
            var node = _drawableNodes[idx];
            bool visible = (dynFlags[idx] & CubismCoreNative.IsVisible) != 0 && opacities[idx] > 0.002f;
            node.Visible = visible;
            if (visible)
            {
                node.ZIndex = rank;
                node.QueueRedraw();
            }
        }
    }

    private sealed class MaskGroup
    {
        public SubViewport Viewport;
        public int[] MaskDrawableIndices;
        public readonly List<DrawableCanvasNode> Nodes = new();
    }

    /// <summary>单个 Drawable 的高效 GPU 三角形网格渲染节点。</summary>
    private sealed partial class DrawableCanvasNode : Node2D
    {
        private readonly CubismModelInstance _model;
        private readonly int _drawableIndex;
        private readonly SubViewport _ownerViewport;
        private readonly Live2DViewportWidget _widget;
        private readonly bool _isMaskPass;

        private int[] _indicesCache;
        private Vector2[] _pointsCache;
        private Vector2[] _uvsCache;
        private Color[] _colorsCache;

        public DrawableCanvasNode(CubismModelInstance model, int drawableIndex, SubViewport ownerViewport,
                                  Live2DViewportWidget widget, bool isMaskPass = false)
        {
            _model = model;
            _drawableIndex = drawableIndex;
            _ownerViewport = ownerViewport;
            _widget = widget;
            _isMaskPass = isMaskPass;
        }

        public override unsafe void _Draw()
        {
            if (!_model.IsValid) return;

            int* texIndices = CubismCoreNative.csmGetDrawableTextureIndices(_model.ModelPtr);
            int texIdx = texIndices[_drawableIndex];
            if (texIdx < 0 || texIdx >= _model.Textures.Count) return;
            var tex = _model.Textures[texIdx];
            if (tex == null) return;

            int* vertCounts = CubismCoreNative.csmGetDrawableVertexCounts(_model.ModelPtr);
            int* idxCounts = CubismCoreNative.csmGetDrawableIndexCounts(_model.ModelPtr);
            int vCount = vertCounts[_drawableIndex];
            int iCount = idxCounts[_drawableIndex];
            if (vCount < 3 || iCount < 3) return;

            float opacity = 1f;
            if (!_isMaskPass)
            {
                float* opacities = CubismCoreNative.csmGetDrawableOpacities(_model.ModelPtr);
                opacity = Math.Clamp(opacities[_drawableIndex], 0f, 1f);
                if (opacity <= 0.002f) return;
            }

            CubismCoreNative.CsmVector2** posPtrs = CubismCoreNative.csmGetDrawableVertexPositions(_model.ModelPtr);
            CubismCoreNative.CsmVector2** uvPtrs = CubismCoreNative.csmGetDrawableVertexUvs(_model.ModelPtr);
            ushort** idxPtrs = CubismCoreNative.csmGetDrawableIndices(_model.ModelPtr);
            CubismCoreNative.CsmVector4* mulColors = CubismCoreNative.csmGetDrawableMultiplyColors(_model.ModelPtr);

            var pos = posPtrs[_drawableIndex];
            var uvs = uvPtrs[_drawableIndex];
            var idxs = idxPtrs[_drawableIndex];

            if (_pointsCache == null || _pointsCache.Length != vCount)
            {
                _pointsCache = new Vector2[vCount];
                _uvsCache = new Vector2[vCount];
                _colorsCache = new Color[vCount];
            }
            if (_indicesCache == null || _indicesCache.Length != iCount)
            {
                _indicesCache = new int[iCount];
                for (int k = 0; k < iCount; k++)
                    _indicesCache[k] = idxs[k];
            }

            Vector2 vpSize = _ownerViewport.Size;
            float cw = _model.CanvasWidthUnits;
            float ch = _model.CanvasHeightUnits;
            float scale = MathF.Min(vpSize.X / cw, vpSize.Y / ch) * _widget._zoom;
            float cx = vpSize.X * 0.5f;
            float cy = vpSize.Y * 0.5f + _widget._offsetY * ch * scale;
            var mc = mulColors != null ? mulColors[_drawableIndex] : new CubismCoreNative.CsmVector4 { X = 1, Y = 1, Z = 1, W = 1 };
            var col = new Color(mc.X, mc.Y, mc.Z, Math.Clamp(mc.W * opacity, 0f, 1f));

            var motion = _widget._returnMotion;
            bool returning = motion.Active;
            var placement = motion.Placement;
            float invHeight = 1f / vpSize.Y;
            for (int v = 0; v < vCount; v++)
            {
                float x = pos[v].X * scale;
                float y = cy - pos[v].Y * scale;
                if (returning)
                {
                    // Units of arch height, identical for the half-resolution eye masks.
                    var p = placement.Project(x * invHeight, y * invHeight);
                    x = p.X * vpSize.Y;
                    y = p.Y * vpSize.Y;
                }
                _pointsCache[v] = new Vector2(cx + x, y);
                _uvsCache[v] = new Vector2(uvs[v].X, 1.0f - uvs[v].Y);
                _colorsCache[v] = col;
            }

            RenderingServer.CanvasItemAddTriangleArray(
                GetCanvasItem(),
                _indicesCache,
                _pointsCache,
                _colorsCache,
                _uvsCache,
                null,
                null,
                tex.GetRid());
        }
    }

    private static Shader GetMaskNormalShader() => _maskNormalShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode unshaded;
            uniform sampler2D mask_tex : filter_linear;
            uniform bool invert_mask = false;
            uniform vec2 vp_size = vec2(384.0, 384.0);
            varying vec2 v_mask_uv;
            void vertex() {
                // 直接使用顶点在 SubViewport 中的像素坐标计算 UV，彻底规避 GL Compatibility 下 SCREEN_UV Y 轴翻转导致瞳孔遮罩失效！
                v_mask_uv = VERTEX / max(vp_size, vec2(1.0));
            }
            void fragment() {
                float m = texture(mask_tex, v_mask_uv).a;
                if (invert_mask) m = 1.0 - m;
                COLOR.a *= m;
            }
            """
    };

    private static Shader GetMaskAddShader() => _maskAddShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_add, unshaded;
            uniform sampler2D mask_tex : filter_linear;
            uniform bool invert_mask = false;
            uniform vec2 vp_size = vec2(384.0, 384.0);
            varying vec2 v_mask_uv;
            void vertex() {
                v_mask_uv = VERTEX / max(vp_size, vec2(1.0));
            }
            void fragment() {
                float m = texture(mask_tex, v_mask_uv).a;
                if (invert_mask) m = 1.0 - m;
                COLOR.a *= m;
            }
            """
    };

    private static Shader GetMaskMulShader() => _maskMulShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode blend_mul, unshaded;
            uniform sampler2D mask_tex : filter_linear;
            uniform bool invert_mask = false;
            uniform vec2 vp_size = vec2(384.0, 384.0);
            varying vec2 v_mask_uv;
            void vertex() {
                v_mask_uv = VERTEX / max(vp_size, vec2(1.0));
            }
            void fragment() {
                float m = texture(mask_tex, v_mask_uv).a;
                if (invert_mask) m = 1.0 - m;
                COLOR.a *= m;
            }
            """
    };

    /// <summary>
    /// 将矩形立绘/Live2D 裁剪为与 LeaderMedallionWidget 内拱形完全一致的轮廓（含平滑抗锯齿边缘）。
    /// invert_y = true 时仅翻转拱形轮廓（敌方倒拱），人物自身仍保持正立。
    /// </summary>
    internal static Shader GetArchClipShader() => _archClipShader ??= new Shader
    {
        Code = """
            shader_type canvas_item;
            render_mode unshaded;
            uniform bool invert_y = false;
            void fragment() {
                // 严格对齐 LeaderMedallionWidget 内拱 7 顶点多边形（138×100 局部像素空间）
                float sx = abs(UV.x - 0.5) * 138.0;
                float sy = (invert_y ? (1.0 - UV.y) : UV.y) * 100.0;
                float sd_side   = sx - 68.08;
                float sd_bot    = sy - 99.68;
                float sd_slope1 = dot(vec2(sx, sy - 0.32), vec2(0.231969, -0.972723));
                float sd_slope2 = dot(vec2(sx - 46.2944, sy - 11.36), vec2(0.784936, -0.619576));
                float sd = max(max(sd_side, sd_bot), max(sd_slope1, sd_slope2));
                float mask = 1.0 - smoothstep(-0.7, 0.3, sd);
                COLOR.a *= mask;
            }
            """
    };
}
