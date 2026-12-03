namespace ShadowverseFan.DeckSearch.Omega;

internal sealed class OmegaTrajectoryShards
{
    private readonly string output;
    private readonly int cards;
    private readonly string _directory;
    private readonly string _fingerprint;
    private readonly string _previous;
    private readonly int[][] _excludedCores;
    internal OmegaTrajectoryShards(string output, int cards, object inputs = null, string previous = null, int[][] excludedCores = null)
    {
        this.output = output;
        this.cards = cards;
        _directory = Directory.CreateDirectory(output + ".episodes").FullName;
        _previous = previous;
        _excludedCores = excludedCores ?? [];
        if (inputs == null) return;
        _fingerprint = OmegaEvidence.Fingerprint(new { protocol = "trajectory-capture-v4", cards, inputs });
        string identity = output + ".inputs.json";
        if (File.Exists(identity) && File.ReadAllText(identity) != _fingerprint)
            throw new InvalidDataException("Existing trajectory capture has different inputs.");
        Atomic(identity, stream => stream.Write(System.Text.Encoding.UTF8.GetBytes(_fingerprint)));
        if (previous != null && (!File.Exists(previous + ".inputs.json") || File.ReadAllText(previous + ".inputs.json") != _fingerprint))
            throw new InvalidDataException("Trajectory resume input fingerprint mismatch.");
    }

    internal int Restore(int index, int seed) => Restore(index, seed, _previous ?? output);
    private static ReadOnlySpan<byte> Header => "OTRAJ003"u8;

    private string PathFor(int index) => Path.Combine(_directory, $"{index:D8}.episode");
    private static long EpisodeId(int index, int seed) => ((long)seed << 32) | (uint)index;

    private int RowWidth => 20 + 3 * cards +
        OmegaEncoder.MaxEntityTokens * (5 + 4 * OmegaEncoder.EntityFeatureDim) +
        OmegaEncoder.MaxActions * (8 + 4 * OmegaEncoder.ActionFeatureDim);

    internal int Restore(int index, int seed, string previousOutput)
    {
        if (_fingerprint != null && (!File.Exists(previousOutput + ".inputs.json") ||
            File.ReadAllText(previousOutput + ".inputs.json") != _fingerprint))
            throw new InvalidDataException("Trajectory resume input fingerprint mismatch.");
        string path = Path.Combine(previousOutput + ".episodes", $"{index:D8}.episode");
        if (!File.Exists(path)) return 0;
        using var reader = File.OpenRead(path);
        int rows = ReadFrame(reader, new byte[20], EpisodeId(index, seed));
        if (Path.GetFullPath(path) == Path.GetFullPath(PathFor(index))) return rows;
        reader.Position = 0;
        Atomic(PathFor(index), destination => reader.CopyTo(destination));
        if (File.Exists(path + ".provenance.json"))
        {
            byte[] metadata = File.ReadAllBytes(path + ".provenance.json");
            Atomic(PathFor(index) + ".provenance.json", destination => destination.Write(metadata));
        }
        return rows;
    }

    private int ReadFrame(FileStream reader, byte[] prefix, long expectedId)
    {
        reader.ReadExactly(prefix);
        long id = System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(prefix.AsSpan(8));
        int rows = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(16));
        if ((!prefix.AsSpan(0, 8).SequenceEqual(Header) && !prefix.AsSpan(0, 8).SequenceEqual("OTRAJ002"u8)) || id != expectedId ||
            rows <= 0 || reader.Length != 20 + (long)rows * RowWidth)
            throw new InvalidDataException($"Corrupt trajectory shard: {reader.Name}");
        return rows;
    }

    internal bool Commit(int index, int seed, IReadOnlyList<TrajectoryStepRecord> rows, int winner)
    {
        if (rows.Any(ExposesExcludedCore))
        {
            OmegaTiming.Count("episodes-excluded-mechanism-exposure", 1);
            return false;
        }
        var metadata = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { protocol = "episode-provenance-v1",
            episode = EpisodeId(index, seed), seed, winner, captureFingerprint = _fingerprint,
            roots = rows.Select((row, root) => new { root, row.Player, row.TurnNumber, row.PhaseFlag, row.Source,
                row.BehaviorSnapshot, row.RootBudget, row.RootSampleProbability, row.BehaviorActionProbability, row.PolicyTargetValid }).ToArray() });
        Atomic(PathFor(index) + ".provenance.json", stream => stream.Write(metadata));
        Atomic(PathFor(index), stream =>
        {
            using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
            TrajectorySerializer.AppendMatchSteps(writer, rows, winner, cards, episodeId: EpisodeId(index, seed));
        });
        return true;
    }

    private bool ExposesExcludedCore(TrajectoryStepRecord row)
    {
        if (_excludedCores.Length == 0) return false;
        var ours = row.Obs.OwnDeckBag.Select((count, card) => (count, card)).Where(x => x.count > 0).Select(x => x.card).ToHashSet();
        var foe = row.TrueOpponentHiddenBag.Select((count, card) => (count, card)).Where(x => x.count > 0).Select(x => x.card).ToHashSet();
        foreach (var x in row.Obs.ObservedOppBag.Select((count, card) => (count, card))) if (x.count > 0) foe.Add(x.card);
        for (int token = 0; token < OmegaEncoder.MaxEntityTokens; token++)
        {
            int card = row.Obs.CardIndices[token];
            if (card <= -2) card = -2 - card;
            if (card < 0 || row.Obs.PadMask[token]) continue;
            int offset = token * OmegaEncoder.EntityFeatureDim;
            float owner = row.Obs.EntityFeatures[offset + 1];
            if (owner > 0) ours.Add(card);
            else if (owner < 0 || row.Obs.EntityFeatures[offset] == 5) foe.Add(card);
        }
        return _excludedCores.Any(core => core.All(ours.Contains) || core.All(foe.Contains));
    }

    internal EpisodeCapture Capture(int index, int seed) => new(this, index, seed);
    internal sealed class EpisodeCapture(OmegaTrajectoryShards owner, int index, int seed) : IDisposable
    {
        private readonly MemoryStream _buffer = new();
        private BinaryWriter _writer;
        internal BinaryWriter Writer => _writer ??= new(_buffer, System.Text.Encoding.UTF8, leaveOpen: true);
        public void Dispose()
        {
            _writer?.Flush();
            if (_buffer.Length > 0)
            {
                byte[] content = _buffer.ToArray();
                System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(content.AsSpan(8), EpisodeId(index, seed));
                int rows = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(content.AsSpan(16));
                if (rows < 1 || content.Length != 20 + rows * owner.RowWidth)
                    throw new InvalidDataException("Tactical template must commit exactly one complete episode.");
                Atomic(owner.PathFor(index), stream => stream.Write(content));
            }
            _writer?.Dispose();
            _buffer.Dispose();
        }
    }

    internal void Assemble(int games, int baseSeed, int firstIndex = 0)
    {
        Atomic(output, stream =>
        {
            stream.Write(Header);
            var prefix = new byte[20];
            var episodeIds = new HashSet<long>();
            for (int index = firstIndex; index < checked(firstIndex + games); index++)
            {
                string path = PathFor(index);
                if (!File.Exists(path)) continue;
                using var reader = File.OpenRead(path);
                long id = EpisodeId(index, Seeds.Combine(baseSeed, index));
                ReadFrame(reader, prefix, id);
                if (!episodeIds.Add(id)) throw new InvalidDataException($"Duplicate episode seed: {id}");
                stream.Write(prefix.AsSpan(8));
                if (prefix.AsSpan(0, 8).SequenceEqual("OTRAJ002"u8))
                {
                    var row = new byte[RowWidth];
                    while (reader.Position < reader.Length)
                    {
                        reader.ReadExactly(row);
                        row[3] |= 4;
                        if ((row[3] >> 4) == (byte)LabelSource.TacticalDrill) row[3] |= 8;
                        stream.Write(row);
                    }
                }
                else reader.CopyTo(stream);
            }
            if (episodeIds.Count == 0) throw new InvalidDataException("No complete trajectory episodes.");
        });
    }

    private static void Atomic(string destination, Action<FileStream> write)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                write(stream);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
