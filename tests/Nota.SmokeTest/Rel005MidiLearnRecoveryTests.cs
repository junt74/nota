// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-005 / #1037: project MIDI Learn assignments survive crash recovery, Save As,
// and restart, matching a normal save. Uses ProjectStateComparer (REL-003). The
// legacy Autosave path (midimap omitted) must show MidiAssignments diffs — that
// case fails the equality checks if someone wires recovery without the sidecar.
// Runnable alone: `--rel-005`.

using System.Text.Json;
using System.Text.Json.Nodes;
using Nota.Application.Samples;
using Nota.Engine;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class Rel005MidiLearnRecoveryTests
{
    // Track volume on track index 0, CC 7 ch1 — project-specific (trackIndex >= 0).
    private const string ProjectMap = """
        [
          {
            "trackIndex": 0,
            "kind": 3,
            "deviceIndex": -1,
            "paramIndex": -1,
            "sourceKind": 0,
            "channel": 0,
            "number": 7,
            "rangeMin": 0,
            "rangeMax": 1,
            "invert": false,
            "displayName": "Track Volume",
            "scopeTrackIndex": -1
          },
          {
            "trackIndex": -1,
            "kind": 7,
            "deviceIndex": -1,
            "paramIndex": -1,
            "sourceKind": 0,
            "channel": 0,
            "number": 11,
            "rangeMin": 0,
            "rangeMax": 1,
            "invert": false,
            "displayName": "Master Volume",
            "scopeTrackIndex": -1
          }
        ]
        """;

    private const string EmptyMap = "[]";

    public static IEnumerable<(string title, Func<IEnumerable<(bool ok, string label)>> run)> Sections()
    {
        yield return ("REL-005: MIDI Learn survives recovery / Save As / restart (#1037)", Run);
    }

    public static IEnumerable<(bool, string)> Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "nota-rel005-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string globalDir = Path.Combine(root, "global-controllers");
        Directory.CreateDirectory(globalDir);
        string globalOverrides = Path.Combine(globalDir, "overrides.json");
        File.WriteAllText(globalOverrides, """{"unbinds":[],"pins":[]}""");
        string globalFingerprint = File.ReadAllText(globalOverrides);

        try
        {
            using var engine = new Nota.Engine.Engine();
            var track = engine.Tracks.AddInstrument();
            track.Name = "Mapped";
            var transport = new TransportState(120.0, 1.0, false, false);
            var samples = new SampleProvenance(engine.Tracks);
            var warnings = new List<string>();
            var doc = ProjectService.Capture(engine.Project(samples), transport, warnings);

            // ---- Normal save (control) ----
            string normalDir = Path.Combine(root, "normal.nota");
            ProjectService.Save(doc, normalDir, engine.Audio);
            File.WriteAllText(Path.Combine(normalDir, RecoveryService.MidimapSidecarName), ProjectMap);

            // ---- Legacy recovery (no midimap) — documents the pre-fix bug ----
            string legacyRec = Path.Combine(root, "legacy-recovery");
            var legacy = new RecoveryService(legacyRec);
            legacy.BeginSession();
            yield return (legacy.Autosave(doc, engine.Audio, normalDir),
                "legacy Autosave writes when the project changed");
            string legacyBundle = Path.Combine(legacyRec, "project.nota");
            yield return (!File.Exists(Path.Combine(legacyBundle, RecoveryService.MidimapSidecarName)),
                "legacy Autosave (midimap omitted) leaves no midimap.json — the #1037 gap");
            var legacyVsNormal = ProjectStateComparer.CompareBundles(legacyBundle, normalDir);
            yield return (legacyVsNormal.Has(ProjectStateCategory.MidiAssignments),
                "legacy recovery vs normal save: MidiAssignments differs (pre-fix failure mode)");
            yield return (!legacyVsNormal.IsIdentical,
                $"legacy recovery is not identical to normal save (diffs={legacyVsNormal.Diffs.Count})");

            // ---- Fixed recovery Autosave includes midimap ----
            string fixRec = Path.Combine(root, "fixed-recovery");
            var fixedSvc = new RecoveryService(fixRec);
            fixedSvc.BeginSession();
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, ProjectMap),
                "fixed Autosave writes when the project changed");
            yield return (!fixedSvc.Autosave(doc, engine.Audio, normalDir, ProjectMap),
                "fixed Autosave skips when manifest and midimap are unchanged");
            string fixBundle = Path.Combine(fixRec, "project.nota");
            yield return (File.Exists(Path.Combine(fixBundle, RecoveryService.MidimapSidecarName)),
                "fixed Autosave writes midimap.json into the recovery bundle");

            var recoveryVsNormal = ProjectStateComparer.CompareBundles(fixBundle, normalDir);
            yield return (recoveryVsNormal.IsIdentical,
                $"recovery vs normal save: ProjectStateComparer identical (diffs={recoveryVsNormal.Diffs.Count}: {Summarize(recoveryVsNormal)})");
            yield return (!recoveryVsNormal.Has(ProjectStateCategory.MidiAssignments),
                "recovery vs normal: MidiAssignments diffs = 0");
            yield return (AssignmentsMatch(fixBundle, 7, 11),
                "recovery midimap keeps project CC7 + master CC11 assignments");

            // Mapping-only change must dirty the recovery snapshot.
            string cleared = EmptyMap;
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, cleared),
                "mapping-only clear triggers a recovery rewrite");
            yield return (File.ReadAllText(Path.Combine(fixBundle, RecoveryService.MidimapSidecarName)).Trim() == "[]",
                "deliberate empty map is written as [] (not sidecar absence)");
            // Restore the assigned map for the three recovery paths below.
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, ProjectMap),
                "re-assigning mappings triggers another recovery rewrite");

            // ---- Path 1: crash recovery (unclean exit → PendingRecovery → load) ----
            // Leave the session marker (no EndSessionClean) and open via a fresh service.
            var afterCrash = new RecoveryService(fixRec);
            var pending = afterCrash.PendingRecovery();
            yield return (pending is not null, "unclean exit exposes PendingRecovery");
            string recoveredDir = Path.Combine(root, "recovered.nota");
            CopyBundle(pending!.BundlePath, recoveredDir);
            // Fresh process / engine: reload the recovered bundle + midimap.
            using (var engine2 = new Nota.Engine.Engine())
            {
                var loaded = ProjectService.Load(recoveredDir);
                yield return (loaded.Tracks.Count == doc.Tracks.Count,
                    "recovered project loads track count");
                yield return (AssignmentsMatch(recoveredDir, 7, 11),
                    "after crash recovery: assignments match (CC7 + CC11)");
                var recoveredVsNormal = ProjectStateComparer.CompareBundles(recoveredDir, normalDir);
                yield return (recoveredVsNormal.IsIdentical,
                    $"crash recovery vs normal: identical (diffs={recoveredVsNormal.Diffs.Count}: {Summarize(recoveredVsNormal)})");
                yield return (!recoveredVsNormal.Has(ProjectStateCategory.MidiAssignments),
                    "crash recovery: MidiAssignments diffs = 0");
            }

            // ---- Path 2: Save As (copy recovered state to a new bundle) ----
            string saveAsDir = Path.Combine(root, "save-as.nota");
            CopyBundle(recoveredDir, saveAsDir);
            yield return (AssignmentsMatch(saveAsDir, 7, 11),
                "after Save As: assignments match (CC7 + CC11)");
            var saveAsVsNormal = ProjectStateComparer.CompareBundles(saveAsDir, normalDir);
            yield return (saveAsVsNormal.IsIdentical,
                $"Save As vs normal: identical (diffs={saveAsVsNormal.Diffs.Count}: {Summarize(saveAsVsNormal)})");
            yield return (!saveAsVsNormal.Has(ProjectStateCategory.MidiAssignments),
                "Save As: MidiAssignments diffs = 0");

            // ---- Path 3: restart (fresh engine loads Save As bundle) ----
            using (var engine3 = new Nota.Engine.Engine())
            {
                var reloaded = ProjectService.Load(saveAsDir);
                yield return (reloaded.Tracks.Count == doc.Tracks.Count,
                    "restart reload opens the Save As bundle");
                yield return (AssignmentsMatch(saveAsDir, 7, 11),
                    "after restart: assignments match (CC7 + CC11)");
                var restartVsNormal = ProjectStateComparer.CompareBundles(saveAsDir, normalDir);
                yield return (restartVsNormal.IsIdentical,
                    $"restart vs normal: identical (diffs={restartVsNormal.Diffs.Count}: {Summarize(restartVsNormal)})");
                yield return (!restartVsNormal.Has(ProjectStateCategory.MidiAssignments),
                    "restart: MidiAssignments diffs = 0");
            }

            // Deliberate removal must not resurrect after a later recovery tick.
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, EmptyMap),
                "deliberate mapping removal autosaves []");
            var emptyPending = new RecoveryService(fixRec).PendingRecovery();
            yield return (emptyPending is not null && AssignmentsEmpty(emptyPending.BundlePath),
                "recovery after clear stays empty (no resurrected assignment)");

            // Global controller overrides stay outside the project bundle.
            yield return (!File.Exists(Path.Combine(fixBundle, "overrides.json"))
                          && !File.Exists(Path.Combine(fixBundle, "controlleroverrides.json"))
                          && File.ReadAllText(globalOverrides) == globalFingerprint,
                "project midimap recovery does not touch global controller overrides");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static bool AssignmentsMatch(string bundleDir, int projectCc, int masterCc)
    {
        var arr = ReadMap(bundleDir);
        if (arr is null || arr.Count != 2) return false;
        bool hasProject = false, hasMaster = false;
        foreach (var item in arr)
        {
            if (item is not JsonObject o) continue;
            int number = o["number"]?.GetValue<int>() ?? -1;
            int trackIndex = o["trackIndex"]?.GetValue<int>() ?? -2;
            int kind = o["kind"]?.GetValue<int>() ?? -1;
            if (number == projectCc && trackIndex == 0 && kind == 3) hasProject = true;   // TrackVolume
            if (number == masterCc && trackIndex == -1 && kind == 7) hasMaster = true;  // MasterVolume
        }
        return hasProject && hasMaster;
    }

    private static bool AssignmentsEmpty(string bundleDir)
    {
        var arr = ReadMap(bundleDir);
        return arr is not null && arr.Count == 0;
    }

    private static JsonArray? ReadMap(string bundleDir)
    {
        string path = Path.Combine(bundleDir, RecoveryService.MidimapSidecarName);
        if (!File.Exists(path)) return null;
        return JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
    }

    private static void CopyBundle(string from, string to)
    {
        if (Directory.Exists(to)) Directory.Delete(to, true);
        CopyDir(from, to);
    }

    private static void CopyDir(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (string file in Directory.GetFiles(from))
            File.Copy(file, Path.Combine(to, Path.GetFileName(file)), overwrite: true);
        foreach (string dir in Directory.GetDirectories(from))
            CopyDir(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    private static string Summarize(ProjectStateComparison c)
    {
        if (c.IsIdentical) return "none";
        return string.Join("; ", c.Diffs.Take(5).Select(d => $"{d.Category}:{d.Path}"));
    }
}
