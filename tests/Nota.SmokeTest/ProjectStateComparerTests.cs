// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-003: project-state comparison helper coverage — identical states report no
// differences (including clone / re-parse round-trip), and each of the eight
// categories is detected when changed intentionally. Runnable alone:
// `dotnet run --project tests/Nota.SmokeTest -- --project-state`.

using System.Text.Json;
using System.Text.Json.Nodes;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class ProjectStateComparerTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static IEnumerable<(bool Ok, string Label)> Run()
    {
        string? repoRoot = FindRepoRoot();
        string? fixture = repoRoot is null
            ? null
            : Path.Combine(repoRoot, "tests", "Nota.SmokeTest", "Fixtures", "reference-song");
        if (fixture is null || !File.Exists(Path.Combine(fixture, ProjectService.ManifestName)))
        {
            yield return (false, "project-state: reference-song fixture missing (REL-011)");
            yield break;
        }

        string root = Path.Combine(Path.GetTempPath(), "nota-rel003-" + Guid.NewGuid().ToString("N"));
        string leftDir = Path.Combine(root, "left.nota");
        string rightDir = Path.Combine(root, "right.nota");
        Directory.CreateDirectory(root);
        try
        {
            CopyDir(fixture, leftDir);
            CopyDir(fixture, rightDir);

            // Seed a stable midimap sidecar on both sides (REL-005 will exercise recovery).
            string midiMap = """
                [
                  {
                    "trackIndex": 1,
                    "kind": 1,
                    "deviceIndex": -1,
                    "paramIndex": 0,
                    "sourceKind": 0,
                    "channel": 0,
                    "number": 7,
                    "rangeMin": 0,
                    "rangeMax": 1,
                    "invert": false,
                    "displayName": "Vol",
                    "scopeTrackIndex": -1
                  }
                ]
                """;
            File.WriteAllText(Path.Combine(leftDir, "midimap.json"), midiMap);
            File.WriteAllText(Path.Combine(rightDir, "midimap.json"), midiMap);

            foreach (var r in IdenticalCases(leftDir, rightDir))
                yield return r;

            foreach (var r in CategoryCases(leftDir))
                yield return r;

            foreach (var r in ReviewRegressions(leftDir, root))
                yield return r;
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    /// <summary>Regressions for PR review: missing manifest, tempo-lane target, ordered null slots.</summary>
    private static IEnumerable<(bool, string)> ReviewRegressions(string baselineDir, string root)
    {
        // P1: absent project.json must throw with the missing path — never report identical.
        string missingLeft = Path.Combine(root, "missing-left");
        string missingRight = Path.Combine(root, "missing-right");
        Directory.CreateDirectory(missingLeft);
        Directory.CreateDirectory(missingRight);
        string expectLeft = Path.Combine(missingLeft, ProjectService.ManifestName);
        string expectRight = Path.Combine(missingRight, ProjectService.ManifestName);
        var both = TryCompareBundles(missingLeft, missingRight);
        yield return (both.Threw, "missing manifest: CompareBundles throws (not identical)");
        yield return (both.Message?.Contains(expectLeft, StringComparison.Ordinal) == true,
            $"missing manifest: exception names path ({expectLeft})");

        var oneSide = TryCompareBundles(baselineDir, missingRight);
        yield return (oneSide.Threw, "missing manifest (one side): CompareBundles throws");
        yield return (oneSide.Message?.Contains(expectRight, StringComparison.Ordinal) == true,
            "missing manifest (one side): exception names the absent side");

        // P2: tempo automation lane (target = 6) must classify as Tempo, not Automation.
        // StableObjectKey sorts keys alphabetically → `{deviceIndex=-1;paramIndex=-1;target=6}`;
        // category must come from the lane's target field, not a `{target=6` substring.
        string tempoDir = Path.Combine(root, "mut-tempo-lane");
        if (Directory.Exists(tempoDir)) Directory.Delete(tempoDir, recursive: true);
        CopyDir(baselineDir, tempoDir);
        var tempoDoc = Load(tempoDir);
        var master = tempoDoc["master"] as JsonObject ?? new JsonObject();
        tempoDoc["master"] = master;
        var lanes = master["automation"] as JsonArray ?? new JsonArray();
        master["automation"] = lanes;
        lanes.Add(new JsonObject
        {
            ["target"] = 6,
            ["deviceIndex"] = -1,
            ["paramIndex"] = -1,
            ["points"] = new JsonArray
            {
                new JsonObject { ["beat"] = 0.0, ["value"] = 120f, ["curve"] = 0f },
                new JsonObject { ["beat"] = 4.0, ["value"] = 140f, ["curve"] = 0f },
            },
        });
        Save(tempoDir, tempoDoc);

        // Baseline also needs an identical lane structure with different values so only the point differs.
        string tempoBase = Path.Combine(root, "tempo-lane-base");
        if (Directory.Exists(tempoBase)) Directory.Delete(tempoBase, recursive: true);
        CopyDir(baselineDir, tempoBase);
        var baseDoc = Load(tempoBase);
        var baseMaster = baseDoc["master"] as JsonObject ?? new JsonObject();
        baseDoc["master"] = baseMaster;
        var baseLanes = baseMaster["automation"] as JsonArray ?? new JsonArray();
        baseMaster["automation"] = baseLanes;
        baseLanes.Add(new JsonObject
        {
            ["target"] = 6,
            ["deviceIndex"] = -1,
            ["paramIndex"] = -1,
            ["points"] = new JsonArray
            {
                new JsonObject { ["beat"] = 0.0, ["value"] = 120f, ["curve"] = 0f },
                new JsonObject { ["beat"] = 4.0, ["value"] = 130f, ["curve"] = 0f },
            },
        });
        Save(tempoBase, baseDoc);

        var tempoCmp = ProjectStateComparer.CompareBundles(tempoBase, tempoDir);
        yield return (tempoCmp.Has(ProjectStateCategory.Tempo) && !tempoCmp.Has(ProjectStateCategory.Automation),
            $"tempo automation lane (target=6): Tempo only (got [{string.Join(",", tempoCmp.Categories)}])");

        // Empty automation may collapse along with its otherwise empty master.
        var tempoOnly = JsonNode.Parse("""{"master":{"automation":[{"target":6}]}}""");
        var emptyMaster = JsonNode.Parse("""{"master":{"automation":[]}}""");
        var added = ProjectStateComparer.Compare(emptyMaster, tempoOnly);
        yield return (added.Categories is [ProjectStateCategory.Tempo],
            $"first tempo lane added: {Summarize(added)}");
        var removed = ProjectStateComparer.Compare(tempoOnly, emptyMaster);
        yield return (removed.Categories is [ProjectStateCategory.Tempo],
            $"last tempo lane removed: {Summarize(removed)}");

        var noLanes = JsonNode.Parse("""{"master":{"volume":1}}""");
        var mixed = JsonNode.Parse("""{"master":{"volume":1,"automation":[{"target":6},{"target":0}]}}""");
        var bothLanes = ProjectStateComparer.Compare(noLanes, mixed);
        yield return (bothLanes.Categories.Count == 2 && bothLanes.Has(ProjectStateCategory.Tempo)
            && bothLanes.Has(ProjectStateCategory.Automation), $"mixed lanes added: {Summarize(bothLanes)}");

        // Volume automation (target=0) must still be Automation, not Tempo.
        string volDir = Path.Combine(root, "mut-vol-lane");
        if (Directory.Exists(volDir)) Directory.Delete(volDir, recursive: true);
        CopyDir(baselineDir, volDir);
        var volDoc = Load(volDir);
        volDoc["tracks"]![1]!["automation"]![0]!["points"]![0]!["value"] = 0.11f;
        Save(volDir, volDoc);
        var volCmp = ProjectStateComparer.CompareBundles(baselineDir, volDir);
        yield return (volCmp.Has(ProjectStateCategory.Automation) && !volCmp.Has(ProjectStateCategory.Tempo),
            $"volume automation (target=0): Automation only (got [{string.Join(",", volCmp.Categories)}])");

        // P2: ordered/positional arrays keep null slots — [null, note] ≠ [note, null].
        var leftNotes = JsonNode.Parse("""
            {"tracks":[{"type":1,"midiClips":[{"startBeat":0,"lengthBeats":4,"notes":[null,{"pitch":60,"start":0,"length":1,"velocity":0.8}]}]}]}
            """)!;
        var rightNotes = JsonNode.Parse("""
            {"tracks":[{"type":1,"midiClips":[{"startBeat":0,"lengthBeats":4,"notes":[{"pitch":60,"start":0,"length":1,"velocity":0.8},null]}]}]}
            """)!;
        var holeCmp = ProjectStateComparer.Compare(leftNotes, rightNotes);
        yield return (!holeCmp.IsIdentical && holeCmp.Has(ProjectStateCategory.Notes),
            $"ordered null slots: [null,note] ≠ [note,null] (diffs={holeCmp.Diffs.Count}, cats=[{string.Join(",", holeCmp.Categories)}])");

        // Same content at the same indices remains identical (null padding preserved equally).
        var sameHoles = ProjectStateComparer.Compare(leftNotes, leftNotes.DeepClone());
        yield return (sameHoles.IsIdentical,
            "ordered null slots: identical layouts still compare equal");

        // Empty property ↔ missing property still equivalent (object-level, not array slots).
        var withEmpty = JsonNode.Parse("""{"tracks":[],"transport":{"bpm":120}}""")!;
        var withoutTracks = JsonNode.Parse("""{"transport":{"bpm":120}}""")!;
        var emptyProp = ProjectStateComparer.Compare(withEmpty, withoutTracks);
        yield return (emptyProp.IsIdentical,
            "empty vs missing tracks property: still equivalent (0 diffs)");
    }

    private static IEnumerable<(bool, string)> IdenticalCases(string leftDir, string rightDir)
    {
        var same = ProjectStateComparer.CompareBundles(leftDir, rightDir);
        yield return (same.IsIdentical,
            $"identical bundles: 0 diffs (got {same.Diffs.Count}: {Summarize(same)})");

        // Re-parse / reorder midimap entries — must not false-positive.
        var map = JsonNode.Parse(File.ReadAllText(Path.Combine(leftDir, "midimap.json")))!.AsArray();
        var shuffled = new JsonArray();
        // Duplicate the same mapping with displayName changed only.
        var clone = (JsonObject)map[0]!.DeepClone()!;
        clone["displayName"] = "Volume CC7";
        shuffled.Add(clone);
        File.WriteAllText(Path.Combine(rightDir, "midimap.json"), shuffled.ToJsonString(JsonOpts));
        var midiOnlyCosmetic = ProjectStateComparer.CompareBundles(leftDir, rightDir);
        yield return (midiOnlyCosmetic.IsIdentical,
            $"midimap displayName-only change: 0 diffs (got {midiOnlyCosmetic.Diffs.Count})");

        // Restore midimap, then compare manifest re-serialized with uid / color noise.
        File.WriteAllText(Path.Combine(rightDir, "midimap.json"),
            File.ReadAllText(Path.Combine(leftDir, "midimap.json")));
        var leftJson = JsonNode.Parse(File.ReadAllText(Path.Combine(leftDir, ProjectService.ManifestName)))!;
        var noisy = leftJson.DeepClone()!;
        noisy["uid"] = Guid.NewGuid().ToString("D");
        noisy["app"] = "Nota-test";
        if (noisy["tracks"] is JsonArray tracks)
        {
            foreach (var t in tracks.OfType<JsonObject>())
            {
                t["colorIndex"] = 3;
                t["armed"] = true;
                t["folded"] = true;
            }
        }
        File.WriteAllText(Path.Combine(rightDir, ProjectService.ManifestName), noisy.ToJsonString(JsonOpts));
        var ignored = ProjectStateComparer.CompareBundles(leftDir, rightDir);
        yield return (ignored.IsIdentical,
            $"ignored identity/UI fields (uid/app/color/armed/folded): 0 diffs (got {ignored.Diffs.Count}: {Summarize(ignored)})");

        // Restore right to a clean clone for category mutations.
        Directory.Delete(rightDir, recursive: true);
        CopyDir(leftDir, rightDir);

        // Float quantization: tiny BPM noise within epsilon must not fire.
        var floatNoise = JsonNode.Parse(File.ReadAllText(Path.Combine(leftDir, ProjectService.ManifestName)))!;
        floatNoise["transport"]!["bpm"] = 124.0 + 1e-9;
        File.WriteAllText(Path.Combine(rightDir, ProjectService.ManifestName), floatNoise.ToJsonString(JsonOpts));
        var floatCmp = ProjectStateComparer.CompareBundles(leftDir, rightDir);
        yield return (floatCmp.IsIdentical,
            $"float epsilon (BPM +1e-9): 0 diffs (got {floatCmp.Diffs.Count})");

        Directory.Delete(rightDir, recursive: true);
        CopyDir(leftDir, rightDir);

        // Content-hash vs path: same plugin-states bytes under a renamed file should match when hashes provided.
        string? stateRel = FindFirst(leftDir, "plugin-states", "*.bin");
        if (stateRel is { Length: > 0 })
        {
            string abs = Path.Combine(leftDir, stateRel);
            string altRel = "plugin-states/renamed-session-state.bin";
            File.Copy(abs, Path.Combine(rightDir, altRel), overwrite: true);
            var rightManifest = JsonNode.Parse(File.ReadAllText(Path.Combine(rightDir, ProjectService.ManifestName)))!;
            RewriteStatePaths(rightManifest, stateRel.Replace('\\', '/'), altRel);
            File.WriteAllText(Path.Combine(rightDir, ProjectService.ManifestName), rightManifest.ToJsonString(JsonOpts));
            // Remove the unused original name from right so HashBlobs only sees the rename.
            string stale = Path.Combine(rightDir, stateRel);
            if (File.Exists(stale)) File.Delete(stale);
            var byHash = ProjectStateComparer.CompareBundles(leftDir, rightDir);
            yield return (byHash.IsIdentical,
                $"same timbre blob under renamed path: 0 diffs via content hash (got {byHash.Diffs.Count}: {Summarize(byHash)})");
        }
        else
        {
            yield return (false, "fixture missing plugin-states blob for rename check");
        }
    }

    private static IEnumerable<(bool, string)> CategoryCases(string baselineDir)
    {
        // Each case starts from a fresh clone of the baseline.
        foreach (var (category, mutate, label) in Mutations())
        {
            string dir = Path.Combine(Path.GetDirectoryName(baselineDir)!, $"mut-{category}");
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            CopyDir(baselineDir, dir);
            mutate(dir);
            var cmp = ProjectStateComparer.CompareBundles(baselineDir, dir);
            bool hit = cmp.Has(category);
            bool only = cmp.Categories.Count == 1 && hit;
            yield return (hit,
                $"detect {category}: present in diffs (categories=[{string.Join(",", cmp.Categories)}], {label})");
            yield return (only || (hit && cmp.Categories.All(c => c == category || SecondaryOk(category, c))),
                $"detect {category}: attributed without unrelated categories (got [{string.Join(",", cmp.Categories)}])");
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // A few mutations unavoidably touch a sibling category (e.g. replacing a sample also
    // changes the clip's sample path under Assets only — keep strict). Allow Timbre+Assets
    // only when we intentionally change an instrument state blob file's bytes.
    private static bool SecondaryOk(ProjectStateCategory primary, ProjectStateCategory other)
        => primary == ProjectStateCategory.Timbre && other == ProjectStateCategory.Assets;

    private static IEnumerable<(ProjectStateCategory Category, Action<string> Mutate, string Label)> Mutations()
    {
        yield return (ProjectStateCategory.Timbre, dir =>
        {
            // Flip a built-in FX parameter on Ref Bus compressor (not a sample).
            var doc = Load(dir);
            var paramsNode = doc["tracks"]![0]!["devices"]![0]!["params"]!.AsArray();
            paramsNode[0] = (paramsNode[0]!.GetValue<double>()) + 3.0;
            Save(dir, doc);
        }, "bus compressor param[0] +3");

        yield return (ProjectStateCategory.MidiAssignments, dir =>
        {
            var map = JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "midimap.json")))!.AsArray();
            map[0]!["number"] = 11; // CC7 → CC11
            File.WriteAllText(Path.Combine(dir, "midimap.json"), map.ToJsonString(JsonOpts));
        }, "midimap CC number 7→11");

        yield return (ProjectStateCategory.Assets, dir =>
        {
            // Replace the bundled WAV bytes (same path) so content hash changes.
            string sample = FindFirst(dir, "samples", "*.wav")
                ?? throw new InvalidOperationException("no sample");
            byte[] bytes = File.ReadAllBytes(Path.Combine(dir, sample));
            bytes[^1] ^= 0x5A;
            File.WriteAllBytes(Path.Combine(dir, sample), bytes);
        }, "sample WAV content flipped");

        yield return (ProjectStateCategory.Routing, dir =>
        {
            var doc = Load(dir);
            // Ref Synth send 0: 0.35 → 0.55
            doc["tracks"]![1]!["sends"]![0] = 0.55;
            Save(dir, doc);
        }, "synth send[0] 0.35→0.55");

        yield return (ProjectStateCategory.Notes, dir =>
        {
            var doc = Load(dir);
            doc["tracks"]![1]!["midiClips"]![0]!["notes"]![0]!["pitch"] = 61;
            Save(dir, doc);
        }, "first MIDI note pitch 60→61");

        yield return (ProjectStateCategory.Automation, dir =>
        {
            var doc = Load(dir);
            doc["tracks"]![1]!["automation"]![0]!["points"]![0]!["value"] = 0.55f;
            Save(dir, doc);
        }, "synth volume automation point 0 value→0.55");

        yield return (ProjectStateCategory.Tempo, dir =>
        {
            var doc = Load(dir);
            doc["transport"]!["bpm"] = 128.0;
            Save(dir, doc);
        }, "BPM 124→128");

        yield return (ProjectStateCategory.Loop, dir =>
        {
            var doc = Load(dir);
            doc["transport"]!["loopEnd"] = 8.0;
            Save(dir, doc);
        }, "loopEnd 4→8");
    }

    private static (bool Threw, string? Message) TryCompareBundles(string left, string right)
    {
        try
        {
            _ = ProjectStateComparer.CompareBundles(left, right);
            return (false, null);
        }
        catch (FileNotFoundException ex)
        {
            return (true, ex.Message);
        }
    }

    private static JsonNode Load(string dir)
        => JsonNode.Parse(File.ReadAllText(Path.Combine(dir, ProjectService.ManifestName)))!;

    private static void Save(string dir, JsonNode doc)
        => File.WriteAllText(Path.Combine(dir, ProjectService.ManifestName), doc.ToJsonString(JsonOpts));

    private static string Summarize(ProjectStateComparison cmp)
        => cmp.IsIdentical ? "none"
            : string.Join("; ", cmp.Diffs.Take(5).Select(d => $"{d.Category}:{d.Path}"));

    private static string? FindFirst(string bundle, string sub, string pattern)
    {
        string root = Path.Combine(bundle, sub);
        if (!Directory.Exists(root)) return null;
        string? file = Directory.EnumerateFiles(root, pattern).FirstOrDefault();
        return file is null ? null : Path.GetRelativePath(bundle, file).Replace('\\', '/');
    }

    private static void RewriteStatePaths(JsonNode node, string from, string to)
    {
        if (node is JsonObject obj)
        {
            foreach (var kv in obj.ToList())
            {
                if (kv.Key is "state" or "frozenState"
                    && kv.Value is JsonValue v
                    && v.TryGetValue(out string? s)
                    && string.Equals(s, from, StringComparison.Ordinal))
                    obj[kv.Key] = to;
                else if (kv.Value is not null)
                    RewriteStatePaths(kv.Value, from, to);
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var child in arr)
                if (child is not null) RewriteStatePaths(child, from, to);
        }
    }

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Nota.sln")))
            dir = dir.Parent;
        return dir?.FullName;
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(d.Replace(from, to));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(f, f.Replace(from, to), overwrite: true);
    }
}
