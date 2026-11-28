using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ShadowverseFan.DeckSearch;

/// <summary>
/// <c>--train-omega</c> 的只读观测器。
///
/// 为什么不复用 DashboardRuns：训练是独立 CLI 流程，不经过 Dashboard 的任务队列，
/// 也就不产出 .run.json。它的唯一事实来源是标准输出落成的日志文件，
/// 因此这里只做「解析日志 + 读落盘产物」，不介入训练本身。
///
/// 解析必须容忍日志的三种既存形态：
///   · 进度行前缀是两空格 + 「·」，且中文标签随阶段变化；
///   · TRAIN_DONE 是一行 JSON（字段随阶段不同，不能按固定 schema 反序列化）；
///   · Gate 行可能通过、失败或精度不足，且可能多次出现（不同代）。
/// </summary>
internal static class TrainMonitor
{
    internal sealed record StageProgress(string Stage, int Done, int Total, int Steps);
    internal sealed record Metric(string Name, string Text);
    internal sealed record TrainStatus(
        string LogPath,
        bool LogExists,
        DateTimeOffset? LogUpdated,
        bool Running,
        string Phase,
        string PhaseDetail,
        StageProgress StageProgress,
        IReadOnlyList<Metric> LatestMetrics,
        IReadOnlyList<string> Gates,
        double? ProgressPercent,
        IReadOnlyList<string> Artifacts);

    // 「· Stage 4-BC 教师采样进度：120/720 局已落盘 (4062 步)」
    // 「· Stage 4-DAgger 在线纠偏进度：100/420 局已落盘 (2711 步)」
    // 「· Stage 5 Gumbel 联赛自对弈进度：40/280 局已落盘 (1630 步)」
    private static readonly Regex ProgressRx = new(
        @"·\s*(?<stage>Stage\s*[0-9]+(?:-[A-Za-z0-9]+)?[^：:]*?)(?:进度)?[：:]\s*(?<done>\d+)/(?<total>\d+)\s*局[^(]*\((?<steps>\d+)\s*步\)",
        RegexOptions.Compiled);

    private static readonly Regex TrainDoneRx = new(
        @"TRAIN_DONE\s*(?<json>\{.*\})\s*$",
        RegexOptions.Compiled);

    private static readonly Regex GateRx = new(
        @"\[GATE\s+(?<state>PASS|FAIL|INCONCLUSIVE)\]\s*(?<name>[^:：]+)[:：]\s*(?<detail>.*)$",
        RegexOptions.Compiled);

    // 阶段收尾行：「产出 9674 个单调改进策略步 (1648.4s)」/「采样完成：...」
    private static readonly Regex StageDoneRx = new(
        @"(产出\s*\d+\s*个|采样完成[：:]|考核汇总)",
        RegexOptions.Compiled);

    private static readonly Regex StageStartRx = new(
        @"^\[(?<stage>Stage[^\]]+)\]\s*(?<detail>.+)$",
        RegexOptions.Compiled);

    internal static string[] TailLines(string path, int count)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            // 训练日志可达数百 MB（自对弈步数很多），只从尾部读，绝不整文件载入。
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            long want = Math.Max(64 * 1024, count * 512L);
            long take = Math.Min(fs.Length, want);
            // 只有真的从文件中间开始读（take < length）时，首行才可能被切断。
            // 整文件都读进来的情况下丢掉首行会把唯一一行日志也吞掉 ——
            // 训练刚启动时日志只有一两行，页面就会显示空白。
            bool partial = take < fs.Length;
            fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            int read = fs.Read(buf, 0, buf.Length);
            string text = Encoding.UTF8.GetString(buf, 0, read);
            var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
            if (partial && lines.Count > 0) lines.RemoveAt(0);
            // 末尾换行会产生一个空尾元素，去掉以免页面多一个空行
            while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
            return (lines.Count <= count ? lines : lines.Skip(lines.Count - count)).ToArray();
        }
        catch
        {
            return null;
        }
    }

    internal static TrainStatus Read(string path)
    {
        var artifacts = CollectArtifacts(path);
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return new TrainStatus(path ?? "", false, null, false, "未找到训练日志", "", null,
                Array.Empty<Metric>(), Array.Empty<string>(), null, artifacts);

        var lines = TailLines(path, 2000) ?? Array.Empty<string>();
        DateTimeOffset updated;
        bool running;
        try
        {
            var fi = new FileInfo(path);
            updated = fi.LastWriteTimeUtc;
            // 训练每隔一段时间会写进度；超过 10 分钟没有任何写入，判定为已停止。
            running = (DateTimeOffset.UtcNow - updated).TotalMinutes < 10;
        }
        catch
        {
            updated = DateTimeOffset.UtcNow;
            running = false;
        }

        string phase = "已启动";
        string detail = "";
        StageProgress stageProgress = null;
        IReadOnlyList<Metric> metrics = Array.Empty<Metric>();
        var gates = new List<string>();

        // 记录「当前阶段」是从第几行开始的：只有该行之后的进度才算数。
        // 否则刚进入 Gen-3 时，页面会显示 Gen-2 遗留的 280/280（100%），
        // 让「已进入新一代」看起来像「已经跑完」，属于会误导人的陈旧数据。
        // 阶段边界的两种标记：
        //   · 开始：「[Stage x/y] ...」或「[Refine-X] ...」；
        //   · 结束：「产出 N 个...」、「采样完成」等收尾行。
        // 收尾行之后该阶段的进度行就作废了——否则阶段跑完、进入下一段长评估时，
        // 页面还挂着上一个阶段的「200/220」，让「已完成」看起来像「卡在这里」。
        // 这正是把 Refine-B 的 (1648.4s) 完成记录误读成实时进度的同一个坑。
        int phaseStartIndex = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string probe = lines[i].TrimEnd();
            if (StageStartRx.IsMatch(probe) || StageDoneRx.IsMatch(probe)) phaseStartIndex = i;
        }

        for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
        {
            string raw = lines[lineIdx];
            string line = raw.TrimEnd();
            if (line.Length == 0) continue;

            var mProg = ProgressRx.Match(line);
            if (mProg.Success)
            {
                // 只接受当前阶段开始之后的进度行。
                if (lineIdx < phaseStartIndex) continue;
                stageProgress = new StageProgress(
                    mProg.Groups["stage"].Value.Trim(),
                    int.Parse(mProg.Groups["done"].Value, CultureInfo.InvariantCulture),
                    int.Parse(mProg.Groups["total"].Value, CultureInfo.InvariantCulture),
                    int.Parse(mProg.Groups["steps"].Value, CultureInfo.InvariantCulture));
                continue;
            }

            var mDone = TrainDoneRx.Match(line);
            if (mDone.Success)
            {
                metrics = ParseTrainDone(mDone.Groups["json"].Value);
                continue;
            }

            var mGate = GateRx.Match(line);
            if (mGate.Success)
            {
                gates.Add($"{mGate.Groups["state"].Value} · {mGate.Groups["name"].Value.Trim()} — {mGate.Groups["detail"].Value.Trim()}");
                continue;
            }

            var mStart = StageStartRx.Match(line);
            if (mStart.Success)
            {
                phase = mStart.Groups["stage"].Value.Trim();
                detail = mStart.Groups["detail"].Value.Trim();
            }
        }

        double? pct = stageProgress is { Total: > 0 }
            ? Math.Round(stageProgress.Done * 100.0 / stageProgress.Total, 1)
            : null;

        return new TrainStatus(path, true, updated, running, phase, detail, stageProgress,
            metrics, gates, pct, artifacts);
    }

    /// <summary>从 TRAIN_DONE 的 JSON 提取可直接展示的指标（字段随阶段变化，故用宽松解析）。</summary>
    private static IReadOnlyList<Metric> ParseTrainDone(string json)
    {
        var list = new List<Metric>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;

            void Add(string label, string key, string suffix = "")
            {
                if (r.TryGetProperty(key, out var v))
                {
                    string text = v.ValueKind switch
                    {
                        JsonValueKind.Number => v.TryGetDouble(out var d)
                            ? (d == Math.Floor(d) && Math.Abs(d) < 1e15 ? ((long)d).ToString(CultureInfo.InvariantCulture) : d.ToString("0.####", CultureInfo.InvariantCulture))
                            : v.ToString(),
                        JsonValueKind.String => v.GetString() ?? "",
                        _ => v.ToString(),
                    };
                    if (text.Length > 0) list.Add(new Metric(label, text + suffix));
                }
            }

            Add("设备", "device");
            Add("GPU", "gpuName");
            Add("参数", "modelParams");
            Add("样本(总)", "totalSamples");
            Add("样本(训练)", "trainSamples");
            Add("样本(验证)", "valSamples");
            Add("对局(训练)", "trainEpisodes");
            Add("对局(验证)", "valEpisodes");
            Add("反事实样本", "counterfactualTrainRows");
            Add("轮数", "epochs");
            Add("耗时(秒)", "elapsedSec");

            if (r.TryGetProperty("finalMetrics", out var fm) && fm.ValueKind == JsonValueKind.Object)
            {
                if (fm.TryGetProperty("valComposite", out var vc) && vc.TryGetDouble(out double vcd))
                    list.Add(new Metric("验证综合损失", vcd.ToString("0.0000", CultureInfo.InvariantCulture)));
                if (fm.TryGetProperty("policyLoss", out var pl) && pl.TryGetDouble(out double pld))
                    list.Add(new Metric("策略损失", pld.ToString("0.0000", CultureInfo.InvariantCulture)));
                if (fm.TryGetProperty("wdlLoss", out var wl) && wl.TryGetDouble(out double wld))
                    list.Add(new Metric("WDL 损失", wld.ToString("0.0000", CultureInfo.InvariantCulture)));
                if (fm.TryGetProperty("rnadKl", out var rk) && rk.TryGetDouble(out double rkd))
                    list.Add(new Metric("锚点 KL", rkd.ToString("0.0000", CultureInfo.InvariantCulture)));
            }

            if (r.TryGetProperty("beliefRecall", out var br) && br.ValueKind == JsonValueKind.Object)
            {
                if (br.TryGetProperty("modelTop10Recall", out var mr) && mr.TryGetDouble(out double mrd))
                    list.Add(new Metric("信念召回 Top-10", mrd.ToString("0.0000", CultureInfo.InvariantCulture)));
                if (br.TryGetProperty("liftOverUniform", out var lu) && lu.TryGetDouble(out double lud))
                    list.Add(new Metric("相对随机提升", lud.ToString("0.##", CultureInfo.InvariantCulture) + "x"));
            }
        }
        catch
        {
            // 日志里的 JSON 若被截断（尾部读取），忽略即可，不能因此让整页失败。
        }
        return list;
    }

    /// <summary>列出训练产物，并标注 mtime 与大小，便于判断哪一版权重是新的。</summary>
    private static IReadOnlyList<string> CollectArtifacts(string logPath)
    {
        var outList = new List<string>();
        try
        {
            string dir = Path.GetDirectoryName(Path.GetFullPath(logPath));
            if (dir == null) return outList;

            // 日志可能放在 game/ 下，也可能放在上级目录（Colab 同步常见两种布局）。
            // 依次尝试候选，取第一个真实存在的 .omega-work，避免写死单一路径。
            string work = null;
            foreach (var cand in new[]
                     {
                         Path.Combine(dir, "game", ".omega-work"),
                         Path.Combine(dir, ".omega-work"),
                         Path.Combine(dir, "..", "game", ".omega-work"),
                     })
            {
                if (Directory.Exists(cand)) { work = Path.GetFullPath(cand); break; }
            }
            if (work == null) return outList;
            var dirInfo = new DirectoryInfo(work);
            var recent = dirInfo.EnumerateDirectories().Where(d => d.Name.StartsWith("train-") || d.Name.StartsWith("refine-"))
                .OrderByDescending(d => d.LastWriteTimeUtc).Take(6);
            foreach (var fi in recent.Prepend(dirInfo).SelectMany(d => d.EnumerateFiles())
                         .Where(f => f.Extension is ".pt" or ".rnet" or ".otraj" or ".json")
                         .OrderByDescending(f => f.LastWriteTimeUtc)
                         .Take(24))
            {
                outList.Add($"{Path.GetRelativePath(work, fi.FullName)}  {fi.Length / 1024d / 1024d:0.0} MB  {fi.LastWriteTimeUtc.ToLocalTime():MM-dd HH:mm}");
            }
        }
        catch { }
        return outList;
    }
}
