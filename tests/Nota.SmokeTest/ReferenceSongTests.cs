// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-011: Minimal self-contained reference song fixture for reliability tests.
// Covers bundled audio samples, MIDI clips + MIDI FX, built-in audio FX + bypass,
// track/device/send/master automation, and group/send/main-output/MIDI routing,
// verified across independent working directories with zero external file paths.
// Runnable alone: `dotnet run --project tests/Nota.SmokeTest -- --reference-song`.

using System.Text.RegularExpressions;
using Nota.Engine;
using Nota.Infrastructure;
using AutomationPoint = Nota.Engine.AutomationPoint;
using AutomationTarget = Nota.Engine.AutomationTarget;

namespace Nota.SmokeTest;

internal static class ReferenceSongTests
{
    private static readonly Regex HashWav = new(@"^[0-9a-f]{32}\.wav$", RegexOptions.CultureInvariant);

    // Built-in device kinds (DevicePageCatalog)
    private const int FxEq8 = 0;
    private const int FxCompressor = 1;
    private const int FxReverb = 2;
    private const int FxDelay = 3;
    private const int FxUtility = 4;
    private const int FxCeiling = 14;
    private const int MidiFxArp = 0;

    // Fixed expected transport & song constants
    private const double ExpectedBpm = 124.0;
    private const double ExpectedMasterVolume = 0.90;
    private const int ExpectedTimeSigNum = 4;
    private const int ExpectedTimeSigDen = 4;
    private const double ExpectedLoopStart = 0.0;
    private const double ExpectedLoopEnd = 4.0;

    private const float BusVolume = 0.85f;
    private const float SynthVolume = 0.78f;
    private const float SynthPan = -0.20f;
    private const float SynthSend0 = 0.35f;
    private const float AudioVolume = 0.82f;
    private const float AudioPan = 0.15f;
    private const float AudioClipGain = 0.80f;
    private const float AuxVolume = 0.90f;
    private const float AuxSend0 = 0.20f;
    private const float ReverbVolume = 0.75f;
    private const float LayerVolume = 0.65f;
    private const float LayerPan = 0.25f;

    // Normalized/clamped non-default parameter fractions (computed from min/max so they stay in range)
    private const float ParamTargetFraction = 0.65f;
    private const float ParamSecondaryFraction = 0.35f;

    private static readonly MidiNote[] ExpectedNotes =
    [
        new(60, 0.0, 0.75, 0.85f),
        new(64, 1.0, 0.75, 0.75f),
        new(67, 2.0, 0.75, 0.80f),
        new(71, 3.0, 0.75, 0.90f),
    ];

    private static readonly AutomationPoint[] ExpectedSynthVolumeAuto =
    [
        new(0.0, 0.70f, 0.0f),
        new(2.0, 0.85f, 0.25f),
        new(4.0, 0.75f, 0.0f),
    ];

    private static readonly AutomationPoint[] ExpectedDelayParamAuto =
    [
        new(0.0, 0.20f, 0.0f),
        new(4.0, 0.60f, -0.20f),
    ];

    private static readonly AutomationPoint[] ExpectedReturnVolAuto =
    [
        new(0.0, 0.60f, 0.0f),
        new(2.0, 0.85f, 0.0f),
    ];

    private static readonly AutomationPoint[] ExpectedAudioPanAuto =
    [
        new(0.0, -0.30f, 0.0f),
        new(2.0, 0.30f, 0.0f),
    ];

    private static readonly AutomationPoint[] ExpectedMasterVolumeAuto =
    [
        new(0.0, 0.85f, 0.0f),
        new(2.0, 0.95f, 0.0f),
        new(4.0, 0.90f, 0.0f),
    ];

    private sealed record ExpectedFxParams(
        float BusCompP0,
        float SynthArpP0,
        float SynthDelayP0,
        float AudioEqP0,
        float ReturnReverbP0,
        float MasterCeilingP0);

    /// <summary>Builds the minimal self-contained reference song and saves it as a `.nota` bundle
    /// at <paramref name="bundleDir"/>. All source media is bundled and temporary sources are removed.</summary>
    internal static (List<string> Warnings, TransportState Transport) CreateBundle(string bundleDir)
    {
        string srcWav = Path.Combine(Path.GetTempPath(), $"nota-rel011-src-{Guid.NewGuid():N}.wav");
        try
        {
            // 0.5s 48 kHz mono 16-bit PCM (~48 KB): deterministic two-tone reference audio
            WavWriter.WriteTones(srcWav, seconds: 0.5, freqs: [220.0, 440.0], amp: 0.35, sampleRate: 48000);
            using var engine = new Nota.Engine.Engine();
            var transport = BuildInEngine(engine, srcWav, out _);
            var warnings = new List<string>();
            var doc = ProjectService.Capture(engine.Project(), transport, warnings);
            ProjectService.Save(doc, bundleDir, engine.Audio);
            return (warnings, transport);
        }
        finally
        {
            try { File.Delete(srcWav); } catch { }
        }
    }

    private static float PickParam(float min, float max, float def, float fraction)
    {
        float v = min + (max - min) * fraction;
        if (MathF.Abs(v - def) < (max - min) * 0.05f)
            v = min + (max - min) * (fraction > 0.5f ? 0.25f : 0.75f);
        return MathF.Round(Math.Clamp(v, min, max), 4);
    }

    private static TransportState BuildInEngine(Nota.Engine.Engine engine, string sourceWavPath, out ExpectedFxParams fxParams)
    {
        engine.Transport.SetBpm(ExpectedBpm);
        engine.Transport.SetTimeSignature(ExpectedTimeSigNum, ExpectedTimeSigDen);
        engine.Transport.SetLoop(true, ExpectedLoopStart, ExpectedLoopEnd);
        engine.Mixer.SetMasterVolume((float)ExpectedMasterVolume);
        engine.Mixer.SetMasterVolumeAutomation(ExpectedMasterVolumeAuto);

        // Master FX: Ceiling (kind 14)
        int masterCeilingIdx = engine.MasterTrack.Devices.AddAudioEffectIndex(FxCeiling);
        float masterCeilingP0 = PickParam(
            engine.MasterTrack.Devices.GetAudioEffectParameterMin(masterCeilingIdx, 0),
            engine.MasterTrack.Devices.GetAudioEffectParameterMax(masterCeilingIdx, 0),
            engine.MasterTrack.Devices.GetAudioEffectParameterDefault(masterCeilingIdx, 0),
            ParamSecondaryFraction);
        engine.MasterTrack.Devices.SetAudioEffectParameter(masterCeilingIdx, 0, masterCeilingP0);

        // Track 0: Group ("Ref Bus") + Compressor
        var bus = engine.Tracks.AddGroup();
        bus.Name = "Ref Bus";
        bus.SetVolume(BusVolume);
        int compIdx = bus.Devices.AddAudioEffectIndex(FxCompressor);
        float busCompP0 = PickParam(
            bus.Devices.GetAudioEffectParameterMin(compIdx, 0),
            bus.Devices.GetAudioEffectParameterMax(compIdx, 0),
            bus.Devices.GetAudioEffectParameterDefault(compIdx, 0),
            ParamSecondaryFraction);
        bus.Devices.SetAudioEffectParameter(compIdx, 0, busCompP0);

        // Track 1: Instrument / MIDI ("Ref Synth") in Group "Ref Bus", with Arp, Delay, bypassed Utility, MIDI clip, automation
        var synth = engine.Tracks.AddInstrument(InstrumentKind.Synth);
        synth.Name = "Ref Synth";
        engine.Tracks.SetGroup(synth, bus);
        synth.SetVolume(SynthVolume);
        synth.SetPan(SynthPan);

        int arpIdx = synth.Devices.AddMidiEffect(MidiFxArp);
        float synthArpP0 = PickParam(
            synth.Devices.GetMidiEffectParameterMin(arpIdx, 0),
            synth.Devices.GetMidiEffectParameterMax(arpIdx, 0),
            synth.Devices.GetMidiEffectParameterDefault(arpIdx, 0),
            ParamTargetFraction);
        synth.Devices.SetMidiEffectParameter(arpIdx, 0, synthArpP0);

        int delayIdx = synth.Devices.AddAudioEffectIndex(FxDelay);
        float synthDelayP0 = PickParam(
            synth.Devices.GetAudioEffectParameterMin(delayIdx, 0),
            synth.Devices.GetAudioEffectParameterMax(delayIdx, 0),
            synth.Devices.GetAudioEffectParameterDefault(delayIdx, 0),
            ParamTargetFraction);
        synth.Devices.SetAudioEffectParameter(delayIdx, 0, synthDelayP0);

        int utilIdx = synth.Devices.AddAudioEffectIndex(FxUtility);
        synth.Devices.SetAudioEffectBypassed(utilIdx, true);

        int midiClip = synth.Clips.AddMidi(startBeat: 0.0, lengthBeats: 4.0);
        synth.Clips.SetNotes(midiClip, ExpectedNotes);

        int synthVolLane = synth.Automation.Add(AutomationTarget.Volume);
        synth.Automation.SetPoints(synthVolLane, ExpectedSynthVolumeAuto);
        int delayLane = synth.Automation.Add(AutomationTarget.DeviceParameter, delayIdx, 0);
        synth.Automation.SetPoints(delayLane, ExpectedDelayParamAuto);

        // Track 2: Audio ("Ref Audio") with bundled WAV clip, EQ-8, Pan automation
        var audio = engine.Tracks.AddAudio();
        audio.Name = "Ref Audio";
        audio.SetVolume(AudioVolume);
        audio.SetPan(AudioPan);
        audio.Clips.AddAudio(sourceWavPath, startBeat: 0.0, sourceOffsetFrames: 0, lengthFrames: 0, gain: AudioClipGain);

        int eqIdx = audio.Devices.AddAudioEffectIndex(FxEq8);
        float audioEqP0 = PickParam(
            audio.Devices.GetAudioEffectParameterMin(eqIdx, 0),
            audio.Devices.GetAudioEffectParameterMax(eqIdx, 0),
            audio.Devices.GetAudioEffectParameterDefault(eqIdx, 0),
            ParamTargetFraction);
        audio.Devices.SetAudioEffectParameter(eqIdx, 0, audioEqP0);

        int audioPanLane = audio.Automation.Add(AutomationTarget.Pan);
        audio.Automation.SetPoints(audioPanLane, ExpectedAudioPanAuto);

        // Track 3: Audio Bus ("Ref Aux") receiving explicit main output from "Ref Audio"
        var aux = engine.Tracks.AddAudio();
        aux.Name = "Ref Aux";
        aux.SetVolume(AuxVolume);
        audio.RouteOutputTo(aux);

        // Track 4: Return ("Ref Reverb") with Reverb FX, receiving sends from "Ref Synth" and "Ref Aux"
        var ret = engine.Tracks.AddReturn() ?? throw new InvalidOperationException("Failed to add return track.");
        ret.Name = "Ref Reverb";
        ret.SetVolume(ReverbVolume);
        int revIdx = ret.Devices.AddAudioEffectIndex(FxReverb);
        float returnReverbP0 = PickParam(
            ret.Devices.GetAudioEffectParameterMin(revIdx, 0),
            ret.Devices.GetAudioEffectParameterMax(revIdx, 0),
            ret.Devices.GetAudioEffectParameterDefault(revIdx, 0),
            ParamTargetFraction);
        ret.Devices.SetAudioEffectParameter(revIdx, 0, returnReverbP0);

        int returnIndex = engine.Tracks.GetReturnIndex(ret.Id);
        synth.SetSend(returnIndex, SynthSend0);
        aux.SetSend(returnIndex, AuxSend0);
        int retVolLane = ret.Automation.Add(AutomationTarget.Volume);
        ret.Automation.SetPoints(retVolLane, ExpectedReturnVolAuto);

        // Track 5: Instrument ("Ref Layer") receiving internal MIDI from "Ref Synth"
        var layer = engine.Tracks.AddInstrument(InstrumentKind.Synth);
        layer.Name = "Ref Layer";
        layer.SetVolume(LayerVolume);
        layer.SetPan(LayerPan);
        layer.SetMidiSources([synth.Id]);

        fxParams = new ExpectedFxParams(busCompP0, synthArpP0, synthDelayP0, audioEqP0, returnReverbP0, masterCeilingP0);
        return new TransportState(ExpectedBpm, ExpectedMasterVolume, false, true, ExpectedTimeSigNum, ExpectedTimeSigDen);
    }

    private static bool Close(double a, double b, double tol = 1e-3) => Math.Abs(a - b) <= tol;
    private static bool CloseF(float a, float b, float tol = 1e-3f) => MathF.Abs(a - b) <= tol;

    private static bool PointsMatch(AutomationPoint[] actual, AutomationPoint[] expected)
    {
        if (actual.Length != expected.Length) return false;
        for (int i = 0; i < actual.Length; i++)
        {
            if (!Close(actual[i].Beat, expected[i].Beat, 1e-4)
                || !CloseF(actual[i].Value, expected[i].Value, 1e-3f)
                || !CloseF(actual[i].Curve, expected[i].Curve, 1e-3f))
                return false;
        }
        return true;
    }

    private static IEnumerable<(bool Ok, string Label)> VerifyLoadedEngine(
        Nota.Engine.Engine engine,
        ProjectDocument loadedDoc,
        ExpectedFxParams expectedFx,
        string prefix)
    {
        // 1. Transport & Loop (BPM is enqueued on the command queue and also checked live after RenderExcerpt)
        bool transportOk = Close(loadedDoc.Transport.Bpm, ExpectedBpm)
            && Close(loadedDoc.Transport.MasterVolume, ExpectedMasterVolume)
            && loadedDoc.Transport.TimeSigNumerator == ExpectedTimeSigNum
            && loadedDoc.Transport.TimeSigDenominator == ExpectedTimeSigDen
            && loadedDoc.Transport.LoopOn
            && engine.Transport.LoopEnabled
            && Close(engine.Transport.LoopStart, ExpectedLoopStart)
            && Close(engine.Transport.LoopEnd, ExpectedLoopEnd);
        yield return (transportOk,
            $"{prefix}: transport/loop preserved (docBpm={loadedDoc.Transport.Bpm:F1}, loop={engine.Transport.LoopStart:F1}..{engine.Transport.LoopEnd:F1})");

        // 2. Track roster & mixer
        bool tracksOk = engine.Tracks.Count == 6;
        Track? bus = tracksOk ? engine.Tracks.At(0) : null;
        Track? synth = tracksOk ? engine.Tracks.At(1) : null;
        Track? audio = tracksOk ? engine.Tracks.At(2) : null;
        Track? aux = tracksOk ? engine.Tracks.At(3) : null;
        Track? ret = tracksOk ? engine.Tracks.At(4) : null;
        Track? layer = tracksOk ? engine.Tracks.At(5) : null;

        bool rosterOk = bus is not null && synth is not null && audio is not null && aux is not null && ret is not null && layer is not null
            && bus.Name == "Ref Bus" && bus.TryGetSnapshot(out var busSnap) && busSnap.Kind == TrackKind.Group && CloseF(busSnap.Volume, BusVolume)
            && synth.Name == "Ref Synth" && synth.TryGetSnapshot(out var synthSnap) && synthSnap.Kind == TrackKind.Instrument && CloseF(synthSnap.Volume, SynthVolume) && CloseF(synthSnap.Pan, SynthPan)
            && audio.Name == "Ref Audio" && audio.TryGetSnapshot(out var audioSnap) && audioSnap.Kind == TrackKind.Audio && CloseF(audioSnap.Volume, AudioVolume) && CloseF(audioSnap.Pan, AudioPan)
            && aux.Name == "Ref Aux" && aux.TryGetSnapshot(out var auxSnap) && auxSnap.Kind == TrackKind.Audio && CloseF(auxSnap.Volume, AuxVolume)
            && ret.Name == "Ref Reverb" && ret.TryGetSnapshot(out var retSnap) && retSnap.Kind == TrackKind.Return && CloseF(retSnap.Volume, ReverbVolume)
            && layer.Name == "Ref Layer" && layer.TryGetSnapshot(out var layerSnap) && layerSnap.Kind == TrackKind.Instrument && CloseF(layerSnap.Volume, LayerVolume) && CloseF(layerSnap.Pan, LayerPan);
        yield return (rosterOk, $"{prefix}: 6 tracks with expected names, kinds, volumes and pans");
        if (!rosterOk) yield break;

        // 3. MIDI state (clip bounds, 4 notes, MIDI FX Arp)
        bool midiClipOk = synth!.TryGetSnapshot(out var synthClipSnap)
            && synthClipSnap.ClipCount == 1
            && synth.Clips.TryGetSnapshot(0, out var mcSnap)
            && mcSnap.Kind == ClipKind.Midi
            && Close(mcSnap.StartBeat, 0.0) && Close(mcSnap.LengthBeats, 4.0);
        var notes = synth.Clips.GetNotes(0);
        bool notesOk = notes.Length == ExpectedNotes.Length;
        if (notesOk)
        {
            for (int i = 0; i < ExpectedNotes.Length; i++)
            {
                if (notes[i].Pitch != ExpectedNotes[i].Pitch
                    || !Close(notes[i].StartBeat, ExpectedNotes[i].StartBeat, 1e-4)
                    || !Close(notes[i].LengthBeats, ExpectedNotes[i].LengthBeats, 1e-4)
                    || !CloseF(notes[i].Velocity, ExpectedNotes[i].Velocity, 1e-3f))
                {
                    notesOk = false;
                    break;
                }
            }
        }
        bool midiFxOk = synth.Devices.MidiEffectCount == 1
            && synth.Devices.GetMidiEffectKind(0) == MidiFxArp
            && CloseF(synth.Devices.GetMidiEffectParameter(0, 0), expectedFx.SynthArpP0, 1e-2f);
        yield return (midiClipOk && notesOk && midiFxOk,
            $"{prefix}: MIDI clip (4 notes) and Arp MIDI FX match expected state");

        // 4. Audio state (bundled sample decoded and clip bounds/gain preserved)
        bool audioClipOk = audio!.TryGetSnapshot(out var audioClipSnap)
            && audioClipSnap.ClipCount == 1
            && audio.Clips.TryGetSnapshot(0, out var acSnap)
            && acSnap.Kind == ClipKind.Audio
            && Close(acSnap.StartBeat, 0.0)
            && acSnap.LengthBeats > 0.9
            && audio.Clips.TryGetAudioClipInfo(0, out var acInfo)
            && CloseF(acInfo.Gain, AudioClipGain)
            && acInfo.SampleId != 0
            && acInfo.LengthFrames == 0
            && engine.Audio.TryGetSampleInfo(acInfo.SampleId, out var sampleInfo)
            && sampleInfo.Channels == 1
            && sampleInfo.Frames == 24000
            && Close(sampleInfo.SampleRate, 48000.0);
        yield return (audioClipOk,
            $"{prefix}: bundled audio clip loaded with expected sample (1ch, 24000 frames @ 48 kHz) and gain ({AudioClipGain:F2})");

        // 5. FX state (kinds, non-default params, bypass flag, Master FX)
        bool fxBusOk = bus!.Devices.AudioEffectCount == 1
            && bus.Devices.GetAudioEffectBuiltinKind(0) == FxCompressor
            && !bus.Devices.IsAudioEffectBypassed(0)
            && CloseF(bus.Devices.GetAudioEffectParameter(0, 0), expectedFx.BusCompP0, 1e-2f);
        bool fxSynthOk = synth.Devices.AudioEffectCount == 2
            && synth.Devices.GetAudioEffectBuiltinKind(0) == FxDelay
            && !synth.Devices.IsAudioEffectBypassed(0)
            && CloseF(synth.Devices.GetAudioEffectParameter(0, 0), expectedFx.SynthDelayP0, 1e-2f)
            && synth.Devices.GetAudioEffectBuiltinKind(1) == FxUtility
            && synth.Devices.IsAudioEffectBypassed(1);
        bool fxAudioOk = audio.Devices.AudioEffectCount == 1
            && audio.Devices.GetAudioEffectBuiltinKind(0) == FxEq8
            && CloseF(audio.Devices.GetAudioEffectParameter(0, 0), expectedFx.AudioEqP0, 1e-2f);
        bool fxReturnOk = ret!.Devices.AudioEffectCount == 1
            && ret.Devices.GetAudioEffectBuiltinKind(0) == FxReverb
            && CloseF(ret.Devices.GetAudioEffectParameter(0, 0), expectedFx.ReturnReverbP0, 1e-2f);
        bool fxMasterOk = engine.MasterTrack.Devices.AudioEffectCount == 1
            && engine.MasterTrack.Devices.GetAudioEffectBuiltinKind(0) == FxCeiling
            && CloseF(engine.MasterTrack.Devices.GetAudioEffectParameter(0, 0), expectedFx.MasterCeilingP0, 1e-2f);
        yield return (fxBusOk && fxSynthOk && fxAudioOk && fxReturnOk && fxMasterOk,
            $"{prefix}: FX chains (Compressor, Delay, bypassed Utility, EQ-8, Reverb, Master Ceiling) match expected state");

        // 6. Automation state (Volume, DeviceParameter, Pan, Return Volume, Master Volume)
        bool synthAutoOk = synth.Automation.Count == 2
            && synth.Automation.TryGetInfo(0, out var sl0) && sl0.Target == AutomationTarget.Volume && PointsMatch(synth.Automation.GetPoints(0), ExpectedSynthVolumeAuto)
            && synth.Automation.TryGetInfo(1, out var sl1) && sl1.Target == AutomationTarget.DeviceParameter && sl1.DeviceIndex == 0 && sl1.ParameterIndex == 0 && PointsMatch(synth.Automation.GetPoints(1), ExpectedDelayParamAuto);
        bool audioAutoOk = audio.Automation.Count == 1
            && audio.Automation.TryGetInfo(0, out var al0) && al0.Target == AutomationTarget.Pan && PointsMatch(audio.Automation.GetPoints(0), ExpectedAudioPanAuto);
        bool returnAutoOk = ret.Automation.Count == 1
            && ret.Automation.TryGetInfo(0, out var rl0) && rl0.Target == AutomationTarget.Volume && PointsMatch(ret.Automation.GetPoints(0), ExpectedReturnVolAuto);
        bool masterAutoOk = loadedDoc.MasterVolumeAutomation.Count == ExpectedMasterVolumeAuto.Length
            && PointsMatch(
                loadedDoc.MasterVolumeAutomation.Select(p => new AutomationPoint(p.Beat, p.Value, p.Curve)).ToArray(),
                ExpectedMasterVolumeAuto);
        yield return (synthAutoOk && audioAutoOk && returnAutoOk && masterAutoOk,
            $"{prefix}: automation lanes (Volume, Delay param, Pan, Return Volume, Master Volume) match expected points and curves");

        // 7. Routing state (Group, Explicit MainOutput, Send/Return, Internal MIDI)
        int retIdx = engine.Tracks.GetReturnIndex(ret.Id);
        bool groupRouteOk = synth.TryGetSnapshot(out var sSnap2) && sSnap2.GroupId == bus.Id;
        bool mainOutRouteOk = audio.GetMainOutput() == aux!.Id;
        bool sendRouteOk = retIdx == 0 && CloseF(synth.GetSend(retIdx), SynthSend0) && CloseF(aux.GetSend(retIdx), AuxSend0);
        bool midiRouteOk = layer!.GetMidiSources().SequenceEqual([synth.Id]);
        yield return (groupRouteOk && mainOutRouteOk && sendRouteOk && midiRouteOk,
            $"{prefix}: routing (Group, MainOutput->Aux, Sends->Return 0, MIDI Synth->Layer) resolves cleanly after reload");
    }

    private static (bool Finite, float Rms, float[] Samples) RenderExcerpt(Nota.Engine.Engine engine)
    {
        const int frames = 24000; // 0.5s at 48 kHz
        const int block = 512;
        var output = new float[frames * 2];
        var chunk = new float[block * 2];
        engine.Transport.Seek(0.0);
        engine.Transport.Play();
        int done = 0;
        while (done < frames)
        {
            int n = Math.Min(block, frames - done);
            engine.RenderOffline(chunk, n, 48000);
            Array.Copy(chunk, 0, output, done * 2, n * 2);
            done += n;
        }
        engine.Transport.Stop();

        bool finite = true;
        double sumSq = 0;
        for (int i = 0; i < output.Length; i++)
        {
            float s = output[i];
            if (float.IsNaN(s) || float.IsInfinity(s)) { finite = false; break; }
            sumSq += s * (double)s;
        }
        float rms = (float)Math.Sqrt(sumSq / output.Length);
        return (finite, rms, output);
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

    public static IEnumerable<(bool Ok, string Label)> Run()
    {
        string origCwd = Environment.CurrentDirectory;
        string rootTmp = Path.Combine(Path.GetTempPath(), "nota-rel011-" + Guid.NewGuid().ToString("N"));
        string dirA = Path.Combine(rootTmp, "origin");
        string dirB = Path.Combine(rootTmp, "relocated");
        string dirC = Path.Combine(rootTmp, "unrelated-cwd");
        string srcWav = Path.Combine(dirA, "source-tone.wav");
        string originBundle = Path.Combine(dirA, "reference-song.nota");
        string relocatedBundle = Path.Combine(dirB, "reference-song.nota");

        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(dirC);

        try
        {
            // Step 1: Build & save self-contained reference song
            WavWriter.WriteTones(srcWav, seconds: 0.5, freqs: [220.0, 440.0], amp: 0.35, sampleRate: 48000);
            ExpectedFxParams expectedFx;
            using (var srcEngine = new Nota.Engine.Engine())
            {
                var transport = BuildInEngine(srcEngine, srcWav, out expectedFx);
                var captureWarnings = new List<string>();
                var doc = ProjectService.Capture(srcEngine.Project(), transport, captureWarnings);
                yield return (captureWarnings.Count == 0, $"origin: capture succeeded without warnings ({captureWarnings.Count})");
                ProjectService.Save(doc, originBundle, srcEngine.Audio);
            }

            // Delete original source WAV immediately to guarantee self-containment
            File.Delete(srcWav);

            string manifestPath = Path.Combine(originBundle, ProjectService.ManifestName);
            string manifestText = File.ReadAllText(manifestPath);
            string samplesDir = Path.Combine(originBundle, "samples");
            string[] bundledWavs = Directory.Exists(samplesDir)
                ? Directory.GetFiles(samplesDir).Select(Path.GetFileName).OfType<string>().ToArray()
                : [];
            bool noAbsPaths = !manifestText.Contains(dirA, StringComparison.OrdinalIgnoreCase)
                && !manifestText.Contains(srcWav, StringComparison.OrdinalIgnoreCase)
                && !manifestText.Contains(origCwd, StringComparison.OrdinalIgnoreCase);
            yield return (bundledWavs.Length == 1 && HashWav.IsMatch(bundledWavs[0]) && noAbsPaths,
                $"origin: bundle embeds 1 content-hashed WAV ({string.Join(", ", bundledWavs)}) and no absolute paths");

            // Step 2: Copy bundle to another directory, delete origin, and switch CWD to an unrelated directory
            CopyDir(originBundle, relocatedBundle);
            Directory.Delete(originBundle, recursive: true);

            Environment.CurrentDirectory = dirC;
            float[] firstRender;
            using (var dstEngine = new Nota.Engine.Engine())
            {
                var loaded = ProjectService.Load(relocatedBundle);
                var applyWarnings = ProjectService.Apply(loaded, dstEngine.Project(), relocatedBundle);
                yield return (applyWarnings.Count == 0,
                    $"relocated (cwd={Path.GetFileName(dirC)}): load & apply succeeded without warnings ({applyWarnings.Count})");

                foreach (var check in VerifyLoadedEngine(dstEngine, loaded, expectedFx, "relocated"))
                    yield return check;

                var (finite, rms, samples) = RenderExcerpt(dstEngine);
                firstRender = samples;
                yield return (finite && rms > 0.001f && Close(dstEngine.Transport.Bpm, ExpectedBpm),
                    $"relocated: offline render produces finite audible stereo output at {dstEngine.Transport.Bpm:F1} BPM (rms={rms:F4})");
            }

            // Step 3: Load via relative path from another working directory (dirB) and verify render determinism
            Environment.CurrentDirectory = dirB;
            using (var relEngine = new Nota.Engine.Engine())
            {
                const string relativeBundle = "reference-song.nota";
                var loaded = ProjectService.Load(relativeBundle);
                var applyWarnings = ProjectService.Apply(loaded, relEngine.Project(), relativeBundle);
                yield return (applyWarnings.Count == 0,
                    $"relative-path load (cwd={Path.GetFileName(dirB)}): load & apply succeeded without warnings ({applyWarnings.Count})");

                foreach (var check in VerifyLoadedEngine(relEngine, loaded, expectedFx, "relative"))
                    yield return check;

                var (finite, rms, secondRender) = RenderExcerpt(relEngine);
                float maxDiff = 0f;
                for (int i = 0; i < Math.Min(firstRender.Length, secondRender.Length); i++)
                    maxDiff = MathF.Max(maxDiff, MathF.Abs(firstRender[i] - secondRender[i]));
                yield return (finite && rms > 0.001f && maxDiff < 1e-5f && Close(relEngine.Transport.Bpm, ExpectedBpm),
                    $"relative: offline render matches relocated render deterministically at {relEngine.Transport.Bpm:F1} BPM (maxDiff={maxDiff:E2})");
            }

            // Step 4: Verify committed static fixture in repo (if present) from a copied directory + unrelated CWD
            string? repoRoot = FindRepoRoot();
            string? fixturePath = repoRoot is not null
                ? Path.Combine(repoRoot, "tests", "Nota.SmokeTest", "Fixtures", "reference-song")
                : null;
            if (fixturePath is not null && Directory.Exists(fixturePath))
            {
                string fixtureCopy = Path.Combine(rootTmp, "fixture-copy", "reference-song.nota");
                CopyDir(fixturePath, fixtureCopy);
                Environment.CurrentDirectory = dirC;
                using var fixEngine = new Nota.Engine.Engine();
                var loaded = ProjectService.Load(fixtureCopy);
                var applyWarnings = ProjectService.Apply(loaded, fixEngine.Project(), fixtureCopy);
                yield return (applyWarnings.Count == 0,
                    $"committed fixture (copied, unrelated cwd): load & apply succeeded without warnings ({applyWarnings.Count})");

                foreach (var check in VerifyLoadedEngine(fixEngine, loaded, expectedFx, "committed-fixture"))
                    yield return check;

                var (finite, rms, fixRender) = RenderExcerpt(fixEngine);
                float maxDiff = 0f;
                for (int i = 0; i < Math.Min(firstRender.Length, fixRender.Length); i++)
                    maxDiff = MathF.Max(maxDiff, MathF.Abs(firstRender[i] - fixRender[i]));
                yield return (finite && rms > 0.001f && maxDiff < 1e-5f && Close(fixEngine.Transport.Bpm, ExpectedBpm),
                    $"committed fixture: offline render matches generated baseline at {fixEngine.Transport.Bpm:F1} BPM (rms={rms:F4}, maxDiff={maxDiff:E2})");
            }
        }
        finally
        {
            Environment.CurrentDirectory = origCwd;
            try { Directory.Delete(rootTmp, recursive: true); } catch { }
        }
    }
}
