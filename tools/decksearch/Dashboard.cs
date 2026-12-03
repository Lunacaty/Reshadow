using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using ShadowverseFan.KernelV3.Ast;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal static class Dashboard
{
    private sealed record Preset(string Id, string Name, string PoolId, string[] Clans);
    private sealed record StartRequest(string Preset, SearchSettings Settings);
    private sealed record CatalogCard(int Id, string Name, string Pack, string Clan, string Kind, int Cost);
    private sealed record Catalog(string[] Packs, IReadOnlyList<CatalogCard> Cards);

    private static readonly Preset[] Presets =
    [
        // 卡池现在落在 data/<卡池>/<卡池>.pool.json 的两层结构里，
        // 旧的 data/pools/*.pool.json 已不存在（数据目录重构遗留）。
        new("legends-rise", "二代第一弹 · 传说揭幕 (Omega)", "二代", ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"]),
        new("standard", "二代全卡池", "二代", ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"]),
        new("sv1", "一代卡池", "一代", ["精灵", "皇家护卫", "巫师", "龙族", "死灵术士", "吸血鬼", "主教", "复仇者"]),
    ];

    /// <summary>卡池文件在新结构里的位置：data/&lt;卡池&gt;/&lt;卡池&gt;.pool.json。</summary>
    private static string PoolPath(string root, Preset p)
        => Path.Combine(root, "data", p.PoolId, p.PoolId + ".pool.json");

    /// <summary>CardPackLoader.LoadAll 的扫描根是 data（data/&lt;卡池&gt;/&lt;卡包&gt;/pack.json）。</summary>
    private static string PacksRoot(string root) => Path.Combine(root, "data");

    internal static int Start(string[] args)
    {
        int port = 3876;
        if (args.Length > 1 || args.Length == 1 && (!int.TryParse(args[0], out port) || port is < 1024 or > 65535))
            throw new ArgumentException("用法为 --web [1024–65535 的端口]。");
        string root = FindGameRoot();
        using var runs = new DashboardRuns(Path.Combine(root, ".decksearch-runs"));
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [], ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        // 默认只绑 loopback：实验台是本机开发工具，不该无意中暴露到局域网。
        // 部署到云端并需要用隧道（cloudflared 等）访问时，显式设
        // DECKSEARCH_WEB_ALLOW_HOST=<隧道域名> 即可同时放开监听与 Host 校验。
        string allowHost = Environment.GetEnvironmentVariable("DECKSEARCH_WEB_ALLOW_HOST")?.Trim() ?? "";
        bool tunnelMode = allowHost.Length > 0;
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(tunnelMode ? IPAddress.Any : IPAddress.Loopback, port);
            o.Limits.MaxRequestBodySize = 1024 * 1024;
        });
        var app = builder.Build();
        var catalogs = new ConcurrentDictionary<string, Lazy<Task<Catalog>>>();
        string baseAddress = $"http://127.0.0.1:{port}";

        app.Use(async (context, next) =>
        {
            bool hostOk = context.Request.Host.Host is "127.0.0.1" or "localhost"
                || (tunnelMode && string.Equals(context.Request.Host.Host, allowHost, StringComparison.OrdinalIgnoreCase));
            // 隧道场景下外部端口由隧道决定，不再等于本地端口。
            bool portOk = tunnelMode || context.Request.Host.Port == port;
            if (!hostOk || !portOk)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            if (HttpMethods.IsPost(context.Request.Method)
                && context.Request.Headers.TryGetValue("Origin", out var origin)
                && origin.ToString() != $"http://{context.Request.Host}")
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
            context.Response.Headers.CacheControl = context.Request.Path.StartsWithSegments("/api") ? "no-store" : "no-cache";
            await next(context);
        });

        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.MapGet("/api/presets", () => Json(Presets.Select(p => new { p.Id, p.Name, p.Clans })));
        app.MapGet("/api/catalog/{presetId}", async (string presetId) =>
        {
            var preset = Presets.FirstOrDefault(p => p.Id == presetId);
            if (preset == null) return Error("找不到该卡池。", 404);
            var task = catalogs.GetOrAdd(presetId, _ => new Lazy<Task<Catalog>>(() => Task.Run(() =>
            {
                // 目录接口始终加载底层赛制全量可用卡包（如 sv2-basic ~ sv2-10），供实验台界面自由勾选子集卡包！
                var pool = (new SearchSettings
                {
                    PoolFile = PoolPath(root, preset),
                    PacksDirectory = PacksRoot(root),
                    EnabledPacks = null,
                }).LoadPool(root);
                var view = pool.ToCardPoolView();
                return new Catalog(
                    pool.EnabledPackIds.Where(p => !p.StartsWith("testset", StringComparison.OrdinalIgnoreCase)).Order().ToArray(),
                    pool.AllCards.Values
                        .Where(c => view.ContainsCard(c.CardId)
                            && (c.PackId == null || !c.PackId.StartsWith("testset", StringComparison.OrdinalIgnoreCase))
                            && (pool.Rules.AllowTokensInConstructedDeck || !c.IsToken)
                            && c.Kind is CardKind.Follower or CardKind.Spell or CardKind.Amulet)
                        .OrderBy(c => c.BaseCost).ThenBy(c => c.CardId)
                        .Select(c => new CatalogCard(c.CardId, Arena.CardName(c), c.PackId, c.Clan.Name ?? "中立",
                            c.Kind.ToString(), c.BaseCost)).ToArray());
            })));
            try { return Json(await task.Value); }
            catch (Exception ex)
            {
                catalogs.TryRemove(new KeyValuePair<string, Lazy<Task<Catalog>>>(presetId, task));
                return Error(ex.Message, 422);
            }
        });
        app.MapGet("/api/omega/ablation", () =>
        {
            string ablateFile = Path.Combine(root, "tools", "decksearch", "models", "sv2_01_training_ablation.json");
            return File.Exists(ablateFile)
                ? Results.File(ablateFile, "application/json; charset=utf-8")
                : Error("尚未生成神经网络训练消融报告。", 404);
        });
        // ── 训练监控（只读）──────────────────────────────────────────────
        // --train-omega 是独立 CLI 流程：它不写入 .decksearch-runs，因此运行记录
        // 视图看不到它。这里直接读它的落盘产物与日志，做成只读观测面。
        //
        // 允许用 ENV 覆盖日志路径，便于把云端（Colab）同步下来的日志挂到同一页面：
        //   DECKSEARCH_TRAIN_LOG=/path/to/train_main.log
        app.MapGet("/api/train/status", () =>
        {
            string logPath = ResolveTrainLogPath(root);
            var st = TrainMonitor.Read(logPath);
            return Json(st);
        });
        app.MapGet("/api/train/log", (int? tail) =>
        {
            string logPath = ResolveTrainLogPath(root);
            var lines = TrainMonitor.TailLines(logPath, Math.Clamp(tail ?? 200, 20, 2000));
            return Json(new { path = logPath, exists = lines != null, lines = lines ?? Array.Empty<string>() });
        });
        // 从云端（Colab bridge）拉取训练日志到本地。只拉不推，不干预训练进程。
        // 凭据仅来自环境变量，响应里只回传成功与否与字节数，绝不回显 token。
        app.MapPost("/api/train/sync", () =>
        {
            var cfg = CloudLogSync.ReadConfig();
            if (cfg == null)
                return Json(new
                {
                    ok = false,
                    message = "未配置 BRIDGE_URL / BRIDGE_TOKEN 环境变量。请在启动实验台前设置它们。",
                    configured = false,
                });
            string logPath = ResolveTrainLogPath(root);
            var res = CloudLogSync.Sync(logPath);
            return Json(new { ok = res.Ok, message = res.Message, bytes = res.Bytes, path = res.LocalPath, configured = true });
        });
        app.MapGet("/api/runs", () => Json(runs.History()));
        app.MapGet("/api/runs/{id:guid}", (Guid id) => runs.Find(id) is { } run ? Json(run) : Error("找不到任务。", 404));
        app.MapGet("/api/runs/{id:guid}/report", (Guid id, bool? download) =>
            RunFile(id, "report", download == true ? $"decksearch-{id:N}.json" : null));
        app.MapGet("/api/runs/{id:guid}/sample", (Guid id) => RunFile(id, "sample"));
        app.MapPost("/api/runs/{id:guid}/cancel", (Guid id) => runs.Cancel(id) ? Json(runs.Find(id)) : Error("该任务已停止。", 409));
        app.MapPost("/api/runs", async (HttpRequest request) =>
        {
            if (!request.HasJsonContentType()) return Error("请求需要 JSON 配置。", 415);
            try
            {
                var form = await JsonSerializer.DeserializeAsync<StartRequest>(request.Body, SearchSettings.JsonOptions, request.HttpContext.RequestAborted);
                var preset = Presets.FirstOrDefault(p => p.Id == form?.Preset);
                if (preset == null || form.Settings == null) return Error("请选择卡池并填写搜索参数。", 400);
                var normalized = NormalizeWebSettings(root, preset, form.Settings);
                ValidateWebSettings(root, preset, normalized);
                return runs.TryStart(preset.Id, normalized, () => Load(root, preset, normalized), out var run)
                    ? Json(run, 202) : Error("已有实验在运行，请等待或停止它。", 409);
            }
            catch (JsonException ex) { return Error($"配置格式有误。{ex.Path}", 400); }
            catch (ArgumentException ex) { return Error(ex.Message, 400); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Error($"无法保存本地运行记录。{ex.Message}", 500);
            }
        });

        app.Lifetime.ApplicationStarted.Register(() => Console.WriteLine($"Reshadow 构筑实验台  {baseAddress}"));
        app.Lifetime.ApplicationStopping.Register(runs.CancelActive);
        app.Run();
        return 0;

        IResult RunFile(Guid id, string kind, string downloadName = null)
        {
            string file = runs.DataFile(id, kind);
            return file == null ? Error(kind == "sample" ? "该任务暂无复验样本。" : "该任务暂无报告。", 404)
                : Results.File(file, "application/json; charset=utf-8", fileDownloadName: downloadName);
        }
    }

    private static SearchSettings NormalizeWebSettings(string root, Preset preset, SearchSettings options)
    {
        string poolPath = PoolPath(root, preset);
        var sourcePool = PoolConfigLoader.LoadPool(poolPath);
        var validPackSet = sourcePool.EnabledPackIds
            .Where(p => !p.StartsWith("testset", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] effectivePacks = options.EnabledPacks?
            .Where(p => !string.IsNullOrWhiteSpace(p) && validPackSet.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (effectivePacks is { Length: 0 })
            effectivePacks = null;
        if (preset.Id == "legends-rise" && effectivePacks == null)
        {
            // 「二代第一弹」= 传说揭幕 + 基本卡；旧的 sv2-basic / sv2-01 是已废弃的包名。
            var firstSet = validPackSet.Where(p => p is "传说揭幕" or "基本卡").ToArray();
            effectivePacks = firstSet.Length > 0 ? firstSet : null;
        }
        else if (preset.Id == "standard" && effectivePacks == null)
            effectivePacks = validPackSet.Order(StringComparer.OrdinalIgnoreCase).ToArray();

        return options with
        {
            PoolFile = poolPath,
            PacksDirectory = PacksRoot(root),
            EnabledPacks = effectivePacks,
        };
    }

    private static CardPoolRuntime Load(string root, Preset preset, SearchSettings options)
        => NormalizeWebSettings(root, preset, options).LoadPool(root);

    private static void ValidateWebSettings(string root, Preset preset, SearchSettings settings)
    {
        settings.Validate();
        int groups = settings.Ais.Length;
        var resolved = settings with
        {
            PoolFile = PoolPath(root, preset),
            PacksDirectory = PacksRoot(root),
        };
        bool isOmegaPreset = preset.Id is "legends-rise" or "standard" && resolved.ShouldUseOmega(root);
        if (groups > 16 || settings.Workers > 32 || settings.Generations > (isOmegaPreset ? 24 : 250)
            || settings.PolicyTrainingRounds > 250 || settings.OpponentsPerAi > 32
            || settings.PopulationPerAi > 250 || settings.MaxDecisions > 10000
            || settings.FinalPairs > 10000 || settings.ScreeningPairs > 10000 || settings.PolicyTrainingPairs > 10000)
            throw new ArgumentException("当前实验参数超过本地界面上限。请减少轮次、组数或对局数。");

        if (isOmegaPreset)
        {
            long slots = groups * 4L;
            long panel = Math.Clamp(settings.OpponentsPerAi * 3L, 4L, Math.Max(4L, slots));
            long chalPerGroup = Math.Clamp(Math.Max(4L, settings.SurvivorsPerAi), 4L, 12L);
            long matPairs = Math.Max(settings.ScreeningPairs + 1L, Math.Clamp((long)settings.FinalPairs, 4L, 32L));
            long holdPairs = Math.Max(4L, Math.Clamp(settings.FinalPairs / 2L, 4L, 24L));
            long ablationPairs = Math.Max(12L, holdPairs * 2L);
            long estOmegaGames = 2L * (
                slots * (slots - 1) / 2 * matPairs
                + settings.Generations * groups * chalPerGroup * panel * (settings.ScreeningPairs + 2L)
                + slots * panel * holdPairs
                + 5L * Math.Min(4L, Math.Max(1L, slots - 1L)) * ablationPairs);
            if (estOmegaGames > 250000)
                throw new ArgumentException("当前 Omega 生态演化预计对局数超过本地上限（25 万局）。请适当调小轮次或对局对数。");
        }
        else if ((long)groups * groups * settings.OpponentsPerAi * Math.Max(
                     (long)settings.PopulationPerAi * settings.ScreeningPairs,
                     2L * settings.SurvivorsPerAi * settings.FinalPairs) > 250000)
        {
            throw new ArgumentException("当前实验规模超过本地界面上限。请减少组数、候选或每个阶段的对局数。");
        }
    }

    /// <summary>训练日志路径：ENV 优先，其次固定的两处约定位置。</summary>
    private static string ResolveTrainLogPath(string root)
    {
        string env = Environment.GetEnvironmentVariable("DECKSEARCH_TRAIN_LOG");
        if (!string.IsNullOrWhiteSpace(env)) return Path.GetFullPath(env);
        string inGame = Path.Combine(root, "train_main.log");
        if (File.Exists(inGame)) return inGame;
        return Path.Combine(root, "..", "train_main.log");
    }

    private static IResult Json<T>(T body, int code = 200) => Results.Json(body, SearchSettings.JsonOptions, statusCode: code);
    private static IResult Error(string message, int code) => Json(new { message }, code);

    private static string FindGameRoot()
    {
        foreach (string path in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                // 数据目录已改为 data/<卡池>/<卡包>/pack.json 两层结构，
                // 旧守卫仍硬性要求 data/packs 存在，导致新布局下永远定位不到 game 根、
                // 实验台一启动就抛「请从 Reshadow 的 game 目录启动」。
                // project.godot 已足以区分 game 根与仓库根，data 只做存在性确认。
                if (File.Exists(Path.Combine(dir.FullName, "project.godot"))
                    && Directory.Exists(Path.Combine(dir.FullName, "data"))) return dir.FullName;
        throw new DirectoryNotFoundException("请从 Reshadow 的 game 目录启动实验台。");
    }
}
