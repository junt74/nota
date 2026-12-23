// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// #1194: the full smoke run's factory-catalog loop used to keep every applied
// track/device until the suite ended. This helper applies every factory preset,
// optionally releases what each one created, and reports peak RSS so the leak
// can be measured without running the whole smoke suite.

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
        long PeakRssBytes,
        long EndRssBytes,
        int EndTrackCount,
        int EndFxAudioCount,
        int EndFxMidiCount,
        bool ReleasedAfterApply);

    /// <summary>Apply every factory preset. When <paramref name="releaseAfterApply"/> is
    /// true, remove the track or device each preset created and clear undo history so
    /// graphs do not accumulate. Check count is independent of the release flag.</summary>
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
            if (engine.Tracks.TryGetSnapshot(engine.Tracks.Count - 1, out var snap)
                && engine.Tracks.FindById(snap.Id) is { } created)
                engine.Tracks.Remove(created);
            engine.History.Clear();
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
        long peakRss = CurrentRssBytes();

        foreach (var p in all)
        {
            int tracksBefore = engine.Tracks.Count;
            int audioBefore = fxTrack.Devices.AudioEffectCount;
            int midiBefore = fxTrack.Devices.MidiEffectCount;

            string w = factory.Apply(engine.Tracks, engine.History, samples, p.Id, fxTrack);
            if (w.Length != 0) { fail++; continue; }
            if (p.IsInstrument) okInst++; else okFx++;

            if (releaseAfterApply)
                ReleaseApplied(engine, fxTrack, p, tracksBefore, audioBefore, midiBefore);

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

        if (releaseAfterApply && lastDev >= audioBeforeGlue)
        {
            compTrack.Devices.RemoveAudioEffect(lastDev);
            engine.History.Clear();
        }

        long endRss = CurrentRssBytes();
        if (endRss > peakRss) peakRss = endRss;

        return new Result(
            CatalogCount: all.Count,
            OkInstrument: okInst,
            OkEffect: okFx,
            Fail: fail,
            Checks: checks,
            Passed: passed,
            PeakRssBytes: peakRss,
            EndRssBytes: endRss,
            EndTrackCount: engine.Tracks.Count,
            EndFxAudioCount: fxTrack.Devices.AudioEffectCount,
            EndFxMidiCount: fxTrack.Devices.MidiEffectCount,
            ReleasedAfterApply: releaseAfterApply);
    }

    /// <summary>Same release policy the full smoke loop uses after #1194.</summary>
    internal static void ReleaseApplied(
        Nota.Engine.Engine engine, Track fxTrack, FactoryPresetInfo p,
        int tracksBefore, int audioBefore, int midiBefore)
    {
        if (p.IsInstrument)
        {
            // Instrument presets create one new track; remove it so instances do not pile up.
            if (engine.Tracks.Count > tracksBefore
                && engine.Tracks.TryGetSnapshot(engine.Tracks.Count - 1, out var snap)
                && engine.Tracks.FindById(snap.Id) is { } created)
                engine.Tracks.Remove(created);
        }
        else if (p.IsMidiEffect)
        {
            int midi = fxTrack.Devices.MidiEffectCount;
            if (midi > midiBefore)
                fxTrack.Devices.RemoveMidiEffect(midi - 1);
        }
        else
        {
            int audio = fxTrack.Devices.AudioEffectCount;
            if (audio > audioBefore)
                fxTrack.Devices.RemoveAudioEffect(audio - 1);
        }
        // Removed tracks/devices stay alive in undo history; clear so peak RSS can drop.
        engine.History.Clear();
        // SnapshotHistory frees a replaced graph only after two renders have passed.
        Span<float> silence = stackalloc float[128 * 2];
        engine.RenderOffline(silence);
        engine.RenderOffline(silence);
    }

    internal static long CurrentRssBytes()
    {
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
        catch { /* non-Linux: fall through */ }
        return Environment.WorkingSet;
    }

    internal static long CurrentHwmBytes()
    {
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
        catch { /* non-Linux: fall through */ }
        return CurrentRssBytes();
    }
}
