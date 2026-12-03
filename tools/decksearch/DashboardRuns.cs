using System.Text.Json;
using ShadowverseFan.DeckSearch.Omega;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal sealed record DashboardRun(Guid Id, string Preset, SearchSettings Settings, string Status, DateTimeOffset Started,
    DateTimeOffset? Ended, SearchProgress Progress, string[] Log, string Error = null, bool HasReport = false, bool HasSample = false,
    string[] VisitedPhases = null);

internal sealed class DashboardRuns : IDisposable
{
    private readonly string _folder;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DashboardRun> _history = new();
    private CancellationTokenSource _cancellation;
    private Task _task;
    private Guid? _active;
    /// <summary>每个 run.json 的 (mtime, length)，用于增量重扫。</summary>
    private readonly Dictionary<string, (DateTime Mtime, long Length)> _stamps = new(StringComparer.OrdinalIgnoreCase);

    internal DashboardRuns(string folder)
    {
        _folder = folder;
        Directory.CreateDirectory(folder);
        foreach (var file in Directory.EnumerateFiles(folder, "*.run.json"))
        {
            try
            {
                var run = JsonSerializer.Deserialize<DashboardRun>(File.ReadAllText(file), SearchSettings.JsonOptions);
                if (run == null || file != PathFor(run.Id, "run")) continue;
                // "running" 有两种来源：
                //   ① 本服务自己启动的任务 —— 进程重启后它必然已中断；
                //   ② 外部 CLI（--run-sv2-01-meta 等）实时写入的任务 —— 它不受本服务生命周期约束。
                // 对 ② 若一律改判 interrupted，网页就会把正在跑的演化显示成「已中断」。
                // 用文件新鲜度区分：近 10 分钟仍有写入的 running 记录视为存活。
                bool freshlyWritten = run.Status is "running"
                    && (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(file)).TotalMinutes < 10;
                _history[run.Id] = run.Status is "running" or "cancelling" && !freshlyWritten
                    ? run with { Status = "interrupted", Error = "服务在实验完成前退出。", Ended = File.GetLastWriteTimeUtc(file) }
                    : run;
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                Console.Error.WriteLine($"无法读取本地实验记录 {Path.GetFileName(file)}。{ex.Message}");
            }
        }
    }

    internal DashboardRun Find(Guid id)
    {
        lock (_gate) return _history.GetValueOrDefault(id);
    }

    internal object History()
    {
        // 外部 CLI（--run-sv2-01-meta 等）会把进度实时写进磁盘，本服务不参与它的生命周期。
        // 若只返回构造时加载的 _history，那些新记录永远看不到，页面会一直停在旧实验上。
        // 因此每次查询前先做一次轻量重扫：按 mtime+长度判断哪些文件变过，只重读这些。
        RefreshFromDisk();
        lock (_gate) return _history.Values.OrderByDescending(r => r.Started).Select(r => new
        {
            r.Id, r.Preset, r.Status, r.Started, r.Ended, r.Progress, r.HasReport, r.HasSample,
            Groups = r.Settings.Ais.Select(x => x.Id).ToArray(), r.Settings.Seed,
        }).ToArray();
    }

    /// <summary>把磁盘上新增或改动过的 .run.json 重新读入内存（增量，不整目录反序列化）。</summary>
    private void RefreshFromDisk()
    {
        Dictionary<string, (DateTime Mtime, long Length)> seen;
        try
        {
            seen = new DirectoryInfo(_folder).EnumerateFiles("*.run.json")
                .ToDictionary(f => f.FullName, f => (f.LastWriteTimeUtc, f.Length), StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return;
        }

        foreach (var (path, stamp) in seen)
        {
            bool unchanged;
            lock (_gate) unchanged = _stamps.TryGetValue(path, out var prev) && prev == stamp;
            if (unchanged) continue;
            try
            {
                var run = JsonSerializer.Deserialize<DashboardRun>(File.ReadAllText(path), SearchSettings.JsonOptions);
                if (run == null || path != PathFor(run.Id, "run")) continue;
                bool freshlyWritten = run.Status is "running"
                    && (DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMinutes < 10;
                var normalized = run.Status is "running" or "cancelling" && !freshlyWritten
                    ? run with { Status = "interrupted", Error = "服务在实验完成前退出。", Ended = File.GetLastWriteTimeUtc(path) }
                    : run;
                lock (_gate)
                {
                    _history[run.Id] = normalized;
                    _stamps[path] = stamp;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                Console.Error.WriteLine($"无法读取本地实验记录 {Path.GetFileName(path)}。{ex.Message}");
            }
        }
    }

    internal string DataFile(Guid id, string kind)
    {
        var run = Find(id);
        bool available = kind == "report" ? run?.HasReport == true : run?.HasSample == true;
        string path = PathFor(id, kind);
        return available && File.Exists(path) ? path : null;
    }

    internal bool TryStart(string preset, SearchSettings settings, Func<CardPoolRuntime> load, out DashboardRun run)
    {
        lock (_gate)
        {
            run = null;
            if (_active != null) return false;
            Guid id = Guid.NewGuid();
            run = new DashboardRun(id, preset, settings, "running", DateTimeOffset.UtcNow, null,
                new SearchProgress("preparing", 0, 0, 0, 0, 0), ["载入卡池并准备对局工作线程"], VisitedPhases: ["preparing"]);
            Write(id, "run", run);
            _history[id] = run;
            _active = id;
            var cancellation = _cancellation = new CancellationTokenSource();
            _task = Task.Run(() => Execute(id, preset, settings, load, cancellation));
            return true;
        }
    }

    internal bool Cancel(Guid id)
    {
        lock (_gate)
        {
            if (_active != id || _history[id].Status != "running") return false;
            _history[id] = _history[id] with { Status = "cancelling" };
            _cancellation.Cancel();
            return true;
        }
    }

    internal void CancelActive()
    {
        lock (_gate)
            if (_active is { } id) Cancel(id);
    }

    private void Execute(Guid id, string preset, SearchSettings settings, Func<CardPoolRuntime> load, CancellationTokenSource cancellation)
    {
        string status = "completed", reason = null;
        bool hasReport = false;
        try
        {
            string gameRoot = Directory.GetParent(_folder)!.FullName;
            string poolFile = preset == "sv1" ? "sv1.pool.json" : "official-standard.pool.json";
            bool useOmega = preset is "legends-rise" or "standard"
                && (settings with { PoolFile = Path.Combine(gameRoot, "data", "pools", poolFile) }).ShouldUseOmega(gameRoot);

            if (useOmega)
            {
                var (omegaMeta, omegaCompatReport) = OmegaEcologyLab.RunForDashboard(
                    gameRoot,
                    settings,
                    load,
                    message => Update(id, r => r with { Log = [..r.Log.TakeLast(79), message] }),
                    progress => Update(id, r => r with
                    {
                        Progress = progress,
                        VisitedPhases = r.Progress.Phase == progress.Phase ? r.VisitedPhases : [..r.VisitedPhases, progress.Phase],
                    }),
                    sample =>
                    {
                        Write(id, "sample", sample);
                        Update(id, r => r with { HasSample = true });
                    },
                    cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                Write(id, "report", omegaCompatReport);
                hasReport = true;
                if (omegaMeta.InvalidPairs > 0
                    || settings.Ais.Any(a => !omegaMeta.RankedArchetypes.Any(r => string.Equals(r.Clan, a.LeaderClan, StringComparison.OrdinalIgnoreCase))))
                {
                    status = "incomplete";
                    reason = omegaMeta.InvalidPairs > 0
                        ? $"演化过程中出现 {omegaMeta.InvalidPairs} 对异常或超时对局，请检查失败日志与卡牌规则。"
                        : "至少一个职业分组未产出完整的生态位构筑。";
                }
            }
            else
            {
                var tournament = new Tournament(settings, () => { cancellation.Token.ThrowIfCancellationRequested(); return load(); });
                var report = tournament.Run(message => Update(id, r => r with { Log = [..r.Log.TakeLast(79), message] }),
                    cancellation.Token, progress => Update(id, r => r with
                    {
                        Progress = progress,
                        VisitedPhases = r.Progress.Phase == progress.Phase ? r.VisitedPhases : [..r.VisitedPhases, progress.Phase],
                    }),
                    sample =>
                    {
                        Write(id, "sample", sample);
                        Update(id, r => r with { HasSample = true });
                    });
                cancellation.Token.ThrowIfCancellationRequested();
                Write(id, "report", report);
                hasReport = true;
                if (settings.Ais.Any(a => !report.Finalists.Any(d => d.Ai == a.Id && d.Result.InvalidPairs == 0)))
                {
                    status = "incomplete";
                    reason = "至少一个 AI 组没有通过完整复验的构筑。可以在报告中查看失败样本。";
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { status = "cancelled"; }
        catch (Exception ex) { status = "failed"; reason = ex.Message; }
        finally
        {
            lock (_gate)
            {
                var finished = _history[id] with { Status = status, Error = reason, HasReport = hasReport, Ended = DateTimeOffset.UtcNow };
                try { Write(id, "run", finished); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    var message = $"运行记录写入失败。{ex.Message}";
                    Console.Error.WriteLine(message);
                    finished = finished with { Log = [..finished.Log, message] };
                }
                _history[id] = finished;
                _active = null;
                _cancellation = null;
                cancellation.Dispose();
            }
        }
    }

    private void Update(Guid id, Func<DashboardRun, DashboardRun> update)
    {
        lock (_gate) _history[id] = update(_history[id]);
    }

    private string PathFor(Guid id, string kind) => Path.Combine(_folder, $"{id:N}.{kind}.json");

    private void Write<T>(Guid id, string kind, T data)
    {
        string path = PathFor(id, kind);
        string pending = path + ".tmp";
        try
        {
            using (var stream = File.Create(pending)) JsonSerializer.Serialize(stream, data, SearchSettings.JsonOptions);
            File.Move(pending, path, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    public void Dispose()
    {
        CancelActive();
        _task?.GetAwaiter().GetResult();
    }
}
