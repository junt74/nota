// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-005 / #1037: project MIDI Learn assignments survive crash recovery, Save As,
// and restart, matching a normal save. Uses ProjectStateComparer (REL-003).
// Generations commit atomically (staging → live, with .prev fallback); interruption
// barriers must leave the previous complete snapshot recoverable.
// Runnable alone: `--rel-005`.
// Real MidiLearnService load/apply and MainWindow Save As live in ModularUiTest
// (`--rel-005` there); this harness covers RecoveryService + comparer + crash barriers.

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
    private const string NextMap = """
        [
          {
            "trackIndex": 0,
            "kind": 3,
            "deviceIndex": -1,
            "paramIndex": -1,
            "sourceKind": 0,
            "channel": 0,
            "number": 1,
            "rangeMin": 0,
            "rangeMax": 1,
            "invert": false,
            "displayName": "Track Volume",
            "scopeTrackIndex": -1
          }
        ]
        """;

    public static IEnumerable<(string title, Func<IEnumerable<(bool ok, string label)>> run)> Sections()
    {
        yield return ("REL-005: MIDI Learn survives recovery / Save As / restart (#1037)", Run);
        yield return ("REL-005: atomic generation survives mid-write crashes (#1037 P2)", RunAtomicBarriers);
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
            string legacyBundle = legacy.LiveBundlePath;
            yield return (!File.Exists(Path.Combine(legacyBundle, RecoveryService.MidimapSidecarName)),
                "legacy Autosave (midimap omitted) leaves no midimap.json — the #1037 gap");
            var legacyVsNormal = ProjectStateComparer.CompareBundles(legacyBundle, normalDir);
            yield return (legacyVsNormal.Has(ProjectStateCategory.MidiAssignments),
                "legacy recovery vs normal save: MidiAssignments differs (pre-fix failure mode)");
            yield return (!legacyVsNormal.IsIdentical,
                $"legacy recovery is not identical to normal save (diffs={legacyVsNormal.Diffs.Count})");

            // ---- Fixed recovery Autosave includes midimap as one generation ----
            string fixRec = Path.Combine(root, "fixed-recovery");
            var fixedSvc = new RecoveryService(fixRec);
            fixedSvc.BeginSession();
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, ProjectMap),
                "fixed Autosave writes when the project changed");
            yield return (!fixedSvc.Autosave(doc, engine.Audio, normalDir, ProjectMap),
                "fixed Autosave skips when manifest and midimap are unchanged");
            string fixBundle = fixedSvc.LiveBundlePath;
            yield return (File.Exists(Path.Combine(fixBundle, RecoveryService.MidimapSidecarName)),
                "fixed Autosave writes midimap.json into the recovery bundle");
            yield return (File.Exists(Path.Combine(fixBundle, RecoveryService.ReadyMarkerName)),
                "fixed Autosave plants a Ready marker on the committed generation");
            yield return (!Directory.Exists(fixedSvc.StagingBundlePath),
                "staging directory is gone after a successful commit");

            var recoveryVsNormal = ProjectStateComparer.CompareBundles(fixBundle, normalDir);
            yield return (recoveryVsNormal.IsIdentical,
                $"recovery vs normal save: ProjectStateComparer identical (diffs={recoveryVsNormal.Diffs.Count}: {Summarize(recoveryVsNormal)})");
            yield return (!recoveryVsNormal.Has(ProjectStateCategory.MidiAssignments),
                "recovery vs normal: MidiAssignments diffs = 0");
            yield return (AssignmentsMatch(fixBundle, 7, 11),
                "recovery midimap keeps project CC7 + master CC11 assignments");

            // Mapping-only change must dirty the recovery snapshot.
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, EmptyMap),
                "mapping-only clear triggers a recovery rewrite");
            yield return (File.ReadAllText(Path.Combine(fixBundle, RecoveryService.MidimapSidecarName)).Trim() == "[]",
                "deliberate empty map is written as [] (not sidecar absence)");
            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, ProjectMap),
                "re-assigning mappings triggers another recovery rewrite");

            // ---- Path 1: crash recovery (unclean exit → PendingRecovery → load) ----
            var afterCrash = new RecoveryService(fixRec);
            var pending = afterCrash.PendingRecovery();
            yield return (pending is not null, "unclean exit exposes PendingRecovery");
            string recoveredDir = Path.Combine(root, "recovered.nota");
            CopyBundle(pending!.BundlePath, recoveredDir);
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

            // ---- Path 2: Save As (new bundle with the same generation files) ----
            string saveAsDir = Path.Combine(root, "save-as.nota");
            CopyBundle(recoveredDir, saveAsDir);
            // Drop recovery-only marker so Save As looks like a normal project bundle.
            try { File.Delete(Path.Combine(saveAsDir, RecoveryService.ReadyMarkerName)); } catch { }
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

            yield return (fixedSvc.Autosave(doc, engine.Audio, normalDir, EmptyMap),
                "deliberate mapping removal autosaves []");
            var emptyPending = new RecoveryService(fixRec).PendingRecovery();
            yield return (emptyPending is not null && AssignmentsEmpty(emptyPending.BundlePath),
                "recovery after clear stays empty (no resurrected assignment)");

            yield return (!File.Exists(Path.Combine(fixBundle, "overrides.json"))
                          && !File.Exists(Path.Combine(fixBundle, "controlleroverrides.json"))
                          && File.ReadAllText(globalOverrides) == globalFingerprint,
                "project midimap recovery does not touch global controller overrides");

            // Pre-atomic snapshot without Ready marker remains recoverable (midimap unknown).
            string oldRec = Path.Combine(root, "pre-atomic");
            Directory.CreateDirectory(Path.Combine(oldRec, RecoveryService.LiveBundleName));
            File.WriteAllText(Path.Combine(oldRec, RecoveryService.LiveBundleName, ProjectService.ManifestName),
                File.ReadAllText(Path.Combine(normalDir, ProjectService.ManifestName)));
            File.WriteAllText(Path.Combine(oldRec, "session.active"), DateTime.Now.ToString("o"));
            var oldPending = new RecoveryService(oldRec).PendingRecovery();
            yield return (oldPending is not null
                          && !File.Exists(Path.Combine(oldPending.BundlePath, RecoveryService.ReadyMarkerName))
                          && !File.Exists(Path.Combine(oldPending.BundlePath, RecoveryService.MidimapSidecarName)),
                "pre-fix snapshot without midimap/Ready is still offered (unknown mapping state)");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    public static IEnumerable<(bool, string)> RunAtomicBarriers()
    {
        string root = Path.Combine(Path.GetTempPath(), "nota-rel005-atomic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var engine = new Nota.Engine.Engine();
            engine.Tracks.AddInstrument().Name = "A";
            var transport = new TransportState(120.0, 1.0, false, false);
            var samples = new SampleProvenance(engine.Tracks);
            var doc1 = ProjectService.Capture(engine.Project(samples), transport, new List<string>());

            string rdir = Path.Combine(root, "recovery");
            var svc = new RecoveryService(rdir);
            svc.BeginSession();
            yield return (svc.Autosave(doc1, engine.Audio, null, ProjectMap),
                "seed generation commits with midimap");
            yield return (AssignmentsMatch(svc.LiveBundlePath, 7, 11)
                          && File.Exists(Path.Combine(svc.LiveBundlePath, RecoveryService.ReadyMarkerName)),
                "seed live generation is complete (Ready + CC7/CC11)");

            // Second document: reorder tracks so a torn midimap would bind the wrong track.
            engine.Tracks.AddInstrument().Name = "B";
            // Move the first track after the second by renaming for a distinct manifest.
            engine.Tracks.At(0)!.Name = "A-renamed";
            var doc2 = ProjectService.Capture(engine.Project(samples), transport, new List<string>());

            foreach (var point in new[]
                     {
                         RecoveryFailPoint.AfterStagingManifest,
                         RecoveryFailPoint.MidMidimapWrite,
                         RecoveryFailPoint.BeforeCommit,
                     })
            {
                // Reset to a clean committed seed for each barrier.
                svc.ClearRecovery();
                svc.BeginSession();
                svc.TestFailPoint = RecoveryFailPoint.None;
                svc.Autosave(doc1, engine.Audio, null, ProjectMap);
                string seedMap = File.ReadAllText(Path.Combine(svc.LiveBundlePath, RecoveryService.MidimapSidecarName));

                svc.TestFailPoint = point;
                bool threw = false;
                try { svc.Autosave(doc2, engine.Audio, null, NextMap); }
                catch (IOException) { threw = true; }
                yield return (threw, $"barrier {point}: Autosave throws as injected");

                svc.TestFailPoint = RecoveryFailPoint.None;
                var pending = new RecoveryService(rdir).PendingRecovery();
                yield return (pending is not null, $"barrier {point}: PendingRecovery still available");
                yield return (pending is not null && AssignmentsMatch(pending.BundlePath, 7, 11),
                    $"barrier {point}: recovery keeps previous assignments (CC7+CC11), not NextMap");
                yield return (pending is not null
                              && File.ReadAllText(Path.Combine(pending.BundlePath, RecoveryService.MidimapSidecarName)) == seedMap,
                    $"barrier {point}: midimap body equals the previous complete generation");
                yield return (pending is not null
                              && RecoveryService.IsCompleteGeneration(pending.BundlePath),
                    $"barrier {point}: offered bundle is a complete generation");

                // Staging must not be offered even if it has a Ready marker (BeforeCommit).
                yield return (!RecoveryService.IsCompleteGeneration(svc.StagingBundlePath)
                              || pending!.BundlePath != svc.StagingBundlePath,
                    $"barrier {point}: staging is never the PendingRecovery bundle");
            }

            // Torn midimap under a forged Ready marker must not load; fall back to .prev.
            svc.ClearRecovery();
            svc.BeginSession();
            svc.Autosave(doc1, engine.Audio, null, ProjectMap);
            // Build a fake incomplete live: copy seed to prev, then write a torn live by hand.
            string live = svc.LiveBundlePath;
            string prev = svc.PrevBundlePath;
            if (Directory.Exists(prev)) Directory.Delete(prev, true);
            Directory.Move(live, prev);
            Directory.CreateDirectory(live);
            File.Copy(Path.Combine(prev, ProjectService.ManifestName),
                Path.Combine(live, ProjectService.ManifestName));
            File.WriteAllText(Path.Combine(live, RecoveryService.MidimapSidecarName), "{\"torn\":");
            File.WriteAllText(Path.Combine(live, RecoveryService.ReadyMarkerName), "forged");
            yield return (!RecoveryService.IsCompleteGeneration(live),
                "forged Ready + torn midimap is not a complete generation");
            var fallback = new RecoveryService(rdir).PendingRecovery();
            yield return (fallback is not null && fallback.BundlePath == prev
                          && AssignmentsMatch(prev, 7, 11),
                "PendingRecovery falls back to .prev when live midimap is torn");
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
