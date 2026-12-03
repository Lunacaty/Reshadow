namespace ShadowverseFan.DeckSearch.Omega;

internal sealed class OmegaFrozenModel : IDisposable
{
    internal IOmegaInferencer Model { get; }
    internal string[] Artifacts { get; }
    private readonly bool _cuda;

    internal OmegaFrozenModel(string gameRoot, string directory, string role, string original, OmegaEncoder encoder)
    {
        string repository = Directory.GetParent(gameRoot)!.FullName;
        string source = Path.GetFullPath(original);
        string prefix = Path.Combine(directory, role);
        string rnet = prefix + ".rnet", bank = prefix + "-ast.json", checkpoint = prefix + ".pt";
        CopyFrozen(source, rnet);
        string temporaryBank = bank + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            encoder.SaveAstBankJson(temporaryBank);
            CopyFrozen(temporaryBank, bank);
        }
        finally { File.Delete(temporaryBank); }
        _cuda = Environment.GetEnvironmentVariable("OMEGA_USE_CUDA") != "0";
        if (!_cuda)
        {
            Model = new NativeSimdInferencer(rnet);
            Artifacts = [bank, rnet];
            return;
        }
        string originalCheckpoint = Path.ChangeExtension(source, ".pt");
        if (!File.Exists(originalCheckpoint)) throw new FileNotFoundException("CUDA study requires the paired checkpoint.", originalCheckpoint);
        CopyFrozen(originalCheckpoint, checkpoint);
        string vocab = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + "_base_vocab.json");
        if (!File.Exists(vocab) && Path.GetFileName(source) == "sv2_01_omega.rnet")
            vocab = Path.Combine(Path.GetDirectoryName(source)!, "sv2_01_base_vocab.json");
        if (!File.Exists(vocab)) throw new FileNotFoundException("Frozen checkpoint is missing its token vocabulary.", vocab);
        CopyFrozen(vocab, prefix + "_base_vocab.json");
        var effective = ManagedCudaInferencer.EnsurePoolCompatibleWeightsEx(repository, bank, checkpoint, rnet, encoder.NumCards, encoder);
        Model = ManagedCudaInferencer.CreateBestAvailable(repository, effective.AstBankPath, effective.CkptPath,
            effective.RnetPath, encoder.NumCards, preferCuda: true, encoder: encoder);
        if (Model is not ManagedCudaInferencer) throw new InvalidOperationException("Requested CUDA study backend is unavailable.");
        Artifacts = [effective.AstBankPath, effective.CkptPath, effective.RnetPath, Path.Combine(repository, "tools", "reshadow_omega", "omega_core.py")];
    }

    private static void CopyFrozen(string source, string destination)
    {
        if (File.Exists(destination))
        {
            if (OmegaResearchRun.HashFile(source) != OmegaResearchRun.HashFile(destination))
                throw new InvalidDataException("Frozen work artifact changed: " + destination);
            return;
        }
        File.Copy(source, destination);
    }

    internal void RequireHealthy()
    {
        if (_cuda && Model is ManagedCudaInferencer inference &&
            (inference.Counters.CudaFaults != 0 || inference.Counters.SimdItems != 0))
            throw new InvalidOperationException("Frozen CUDA study recorded inference faults or SIMD fallback.");
    }
    public void Dispose() => Model.Dispose();
}
