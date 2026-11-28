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
    private sealed record Preset(string Id, string Name, string PoolFile, string[] Clans);
    private sealed record StartRequest(string Preset, SearchSettings Settings);
    private sealed record CatalogCard(int Id, string Name, string Pack, string Clan, string Kind, int Cost);
    private sealed record Catalog(string[] Packs, IReadOnlyList<CatalogCard> Cards);

    private static readonly Preset[] Presets =
    [
        new("legends-rise", "二代第一弹 · 传说揭幕 (Omega)", "official-standard.pool.json", ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"]),
        new("standard", "二代官方全卡池", "official-standard.pool.json", ["精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者"]),
        new("sv1", "一代卡池", "sv1.pool.json", ["精灵", "皇家护卫", "巫师", "龙族", "死灵术士", "吸血鬼", "主教", "复仇者"]),
    ];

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
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, port);
            o.Limits.MaxRequestBodySize = 1024 * 1024;
        });
        var app = builder.Build();
        var catalogs = new ConcurrentDictionary<string, Lazy<Task<Catalog>>>();
        string baseAddress = $"http://127.0.0.1:{port}";

        app.Use(async (context, next) =>
        {
            if (context.Request.Host.Port != port || context.Request.Host.Host is not ("127.0.0.1" or "localhost"))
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
                    PoolFile = Path.Combine(root, "data", "pools", preset.PoolFile),
                    PacksDirectory = Path.Combine(root, "data", "packs"),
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
        string poolPath = Path.Combine(root, "data", "pools", preset.PoolFile);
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
            effectivePacks = ["sv2-basic", "sv2-01"];
        else if (preset.Id == "standard" && effectivePacks == null)
            effectivePacks = validPackSet.Order(StringComparer.OrdinalIgnoreCase).ToArray();

        return options with
        {
            PoolFile = poolPath,
            PacksDirectory = Path.Combine(root, "data", "packs"),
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
            PoolFile = Path.Combine(root, "data", "pools", preset.PoolFile),
            PacksDirectory = Path.Combine(root, "data", "packs"),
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

    private static IResult Json<T>(T body, int code = 200) => Results.Json(body, SearchSettings.JsonOptions, statusCode: code);
    private static IResult Error(string message, int code) => Json(new { message }, code);

    private static string FindGameRoot()
    {
        foreach (string path in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
            for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "project.godot"))
                    && Directory.Exists(Path.Combine(dir.FullName, "data", "packs"))) return dir.FullName;
        throw new DirectoryNotFoundException("请从 Reshadow 的 game 目录启动实验台。");
    }
}
