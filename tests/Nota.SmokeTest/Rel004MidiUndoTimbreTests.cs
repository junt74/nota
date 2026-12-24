// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-004 / #1378: drum volume + ADSR survive MIDI-record Undo/Redo. Asserts the
// concrete values and uses ProjectStateComparer (REL-003) so Undo matches the
// pre-recording state (no unintended diffs) and Redo matches the post-recording
// state, with Timbre intact in both. Runnable alone: `--rel-004` (also part of
// `--racks` once RackMacroUndoTests is wired).

using Nota.Application.Samples;
using Nota.Engine;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class Rel004MidiUndoTimbreTests
{
    private const double Sr = 48000.0;
    private const int Chunk = 512, Synth = 1;
    // Synth param indices (Wave, Attack, Decay, Sustain, Release, …).
    private const int Attack = 1, Decay = 2, Sustain = 3, Release = 4;

    private const float Vol = 0.37f, PadDecay = 0.41f;
    private const float Atk = 0.77f, Dec = 0.55f, Sus = 0.33f, Rel = 0.62f;

    public static IEnumerable<(string title, Func<IEnumerable<(bool ok, string label)>> run)> Sections()
    {
        yield return ("REL-004: MIDI undo keeps drum volume and ADSR (#1378)", Run);
    }

    public static IEnumerable<(bool, string)> Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "nota-rel004-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            using var e = new Nota.Engine.Engine();
            var t = e.Tracks.AddInstrument(InstrumentKind.DrumRack);
            var rack = t.Devices.EffectRackAt(-1)!;
            int chain = rack.AddChain(Synth);
            rack.SetChainTriggerNote(chain, 36);

            // Factory kits map macros to pad controls; reproduce that exposure.
            for (int m = 0; m < 4; m++) rack.SetMacro(m, 0.5f);
            rack.AddMacroMapping(0, chain, RackMapping.PadControls, RackMapping.PadVolume, 0f, 2f);
            rack.AddMacroMapping(1, chain, RackMapping.PadControls, RackMapping.PadDecay, 0f, 1f);
            rack.AddMacroMapping(2, chain, -1, Attack, 0f, 1f);
            rack.AddMacroMapping(3, chain, -1, Decay, 0f, 1f);

            float drivenVol = rack.GetChainGain(chain);
            float drivenAtk = rack.GetChainInstrumentParameter(chain, Attack);

            rack.SetChainGain(chain, Vol);
            rack.SetChainDecay(chain, PadDecay);
            rack.SetChainInstrumentParameter(chain, Attack, Atk);
            rack.SetChainInstrumentParameter(chain, Decay, Dec);
            rack.SetChainInstrumentParameter(chain, Sustain, Sus);
            rack.SetChainInstrumentParameter(chain, Release, Rel);

            yield return (!Near(drivenVol, Vol) && !Near(drivenAtk, Atk),
                $"hand edit differs from macro-driven defaults (vol {drivenVol:F2}→{Vol:F2}, atk {drivenAtk:F2}→{Atk:F2})");

            string preDir = SaveState(e, root, "pre");
            RecordTake(e, t);
            bool recorded = ClipCount(t) == 1;
            string postDir = SaveState(e, root, "post");

            yield return (recorded, "MIDI take recorded (1 clip)");
            yield return (TimbreOk(rack, chain),
                $"post-record timbre held ({Show(rack, chain)})");

            e.History.Undo();
            string undoDir = SaveState(e, root, "undo");
            var undoVsPre = ProjectStateComparer.CompareBundles(undoDir, preDir);
            yield return (ClipCount(t) == 0, "Undo removes the take");
            yield return (TimbreOk(rack, chain),
                $"Undo keeps volume+ADSR ({Show(rack, chain)})");
            yield return (undoVsPre.IsIdentical,
                $"Undo state equals pre-recording (ProjectStateComparer diffs={undoVsPre.Diffs.Count}: {Summarize(undoVsPre)})");
            yield return (!undoVsPre.Has(ProjectStateCategory.Timbre),
                "Undo has no unintended Timbre diffs vs pre-recording");

            e.History.Redo();
            string redoDir = SaveState(e, root, "redo");
            var redoVsPost = ProjectStateComparer.CompareBundles(redoDir, postDir);
            yield return (ClipCount(t) == 1, "Redo restores the take");
            yield return (TimbreOk(rack, chain),
                $"Redo keeps volume+ADSR ({Show(rack, chain)})");
            yield return (redoVsPost.IsIdentical,
                $"Redo state equals post-recording (ProjectStateComparer diffs={redoVsPost.Diffs.Count}: {Summarize(redoVsPost)})");
            yield return (!redoVsPost.Has(ProjectStateCategory.Timbre),
                "Redo has no unintended Timbre diffs vs post-recording");

            // Direct numeric assertions so a Timbre-blind comparer bug cannot greenwash a regression.
            yield return (Near(rack.GetChainGain(chain), Vol), $"volume still {Vol:F2}");
            yield return (Near(rack.GetChainDecay(chain), PadDecay), $"pad decay still {PadDecay:F2}");
            yield return (Near(rack.GetChainInstrumentParameter(chain, Attack), Atk), $"Attack still {Atk:F2}");
            yield return (Near(rack.GetChainInstrumentParameter(chain, Decay), Dec), $"Decay still {Dec:F2}");
            yield return (Near(rack.GetChainInstrumentParameter(chain, Sustain), Sus), $"Sustain still {Sus:F2}");
            yield return (Near(rack.GetChainInstrumentParameter(chain, Release), Rel), $"Release still {Rel:F2}");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }

    private static bool TimbreOk(EffectRack rack, int chain) =>
        Near(rack.GetChainGain(chain), Vol)
        && Near(rack.GetChainDecay(chain), PadDecay)
        && Near(rack.GetChainInstrumentParameter(chain, Attack), Atk)
        && Near(rack.GetChainInstrumentParameter(chain, Decay), Dec)
        && Near(rack.GetChainInstrumentParameter(chain, Sustain), Sus)
        && Near(rack.GetChainInstrumentParameter(chain, Release), Rel);

    private static string Show(EffectRack rack, int chain) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"vol={rack.GetChainGain(chain):F2} padDec={rack.GetChainDecay(chain):F2} " +
            $"A={rack.GetChainInstrumentParameter(chain, Attack):F2} " +
            $"D={rack.GetChainInstrumentParameter(chain, Decay):F2} " +
            $"S={rack.GetChainInstrumentParameter(chain, Sustain):F2} " +
            $"R={rack.GetChainInstrumentParameter(chain, Release):F2}");

    private static string Summarize(ProjectStateComparison c)
    {
        if (c.IsIdentical) return "none";
        return string.Join("; ", c.Diffs.Take(5).Select(d => $"{d.Category}:{d.Path}"));
    }

    private static bool Near(float a, float b) => Math.Abs(a - b) < 1e-3f;

    private static int ClipCount(Track t)
    {
        int n = 0;
        while (t.Clips.TryGetSnapshot(n, out _)) n++;
        return n;
    }

    private static void Roll(Nota.Engine.Engine e, int blocks)
    {
        var buf = new float[Chunk * 2];
        for (int i = 0; i < blocks; i++) e.RenderOffline(buf, Chunk, Sr);
    }

    private static void RecordTake(Nota.Engine.Engine e, Track t)
    {
        e.Transport.SetCountIn(0);
        t.SetArmed(true);
        Roll(e, 2);
        e.Recorder.Start();
        Roll(e, 20);
        e.Midi.NoteOn(36, 0.8f);
        Roll(e, 20);
        e.Midi.NoteOff(36);
        Roll(e, 20);
        e.Poll();
        e.Recorder.Stop();
        Roll(e, 4);
        e.Poll();
    }

    private static string SaveState(Nota.Engine.Engine e, string root, string name)
    {
        string dir = Path.Combine(root, name + ".nota");
        Directory.CreateDirectory(dir);
        var warnings = new List<string>();
        var samples = new SampleProvenance(e.Tracks);
        var doc = ProjectService.Capture(e.Project(samples), new TransportState(120, 1, false, false), warnings);
        ProjectService.Save(doc, dir, e.Audio);
        return dir;
    }
}
