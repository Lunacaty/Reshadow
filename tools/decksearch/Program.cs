using System.Text.Json;

namespace ShadowverseFan.DeckSearch;

internal static class Program
{
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length > 0 && args[0] == "--web") return Dashboard.Start(args[1..]);
            if (args is ["--omega-contract-test"])
                return Omega.OmegaContractChecks.Run();
            if (args is ["--omega-verify-replay", var actionReplay])
                return Omega.OmegaReplayTrace.Run(actionReplay);
            if (args is ["--omega-challenge-study", var challengeCfg])
            {
                string root = Stage1SelfTest.FindGameRoot();
                var pool = Omega.OmegaTrainingPipeline.CreateStandardSubsetSettings(root).LoadPool(root);
                return Omega.OmegaChallengeStudy.RunFromConfigFile(pool, challengeCfg);
            }
            if (args is ["--omega-route-study", var routeCfg])
            {
                string root = Stage1SelfTest.FindGameRoot();
                var pool = Omega.OmegaTrainingPipeline.CreateStandardSubsetSettings(root).LoadPool(root);
                return Omega.OmegaRouteAnalysis.RunFromRequestFile(pool, routeCfg);
            }
            if (args.Length >= 8 && args[0] == "--omega-collect-gumbel")
            {
                string root = Stage1SelfTest.FindGameRoot();
                int workers = args.Length >= 9 ? int.Parse(args[8]) : 16;
                string ancCkpt = args.Length >= 10 && args[9] != "none" ? args[9] : null;
                string ancRnet = args.Length >= 11 && args[10] != "none" ? args[10] : null;
                return Omega.OmegaTrainingPipeline.CollectGumbelDistillStandalone(
                    root, args[1], args[2], args[3], args[4], args[5], int.Parse(args[6]), int.Parse(args[7]), workers, ancCkpt, ancRnet);
            }
            if (args.Length >= 5 && args[0] == "--omega-collect-onpolicy")
            {
                string root = Stage1SelfTest.FindGameRoot();
                var pool = Omega.OmegaTrainingPipeline.CreateStandardSubsetSettings(root).LoadPool(root);
                float temp = args.Length >= 6 ? float.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture) : 1.0f;
                int sims = args.Length >= 7 ? int.Parse(args[6]) : 0;
                int workers = args.Length >= 8 ? int.Parse(args[7]) : 0;
                string oppRnet = args.Length >= 9 ? args[8] : null;
                float closeFrac = args.Length >= 10 ? float.Parse(args[9], System.Globalization.CultureInfo.InvariantCulture) : 0.35f;
                string rostersPath = args.Length >= 11 ? args[10] : null;
                return Omega.OnPolicyTrajectorySerializer.CollectRealSelfPlay(
                    pool, args[1], args[2], int.Parse(args[3]), int.Parse(args[4]), temp, sims, workers, oppRnet, closeFrac, rostersPath);
            }
            if (args.Length >= 3 && args[0] == "--omega-loss-diagnosis")
            {
                string root = Stage1SelfTest.FindGameRoot();
                var pool = Omega.OmegaTrainingPipeline.CreateStandardSubsetSettings(root).LoadPool(root);
                int games = args.Length >= 4 ? int.Parse(args[3]) : 24;
                int seed = args.Length >= 5 ? int.Parse(args[4]) : 20261203;
                int sims = args.Length >= 6 ? int.Parse(args[5]) : 8;
                return Omega.OmegaLossDiagnosis.Run(pool, args[1], args[2], games, seed, sims);
            }
            if (args is ["--omega-matrix-work", var matrixWeights, var matrixOutput, var matrixGames, var matrixWorkers, var matrixSeed])
                return Omega.OmegaMatrixWork.Run(matrixWeights, matrixOutput, int.Parse(matrixGames), int.Parse(matrixWorkers), int.Parse(matrixSeed));
            if (args is ["--omega-collect-selfplay", var sourceRun, var currentModel, var anchorModel,
                var workOutput, var workGames, var firstEpisode, var workWorkers, var workSeed])
                return Omega.OmegaSelfPlayWork.Run(sourceRun, currentModel, anchorModel, workOutput,
                    int.Parse(workGames), int.Parse(firstEpisode), int.Parse(workWorkers), int.Parse(workSeed));
            if (args is ["--omega-resource-study", var resourceWorlds, var resourceWorkers, var resourceSeed])
                return Omega.OmegaResourceStudy.Run(int.Parse(resourceWorlds), int.Parse(resourceWorkers), int.Parse(resourceSeed));
            if (args is ["--omega-collect-drills", var drillCount, var drillWorkers])
                return Omega.OmegaTrainingPipeline.CollectDrillFixture(int.Parse(drillCount), int.Parse(drillWorkers));
            if (args is ["--omega-prepare-study", var studyDirectory, var studyBlocks, var studyWorkers, var studySeed])
                return Omega.OmegaStudyPlan.Prepare(studyDirectory, int.Parse(studyBlocks), int.Parse(studyWorkers), int.Parse(studySeed));
            if (args is ["--omega-allocation-study", var allocationWeights, var allocationPairs, var allocationWorkers, var allocationSeed])
                return Omega.OmegaAllocationStudy.Run(allocationWeights, int.Parse(allocationPairs), int.Parse(allocationWorkers), int.Parse(allocationSeed));
            if (args is ["--omega-audit-report", var auditReport])
                return Omega.OmegaEvaluationProtocol.AuditReport(auditReport);
            if (args is ["--omega-collect-replay", var replayGames, var replayWorkers, var replaySeed])
                return Omega.OmegaTrainingPipeline.CollectReplayFixture(
                    int.Parse(replayGames), int.Parse(replayWorkers), int.Parse(replaySeed));
            if (args is ["--omega-promote", var candidateManifest, var evaluationReport])
                return Omega.OmegaModelRegistry.Promote(candidateManifest, evaluationReport);
            if (args.Length is >= 1 and <= 7 && args[0] == "--omega-baseline")
                return Omega.OmegaResearchRun.Run(args.ElementAtOrDefault(1) ?? "all",
                    args.Length > 2 ? int.Parse(args[2]) : 32, args.Length > 3 ? int.Parse(args[3]) : 0,
                    args.Length > 4 ? int.Parse(args[4]) : Math.Clamp(Environment.ProcessorCount, 1, 12),
                    args.Length > 5 ? int.Parse(args[5]) : 20261128, args.ElementAtOrDefault(6));
            if (args is ["--omega-transfer", var transferPanel, var candidateWeights, var referenceWeights])
                return Omega.OmegaTransferStudy.Run(transferPanel, candidateWeights, referenceWeights);
            if (args.Length is 7 or 8 && args[0] == "--omega-population")
                return Omega.OmegaPopulationStudy.Run(Path.GetFullPath(args[1]), int.Parse(args[2]), int.Parse(args[3]),
                    int.Parse(args[4]), int.Parse(args[5]), int.Parse(args[6]), args.Length == 8 ? int.Parse(args[7]) : 25);
            if (args is ["--self-test"])
            {
                SelfTest.Run();
                return 0;
            }
            if (args is ["--puzzle-test"])
            {
                TacticalBenchmarkSuite.RunAndRequireAll(verbose: true);
                return 0;
            }
            if (args.Length >= 1 && args[0] == "--puzzle-omega")
            {
                string gameRoot = Stage1SelfTest.FindGameRoot();
                var pool = Omega.OmegaTrainingPipeline.CreateStandardSubsetSettings(gameRoot).LoadPool(gameRoot);
                var enc = new Omega.OmegaEncoder(pool);
                string workDir = Path.Combine(gameRoot, ".omega-work");
                Directory.CreateDirectory(workDir);
                string astBank = Path.Combine(workDir, "sv2_01_ast_bank.json");
                enc.SaveAstBankJson(astBank);
                Omega.IOmegaInferencer inf;
                if (args.Length >= 2 && File.Exists(args[1]))
                {
                    inf = new Omega.NativeSimdInferencer(args[1]);
                }
                else
                {
                    var (checkpoint, weightsPath) = Omega.OmegaModelRegistry.Resolve(gameRoot);
                    inf = Omega.ManagedCudaInferencer.CreateBestAvailable(
                        Directory.GetParent(gameRoot)!.FullName, astBank,
                        checkpoint, weightsPath,
                        enc.NumCards, preferCuda: true, encoder: enc);
                }
                using (inf)
                {
                    var res = TacticalBenchmarkSuite.EvaluateAll(pool,
                        (rt, d) => new Omega.GumbelSearchPilot(rt, enc, inf, d, simulationBudget: 16, enableExactLethalVerifier: true),
                        verbose: true);
                    Console.WriteLine($"[Omega Puzzle Result] {res.Count(x => x.Passed)}/{res.Count}");
                    var review = TacticalBenchmarkSuite.Review(res, Omega.OmegaResearchRun.HashFile(astBank));
                    Omega.OmegaResearchRun.WriteJson(Path.Combine(workDir, "tactical-review.json"), review);
                    var gate = Omega.OmegaEvaluationProtocol.TacticsGate(review);
                    Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(gate, SearchSettings.JsonOptions));
                    return gate.Passed ? 0 : 1;
                }
            }
            if (args.Length == 2 && args[0] == "--rnet-load-probe") return RnetLoadProbe.Run(args[1]);
            if (args is ["--stage3-test"])
            {
                Stage3SelfTest.Run(verbose: true);
                return 0;
            }
            if (args is ["--train-omega"])
            {
                Omega.OmegaTrainingPipeline.RunFullCurriculum(verbose: true);
                return 0;
            }
            if (args.Length is 1 or 2 && args[0] == "--refine-v6")
            {
                Omega.OmegaTrainingPipeline.RunCleanStage5Refinement(args.ElementAtOrDefault(1), verbose: true);
                return 0;
            }
            if (args.Length >= 1 && args[0] == "--verify-and-meta")
            {
                int gens = args.Length >= 2 && int.TryParse(args[1], out int g) ? g : 6;
                Omega.OmegaTrainingPipeline.VerifySavedModelAndRunMeta(gens);
                return 0;
            }
            if (args.Length >= 1 && args[0] == "--run-sv2-01-meta")
            {
                int gens = args.Length >= 2 && int.TryParse(args[1], out int g) ? g : 6;
                Omega.OmegaEcologyLab.RunLegendsRiseTabulaRasa(metaGenerations: gens, verbose: true);
                return 0;
            }
            if (args.Length is < 1 or > 2 || args[0] is "-h" or "--help")
            {
                Console.Error.WriteLine("用法：DeckSearch <配置.json> [结果.json]");
                Console.Error.WriteLine("自测：DeckSearch --self-test | --stage3-test | --puzzle-test | --puzzle-omega");
                Console.Error.WriteLine("训练：DeckSearch --train-omega | --refine-v6 | --verify-and-meta [代数]");
                Console.Error.WriteLine("研究：DeckSearch --omega-baseline [条件|all] [区块数] [首区块] [workers] [种子] [RNET]");
                Console.Error.WriteLine("泛化：DeckSearch --omega-transfer <面板.json> <候选.rnet> <参照.rnet>");
                Console.Error.WriteLine("种群：DeckSearch --omega-population <RNET> <轮数> <重复数> <workers> <种子> <每格对子数> [人数]");
                Console.Error.WriteLine("演化：DeckSearch --run-sv2-01-meta [代数]");
                Console.Error.WriteLine("实验台：DeckSearch --web [端口]");
                return args.Length == 1 ? 0 : 2;
            }
            string configPath = Path.GetFullPath(args[0]);
            string folder = Path.GetDirectoryName(configPath)!;
            var settings = JsonSerializer.Deserialize<SearchSettings>(File.ReadAllText(configPath), SearchSettings.JsonOptions)
                ?? throw new ArgumentException("配置不能为空。");
            settings.Validate();
            string output = args.Length == 2 ? Path.GetFullPath(args[1])
                : Path.Combine(folder, Path.GetFileNameWithoutExtension(configPath) + ".result.json");
            if (string.Equals(configPath, output, OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                throw new ArgumentException("结果文件应与配置文件使用不同路径。");

            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, ev) => { ev.Cancel = true; cancellation.Cancel(); };
            var started = System.Diagnostics.Stopwatch.StartNew();
            string destination = Path.GetDirectoryName(output)!;
            Directory.CreateDirectory(destination);
            string pending = Path.Combine(destination, $".tmp-decksearch-{Guid.NewGuid():N}");
            string rootDir = Stage1SelfTest.FindGameRoot();

            if (settings.ShouldUseOmega(rootDir))
            {
                Omega.OmegaMetaReport omegaReport;
                try
                {
                    var (omega, compat) = Omega.OmegaEcologyLab.RunFromCli(
                        rootDir, folder, settings, Console.Error.WriteLine, cancellation.Token);
                    omegaReport = omega;
                    using (var resultFile = File.Open(pending, FileMode.CreateNew, FileAccess.Write))
                        JsonSerializer.Serialize(resultFile, compat, SearchSettings.JsonOptions);
                    File.Move(pending, output, overwrite: true);
                }
                finally { File.Delete(pending); }

                Console.WriteLine($"[Reshadow-Omega] 对局 {omegaReport.TotalGamesPlayed} 局，耗时 {started.Elapsed.TotalSeconds:F1} 秒。报告 {output}");
                foreach (var profile in settings.Ais)
                {
                    var best = omegaReport.RankedArchetypes.FirstOrDefault(x =>
                            x.Id.StartsWith(profile.Id + "·", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(x.Id, profile.Id, StringComparison.OrdinalIgnoreCase))
                        ?? omegaReport.RankedArchetypes.FirstOrDefault(x =>
                            string.Equals(x.Clan, profile.LeaderClan, StringComparison.OrdinalIgnoreCase));
                    Console.WriteLine(best == null
                        ? $"{profile.Id} 没有入围构筑"
                        : $"{profile.Id} 代表流派 {best.Id} 环境胜率 {best.ExpectedMetaWinRate:P1}，稳态占比 {best.MetaShare:P1}");
                }
                return omegaReport.InvalidPairs == 0 ? 0 : 1;
            }

            SearchReport report;
            try
            {
                using (var resultFile = File.Open(pending, FileMode.CreateNew, FileAccess.Write))
                {
                    var search = new Tournament(settings, () => settings.LoadPool(folder));
                    report = search.Run(Console.Error.WriteLine, cancellation.Token);
                    JsonSerializer.Serialize(resultFile, report, SearchSettings.JsonOptions);
                }
                File.Move(pending, output, overwrite: true);
            }
            finally { File.Delete(pending); }
            Console.WriteLine($"对局 {report.GamesPlayed} 局，耗时 {started.Elapsed.TotalSeconds:F1} 秒。报告 {output}");
            foreach (var profile in settings.Ais)
            {
                var best = report.Finalists.FirstOrDefault(x => x.Ai == profile.Id && x.Result.InvalidPairs == 0);
                Console.WriteLine(best == null
                    ? $"{profile.Id} 没有通过完整复验的构筑"
                    : $"{profile.Id} 最佳复验得分 {best.Result.Score:P1}，{best.Result.ValidPairs * 2} 局");
            }
            return settings.Ais.All(ai => report.Finalists.Any(x => x.Ai == ai.Id && x.Result.InvalidPairs == 0)) ? 0 : 1;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("已取消搜索。");
            return 130;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Environment.GetEnvironmentVariable("OMEGA_DEBUG_STACKS") == "1" ? ex.ToString() : ex.Message);
            return 2;
        }
    }
}
