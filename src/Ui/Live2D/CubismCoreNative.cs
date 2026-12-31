using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;

namespace ShadowverseFan.Ui.Live2D;

/// <summary>
/// 官方 Live2D Cubism Core (Live2DCubismCore.dll) 的 C# P/Invoke 绑定。
///
/// 运行时按以下顺序自动查找官方 DLL：
///   1) ContentPaths.FilePath("assets", "live2d", "runtime", "Live2DCubismCore.dll")
///   2) AppContext.BaseDirectory/assets/live2d/runtime/Live2DCubismCore.dll
///   3) AppContext.BaseDirectory/Live2DCubismCore.dll
///   4) 当前工作目录/assets/live2d/runtime/Live2DCubismCore.dll
/// 若 DLL 不可用，TryEnsureLoaded() 返回 false，由上层平滑回退到静态立绘。
/// </summary>
public static unsafe class CubismCoreNative
{
    public const string DllName = "Live2DCubismCore";

    public const int AlignofMoc = 64;
    public const int AlignofModel = 16;

    // Constant drawable flags
    public const byte BlendAdditive = 1 << 0;
    public const byte BlendMultiplicative = 1 << 1;
    public const byte IsDoubleSided = 1 << 2;
    public const byte IsInvertedMask = 1 << 3;

    // Dynamic drawable flags
    public const byte IsVisible = 1 << 0;

    [StructLayout(LayoutKind.Sequential)]
    public struct CsmVector2
    {
        public float X;
        public float Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CsmVector4
    {
        public float X;
        public float Y;
        public float Z;
        public float W;
    }

    private static readonly object InitLock = new();
    private static bool _resolverInstalled;
    private static bool _probeDone;
    private static bool _available;
    private static string _loadedPath;
    private static string _lastError;

    public static bool IsAvailable
    {
        get
        {
            TryEnsureLoaded();
            return _available;
        }
    }

    public static string LoadedPath => _loadedPath;
    public static string LastError => _lastError;

    public static bool TryEnsureLoaded()
    {
        if (_probeDone) return _available;
        lock (InitLock)
        {
            if (_probeDone) return _available;
            InstallResolverLocked();
            try
            {
                uint ver = csmGetVersion();
                _available = ver != 0;
                if (!_available) _lastError = "csmGetVersion returned 0";
            }
            catch (Exception ex)
            {
                _available = false;
                _lastError = ex.Message;
            }
            _probeDone = true;
            return _available;
        }
    }

    private static void InstallResolverLocked()
    {
        if (_resolverInstalled) return;
        _resolverInstalled = true;
        try
        {
            NativeLibrary.SetDllImportResolver(typeof(CubismCoreNative).Assembly, ResolveNativeLibrary);
        }
        catch (InvalidOperationException)
        {
            // 若已注册过解析器则忽略
        }
    }

    private static IntPtr ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, DllName, StringComparison.OrdinalIgnoreCase))
            return IntPtr.Zero;

        string[] candidates =
        {
            ContentPaths.FilePath("assets", "live2d", "runtime", "Live2DCubismCore.dll"),
            Path.Combine(AppContext.BaseDirectory ?? "", "assets", "live2d", "runtime", "Live2DCubismCore.dll"),
            Path.Combine(AppContext.BaseDirectory ?? "", "Live2DCubismCore.dll"),
            Path.Combine(Directory.GetCurrentDirectory(), "assets", "live2d", "runtime", "Live2DCubismCore.dll"),
        };

        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (!File.Exists(path)) continue;
            if (NativeLibrary.TryLoad(path, out var handle))
            {
                _loadedPath = path;
                return handle;
            }
        }

        if (NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallback))
        {
            _loadedPath = libraryName;
            return fallback;
        }

        return IntPtr.Zero;
    }

    // ---- Version & Consistency ----
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint csmGetVersion();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint csmGetLatestMocVersion();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint csmGetMocVersion(void* address, uint size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int csmHasMocConsistency(void* address, uint size);

    // ---- Moc & Model ----
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr csmReviveMocInPlace(void* address, uint size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint csmGetSizeofModel(IntPtr moc);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr csmInitializeModelInPlace(IntPtr moc, void* address, uint size);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void csmUpdateModel(IntPtr model);

    // ---- Canvas ----
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void csmReadCanvasInfo(
        IntPtr model,
        out CsmVector2 outSizeInPixels,
        out CsmVector2 outOriginInPixels,
        out float outPixelsPerUnit);

    // ---- Parameters ----
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int csmGetParameterCount(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte** csmGetParameterIds(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float* csmGetParameterMinimumValues(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float* csmGetParameterMaximumValues(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float* csmGetParameterDefaultValues(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float* csmGetParameterValues(IntPtr model);

    // ---- Parts ----
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int csmGetPartCount(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte** csmGetPartIds(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float* csmGetPartOpacities(IntPtr model);

    // ---- Drawables ----
    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int csmGetDrawableCount(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte** csmGetDrawableIds(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableParentPartIndices(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* csmGetDrawableConstantFlags(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern byte* csmGetDrawableDynamicFlags(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableTextureIndices(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableDrawOrders(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableRenderOrders(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern float* csmGetDrawableOpacities(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableMaskCounts(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int** csmGetDrawableMasks(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableVertexCounts(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern CsmVector2** csmGetDrawableVertexPositions(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern CsmVector2** csmGetDrawableVertexUvs(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern int* csmGetDrawableIndexCounts(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern ushort** csmGetDrawableIndices(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern CsmVector4* csmGetDrawableMultiplyColors(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern CsmVector4* csmGetDrawableScreenColors(IntPtr model);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl)]
    public static extern void csmResetDrawableDynamicFlags(IntPtr model);
}
