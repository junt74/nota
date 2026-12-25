// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-006 / #1101: history restore distinguishes an explicit controller unbind / a
// captured empty project copy (Back to default on the last override) from a project
// that never captured overrides. Uses real ControllerOverrides Save/Load and
// ProjectHistory Commit/Checkout — not hand-written JSON alone.
// Runnable alone: `--rel-006`.

using System.Text.Json.Nodes;
using Nota.Application;
using Nota.Application.Controllers;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class Rel006ControllerOverrideHistoryTests
{
    // MidiTargetKind.TransportPlay as persisted in midimap / overrides.
    private const int Play = 8;

    public static IEnumerable<(string title, Func<IEnumerable<(bool ok, string label)>> run)> Sections()
    {
        yield return ("REL-006: explicit unbind vs unset through history + globals (#1101)", Run);
    }

    private static IEnumerable<(bool ok, string label)> Run()
    {
        var root = Directory.CreateTempSubdirectory("nota-rel006-").FullName;
        try
        {
            string global = Path.Combine(root, "controllers", "overrides.json");
            Directory.CreateDirectory(Path.GetDirectoryName(global)!);
            string projectA = Path.Combine(root, "A.nota");
            string projectNever = Path.Combine(root, "Never.nota");
            string projectB = Path.Combine(root, "B.nota");
            Directory.CreateDirectory(projectA);
            Directory.CreateDirectory(projectNever);
            Directory.CreateDirectory(projectB);

            // Minimal manifests so ProjectHistory can snapshot sidecars.
            WriteMinimalManifest(projectA);
            WriteMinimalManifest(projectNever);
            WriteMinimalManifest(projectB);

            var trackIds = new[] { 101, 102 };
            int IdAt(int i) => i >= 0 && i < trackIds.Length ? trackIds[i] : -1;
            int IndexOf(int id) => Array.IndexOf(trackIds, id);
            var play = new StoredTarget(Play);
            IProjectHistory history = new ProjectHistory("0.0.0-rel006");

            // ---- Seed: clean globals, Play is bound by default (not unbound) ----
            var a = new ControllerOverrides(global);
            a.LoadGlobal();
            a.LoadProject(null, IdAt);
            yield return (!a.IsUnbound(play), "baseline: Play is not unbound");

            // A1: explicit Unbind Play + save + history commit
            a.Unbind(play);
            a.SaveProject(projectA, IndexOf);
            string a1Path = Path.Combine(projectA, ControllerOverrides.ProjectFileName);
            yield return (File.Exists(a1Path), "A1: SaveProject keeps controlleroverrides.json after Unbind");
            yield return (a.IsUnbound(play), "A1: Play is unbound in the open project");
            var vA1 = history.Commit(projectA, "A1 unbind Play");
            yield return (vA1 is not null, "A1: history records the unbind version");

            // A2: Back to default on the last override + save + history commit
            a.Reset(play);
            a.SaveProject(projectA, IndexOf);
            yield return (!a.IsUnbound(play), "A2: Back to default clears the unbind in memory");
            yield return (File.Exists(a1Path),
                "A2: SaveProject keeps controlleroverrides.json after clearing the last override (#1101)");
            if (File.Exists(a1Path))
            {
                var parsed = ControllerOverrides.Parse(File.ReadAllText(a1Path), IdAt);
                yield return (parsed is { HasGlobalCopy: true, Unbinds.Count: 0, Pins.Count: 0 },
                    "A2: file is an empty project copy (global:true), not absent");
            }
            else
            {
                yield return (false, "A2: file is an empty project copy (global:true), not absent");
            }
            var vA2 = history.Commit(projectA, "A2 back to default");
            yield return (vA2 is not null, "A2: history records the empty-copy version");

            // Never-edited project: save must leave no overrides file (inherit globals).
            var never = new ControllerOverrides(global);
            never.LoadGlobal();
            never.LoadProject(null, IdAt);
            never.SaveProject(projectNever, IndexOf);
            yield return (!File.Exists(Path.Combine(projectNever, ControllerOverrides.ProjectFileName)),
                "never-edited: SaveProject omits controlleroverrides.json");

            // Project B unbinds Play → mutates the shared global file (issue repro step 2).
            var b = new ControllerOverrides(global);
            b.LoadGlobal();
            b.LoadProject(null, IdAt);
            b.Unbind(play);
            b.SaveProject(projectB, IndexOf);
            yield return (b.IsUnbound(play) && File.Exists(global),
                "B: Unbind Play updates the global overrides file");

            // Reopen A2 working copy: must NOT pick up B's global unbind.
            var reopenA2 = new ControllerOverrides(global);
            reopenA2.LoadGlobal();
            reopenA2.LoadProject(projectA, IdAt);
            yield return (!reopenA2.IsUnbound(play),
                "A2 reopen: explicit empty copy ignores later global Unbind of Play");

            // Never-edited still inherits today's globals.
            var reopenNever = new ControllerOverrides(global);
            reopenNever.LoadGlobal();
            reopenNever.LoadProject(projectNever, IdAt);
            yield return (reopenNever.IsUnbound(play),
                "never-edited reopen: inherits global Unbind of Play");

            // History restore A1: Play stays unbound even though we will clear globals next.
            history.Checkout(projectA, vA1!.Id);
            yield return (File.Exists(a1Path), "history→A1: controlleroverrides.json restored");
            var afterA1 = new ControllerOverrides(global);
            afterA1.LoadGlobal();
            afterA1.LoadProject(projectA, IdAt);
            yield return (afterA1.IsUnbound(play), "history→A1: Play stays explicitly unbound");

            // Clear the global unbind (simulate another session / Back to default elsewhere).
            File.WriteAllText(global, """{"format":1,"unbind":[],"pin":[]}""");
            var a1AfterGlobalClear = new ControllerOverrides(global);
            a1AfterGlobalClear.LoadGlobal();
            a1AfterGlobalClear.LoadProject(projectA, IdAt);
            yield return (a1AfterGlobalClear.IsUnbound(play),
                "A1 after globals cleared: explicit Unbind does not resurrect / is not lost");

            var neverAfterClear = new ControllerOverrides(global);
            neverAfterClear.LoadGlobal();
            neverAfterClear.LoadProject(projectNever, IdAt);
            yield return (!neverAfterClear.IsUnbound(play),
                "never-edited after globals cleared: inherits unbound=false");

            // History restore A2 again: empty copy, Play not unbound, even if globals gain an unbind.
            history.Checkout(projectA, vA2!.Id);
            yield return (File.Exists(a1Path), "history→A2: empty controlleroverrides.json restored");
            // Re-introduce a global unbind without touching project A.
            var gAgain = new ControllerOverrides(global);
            gAgain.LoadGlobal();
            gAgain.LoadProject(null, IdAt);
            gAgain.Unbind(play);
            var afterA2 = new ControllerOverrides(global);
            afterA2.LoadGlobal();
            afterA2.LoadProject(projectA, IdAt);
            yield return (!afterA2.IsUnbound(play),
                "history→A2 after global Unbind: empty project copy still keeps Play bound");

            // ProjectStateComparer: absent ≠ empty global copy; A1 ≠ A2.
            // Skip when the A2 empty copy was never written (pre-fix SaveProject) — those
            // cases already failed above; avoid throwing mid-enumeration.
            if (File.Exists(a1Path))
            {
                string a2Snap = Path.Combine(root, "A2-snap.nota");
                Directory.CreateDirectory(a2Snap);
                WriteMinimalManifest(a2Snap);
                File.Copy(a1Path, Path.Combine(a2Snap, ControllerOverrides.ProjectFileName));
                string a1Snap = Path.Combine(root, "A1-snap.nota");
                Directory.CreateDirectory(a1Snap);
                WriteMinimalManifest(a1Snap);
                history.Checkout(projectA, vA1.Id);
                if (File.Exists(a1Path))
                    File.Copy(a1Path, Path.Combine(a1Snap, ControllerOverrides.ProjectFileName));

                var absentVsEmpty = ProjectStateComparer.CompareBundles(projectNever, a2Snap);
                yield return (absentVsEmpty.Has(ProjectStateCategory.MidiAssignments),
                    "comparer: never-edited (absent) ≠ A2 empty global copy");

                var a1VsA2 = ProjectStateComparer.CompareBundles(a1Snap, a2Snap);
                yield return (a1VsA2.Has(ProjectStateCategory.MidiAssignments),
                    "comparer: A1 explicit Unbind ≠ A2 empty copy");

                var a2VsA2 = ProjectStateComparer.CompareBundles(a2Snap, a2Snap);
                yield return (a2VsA2.IsIdentical, "comparer: identical empty copies match");

                // Pre-fix probe: deleting the empty file (old SaveProject branch) resurrects global unbind.
                string probe = Path.Combine(root, "probe-old-empty-save.nota");
                Directory.CreateDirectory(probe);
                WriteMinimalManifest(probe);
                File.Copy(Path.Combine(a2Snap, ControllerOverrides.ProjectFileName),
                    Path.Combine(probe, ControllerOverrides.ProjectFileName));
                File.Delete(Path.Combine(probe, ControllerOverrides.ProjectFileName));
                var oldBug = new ControllerOverrides(global);
                oldBug.LoadGlobal();
                oldBug.LoadProject(probe, IdAt);
                yield return (oldBug.IsUnbound(play),
                    "pre-fix empty-save probe: deleting the file makes A2 inherit global Unbind (the #1101 failure)");
            }
            else
            {
                yield return (false, "comparer: never-edited (absent) ≠ A2 empty global copy");
                yield return (false, "comparer: A1 explicit Unbind ≠ A2 empty copy");
                yield return (false, "comparer: identical empty copies match");
                yield return (false, "pre-fix empty-save probe: deleting the file makes A2 inherit global Unbind (the #1101 failure)");
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch (IOException) { }
        }
    }

    private static void WriteMinimalManifest(string bundleDir)
        => File.WriteAllText(Path.Combine(bundleDir, ProjectService.ManifestName),
            """{"formatVersion":1,"sceneCount":8,"tracks":[]}""");
}
