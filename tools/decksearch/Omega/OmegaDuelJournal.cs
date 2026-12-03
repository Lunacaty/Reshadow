using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

/// <summary>Completed match blocks, bound to immutable inputs and a single writer.</summary>
internal sealed class OmegaDuelJournal : IDisposable
{
    private readonly string _directory;
    private readonly FileStream _lease;
    private readonly object _commitLock = new();
    private readonly int _gamesPerBlock;
    private int _restoredBlocks;
    internal int RestoredBlocks => Volatile.Read(ref _restoredBlocks);
    internal string EvidenceDirectory => _directory;

    internal OmegaDuelJournal(string directory, string fingerprint, int gamesPerBlock = 4)
    {
        if (gamesPerBlock is not (1 or 2 or 4)) throw new ArgumentOutOfRangeException(nameof(gamesPerBlock));
        _gamesPerBlock = gamesPerBlock;
        if (gamesPerBlock == 2) fingerprint = "paired-games-v1:" + fingerprint;
        if (gamesPerBlock == 1) fingerprint = "single-game-v1:" + fingerprint;
        _directory = Directory.CreateDirectory(directory).FullName;
        _lease = new FileStream(Path.Combine(_directory, "writer.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None);
        try
        {
            string identity = Path.Combine(_directory, "identity.json");
            if (File.Exists(identity))
            {
                if (JsonSerializer.Deserialize<string>(File.ReadAllText(identity)) != fingerprint)
                    throw new InvalidDataException("Duel resume inputs differ from the frozen journal.");
            }
            else OmegaResearchRun.WriteJson(identity, fingerprint);
        }
        catch { _lease.Dispose(); throw; }
    }

    private string PathFor(int index) => Path.Combine(_directory, $"{index:D8}.json");

    internal OmegaDuelBlock Restore(OmegaScheduleBlock fixture)
    {
        string path = PathFor(fixture.Index);
        if (!File.Exists(path)) return null;
        var block = JsonSerializer.Deserialize<OmegaDuelBlock>(File.ReadAllText(path), SearchSettings.JsonOptions)
            ?? throw new InvalidDataException($"Empty duel block {path}");
        if (block.Index != fixture.Index || block.Seed != fixture.Seed || block.DeckA != fixture.DeckA ||
            block.DeckB != fixture.DeckB || block.ClanA != fixture.ClanA || block.ClanB != fixture.ClanB ||
            block.Winners.Length != _gamesPerBlock || !double.IsFinite(block.WallSeconds) || block.WallSeconds < 0)
            throw new InvalidDataException($"Duel block conflicts with schedule: {path}");
        // Invalid attempts remain evidence, and are retried on resume.
        if (!block.Winners.All(OmegaEvaluationProtocol.IsValid)) return null;
        ValidateReplays(block);
        Interlocked.Increment(ref _restoredBlocks);
        return block;
    }

    internal void Commit(OmegaDuelBlock block)
    {
        lock (_commitLock)
        {
            if (block.Winners.Length != _gamesPerBlock || !block.Winners.All(OmegaEvaluationProtocol.IsValid))
            {
                OmegaResearchRun.WriteJson(Path.Combine(_directory, $"attempt-{block.Index:D8}-{Guid.NewGuid():N}.json"), block);
                return;
            }
            string path = PathFor(block.Index);
            ValidateReplays(block);
            if (File.Exists(path))
            {
                var previous = JsonSerializer.Deserialize<OmegaDuelBlock>(File.ReadAllText(path), SearchSettings.JsonOptions);
                if (previous == null || previous.Seed != block.Seed || previous.DeckA != block.DeckA ||
                    previous.DeckB != block.DeckB || previous.ClanA != block.ClanA || previous.ClanB != block.ClanB ||
                    !previous.Winners.SequenceEqual(block.Winners) ||
                    OmegaEvidence.Fingerprint(previous.Replays) != OmegaEvidence.Fingerprint(block.Replays))
                    throw new InvalidDataException("Conflicting result for an already committed duel block.");
                return;
            }
            OmegaResearchRun.WriteJson(path, block);
        }
    }
    private void ValidateReplays(OmegaDuelBlock block)
    {
        if (block.Replays == null) return; // Historical journals predate action recording.
        if (block.Replays.Length != _gamesPerBlock || block.Replays.Any(r => r == null))
            throw new InvalidDataException("A recorded block requires one complete trace per game.");
        for (int index = 0; index < block.Replays.Length; index++)
        {
            var replay = block.Replays[index];
            string path = Path.GetFullPath(replay.File, _directory);
            if (!Path.GetRelativePath(_directory, path).StartsWith("replays" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !OmegaEvaluationProtocol.IsValid(replay.Winner) || !File.Exists(path)
                || OmegaResearchRun.HashFile(path) != replay.Sha256)
                throw new InvalidDataException("Committed replay is missing, corrupt, or outside its journal.");
            int scored = replay.ScorePlayer == 1 && replay.Winner is 0 or 1 ? 1 - replay.Winner : replay.Winner;
            if (replay.ScorePlayer is not (0 or 1) || scored != block.Winners[index])
                throw new InvalidDataException("Replay result disagrees with the block's scoring perspective.");
        }
    }
    public void Dispose() => _lease.Dispose();
}
