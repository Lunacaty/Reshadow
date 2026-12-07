using System;
using System.IO;

namespace ShadowverseFan.Ui;

/// <summary>
/// 内容定位器。
///
/// 目录布局是**唯一**的，不存在第二种形式，也**不做任何向上级目录搜索**：
///
///   &lt;root&gt;/assets/cards.json          权威卡名表
///   &lt;root&gt;/assets/kernel/glossary.json 术语表
///   &lt;root&gt;/data/&lt;卡池&gt;/&lt;卡池&gt;.pool.json
///   &lt;root&gt;/data/&lt;卡池&gt;/&lt;卡包&gt;/pack.json
///   &lt;root&gt;/data/&lt;卡池&gt;/&lt;卡包&gt;/cards/&lt;卡号&gt;.png
///
/// 早先这里会从程序集目录向上找 10 层，导致把发布包放进开发仓库后
/// 删掉 build/data 依然能摸到 game/data —— 「内容到底从哪读」变成玄学。
/// 现在只认三个明确位置，找不到就是没有。
///
/// **本类绝不能引用 Godot** —— Bridge 层要能在无头测试工程里直接跑。
/// </summary>
public static class ContentPaths
{
    private static string _root;

    /// <summary>内容根（含 assets/ 与 data/ 的那个目录）。</summary>
    public static string Root
    {
        get
        {
            if (_root != null) return _root;

            // 1) 进程所在目录（导出后 = exe 目录）
            var procDir = ProcDir();
            if (!string.IsNullOrEmpty(procDir) && HasContent(procDir))
            {
                _root = procDir;
                return _root;
            }

            // 2) 程序集目录（开发期从 .godot / .et 启动）
            var baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrEmpty(baseDir) && HasContent(baseDir))
            {
                _root = baseDir;
                return _root;
            }

            // 3) 当前工作目录
            var cwd = Directory.GetCurrentDirectory();
            if (!string.IsNullOrEmpty(cwd) && HasContent(cwd))
            {
                _root = cwd;
                return _root;
            }

            // 都不满足：就用进程目录兜底，后续读取会明确报「找不到」，不再静默上溯。
            _root = procDir ?? baseDir ?? cwd;
            return _root;
        }
    }

    /// <summary>data/ 根：其下每个子目录是一个卡池。</summary>
    public static string DataRoot => Path.Combine(Root, "data");

    /// <summary>该目录是否为打包发布根（打包脚本写入 .packaged 标记）。</summary>
    public static bool IsPackagedBuild(string dir)
    {
        try
        {
            return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, ".packaged"));
        }
        catch { return false; }
    }

    private static bool HasContent(string dir)
    {
        try
        {
            return Directory.Exists(Path.Combine(dir, "assets"))
                && Directory.Exists(Path.Combine(dir, "data"));
        }
        catch { return false; }
    }

    /// <summary>
    /// 进程所在目录。
    ///
    /// 不用 Godot 的 OS.GetExecutablePath：那会在无头工程里触发
    /// Godot 程序集的类型初始化。Environment.ProcessPath 是纯 .NET 的。
    /// </summary>
    private static string ProcDir()
    {
        try
        {
            var p = Environment.ProcessPath;
            return string.IsNullOrEmpty(p) ? null : Path.GetDirectoryName(p);
        }
        catch { return null; }
    }

    /// <summary>拼出文件系统上的绝对路径（不保证存在）。</summary>
    public static string FilePath(params string[] parts)
        => Path.Combine(Root, Path.Combine(parts));

    /// <summary>
    /// 卡包目录：data/&lt;卡池&gt;/&lt;卡包&gt;/
    ///
    /// 卡包名就是目录名（中文），卡池是它的上一级。找不到就返回 null，
    /// 调用方据此跳过该卡包，不再猜别的路径。
    /// </summary>
    public static string PackDirectory(string packName)
    {
        if (string.IsNullOrWhiteSpace(packName)) return null;
        try
        {
            var dataRoot = DataRoot;
            if (!Directory.Exists(dataRoot)) return null;
            foreach (var poolDir in Directory.GetDirectories(dataRoot))
            {
                var candidate = Path.Combine(poolDir, packName);
                if (Directory.Exists(candidate)) return candidate;
            }
        }
        catch { }
        return null;
    }

    /// <summary>卡包自带的 cards/ 目录。</summary>
    public static string PackCardsDirectory(string packName)
    {
        var packDir = PackDirectory(packName);
        return packDir == null ? null : Path.Combine(packDir, "cards");
    }

    /// <summary>启动自检：把定位结果打成文本。</summary>
    public static string Diagnose()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[ContentPaths] root = " + Root);
        sb.AppendLine("  proc = " + (ProcDir() ?? "?"));
        sb.AppendLine("  base = " + AppContext.BaseDirectory);
        sb.AppendLine("  assets/  " + (Directory.Exists(Path.Combine(Root, "assets")) ? "OK" : "MISSING"));
        sb.AppendLine("  data/    " + (Directory.Exists(DataRoot) ? "OK" : "MISSING"));

        int pools = 0, packs = 0;
        try
        {
            if (Directory.Exists(DataRoot))
                foreach (var poolDir in Directory.GetDirectories(DataRoot))
                {
                    pools++;
                    foreach (var packDir in Directory.GetDirectories(poolDir))
                        if (File.Exists(Path.Combine(packDir, "pack.json"))) packs++;
                }
        }
        catch { }
        sb.AppendLine("  pools=" + pools + " packs=" + packs);
        return sb.ToString();
    }
}
