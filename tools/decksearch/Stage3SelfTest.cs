using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using ShadowverseFan.DeckSearch.Omega;
using ShadowverseFan.KernelV3.Battle;
using ShadowverseFan.KernelV3.Packs;

namespace ShadowverseFan.DeckSearch;

internal static class Stage3SelfTest
{
    public static string PythonExe => ResolvePythonExe();

    private static string ResolvePythonExe()
    {
        string env = Environment.GetEnvironmentVariable("OMEGA_PYTHON");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env))
            return env;
        if (OperatingSystem.IsWindows())
        {
            string[] candidates =
            [
                @"E:\Tools\Anaconda3\envs\RagForPhilosophy\python.exe",
                @"E:\Tools\Anaconda3\python.exe",
                @"E:\Tools\Py\python.exe",
            ];
            foreach (string c in candidates)
                if (File.Exists(c)) return c;
            return "python";
        }
        // 优先当前激活的虚拟环境，其次再退回系统 python3。
        string venv = Environment.GetEnvironmentVariable("VIRTUAL_ENV");
        if (!string.IsNullOrWhiteSpace(venv))
        {
            string vpy = Path.Combine(venv, "bin", "python");
            if (File.Exists(vpy)) return vpy;
        }
        return "python3";
    }

    public static void Run(bool verbose = true)
    {
        string gameRoot = Stage1SelfTest.FindGameRoot();
        string repoRoot = Directory.GetParent(gameRoot)!.FullName;
        string workDir = Path.Combine(gameRoot, ".omega-work");
        bool workDirExistedBefore = Directory.Exists(workDir);
        Directory.CreateDirectory(workDir);

        string astBankPath = Path.Combine(workDir, "sv2_01_ast_bank.json");
        string initCkptPath = Path.Combine(workDir, "stage3_init.pt");
        string initRnetPath = Path.Combine(workDir, "stage3_init.rnet");
        try
        {
            var settings = new SearchSettings
            {
                PoolFile = Path.Combine(gameRoot, "data", "pools", "official-standard.pool.json"),
                PacksDirectory = Path.Combine(gameRoot, "data", "packs"),
                EnabledPacks = ["sv2-basic", "sv2-01"],
                Ais = new[] { "精灵", "皇家护卫", "巫师", "龙族", "梦魇", "主教", "超越者" }
                    .Select(c => new AiSettings { Id = c, LeaderClan = c, IncludeNeutral = true }).ToArray(),
            };
            var pool = settings.LoadPool(gameRoot);
            var view = pool.ToCardPoolView();
            var encoder = new OmegaEncoder(pool);

            encoder.SaveAstBankJson(astBankPath);

            string scriptPath = Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py");
            RunPython([scriptPath, "--mode", "init", "--ast-bank", astBankPath, "--ckpt", initCkptPath, "--rnet", initRnetPath]);

            var samplePositions = CollectDiverseObservations(pool, view, settings, encoder, count: 64);

            using (var nativeSimd = new NativeSimdInferencer(initRnetPath))
            {
                var nativePreds = samplePositions.Select(p => nativeSimd.Evaluate(p)).ToArray();

                int port = Omega.ManagedCudaInferencer.PickFreePort();
                using var daemonFp32 = StartDaemon(scriptPath, astBankPath, initCkptPath, port, fp16: false);
                try
                {
                    OmegaPrediction[] cudaPreds;
                    using (var cudaClient = new CudaTcpBatchClient("127.0.0.1", port, encoder.NumCards, maxBatch: 64))
                        cudaPreds = cudaClient.EvaluateBatch(samplePositions);

                    float maxDiff = 0f;
                    for (int i = 0; i < samplePositions.Count; i++)
                    {
                        maxDiff = Math.Max(maxDiff, Math.Abs(nativePreds[i].WinScore - cudaPreds[i].WinScore));
                        for (int a = 0; a < samplePositions[i].ActionCount; a++)
                            maxDiff = Math.Max(maxDiff, Math.Abs(nativePreds[i].PolicyLogits[a] - cudaPreds[i].PolicyLogits[a]));
                        for (int c = 0; c < encoder.NumCards; c++)
                            maxDiff = Math.Max(maxDiff, Math.Abs(nativePreds[i].OpponentDeckPosterior[c] - cudaPreds[i].OpponentDeckPosterior[c]));
                        for (int t = 0; t < OmegaEncoder.MaxEntityTokens; t++)
                        {
                            maxDiff = Math.Max(maxDiff, Math.Abs(nativePreds[i].HiddenSlotTopCardScores[t] - cudaPreds[i].HiddenSlotTopCardScores[t]));
                            if (nativePreds[i].HiddenSlotTopCardScores[t] > 0.05f && nativePreds[i].HiddenSlotTopCardIdx[t] != cudaPreds[i].HiddenSlotTopCardIdx[t])
                                throw new InvalidOperationException($"Stage 3 暗牌槽位 Top1 预测下标不一致：pos={i}, slot={t}, simd={nativePreds[i].HiddenSlotTopCardIdx[t]}, cuda={cudaPreds[i].HiddenSlotTopCardIdx[t]}");
                        }
                    }

                    if (maxDiff > 1e-4f)
                        throw new InvalidOperationException($"Stage 3 PyTorch FP32 与 C# NativeSIMD 数值误差超标：maxDiff={maxDiff:E3} >= 1e-4");
                }
                finally
                {
                    StopDaemon(port, daemonFp32);
                }
            }

            int portFp16 = Omega.ManagedCudaInferencer.PickFreePort();
            using (var daemonFp16 = StartDaemon(scriptPath, astBankPath, initCkptPath, portFp16, fp16: true))
            {
                try
                {
                    var benchBatch = Enumerable.Range(0, 256).Select(k => samplePositions[k % samplePositions.Count]).ToArray();
                    using var warmClient = new CudaTcpBatchClient("127.0.0.1", portFp16, encoder.NumCards, maxBatch: 256);
                    for (int w = 0; w < 4; w++) _ = warmClient.EvaluateBatch(benchBatch);

                    const int totalBatches = 40;
                    var sw = Stopwatch.StartNew();
                    Parallel.For(0, totalBatches, new ParallelOptions { MaxDegreeOfParallelism = 4 }, _ =>
                    {
                        var preds = warmClient.EvaluateBatch(benchBatch);
                        if (preds.Length == 0) throw new InvalidOperationException();
                    });
                    sw.Stop();
                    double evalsPerSec = (totalBatches * benchBatch.Length) / Math.Max(1e-6, sw.Elapsed.TotalSeconds);
                    double minThroughput = OperatingSystem.IsWindows() ? 5000 : 12000;
                    if (evalsPerSec < minThroughput)
                        throw new InvalidOperationException($"Stage 3 GPU 批推理吞吐未达标：{evalsPerSec:F0} evals/s < {minThroughput:F0} evals/s");

                    if (verbose)
                        Console.WriteLine($"[Stage 3 PASS] 卡池 AST 编码 {encoder.NumCards} 张卡，FP32 PyTorch<->C# SIMD 最大误差 <1e-4，CUDA FP16 批吞吐 {evalsPerSec:F0} 局面/秒。");
                }
                finally
                {
                    StopDaemon(portFp16, daemonFp16);
                }
            }

            VerifyMultiPackZeroShotAdaptation(gameRoot, repoRoot, workDir, verbose);
        }
        finally
        {
            foreach (var tmp in new[] { astBankPath, initCkptPath, initRnetPath })
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            if (!workDirExistedBefore)
                try { if (Directory.Exists(workDir) && !Directory.EnumerateFileSystemEntries(workDir).Any()) Directory.Delete(workDir); } catch { }
        }
    }

    private static void VerifyMultiPackZeroShotAdaptation(string gameRoot, string repoRoot, string workDir, bool verbose)
    {
        string prodCkpt = Path.Combine(gameRoot, "tools", "decksearch", "models", "sv2_01_omega.pt");
        string prodRnet = Path.Combine(gameRoot, "tools", "decksearch", "models", "sv2_01_omega.rnet");
        string pack02Dir = Path.Combine(gameRoot, "data", "packs", "sv2-02");
        if (!File.Exists(prodCkpt) || !Directory.Exists(pack02Dir)) return;

        var expSettings = new SearchSettings
        {
            PoolFile = Path.Combine(gameRoot, "data", "pools", "official-standard.pool.json"),
            PacksDirectory = Path.Combine(gameRoot, "data", "packs"),
            EnabledPacks = ["sv2-basic", "sv2-01", "sv2-02"],
            Ais = [new AiSettings { Id = "巫师", LeaderClan = "巫师", IncludeNeutral = true }],
        };
        var expPool = expSettings.LoadPool(gameRoot);
        var expView = expPool.ToCardPoolView();
        var expEnc = new OmegaEncoder(expPool);
        if (expEnc.NumCards <= 293)
            throw new InvalidOperationException($"期望扩展卡包后卡牌数 > 293，实际 {expEnc.NumCards}。");

        string tmpAst = Path.Combine(workDir, "test_sv2_02_ast.json");
        expEnc.SaveAstBankJson(tmpAst);
        var (adCkpt, adRnet) = ManagedCudaInferencer.EnsurePoolCompatibleWeights(
            repoRoot, tmpAst, prodCkpt, prodRnet, expEnc.NumCards, expEnc);
        try
        {
            using var simd = new NativeSimdInferencer(adRnet);
            if (simd.NumCards != expEnc.NumCards)
                throw new InvalidOperationException($"适配后 RNET 卡牌数不匹配：{simd.NumCards} != {expEnc.NumCards}");

            var gen = new SynergyDeckGenerator(expPool, expView, expSettings.Ais[0], expEnc.SemanticProfiles);
            var d = gen.SampleTabulaRasa(new Random(2026), 0.5, 0.5)!;
            var st = expPool.CreateBattleState(99, expView, loadInstalledContent: false, captureBattleLogs: false);
            var rn = new MatchRunner(st);
            rn.StartWithProfiles(0, d.Deck, d.Profile, d.Deck, d.Profile);
            var sv202Card = expPool.AllCards.Values.First(c => c.PackId == "sv2-02" && !c.IsToken);
            st.Players[0].Hand.Clear();
            st.CreateEntity(sv202Card.CardId, ShadowverseFan.KernelV3.Core.ZoneRef.Hand, 0);
            rn.ConfirmMulligan();
            var acts = Arena.SmartLegalActions(rn);
            var obs = expEnc.EncodeMainPhase(rn, acts, 0);
            var pred = simd.Evaluate(obs);
            if (!float.IsFinite(pred.WinScore) || pred.PolicyLogits.Any(x => !float.IsFinite(x)))
                throw new InvalidOperationException("跨卡包零样本适配后推理产生非有限数值。");
            int newPackCardIdx = expEnc.CardIdToIndex[sv202Card.CardId];
            float newCardPrior = pred.OpponentDeckPosterior[newPackCardIdx];
            if (newCardPrior < 0.03f || newCardPrior > 0.85f)
                throw new InvalidOperationException($"跨卡包未见新卡初始信念先验未校准（期望落在合理先验区间 [0.03, 0.85]，实测 {newCardPrior:F3} 张）！");

            // 验证即使 AST 词表下标完全重排（不依赖顺序切片），omega_core.py 仍按 Token 名称精确对齐嵌入
            var permEnc = new OmegaEncoder(expPool, new Dictionary<string, int> { ["PAD"] = 0, ["UNK"] = 1 });
            string permAst = Path.Combine(workDir, "test_sv2_02_perm_ast.json");
            string permRnet = Path.Combine(workDir, "test_sv2_02_perm.rnet");
            try
            {
                permEnc.SaveAstBankJson(permAst);
                string scriptPath = Path.Combine(repoRoot, "tools", "reshadow_omega", "omega_core.py");
                RunPython([scriptPath, "--mode", "adapt", "--ast-bank", permAst, "--ckpt", prodCkpt, "--rnet", permRnet]);
                using var permSimd = new NativeSimdInferencer(permRnet);
                var permPred = permSimd.Evaluate(permEnc.EncodeMainPhase(rn, acts, 0));
                if (Math.Abs(pred.WinScore - permPred.WinScore) > 1e-4f)
                    throw new InvalidOperationException($"跨卡包词表乱序按名映射误差超标：diff={Math.Abs(pred.WinScore - permPred.WinScore):E3}");
            }
            finally
            {
                foreach (var pf in new[] { permAst, permRnet })
                    try { if (File.Exists(pf)) File.Delete(pf); } catch { }
            }

            if (verbose)
                Console.WriteLine($"[Stage 3 Multi-Pack PASS] sv2-basic+sv2-01+sv2-02 ({expEnc.NumCards} 张卡) 零样本 AST 适配与乱序词表按名映射验证通过。");
        }
        finally
        {
            string poolSig = ManagedCudaInferencer.ComputePoolSignature(expEnc, tmpAst, expEnc.NumCards);
            string adaptedAst = Path.Combine(workDir, $"adapted_{poolSig}_ast.json");
            foreach (var f in new[] { tmpAst, adaptedAst, adCkpt, adRnet })
                try { if (f != prodCkpt && f != prodRnet && File.Exists(f)) File.Delete(f); } catch { }
        }
    }

    private static List<EncodedObservation> CollectDiverseObservations(
        CardPoolRuntime pool, CardPool view, SearchSettings settings, OmegaEncoder encoder, int count)
    {
        var rng = new Random(30303);
        var factories = settings.Ais.Select(ai => new DeckFactory(pool, view, ai)).ToArray();
        var decks = factories.Select(f => Enumerable.Range(0, 32).Select(_ => f.Propose(rng, null)).First(x => x != null)).ToArray();

        var list = new List<EncodedObservation>(count);
        int gameIdx = 0;
        while (list.Count < count)
        {
            var d0 = decks[gameIdx % decks.Length];
            var d1 = decks[(gameIdx * 2 + 3) % decks.Length];
            int seed = Seeds.Combine(5510, gameIdx++);
            var state = pool.CreateBattleState(seed, view, loadInstalledContent: false, captureBattleLogs: false);
            var runner = new MatchRunner(state);
            var tracker = new PublicHandTracker(0);
            runner.StartWithProfiles(0, d0.Deck, d0.Profile, d1.Deck, d1.Profile);
            tracker.RecordPreMulliganHand(state);
            if (list.Count < count)
                list.Add(encoder.EncodeMulligan(state, 0));
            runner.ConfirmMulligan();
            tracker.RecordPostMulliganHand(state);

            int step = 0;
            while (runner.Phase == MatchPhase.Playing && step++ < 60 && list.Count < count)
            {
                if (runner.PendingChoice is { } p)
                {
                    var distinct = p.Candidates.Distinct().ToArray();
                    if (distinct.Length > 1 && list.Count < count)
                        list.Add(encoder.EncodePendingChoice(runner, p, distinct));
                    runner.SubmitChoice(p.ChoiceId, p.Candidates.Take(p.MinSelect).ToArray());
                    continue;
                }
                var acts = Arena.SmartLegalActions(runner);
                if (acts.Count > 1 && runner.ActivePlayer == 0 && step >= 4)
                {
                    // 同时覆盖普通观测与 c_idx <= -2 (maskedZeroShotCardIds) 纯 AST 路径，确保 PyTorch full_norm 与 C# SIMD 尾部表严格对齐
                    HashSet<int> zsMask = (list.Count % 4 == 3)
                        ? state.Players[0].Hand.Where(h => h.Def != null).Take(2).Select(h => h.Def.CardId).ToHashSet()
                        : null;
                    list.Add(encoder.EncodeMainPhase(runner, acts, 0, tracker, zsMask));
                }
                runner.Execute(acts[step % acts.Count]);
            }
        }
        return list;
    }

    internal static Process StartDaemon(string scriptPath, string astBankPath, string ckptPath, int port, bool fp16, Action<string> onStderrLine = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = PythonExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            // 守护进程失败时若不捕获 stderr，Python 侧堆栈完全不可见（只剩一个「端口超时」）。
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            // 父进程 PID 监视线程靠 stdin 的 EOF 判定父进程已死：
            // 不重定向 stdin 时子进程会继承宿主控制台，父进程被强杀后管道不会关闭，
            // 孤儿 python.exe 就会长期占住显存（本机 8GB 卡上这是致命的）。
            RedirectStandardInput = true,
        };
        psi.ArgumentList.Add(scriptPath);
        psi.ArgumentList.Add("--mode");
        psi.ArgumentList.Add("daemon");
        psi.ArgumentList.Add("--ast-bank");
        psi.ArgumentList.Add(astBankPath);
        if (!string.IsNullOrEmpty(ckptPath))
        {
            psi.ArgumentList.Add("--ckpt");
            psi.ArgumentList.Add(ckptPath);
        }
        psi.ArgumentList.Add("--port");
        psi.ArgumentList.Add(port.ToString());
        if (fp16) psi.ArgumentList.Add("--fp16");

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 Python CUDA 守护进程。");
        // 异步排空两个管道，避免缓冲区写满把子进程阻塞在 write 上。
        var stderrBuf = new System.Text.StringBuilder();
        // Python 侧在 listen 之后会打印一行 "READY port=... device=... cards=..."。
        // 这是「真的已绑定端口且模型已加载」的唯一权威信号；只用 TCP 探活会把
        // 「端口刚好被别的进程占用」误判成就绪。故两者都要满足。
        var stdoutSeenReady = false;
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null && e.Data.StartsWith("READY", StringComparison.Ordinal)) stdoutSeenReady = true;
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (stderrBuf) stderrBuf.AppendLine(e.Data);
            // 守护进程在请求处理中抛异常时只会关连接，C# 侧看到的是 EndOfStreamException，
            // 真正的 Python traceback 留在 stderrBuf 里、进程不退出就永不显示。转发出去。
            try { onStderrLine?.Invoke(e.Data); } catch { }
        };
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();

        // 显存被其他进程占用时，torch 导入 + 权重加载冷启动可明显超过 20 秒；
        // 超时上限放宽，并由 OMEGA_DAEMON_TIMEOUT_SEC 覆盖（训练环境可按需调大）。
        int timeoutMs = int.TryParse(Environment.GetEnvironmentVariable("OMEGA_DAEMON_TIMEOUT_SEC"), out int tsec) && tsec > 0
            ? tsec * 1000
            : 90000;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (proc.HasExited)
            {
                string detail;
                lock (stderrBuf) detail = stderrBuf.ToString().Trim();
                throw new InvalidOperationException($"CUDA 守护进程异常退出，exitCode={proc.ExitCode}。{(detail.Length > 0 ? "stderr: " + detail : "(无 stderr 输出)")}");
            }
            if (stdoutSeenReady)
            {
                try
                {
                    using var probe = new TcpClient();
                    probe.Connect("127.0.0.1", port);
                    return proc;
                }
                catch { /* READY 已打印但监听尚未完全就绪：继续轮询 */ }
            }
            Thread.Sleep(120);
        }
        KillTree(proc);
        string tail;
        lock (stderrBuf) tail = stderrBuf.ToString().Trim();
        throw new TimeoutException($"等待 CUDA 守护进程端口监听超时（{timeoutMs / 1000}s）。{(tail.Length > 0 ? "stderr: " + tail : "(无 stderr 输出)")}");
    }

    internal static void StopDaemon(int port, Process proc)
    {
        try
        {
            using var c = new TcpClient("127.0.0.1", port);
            using var s = c.GetStream();
            using var bw = new BinaryWriter(s);
            bw.Write(0x51554954);
            bw.Write(0);
            bw.Write(0);
            bw.Flush();
        }
        catch { }
        try { if (proc != null && !proc.WaitForExit(1000)) KillTree(proc); } catch { }
    }

    /// <summary>连子进程一起杀：Python 守护进程可能派生 worker，只杀父进程会留下残留占用显存。</summary>
    private static void KillTree(Process proc)
    {
        try { if (proc != null && !proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
    }

    internal static void RunPython(IReadOnlyList<string> args, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var psi = new ProcessStartInfo
        {
            FileName = PythonExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            // 必须重定向两个管道：训练/演化脚本在显存不足、数据损坏、参数异常时退出，
            // 若不捕获输出，C# 侧只剩一个退出码，--web 后台任务与无人值守训练里完全没有堆栈可查。
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi)!;

        var errBuf = new System.Text.StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data != null) { lock (errBuf) errBuf.AppendLine(e.Data); } };
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) Console.WriteLine(e.Data); };
        proc.BeginErrorReadLine();
        proc.BeginOutputReadLine();

        using var reg = cancellation.Register(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        });
        try
        {
            proc.WaitForExit();
            // 异步读取线程要跑完，否则 stderr 尾部可能还没落到缓冲里。
            proc.WaitForExit();
        }
        finally
        {
            if (cancellation.IsCancellationRequested)
                try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
        }
        cancellation.ThrowIfCancellationRequested();
        if (proc.ExitCode != 0)
        {
            string errTail;
            lock (errBuf)
            {
                string all = errBuf.ToString().Trim();
                errTail = all.Length <= 4000 ? all : all.Substring(all.Length - 4000);
            }
            throw new InvalidOperationException(
                $"Python 执行失败 (exitCode={proc.ExitCode})：{string.Join(" ", args)}"
                + (errTail.Length > 0 ? Environment.NewLine + "stderr:" + Environment.NewLine + errTail : "（无 stderr 输出）"));
        }
    }
}
