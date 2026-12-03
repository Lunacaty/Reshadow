using System.Text.Json;
using System.Threading;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>
/// 把正在运行的生态演化实时投影到实验台能读的 <c>.decksearch-runs/&lt;id&gt;.run.json</c>。
///
/// 为什么需要它：<see cref="MetaEcologySolver.WritePublishedDashboardRun"/> 只在演化**全部结束后**
/// 写一次文件，且状态固定为 "completed"。CLI 跑 <c>--run-sv2-01-meta</c> 时中间没有任何落盘，
/// 实验台的 /api/runs 因此一直是空数组 —— 网页里看不到正在进行的任务。
///
/// 设计约束：
///   · 复用固定 id（与发布版一致），结束时的终态写入会自然覆盖掉这里的 "running" 记录；
///   · 每次进度回调都整体重写该文件（原子替换），避免读到半个 JSON；
///   · 失败绝不影响训练本身 —— 观测面不能成为主流程的故障点。
/// </summary>
internal sealed class EcologyLiveRunPublisher
{
    /// <summary>与 WritePublishedDashboardRun 使用同一 id，保证终态覆盖同一条记录。</summary>
    private static readonly Guid RunId = Guid.Parse("20260418-0001-4000-8000-000000000209");

    private readonly string _filePath;
    private readonly object _gate = new();
    private readonly List<string> _log = new(64);
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private SearchSettings _settings;
    private SearchProgress _progress;
    private int _games;
    private Timer _heartbeat;

    internal EcologyLiveRunPublisher(string gameRoot, SearchSettings settings)
    {
        string runsRoot = Path.Combine(gameRoot, ".decksearch-runs");
        Directory.CreateDirectory(runsRoot);
        _filePath = Path.Combine(runsRoot, RunId.ToString("N") + ".run.json");
        // 发布/回放用的相对路径，避免把云端绝对路径写进网页数据。
        // 早先这里硬编码成 "data/pools/omega-official-standard.pool.json" ——
        // 那个目录在新结构里根本不存在，纯属占位符，网页因此总显示成「官方标准」，
        // 与实际跑的卡池无关。现在按真实设置相对化，显示的就是真正用的池。
        string repoRoot = Directory.GetParent(gameRoot)?.FullName ?? gameRoot;
        static string Rel(string p, string baseDir)
            => string.IsNullOrEmpty(p) ? p
             : (Path.IsPathRooted(p) ? Path.GetRelativePath(baseDir, p).Replace('\\', '/') : p);
        _settings = settings with
        {
            PacksDirectory = Rel(settings.PacksDirectory, repoRoot),
            PoolFile = Rel(settings.PoolFile, repoRoot),
        };
    }

    internal void Start()
    {
        Flush("生态演化启动，等待第 1 代矩阵补齐…");
        // 心跳：矩阵阶段每 8 个任务才报一次进度，早期可能十几分钟没有写入；
        // 而网页侧「N 分钟无写入即判中断」会把正在跑的演化显示成已停。
        // 固定 20 秒刷一次 mtime，保证存活判定始终成立。
        _heartbeat = new Timer(_ => Flush(null), null,
            TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(20));
    }

    internal void AppendLog(string message)
    {
        lock (_gate)
        {
            _log.Add(message);
            if (_log.Count > 200) _log.RemoveRange(0, _log.Count - 200);
        }
    }

    internal void Report(SearchProgress progress)
    {
        lock (_gate)
        {
            _progress = progress;
            _games = Math.Max(_games, progress.Games);
        }
        string phase = progress.Phase switch
        {
            "search" => $"第 {progress.Round} 代生态矩阵评估",
            "final" => "最终复验",
            _ => progress.Phase,
        };
        Flush(null, $"{phase}：{progress.Games} 局（本阶段 {progress.StageGames}/{progress.StageTotal}），无效对数 {progress.InvalidPairs}");
    }

    private void Flush(string note, string extra = null)
    {
        try
        {
            lock (_gate)
            {
                var lines = new List<string>
                {
                    $"Reshadow-Omega 生态演化进行中（已运行 {(DateTimeOffset.UtcNow - _started).TotalMinutes:F1} 分钟）。"
                };
                if (extra != null) lines.Add(extra);
                if (note != null) lines.Add(note);
                lines.AddRange(_log.TakeLast(20));

                var run = new DashboardRun(
                    RunId,
                    "legends-rise",
                    _settings,
                    "running",
                    _started,
                    null,
                    _progress ?? new SearchProgress("preparing", 0, _games, 0, 0, 0),
                    lines.ToArray(),
                    null,
                    HasReport: false,
                    HasSample: false,
                    VisitedPhases: ["preparing", "search"]);

                // 先写临时文件再原子替换：读取方永远看不到半截 JSON。
                string tmp = _filePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(run, SearchSettings.JsonOptions));
                File.Move(tmp, _filePath, overwrite: true);
            }
        }
        catch
        {
            // 观测失败不影响演化本身。
        }
    }
}
