// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-005 / #1037: real MidiLearnService load/apply + MainWindow Save As / recovery
// tick. Complements the SmokeTest harness (atomic generations + ProjectStateComparer).

using System.Reflection;
using Avalonia.Controls;
using Microsoft.Extensions.DependencyInjection;
using Nota.App;
using Nota.Application;
using Nota.Infrastructure;
using Nota.Presentation;

internal static class Rel005MidiLearnRecoveryChecks
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;

    internal static void Run(Action<bool, string> check, Action pump)
    {
        var vm = App.Services.GetRequiredService<MainWindowViewModel>();
        var engine = vm.Engine;
        engine.Audio.Stop();
        var window = new MainWindow { DataContext = vm };
        window.Show();
        pump();

        object? Call(string name, params object?[] args) => typeof(MainWindow).GetMethod(name, Flags)!.Invoke(window, args);
        void Wait(Task t)
        {
            for (var until = DateTime.UtcNow.AddSeconds(30); !t.IsCompleted && DateTime.UtcNow < until;)
            {
                pump();
                Thread.Sleep(10);
            }
            if (!t.IsCompleted) throw new TimeoutException("project operation did not finish");
        }
        T Await<T>(Task<T> t) { Wait(t); return t.Result; }

        var pathField = typeof(MainWindow).GetField("_projectPath", Flags)!;
        var pick = typeof(MainWindow).GetField("_pickProjectPath", Flags)!;
        var learn = window.LearnService
            ?? throw new InvalidOperationException("MidiLearnService was not wired on MainWindow");
        var recovery = App.Services.GetRequiredService<RecoveryService>();
        recovery.BeginSession();

        string scratch = Path.Combine(Path.GetTempPath(), "nota-rel005-ui-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(scratch);
        string normal = Path.Combine(scratch, "Normal.nota");
        string saveAs = Path.Combine(scratch, "SaveAs.nota");

        try
        {
            // Fresh track + real MIDI Learn bindings (CC → TrackVolume / MasterVolume).
            while (engine.Tracks.Count > 0)
                engine.Tracks.Remove(engine.Tracks.At(0)!);
            var track = engine.Tracks.AddInstrument();
            track.Name = "Mapped";
            learn.Clear();
            object? Bind(params object?[] args) =>
                typeof(MidiLearnService).GetMethod("Bind", Flags)!.Invoke(learn, args);
            Bind(new MidiBinding(MidiTarget.TrackVolume(track.Id), "Track Volume"), MidiSourceKind.Cc, 0, 7, 0);
            Bind(new MidiBinding(MidiTarget.MasterVolume, "Master Volume"), MidiSourceKind.Cc, 0, 11, 0);
            check(learn.MappingFor(MidiTarget.TrackVolume(track.Id)) is { Number: 7 }
                  && learn.MappingFor(MidiTarget.MasterVolume) is { Number: 11 },
                "MidiLearnService holds project CC7 + master CC11 before save");

            pathField.SetValue(window, normal);
            bool saved = Await((Task<bool>)Call("DoSaveAsync", false, null)!);
            check(saved && File.Exists(Path.Combine(normal, RecoveryService.MidimapSidecarName)),
                "normal Save writes midimap.json through MidiLearnService.SaveMappings");

            string normalMap = File.ReadAllText(Path.Combine(normal, RecoveryService.MidimapSidecarName));
            check(normalMap == learn.SerializeMappings(),
                "SerializeMappings matches the on-disk normal-save midimap");

            // Recovery tick (same path as the UI timer).
            Call("OnAutosaveTick");
            pump();
            var pending = recovery.PendingRecovery();
            check(pending is not null
                  && File.Exists(Path.Combine(pending.BundlePath, RecoveryService.MidimapSidecarName))
                  && File.Exists(Path.Combine(pending.BundlePath, RecoveryService.ReadyMarkerName)),
                "OnAutosaveTick commits a Ready generation with midimap");

            string recoveryMap = File.ReadAllText(Path.Combine(pending!.BundlePath, RecoveryService.MidimapSidecarName));
            var recoveryVsNormal = ProjectStateComparer.CompareBundles(pending.BundlePath, normal);
            check(recoveryMap == normalMap
                  && !recoveryVsNormal.Has(ProjectStateCategory.MidiAssignments),
                $"recovery midimap matches normal Save (MidiAssignments diffs={(recoveryVsNormal.Has(ProjectStateCategory.MidiAssignments) ? ">0" : "0")}, other diffs={recoveryVsNormal.Diffs.Count})");

            // Crash recovery → OpenProjectAsync loads midimap through MidiLearnService.LoadMappings.
            learn.Clear();
            check(learn.Mappings.Count == 0, "cleared learn table before recovery open");
            bool recovered = Await((Task<bool>)Call("OpenProjectAsync", pending.BundlePath)!);
            // Track id may change after reload; match by CC number / kind instead.
            bool hasCc7 = learn.Mappings.Any(m => m.SourceKind == MidiSourceKind.Cc && m.Number == 7
                && m.Target.Kind == MidiTargetKind.TrackVolume);
            bool hasCc11 = learn.Mappings.Any(m => m.SourceKind == MidiSourceKind.Cc && m.Number == 11
                && m.Target.Kind == MidiTargetKind.MasterVolume);
            check(recovered && hasCc7 && hasCc11,
                $"OpenProjectAsync(recovery) reloads assignments via LoadMappings (cc7={hasCc7}, cc11={hasCc11})");

            // Real Save As before driving controls, so the bundle still matches normal save.
            pick.SetValue(window, new Func<Task<string?>>(() => Task.FromResult<string?>(saveAs)));
            bool wroteAs;
            try { wroteAs = Await((Task<bool>)Call("DoSaveAsync", true, null)!); }
            finally { pick.SetValue(window, null); }
            check(wroteAs && File.Exists(Path.Combine(saveAs, RecoveryService.MidimapSidecarName)),
                "Save As writes midimap.json through the real DoSaveAsync path");
            var saveAsVsNormal = ProjectStateComparer.CompareBundles(saveAs, normal);
            check(!saveAsVsNormal.Has(ProjectStateCategory.MidiAssignments),
                $"Save As vs normal: MidiAssignments diffs=0 (total diffs={saveAsVsNormal.Diffs.Count}: {string.Join("; ", saveAsVsNormal.Diffs.Take(3).Select(d => $"{d.Category}:{d.Path}"))})");

            // Dispatch proves LoadMappings left a live table.
            var applier = App.Services.GetRequiredService<Nota.App.Controllers.ControlApplier>();
            var loadedTrack = engine.Tracks.At(0)!;
            var volTarget = MidiTarget.TrackVolume(loadedTrack.Id);
            double before = applier.CurrentNormalized(volTarget) ?? -1;
            learn.DispatchFromController(false, 0, 7, 127);
            double after = applier.CurrentNormalized(volTarget) ?? -1;
            check(after > before || after >= 0.99,
                $"reloaded CC7 drives track volume ({before:F2} → {after:F2})");

            // Restart: clear + OpenProjectAsync(Save As bundle) in this process (fresh LoadMappings).
            learn.Clear();
            bool reopened = Await((Task<bool>)Call("OpenProjectAsync", saveAs)!);
            bool again7 = learn.Mappings.Any(m => m.SourceKind == MidiSourceKind.Cc && m.Number == 7
                && m.Target.Kind == MidiTargetKind.TrackVolume);
            bool again11 = learn.Mappings.Any(m => m.SourceKind == MidiSourceKind.Cc && m.Number == 11
                && m.Target.Kind == MidiTargetKind.MasterVolume);
            check(reopened && again7 && again11,
                $"restart OpenProjectAsync(Save As) restores assignments (cc7={again7}, cc11={again11})");
        }
        finally
        {
            pathField.SetValue(window, null);
            try { recovery.ClearRecovery(); } catch { }
            window.Close();
            pump();
            try { Directory.Delete(scratch, recursive: true); } catch (IOException) { }
        }
    }
}
