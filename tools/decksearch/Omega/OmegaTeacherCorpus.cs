using System.Buffers.Binary;
using System.Text.Json;

namespace ShadowverseFan.DeckSearch.Omega;

// Reusing immutable teacher data is a new learner run, never an optimizer
// resume. Source-runtime provenance stays attached to the imported corpus.
internal static class OmegaTeacherCorpus
{
    internal static bool TryImport(string name, string kind, int trainingSeed, int games, int seed,
        string bank, string roster, string destination, out int rows)
    {
        rows = 0;
        string manifestPath = Environment.GetEnvironmentVariable("OMEGA_TEACHER_CORPUS");
        if (string.IsNullOrWhiteSpace(manifestPath)) return false;
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var root = manifest.RootElement;
        if (root.GetProperty("protocol").GetString() != "frozen-teacher-corpus-v1" ||
            root.GetProperty("trainingSeed").GetInt32() != trainingSeed ||
            !Matches(root.GetProperty("bankSha256"), bank) || !Matches(root.GetProperty("rosterSha256"), roster))
            throw new InvalidDataException("Frozen teacher corpus has different rules, vocabulary, rosters or training seed.");
        var entry = root.GetProperty("files").GetProperty(name);
        string source = entry.GetProperty("path").GetString();
        string capturePath = source + ".capture.json";
        if (!Matches(entry.GetProperty("sha256"), source) || !Matches(entry.GetProperty("captureSha256"), capturePath))
            throw new InvalidDataException("Frozen teacher corpus or its source provenance changed.");
        using var capture = JsonDocument.Parse(File.ReadAllText(capturePath));
        using var currentBank = JsonDocument.Parse(File.ReadAllText(bank));
        using var currentRoster = JsonDocument.Parse(File.ReadAllText(roster));
        var inputs = capture.RootElement;
        var expectedExclusions = currentRoster.RootElement.GetProperty("heldOutCardIds");
        var actualExclusions = inputs.GetProperty("excluded");
        string[] CoreKeys(JsonElement cores) => cores.EnumerateArray().Select(core =>
            string.Join(",", core.EnumerateArray().Select(id => id.GetInt32()).Order())).Order(StringComparer.Ordinal).ToArray();
        if (inputs.GetProperty("kind").GetString() != kind || inputs.GetProperty("games").GetInt32() != games ||
            inputs.GetProperty("seed").GetInt32() != seed || inputs.GetProperty("weights").ValueKind != JsonValueKind.Null ||
            !JsonElement.DeepEquals(inputs.GetProperty("bank"), currentBank.RootElement) ||
            !expectedExclusions.EnumerateArray().Select(x => x.GetInt32()).Order().SequenceEqual(
                actualExclusions.EnumerateArray().Select(x => x.GetInt32()).Order()) ||
            !CoreKeys(inputs.GetProperty("excludedCores")).SequenceEqual(CoreKeys(currentRoster.RootElement.GetProperty("heldOutCoreCombinations"))))
            throw new InvalidDataException("Teacher capture changed its budget, seed, exclusions or uses learned weights.");
        int cards = currentBank.RootElement.GetProperty("cards").GetArrayLength();
        var information = ValidateFrames(source, cards, games, seed);
        if (entry.GetProperty("rows").GetInt32() != information.Rows ||
            entry.GetProperty("acceptedEpisodes").GetInt32() != information.Episodes ||
            entry.GetProperty("rowExposureStatus").GetString() != "passed")
            throw new InvalidDataException("Teacher corpus row/exposure evidence does not match its exact complete frames.");
        CopyVerified(source, destination, entry.GetProperty("sha256").GetString());
        CopyVerified(capturePath, destination + ".capture.json", entry.GetProperty("captureSha256").GetString());
        string provenance = Path.Combine(Path.GetDirectoryName(destination)!, "teacher-corpus-provenance.json");
        var previous = File.Exists(provenance)
            ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(File.ReadAllText(provenance)) : [];
        previous[name] = JsonSerializer.SerializeToElement(new
        {
            protocol = "teacher-corpus-import-v1", source, manifest = Path.GetFullPath(manifestPath),
            manifestSha256 = OmegaResearchRun.HashFile(manifestPath), sourceSha256 = OmegaResearchRun.HashFile(source),
            sourceCaptureSha256 = OmegaResearchRun.HashFile(capturePath), sourceRuntime = inputs.GetProperty("runtime"),
            games, seed, acceptedEpisodes = information.Episodes, rows = information.Rows
        });
        OmegaResearchRun.WriteJson(provenance, previous);
        rows = information.Rows;
        ProgressDocLogger.Log("", $"Imported frozen teacher corpus {name}: {information.Episodes}/{games} accepted complete episodes, {rows} rows; no learner weights imported.");
        return true;
    }

    internal static (int Episodes, int Rows) ValidateFrames(string path, int cards, int games, int seed)
    {
        int width = 20 + 3 * cards + OmegaEncoder.MaxEntityTokens * (5 + 4 * OmegaEncoder.EntityFeatureDim) +
            OmegaEncoder.MaxActions * (8 + 4 * OmegaEncoder.ActionFeatureDim);
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        stream.ReadExactly(header[..8]);
        if (!header[..8].SequenceEqual("OTRAJ003"u8)) throw new InvalidDataException("Teacher corpus requires OTRAJ003.");
        var episodes = new HashSet<int>();
        int rows = 0;
        while (stream.Position < stream.Length)
        {
            stream.ReadExactly(header);
            long id = BinaryPrimitives.ReadInt64LittleEndian(header);
            int index = unchecked((int)(uint)id), count = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            long expected = ((long)Seeds.Combine(seed, index) << 32) | (uint)index;
            if (index < 0 || index >= games || id != expected || !episodes.Add(index) || count <= 0 ||
                (long)count * width > stream.Length - stream.Position)
                throw new InvalidDataException("Teacher corpus has duplicate, incomplete or differently seeded episodes.");
            stream.Seek((long)count * width, SeekOrigin.Current);
            rows = checked(rows + count);
        }
        if (episodes.Count == 0) throw new InvalidDataException("Teacher corpus is empty.");
        return (episodes.Count, rows);
    }

    private static bool Matches(JsonElement expected, string path) => File.Exists(path) &&
        string.Equals(expected.GetString(), OmegaResearchRun.HashFile(path), StringComparison.OrdinalIgnoreCase);

    private static void CopyVerified(string source, string target, string expected)
    {
        if (File.Exists(target))
        {
            if (!string.Equals(OmegaResearchRun.HashFile(target), expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Existing imported teacher corpus differs.");
            return;
        }
        string temporary = target + ".teacher-import-tmp";
        File.Copy(source, temporary, overwrite: true);
        if (!string.Equals(OmegaResearchRun.HashFile(temporary), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Teacher corpus changed during import.");
        File.Move(temporary, target);
    }
}
