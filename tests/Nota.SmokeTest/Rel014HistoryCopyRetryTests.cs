// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-014 / #1098: opening a History version as a copy must leave a clean retry path
// after the first attempt fails. Uses real ProjectHistory.OpenVersionAsCopy (the same
// service path MainWindow.OpenVersionAsCopyAsync calls) — not hand-written fixtures.
// Failures are injected via a moved sample (issue repro) and HistoryCopyFailPoint
// barriers (I/O-style abort mid-copy). Runnable alone: `--rel-014`.

using System.Security.Cryptography;
using System.Text;
using Nota.Application;
using Nota.Infrastructure;

namespace Nota.SmokeTest;

internal static class Rel014HistoryCopyRetryTests
{
    public static IEnumerable<(string title, Func<IEnumerable<(bool ok, string label)>> run)> Sections()
    {
        yield return ("REL-014: history open-as-copy retry after first failure (#1098)", Run);
    }

    private static IEnumerable<(bool ok, string label)> Run()
    {
        var root = Directory.CreateTempSubdirectory("nota-rel014-").FullName;
        string wav = Path.Combine(root, "unique.wav");
        WavWriter.WriteSine(wav, seconds: 0.5, freq: 220, sampleRate: 44100);
        string src = Path.Combine(root, "Source.nota");
        var transport = new TransportState(120.0, 1.0, false, false);
        var history = new ProjectHistory("0.0.0-rel014");

        void Save(Nota.Engine.Engine e, string to)
            => ProjectService.Save(ProjectService.Capture(e.Project(), transport, new List<string>()), to, e.Audio);

        try
        {
            // ---- Two-version fixture: A (audio) then B (no audio) ----
            Directory.CreateDirectory(src);
            string? versionA;
            string? versionB;
            string uniqueSampleRel;
            using (var eng = new Nota.Engine.Engine())
            {
                eng.Tracks.AddInstrument().Name = "Keys";
                Save(eng, src);
                versionB = history.Commit(src, "B before audio")!.Id;

                var audio = eng.Tracks.AddAudio();
                audio.Name = "A-audio";
                audio.Clips.AddAudio(wav, startBeat: 0, sourceOffsetFrames: 0, lengthFrames: 0, gain: 1f);
                Save(eng, src);
                versionA = history.Commit(src, "A with unique WAV")!.Id;
            }

            var samples = Directory.GetFiles(Path.Combine(src, "samples"), "*.wav");
            yield return (samples.Length == 1, $"fixture: one sample in source ({samples.Length})");
            uniqueSampleRel = "samples/" + Path.GetFileName(samples[0]);
            string uniqueSamplePath = Path.Combine(src, uniqueSampleRel);
            string aside = Path.Combine(root, "aside-" + Path.GetFileName(samples[0]));
            string fpBefore = FingerprintHistory(src);

            // ---- Legacy MainWindow path (CopyTo + Checkout, no cleanup): documents pre-fix ----
            // This is the pre-fix OpenVersionAsCopyAsync body. A regression that restores it
            // (writing into dst before checkout validates) fails the OpenVersionAsCopy checks below.
            string legacyDst = Path.Combine(root, "Legacy.nota");
            Directory.CreateDirectory(legacyDst);
            File.Move(uniqueSamplePath, aside);
            history.CopyTo(src, legacyDst);
            bool legacyCheckoutFailed = false;
            try { history.Checkout(legacyDst, versionA!); }
            catch (ProjectHistoryException) { legacyCheckoutFailed = true; }
            bool legacyBlocked = Directory.Exists(legacyDst)
                && Directory.EnumerateFileSystemEntries(legacyDst).Any();
            File.Move(aside, uniqueSamplePath);
            yield return (legacyCheckoutFailed, "pre-fix path: checkout fails when A's WAV is missing");
            yield return (legacyBlocked,
                "pre-fix path: nonempty destination blocks the same-name retry (UI refuses it)");
            yield return (FingerprintHistory(src) == fpBefore,
                "pre-fix path: source .history fingerprint unchanged after failed copy");

            // ---- #1098: missing WAV → OpenVersionAsCopy fails cleanly; retry after restore ----
            string dst = Path.Combine(root, "Copy.nota");
            File.Move(uniqueSamplePath, aside);
            string fpMissing = FingerprintHistory(src);
            bool missingFailed = false;
            string? missingMsg = null;
            try { history.OpenVersionAsCopy(src, dst, versionA!); }
            catch (Exception ex) when (ex is ProjectHistoryException or IOException)
            {
                missingFailed = true;
                missingMsg = ex.Message;
            }
            yield return (missingFailed, $"OpenVersionAsCopy reports the missing-WAV failure ({missingMsg})");
            yield return (!HasEntries(dst),
                "after failure: destination is unused (absent or empty) for the same-name retry");
            yield return (!LeftoverStaging(root),
                "after failure: no .nota-opencopy-* staging leftover");
            yield return (FingerprintHistory(src) == fpMissing,
                "after failure: source .history is byte-identical (fingerprint)");

            File.Move(aside, uniqueSamplePath);
            // Same process, same destination path — no app restart.
            bool retryOk = false;
            string? retryErr = null;
            try
            {
                history.OpenVersionAsCopy(src, dst, versionA!);
                retryOk = true;
            }
            catch (Exception ex) when (ex is ProjectHistoryException or IOException or UnauthorizedAccessException)
            {
                retryErr = ex.Message;
            }
            var copied = retryOk ? history.Read(dst) : ProjectHistoryState.Empty;
            yield return (retryOk && copied.Head == versionA && copied.Versions.Count == 2,
                $"retry without restart: copy opens at A ({copied.Head}) with full history ({copied.Versions.Count})"
                + (retryErr is null ? "" : $" — {retryErr}"));
            yield return (retryOk && File.Exists(Path.Combine(dst, uniqueSampleRel)),
                "retry: A's unique WAV is present in the published copy");
            yield return (FingerprintHistory(src) == fpBefore,
                "retry: source .history still matches the original fingerprint");
            yield return (!LeftoverStaging(root), "retry: no staging leftover after success");

            // ---- Injected mid-copy barriers (same process, cause removed → retry OK) ----
            foreach (var point in new[]
                     {
                         HistoryCopyFailPoint.AfterHistoryFiles,
                         HistoryCopyFailPoint.BeforeCheckout,
                         HistoryCopyFailPoint.BeforePublish,
                     })
            {
                string d = Path.Combine(root, $"Inject-{point}.nota");
                string fp = FingerprintHistory(src);
                history.TestFailPoint = point;
                bool injected = false;
                try { history.OpenVersionAsCopy(src, d, versionA!); }
                catch (IOException) { injected = true; }
                history.TestFailPoint = HistoryCopyFailPoint.None;
                yield return (injected, $"inject {point}: first attempt fails");
                yield return (!HasEntries(d) && !LeftoverStaging(root),
                    $"inject {point}: destination unused and staging cleaned");
                yield return (FingerprintHistory(src) == fp,
                    $"inject {point}: source history fingerprint unchanged");

                history.OpenVersionAsCopy(src, d, versionA!);
                yield return (history.Read(d).Head == versionA && File.Exists(Path.Combine(d, uniqueSampleRel)),
                    $"inject {point}: retry in the same process succeeds and matches source audio");
            }

            // ---- Repeated failures must not leak state ----
            string leakDst = Path.Combine(root, "Leak.nota");
            history.TestFailPoint = HistoryCopyFailPoint.BeforeCheckout;
            for (int i = 0; i < 3; i++)
            {
                try { history.OpenVersionAsCopy(src, leakDst, versionA!); } catch (IOException) { /* expected */ }
            }
            history.TestFailPoint = HistoryCopyFailPoint.None;
            yield return (!HasEntries(leakDst) && !LeftoverStaging(root),
                "three injected failures: still no destination poison or staging leak");
            history.OpenVersionAsCopy(src, leakDst, versionA!);
            yield return (history.Read(leakDst).Head == versionA,
                "after repeated failures: retry still publishes a clean copy");

            // ---- Nonempty destination with unrelated user file stays protected ----
            string guarded = Path.Combine(root, "Guarded.nota");
            Directory.CreateDirectory(guarded);
            string userFile = Path.Combine(guarded, "notes.txt");
            File.WriteAllText(userFile, "keep me");
            bool refused = false;
            try { history.OpenVersionAsCopy(src, guarded, versionA!); }
            catch (ProjectHistoryException) { refused = true; }
            yield return (refused && File.Exists(userFile) && File.ReadAllText(userFile) == "keep me",
                "nonempty destination with an unrelated file is refused and left intact");

            // ---- TOCTOU: file planted after empty check / before cleanup must survive ----
            // Gate is process-local; another process may create a file in an empty destination
            // between the emptiness check and a buggy recursive delete. Failure cleanup must
            // delete ONLY staging. (On 808fc418 the catch deleted an empty destination after
            // the hook planted a file — this check FAILED there.)
            string raceDst = Path.Combine(root, "Race.nota");
            Directory.CreateDirectory(raceDst);
            string racer = Path.Combine(raceDst, "racer.txt");
            history.TestFailPoint = HistoryCopyFailPoint.BeforeCheckout;
            history.TestAfterEmptyDestinationCheck = d => File.WriteAllText(Path.Combine(d, "racer.txt"), "keep");
            bool raceFailed = false;
            try { history.OpenVersionAsCopy(src, raceDst, versionA!); }
            catch (IOException) { raceFailed = true; }
            history.TestFailPoint = HistoryCopyFailPoint.None;
            history.TestAfterEmptyDestinationCheck = null;
            yield return (raceFailed, "TOCTOU plant: first attempt still fails");
            yield return (File.Exists(racer) && File.ReadAllText(racer) == "keep",
                "TOCTOU plant: concurrent destination file survives failed-attempt cleanup");
            yield return (!LeftoverStaging(root), "TOCTOU plant: staging cleaned");
            yield return (FingerprintHistory(src) == fpBefore,
                "TOCTOU plant: source history fingerprint unchanged");

            // ---- Publish race: destination gains a file before Move — leave it, clean staging ----
            string pubRace = Path.Combine(root, "PublishRace.nota");
            Directory.CreateDirectory(pubRace);
            string pubRacer = Path.Combine(pubRace, "appeared.txt");
            history.TestAfterEmptyDestinationCheck = d => File.WriteAllText(Path.Combine(d, "appeared.txt"), "keep");
            bool pubRefused = false;
            try { history.OpenVersionAsCopy(src, pubRace, versionA!); }
            catch (ProjectHistoryException) { pubRefused = true; }
            history.TestAfterEmptyDestinationCheck = null;
            yield return (pubRefused && File.Exists(pubRacer) && File.ReadAllText(pubRacer) == "keep",
                "publish race: destination file that appeared before Move is kept");
            yield return (!LeftoverStaging(root), "publish race: staging cleaned after refused publish");

            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode ownerOnly =
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                foreach (var mode in new[] { ownerOnly, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute })
                {
                    string restricted = Path.Combine(root, $"Restricted-{(int)mode}.nota");
                    Directory.CreateDirectory(restricted);
                    File.SetUnixFileMode(restricted, mode);
                    bool stagingWasPrivate = false;
                    history.TestAfterEmptyDestinationCheck = _ =>
                    {
                        string staging = Directory.GetDirectories(root, ProjectHistory.OpenCopyStagingPrefix + "*").Single();
                        stagingWasPrivate = !OperatingSystem.IsWindows()
                            && File.GetUnixFileMode(staging) == ownerOnly;
                    };
                    try { history.OpenVersionAsCopy(src, restricted, versionA!); }
                    finally { history.TestAfterEmptyDestinationCheck = null; }

                    yield return (stagingWasPrivate, $"Unix mode {mode}: staged content is protected before publication");
                    yield return (File.GetUnixFileMode(restricted) == mode
                        && File.Exists(Path.Combine(restricted, uniqueSampleRel)),
                        $"Unix mode {mode}: published copy preserves the existing destination mode and sample");
                    yield return (!LeftoverStaging(root), $"Unix mode {mode}: successful publish removes the staging directory");
                }
            }

            // ---- Opening B (no unique WAV dependency) still works ----
            string justB = Path.Combine(root, "JustB.nota");
            history.OpenVersionAsCopy(src, justB, versionB!);
            yield return (history.Read(justB).Head == versionB,
                "opening B as a copy still succeeds (non-regression)");
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { /* best-effort */ }
        }
    }

    /// <summary>True when the destination already has entries (the UI/service refusal condition).</summary>
    private static bool HasEntries(string path)
        => Directory.Exists(path) && Directory.EnumerateFileSystemEntries(path).Any();

    private static bool LeftoverStaging(string parent)
        => Directory.Exists(parent)
           && Directory.EnumerateDirectories(parent, ProjectHistory.OpenCopyStagingPrefix + "*").Any();

    private static string FingerprintHistory(string bundleDir)
    {
        string hist = Path.Combine(bundleDir, ProjectHistory.HistoryDir);
        if (!Directory.Exists(hist)) return "";
        using var sha = SHA256.Create();
        foreach (var file in Directory.EnumerateFiles(hist, "*", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            byte[] name = Encoding.UTF8.GetBytes(Path.GetRelativePath(hist, file).Replace('\\', '/'));
            sha.TransformBlock(name, 0, name.Length, null, 0);
            byte[] bytes = File.ReadAllBytes(file);
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock([], 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }
}
