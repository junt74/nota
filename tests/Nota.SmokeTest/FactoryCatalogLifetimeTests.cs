// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// #1194: the full smoke run's factory-catalog loop used to keep every applied
// track/device until the suite ended. This helper applies every factory preset,
// optionally releases what each one created, and reports peak RSS so the leak
// can be measured without running the whole smoke suite.

using System.Diagnostics;
using Nota.Application.Samples;
using Nota.Engine;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class FactoryCatalogLifetimeTests
{
    internal readonly record struct Result(
        int CatalogCount,
        int OkInstrument,
        int OkEffect,
        int Fail,
        int Checks,
        int Passed,
        int LifetimeVerified,
        int LifetimeFailures,
        long PeakRssBytes,
        long EndRssBytes,
        int EndTrackCount,
        int EndFxAudioCount,
        int EndFxMidiCount,
        bool ReleasedAfterApply);

    /// <summary>Apply every factory preset. When <paramref name="releaseAfterApply"/> is
    /// true, remove whatever each apply created (success or failure) and clear undo history
    /// so graphs do not accumulate. The original 10 <see cref="Result.Checks"/> stay fixed;
    /// per-apply lifetime verification is tallied separately.</summary>
    public static Result Run(bool releaseAfterApply)
    {
        int checks = 0, passed = 0;
        void Check(bool cond, string label)
        {
            checks++;
            if (cond) passed++;
            Console.WriteLine($"  [{(cond ? "PASS" : "FAIL")}] {label}");
        }

        using var engine = new Nota.Engine.Engine();
        var samples = new SampleProvenance(engine.Tracks);

        // Mirror the built-in instrument round-trip that precedes the factory loop in
        // Program.cs so the focused mode exercises the same surrounding setup.
        var it = engine.Tracks.AddInstrument(InstrumentKind.WavetableSynth);
        int posIdx = -1;
        for (int i = 0; i < it.Devices.GetPluginParameterCount(-1); i++)
            if (it.Devices.GetPluginParameterId(-1, i) == "position") posIdx = i;
        it.Devices.SetPluginParameter(-1, posIdx, 0.66f);
        var idoc = PresetService.Capture(it, engine.Audio, samples, -1, "Aurora Test");
        Check(idoc is { Type: "builtin-instrument", BuiltinKind: 5 },
            "capture built-in instrument preset (Aurora, kind 5)");
        Check(idoc!.NamedParams is { Count: > 0 } && idoc.NamedParams.ContainsKey("position"),
            "instrument preset carries named params");

        string itmp = Path.Combine(Path.GetTempPath(), "nota-ipreset-" + Guid.NewGuid().ToString("N"));
        var iloaded = PresetService.Load(PresetService.Save(idoc, itmp));
        int before = engine.Tracks.Count;
        string iwarn = PresetService.Apply(iloaded, engine.Tracks, engine.History, samples);
        Check(iwarn.Length == 0 && engine.Tracks.Count == before + 1,
            "apply instrument preset creates a new track");
        Check(idoc.NamedParams["position"] is > 0.65f and < 0.67f,
            "captured position value preserved in doc");
        try { Directory.Delete(itmp, true); } catch { /* best-effort cleanup */ }

        if (releaseAfterApply)
        {
            // Drop the extra Aurora track from the round-trip; keep `it` for symmetry with
            // the full run which also leaves pre-loop tracks in place.
            ReleaseApplied(engine, it, before, it.Devices.AudioEffectCount, it.Devices.MidiEffectCount);
        }

        var factory = new FactoryPresetCatalog();
        var all = factory.All();
        Check(all.Count >= 20, $"factory catalog ships presets ({all.Count})");
        Check(all.Any(p => p.IsInstrument) && all.Any(p => !p.IsInstrument),
            "catalog has both instrument + effect presets");
        Check(all.Any(p => p.IsInstrument && p.BuiltinKind == 5),
            "catalog has Aurora (wavetable) presets");

        var fxTrack = engine.Tracks.AddInstrument();
        int okInst = 0, okFx = 0, fail = 0;
        int lifetimeVerified = 0, lifetimeFailures = 0;
        long peakRss = CurrentRssBytes();

        foreach (var p in all)
        {
            int tracksBefore = engine.Tracks.Count;
            int audioBefore = fxTrack.Devices.AudioEffectCount;
            int midiBefore = fxTrack.Devices.MidiEffectCount;

            string w = factory.Apply(engine.Tracks, engine.History, samples, p.Id, fxTrack);
            // Count success/failure separately from release: Apply can add a track/device
            // and still return a warning (e.g. sample load failure).
            if (w.Length != 0) fail++;
            else if (p.IsInstrument) okInst++;
            else okFx++;

            if (releaseAfterApply)
            {
                ReleaseApplied(engine, fxTrack, tracksBefore, audioBefore, midiBefore);
                if (engine.Tracks.Count == tracksBefore
                    && fxTrack.Devices.AudioEffectCount == audioBefore
                    && fxTrack.Devices.MidiEffectCount == midiBefore)
                    lifetimeVerified++;
                else
                    lifetimeFailures++;
            }

            long rss = CurrentRssBytes();
            if (rss > peakRss) peakRss = rss;
        }

        Check(fail == 0,
            $"every factory preset applies cleanly ({okInst} instrument, {okFx} effect, {fail} failed)");

        // An effect factory preset restores its named params onto a device.
        var compTrack = engine.Tracks.AddInstrument();
        var glue = all.First(p => !p.IsInstrument && p.BuiltinKind == 1);
        int audioBeforeGlue = compTrack.Devices.AudioEffectCount;
        factory.Apply(engine.Tracks, engine.History, samples, glue.Id, compTrack);
        int lastDev = compTrack.Devices.AudioEffectCount - 1;
        Check(lastDev >= 0 && compTrack.Devices.GetAudioEffectBuiltinKind(lastDev) == 1,
            "factory effect preset added a Compressor device");
        Check(all.Count(p => !p.IsInstrument && !p.IsMidiEffect && p.BuiltinKind == 1) >= 25,
            $"at least 25 Compressor factory presets ({all.Count(p => !p.IsInstrument && !p.IsMidiEffect && p.BuiltinKind == 1)})");

        if (releaseAfterApply)
            ReleaseApplied(engine, compTrack, engine.Tracks.Count, audioBeforeGlue, compTrack.Devices.MidiEffectCount);

        long endRss = CurrentRssBytes();
        if (endRss > peakRss) peakRss = endRss;

        if (releaseAfterApply)
        {
            Console.WriteLine(
                $"  [lifetime] verified={lifetimeVerified} failures={lifetimeFailures} " +
                $"(not counted in checks={checks})");
        }

        return new Result(
            CatalogCount: all.Count,
            OkInstrument: okInst,
            OkEffect: okFx,
            Fail: fail,
            Checks: checks,
            Passed: passed,
            LifetimeVerified: lifetimeVerified,
            LifetimeFailures: lifetimeFailures,
            PeakRssBytes: peakRss,
            EndRssBytes: endRss,
            EndTrackCount: engine.Tracks.Count,
            EndFxAudioCount: fxTrack.Devices.AudioEffectCount,
            EndFxMidiCount: fxTrack.Devices.MidiEffectCount,
            ReleasedAfterApply: releaseAfterApply);
    }

    /// <summary>Drop whatever the last apply added relative to the pre-apply counts.
    /// Works for success and for Apply warnings that still created objects. Returns true
    /// when counts match the baseline after release.</summary>
    internal static bool ReleaseApplied(
        Nota.Engine.Engine engine, Track fxTrack,
        int tracksBefore, int audioBefore, int midiBefore)
    {
        // Prefer delta-based cleanup over preset kind: a failed instrument apply can still
        // leave a track, and a failed effect apply can still leave a device.
        while (engine.Tracks.Count > tracksBefore)
        {
            if (!engine.Tracks.TryGetSnapshot(engine.Tracks.Count - 1, out var snap)
                || engine.Tracks.FindById(snap.Id) is not { } created
                || !engine.Tracks.Remove(created))
                break;
        }
        while (fxTrack.IsAvailable && fxTrack.Devices.AudioEffectCount > audioBefore)
        {
            if (!fxTrack.Devices.RemoveAudioEffect(fxTrack.Devices.AudioEffectCount - 1))
                break;
        }
        while (fxTrack.IsAvailable && fxTrack.Devices.MidiEffectCount > midiBefore)
        {
            if (!fxTrack.Devices.RemoveMidiEffect(fxTrack.Devices.MidiEffectCount - 1))
                break;
        }
        // Removed tracks/devices stay alive in undo history; clear so peak RSS can drop.
        engine.History.Clear();
        // SnapshotHistory frees a replaced graph only after two renders have passed.
        Span<float> silence = stackalloc float[128 * 2];
        engine.RenderOffline(silence);
        engine.RenderOffline(silence);

        return engine.Tracks.Count == tracksBefore
            && (!fxTrack.IsAvailable
                || (fxTrack.Devices.AudioEffectCount == audioBefore
                    && fxTrack.Devices.MidiEffectCount == midiBefore));
    }

    internal static long CurrentRssBytes()
    {
        if (OperatingSystem.IsWindows())
            return Process.GetCurrentProcess().WorkingSet64;
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith("VmRSS:", StringComparison.Ordinal)) continue;
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
                    return kb * 1024;
            }
        }
        catch { /* fall through */ }
        return Environment.WorkingSet;
    }

    /// <summary>Peak working set for the process. On Windows uses
    /// <see cref="Process.PeakWorkingSet64"/> (VmHWM equivalent); on Linux reads VmHWM.</summary>
    internal static long CurrentHwmBytes()
    {
        if (OperatingSystem.IsWindows())
            return Process.GetCurrentProcess().PeakWorkingSet64;
        try
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (!line.StartsWith("VmHWM:", StringComparison.Ordinal)) continue;
                var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], out var kb))
                    return kb * 1024;
            }
        }
        catch { /* fall through */ }
        return CurrentRssBytes();
    }
}
