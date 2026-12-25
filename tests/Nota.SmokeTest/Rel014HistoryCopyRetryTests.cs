// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-014 / #1098: opening a History version as a copy must leave a clean retry path
// after the first attempt fails. Uses real ProjectHistory.OpenVersionAsCopy (the same
// service path MainWindow.OpenVersionAsCopyAsync calls) — not hand-written fixtures.
// Failures are injected via a moved sample (issue repro) and HistoryCopyFailPoint
// barriers (I/O-style abort mid-copy). Runnable alone: `--rel-014`.

using System.Diagnostics;
using System.Security.AccessControl;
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
            yield return (!LeftoverStaging(raceDst), "TOCTOU plant: staging cleaned");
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
                "publish race: destination file that appeared before publication is kept");
            yield return (!LeftoverStaging(pubRace), "publish race: staging cleaned after refused publish");

            string manifestRace = Path.Combine(root, "ManifestRace.nota");
            Directory.CreateDirectory(manifestRace);
            string concurrentManifest = Path.Combine(manifestRace, ProjectService.ManifestName);
            history.TestBeforeCopyManifestPublish = _ => File.WriteAllText(concurrentManifest, "concurrent content");
            bool conflictFailed = false;
            try { history.OpenVersionAsCopy(src, manifestRace, versionA!); }
            catch (IOException) { conflictFailed = true; }
            finally { history.TestBeforeCopyManifestPublish = null; }
            yield return (conflictFailed && File.Exists(concurrentManifest)
                && File.ReadAllText(concurrentManifest) == "concurrent content"
                && Directory.GetFileSystemEntries(manifestRace).Length == 1,
                "publish rollback: a concurrent manifest is kept and the staged payload is removed");

            // ---- Rollback ownership: an already-published file replaced at the same path must survive ----
            string replacedInPlace = Path.Combine(root, "ReplacedInPlace.nota");
            Directory.CreateDirectory(replacedInPlace);
            string replacedInPlaceSample = Path.Combine(replacedInPlace, uniqueSampleRel);
            bool sampleWasPublishedBeforeInPlaceReplace = false;
            history.TestBeforeCopyManifestPublish = _ =>
            {
                sampleWasPublishedBeforeInPlaceReplace = File.Exists(replacedInPlaceSample);
                File.WriteAllText(replacedInPlaceSample, "replaced in place");
                throw new IOException("simulated failure after concurrent in-place replacement");
            };
            bool inPlaceReplaceFailed = false;
            try { history.OpenVersionAsCopy(src, replacedInPlace, versionA!); }
            catch (IOException) { inPlaceReplaceFailed = true; }
            finally { history.TestBeforeCopyManifestPublish = null; }
            yield return (sampleWasPublishedBeforeInPlaceReplace && inPlaceReplaceFailed
                && File.Exists(replacedInPlaceSample)
                && File.ReadAllText(replacedInPlaceSample) == "replaced in place"
                && !Directory.Exists(Path.Combine(replacedInPlace, ProjectHistory.HistoryDir))
                && !LeftoverStaging(replacedInPlace),
                "publish rollback: published file overwritten in place survives while owned payload rolls back");

            string replacedAtomic = Path.Combine(root, "ReplacedAtomic.nota");
            Directory.CreateDirectory(replacedAtomic);
            string replacedAtomicSample = Path.Combine(replacedAtomic, uniqueSampleRel);
            string replacedAtomicVersions = Path.Combine(replacedAtomic, ProjectHistory.HistoryDir, "versions.json");
            byte[]? expectedVersionsBytes = null;
            bool filesWerePublishedBeforeAtomicReplace = false;
            history.TestBeforeCopyManifestPublish = _ =>
            {
                filesWerePublishedBeforeAtomicReplace =
                    File.Exists(replacedAtomicSample) && File.Exists(replacedAtomicVersions);
                string tmpSample = Path.Combine(root, "atomic-sample-replacement.tmp");
                File.WriteAllText(tmpSample, "replaced by atomic rename");
                File.Move(tmpSample, replacedAtomicSample, overwrite: true);

                // Replace versions.json via atomic rename using identical bytes (new inode/FileId).
                expectedVersionsBytes = File.ReadAllBytes(replacedAtomicVersions);
                string tmpVersions = Path.Combine(root, "atomic-versions-replacement.tmp");
                File.WriteAllBytes(tmpVersions, expectedVersionsBytes);
                File.Move(tmpVersions, replacedAtomicVersions, overwrite: true);

                File.WriteAllText(Path.Combine(replacedAtomic, ProjectService.ManifestName), "concurrent manifest");
            };
            bool atomicReplaceFailed = false;
            try { history.OpenVersionAsCopy(src, replacedAtomic, versionA!); }
            catch (IOException) { atomicReplaceFailed = true; }
            finally { history.TestBeforeCopyManifestPublish = null; }
            yield return (filesWerePublishedBeforeAtomicReplace && atomicReplaceFailed
                && File.Exists(replacedAtomicSample)
                && File.ReadAllText(replacedAtomicSample) == "replaced by atomic rename"
                && File.Exists(replacedAtomicVersions)
                && expectedVersionsBytes is not null
                && File.ReadAllBytes(replacedAtomicVersions).SequenceEqual(expectedVersionsBytes)
                && !Directory.Exists(Path.Combine(replacedAtomic, ProjectHistory.HistoryDir, "objects"))
                && !LeftoverStaging(replacedAtomic),
                "publish rollback: atomically replaced published files (changed or identical bytes) survive");

            // Two writers can take the path during rollback: one before we park the
            // payload and another before we try to restore the first writer's file.
            string doubleRace = Path.Combine(root, "RollbackDoubleRace.nota");
            Directory.CreateDirectory(doubleRace);
            string doubleRaceSample = Path.GetFullPath(Path.Combine(doubleRace, uniqueSampleRel));
            var pathComparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publication failure");
            history.TestBeforeCopyRollbackFile = path =>
            {
                if (!string.Equals(path, doubleRaceSample, pathComparison)) return;
                string replacement = Path.Combine(root, "rollback-replacement.tmp");
                File.WriteAllText(replacement, "first writer");
                File.Move(replacement, path, overwrite: true);
            };
            history.TestAfterCopyRollbackFileParked = path =>
            {
                if (string.Equals(path, doubleRaceSample, pathComparison))
                    File.WriteAllText(path, "second writer");
            };
            bool doubleRaceFailed = false;
            try { history.OpenVersionAsCopy(src, doubleRace, versionA!); }
            catch (IOException) { doubleRaceFailed = true; }
            finally
            {
                history.TestBeforeCopyManifestPublish = null;
                history.TestBeforeCopyRollbackFile = null;
                history.TestAfterCopyRollbackFileParked = null;
            }

            string? parkedForeign = Directory.EnumerateDirectories(doubleRace, ProjectHistory.OpenCopyStagingPrefix + "*")
                .SelectMany(directory => Directory.EnumerateFiles(directory, "rb-*")).SingleOrDefault();
            yield return (doubleRaceFailed && parkedForeign is not null
                && File.ReadAllText(parkedForeign) == "first writer"
                && File.ReadAllText(doubleRaceSample) == "second writer",
                "rollback double race: both writers' files are kept when the original path is occupied");

            var doubleRaceRecovery = new ProjectHistory("0.0.0-rel014");
            bool occupiedRestoreFailed = false;
            try { doubleRaceRecovery.OpenVersionAsCopy(src, doubleRace, versionA!); }
            catch (IOException) { occupiedRestoreFailed = true; }
            yield return (occupiedRestoreFailed && parkedForeign is not null && File.Exists(parkedForeign)
                && File.ReadAllText(parkedForeign) == "first writer"
                && File.ReadAllText(doubleRaceSample) == "second writer",
                "rollback double race: a failed recovery keeps both files");

            File.Delete(doubleRaceSample);
            bool restoredFileBlocksCopy = false;
            try { doubleRaceRecovery.OpenVersionAsCopy(src, doubleRace, versionA!); }
            catch (ProjectHistoryException ex) when (ex.DestinationInUse) { restoredFileBlocksCopy = true; }
            yield return (restoredFileBlocksCopy && File.ReadAllText(doubleRaceSample) == "first writer"
                && !LeftoverStaging(doubleRace),
                "rollback double race: recovery safely restores the parked file when the path is free");

            File.Delete(doubleRaceSample);
            // Recovery left the restored file's directory in place along with the file.
            Directory.Delete(Path.GetDirectoryName(doubleRaceSample)!, recursive: false);
            doubleRaceRecovery.OpenVersionAsCopy(src, doubleRace, versionA!);
            yield return (doubleRaceRecovery.Read(doubleRace).Head == versionA && !LeftoverStaging(doubleRace),
                "rollback double race: same-path copy succeeds after both conflicts are resolved");

            // ---- Failed rollback recovery: retry at same path succeeds once cause is removed ----
            string rollbackRetry = Path.Combine(root, "RollbackRetry.nota");
            Directory.CreateDirectory(rollbackRetry);
            string blockedSample = Path.Combine(rollbackRetry, uniqueSampleRel);
            history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publish failure");
            history.TestBeforeCopyRollbackFile = path =>
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(blockedSample),
                        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    throw new IOException("simulated delete-share lock during rollback");
            };
            bool blockedPublishFailed = false;
            try { history.OpenVersionAsCopy(src, rollbackRetry, versionA!); }
            catch (IOException) { blockedPublishFailed = true; }
            finally { history.TestBeforeCopyManifestPublish = null; }
            yield return (blockedPublishFailed && File.Exists(blockedSample),
                "failed rollback: locked published file remains until the lock is cleared");

            // Retrying while the rollback block is still present must fail without losing recovery state.
            bool retryWhileStillLockedFailed = false;
            try { history.OpenVersionAsCopy(src, rollbackRetry, versionA!); }
            catch (IOException) { retryWhileStillLockedFailed = true; }
            finally { history.TestBeforeCopyRollbackFile = null; }
            yield return (retryWhileStillLockedFailed && File.Exists(blockedSample),
                "failed rollback: retry while lock persists reports I/O failure and keeps recovery state");

            // Use a fresh ProjectHistory instance to verify recovery works from persisted state.
            var freshHistory = new ProjectHistory("0.0.0-rel014");
            freshHistory.OpenVersionAsCopy(src, rollbackRetry, versionA!);
            yield return (freshHistory.Read(rollbackRetry).Head == versionA
                && File.Exists(blockedSample)
                && new FileInfo(blockedSample).Length == new FileInfo(uniqueSamplePath).Length
                && !LeftoverStaging(rollbackRetry),
                "failed rollback: removing the cause allows same-path recovery and copy retry");

            // ---- Failed rollback recovery must never delete another process's files ----
            string rollbackForeignAdded = Path.Combine(root, "RollbackForeignAdded.nota");
            Directory.CreateDirectory(rollbackForeignAdded);
            string blockedSampleWithForeign = Path.Combine(rollbackForeignAdded, uniqueSampleRel);
            history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publish failure");
            history.TestBeforeCopyRollbackFile = path =>
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(blockedSampleWithForeign),
                        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    throw new IOException("simulated rollback lock");
            };
            try { history.OpenVersionAsCopy(src, rollbackForeignAdded, versionA!); }
            catch (IOException) { /* expected */ }
            finally
            {
                history.TestBeforeCopyManifestPublish = null;
                history.TestBeforeCopyRollbackFile = null;
            }
            string foreignTopFile = Path.Combine(rollbackForeignAdded, "foreign.txt");
            string foreignNestedFile = Path.Combine(rollbackForeignAdded, "samples", "foreign-other.wav");
            File.WriteAllText(foreignTopFile, "keep top foreign");
            File.WriteAllText(foreignNestedFile, "keep nested foreign");
            bool foreignAddedRefused = false;
            try { history.OpenVersionAsCopy(src, rollbackForeignAdded, versionA!); }
            catch (ProjectHistoryException ex) { foreignAddedRefused = ex.DestinationInUse; }
            yield return (foreignAddedRefused
                && !File.Exists(blockedSampleWithForeign)
                && !LeftoverStaging(rollbackForeignAdded)
                && File.Exists(foreignTopFile) && File.ReadAllText(foreignTopFile) == "keep top foreign"
                && File.Exists(foreignNestedFile) && File.ReadAllText(foreignNestedFile) == "keep nested foreign",
                "failed rollback recovery: cleans owned leftovers while preserving concurrent files");

            string rollbackForeignTakeover = Path.Combine(root, "RollbackForeignTakeover.nota");
            Directory.CreateDirectory(rollbackForeignTakeover);
            string blockedSampleTakenOver = Path.Combine(rollbackForeignTakeover, uniqueSampleRel);
            history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publish failure");
            history.TestBeforeCopyRollbackFile = path =>
            {
                if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(blockedSampleTakenOver),
                        OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
                    throw new IOException("simulated rollback lock");
            };
            try { history.OpenVersionAsCopy(src, rollbackForeignTakeover, versionA!); }
            catch (IOException) { /* expected */ }
            finally
            {
                history.TestBeforeCopyManifestPublish = null;
                history.TestBeforeCopyRollbackFile = null;
            }
            File.WriteAllText(blockedSampleTakenOver, "foreign takeover after failed rollback");
            bool takeoverRefused = false;
            try { history.OpenVersionAsCopy(src, rollbackForeignTakeover, versionA!); }
            catch (ProjectHistoryException ex) { takeoverRefused = ex.DestinationInUse; }
            yield return (takeoverRefused
                && !LeftoverStaging(rollbackForeignTakeover)
                && File.Exists(blockedSampleTakenOver)
                && File.ReadAllText(blockedSampleTakenOver) == "foreign takeover after failed rollback",
                "failed rollback recovery: keeps un-rolled-back file if another process replaced it before retry");

            // ---- Real OS-level rollback block (Windows delete-share lock / Unix non-writable subdir) ----
            if (OperatingSystem.IsWindows() || Environment.UserName != "root")
            {
                string osBlocked = Path.Combine(root, "RollbackOsLock.nota");
                Directory.CreateDirectory(osBlocked);
                string osBlockedSample = Path.Combine(osBlocked, uniqueSampleRel);
                string osBlockedSamplesDir = Path.Combine(osBlocked, "samples");
                FileStream? winNoDeleteShareHandle = null;
                UnixFileMode savedSamplesDirMode = default;
                history.TestBeforeCopyManifestPublish = _ =>
                {
                    if (OperatingSystem.IsWindows())
                    {
                        winNoDeleteShareHandle = new FileStream(
                            osBlockedSample, FileMode.Open, FileAccess.Read, FileShare.Read);
                    }
                    else
                    {
                        savedSamplesDirMode = File.GetUnixFileMode(osBlockedSamplesDir);
                        File.SetUnixFileMode(osBlockedSamplesDir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    }
                    throw new IOException("abort while OS lock prevents rolling back published sample");
                };
                bool osBlockedAttemptFailed = false;
                try { history.OpenVersionAsCopy(src, osBlocked, versionA!); }
                catch (IOException) { osBlockedAttemptFailed = true; }
                finally { history.TestBeforeCopyManifestPublish = null; }

                bool sampleRemainedWhileOsLocked = File.Exists(osBlockedSample);
                if (OperatingSystem.IsWindows())
                    winNoDeleteShareHandle?.Dispose();
                else if (Directory.Exists(osBlockedSamplesDir))
                    File.SetUnixFileMode(osBlockedSamplesDir, savedSamplesDirMode);

                history.OpenVersionAsCopy(src, osBlocked, versionA!);
                yield return (osBlockedAttemptFailed && sampleRemainedWhileOsLocked
                    && history.Read(osBlocked).Head == versionA
                    && File.Exists(osBlockedSample)
                    && !LeftoverStaging(osBlocked),
                    "failed rollback (OS lock): releasing the lock lets same-path retry recover and succeed");
            }

            // Abort after a file was published and verify that the original directory
            // remains usable at the same path, with its access controls intact.
            string existing = Path.Combine(root, "Existing.nota");
            var existingInfo = Directory.CreateDirectory(existing);
            const UnixFileMode ownerOnly =
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            byte[]? originalAcl = null;
            if (OperatingSystem.IsWindows())
            {
                var acl = existingInfo.GetAccessControl(AccessControlSections.Access);
                acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
                existingInfo.SetAccessControl(acl);
                originalAcl = ReadAcl(existingInfo);
            }
            else
            {
                File.SetUnixFileMode(existing, ownerOnly);
            }

            // macOS and Windows expose a mutable directory birth time. A replacement
            // directory would have a different birth time even if its mode matched.
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
                Directory.SetCreationTimeUtc(existing, new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            DateTime originalCreation = Directory.GetCreationTimeUtc(existing);

            history.TestFailPoint = HistoryCopyFailPoint.DuringPublish;
            bool publishFailed = false;
            try { history.OpenVersionAsCopy(src, existing, versionA!); }
            catch (IOException) { publishFailed = true; }
            finally { history.TestFailPoint = HistoryCopyFailPoint.None; }
            yield return (publishFailed && Directory.Exists(existing) && !HasEntries(existing),
                "existing destination: mid-publication failure rolls back the copy and leaves the directory empty");
            yield return (HasOriginalAccess(),
                "existing destination: access controls survive failed publication");

            history.OpenVersionAsCopy(src, existing, versionA!);
            yield return (history.Read(existing).Head == versionA && File.Exists(Path.Combine(existing, uniqueSampleRel)),
                "existing destination: same-name retry after partial publication keeps full copy and sample");
            yield return (HasOriginalAccess(),
                "existing destination: access controls survive successful publication");
            if (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
                yield return (Directory.GetCreationTimeUtc(existing) == originalCreation,
                    "existing destination: the original directory remains in place after retry");

            bool HasOriginalAccess() => OperatingSystem.IsWindows()
                ? originalAcl!.SequenceEqual(ReadAcl(existingInfo))
                : File.GetUnixFileMode(existing) == ownerOnly;

            if (!OperatingSystem.IsWindows())
            {
                string shared = Path.Combine(root, "Shared.nota");
                const UnixFileMode sharedMode = ownerOnly | UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
                Directory.CreateDirectory(shared);
                File.SetUnixFileMode(shared, sharedMode);
                bool stagingWasPrivate = false;
                history.TestAfterEmptyDestinationCheck = destination =>
                {
                    string staging = Directory.GetDirectories(destination, ProjectHistory.OpenCopyStagingPrefix + "*").Single();
                    stagingWasPrivate = !OperatingSystem.IsWindows() && File.GetUnixFileMode(staging) == ownerOnly;
                };
                try { history.OpenVersionAsCopy(src, shared, versionA!); }
                finally { history.TestAfterEmptyDestinationCheck = null; }

                yield return (stagingWasPrivate && File.GetUnixFileMode(shared) == sharedMode,
                    "shared destination: private staging and original group access bits are retained");
            }

            if (!OperatingSystem.IsWindows() && Environment.UserName != "root")
            {
                string readOnlyParent = Path.Combine(root, "ReadOnlyParent");
                string writableDestination = Path.Combine(readOnlyParent, "Writable.nota");
                Directory.CreateDirectory(writableDestination);
                var parentMode = File.GetUnixFileMode(readOnlyParent);
                File.SetUnixFileMode(readOnlyParent, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                bool copiedUnderReadOnlyParent = false;
                try
                {
                    history.OpenVersionAsCopy(src, writableDestination, versionA!);
                    copiedUnderReadOnlyParent = File.Exists(Path.Combine(writableDestination, uniqueSampleRel));
                }
                catch (UnauthorizedAccessException) { /* old sibling staging cannot write to the parent */ }
                finally { File.SetUnixFileMode(readOnlyParent, parentMode); }

                yield return (copiedUnderReadOnlyParent,
                    "existing destination: copy works when only the destination is writable");
                yield return (!LeftoverStaging(writableDestination),
                    "existing destination: no staging leftover inside the published bundle");
            }

            // ---- Journal write failure: pre-publish failure aborts cleanly; post-rollback failure still recovers ----
            string journalPreFail = Path.Combine(root, "JournalPreFail.nota");
            Directory.CreateDirectory(journalPreFail);
            history.TestBeforeWriteCopyRollbackJournal = _ => throw new IOException("simulated ENOSPC writing pre-publish journal");
            bool preJournalFailed = false;
            try { history.OpenVersionAsCopy(src, journalPreFail, versionA!); }
            catch (IOException) { preJournalFailed = true; }
            finally { history.TestBeforeWriteCopyRollbackJournal = null; }
            yield return (preJournalFailed && !HasEntries(journalPreFail) && !LeftoverStaging(journalPreFail),
                "journal write failure before publish: aborts without touching destination or leaving staging");

            history.OpenVersionAsCopy(src, journalPreFail, versionA!);
            yield return (history.Read(journalPreFail).Head == versionA
                && File.Exists(Path.Combine(journalPreFail, uniqueSampleRel))
                && !LeftoverStaging(journalPreFail),
                "journal write failure before publish: retry at same destination succeeds once cause is resolved");

            string journalPostFail = Path.Combine(root, "JournalPostFail.nota");
            Directory.CreateDirectory(journalPostFail);
            string journalPostFailSample = Path.GetFullPath(Path.Combine(journalPostFail, uniqueSampleRel));
            int journalWriteCount = 0;
            history.TestBeforeWriteCopyRollbackJournal = _ =>
            {
                // Call 1 = pre-publish initial journal, Call 2 = real directory identities before file moves,
                // Call 3 = post-rollback journal update (injected failure).
                if (++journalWriteCount >= 3)
                    throw new IOException("simulated ENOSPC updating rollback journal");
            };
            history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publish failure");
            history.TestBeforeCopyRollbackFile = path =>
            {
                if (string.Equals(Path.GetFullPath(path), journalPostFailSample, pathComparison))
                    throw new IOException("simulated rollback lock");
            };
            bool postJournalFailed = false;
            try { history.OpenVersionAsCopy(src, journalPostFail, versionA!); }
            catch (IOException) { postJournalFailed = true; }
            finally
            {
                history.TestBeforeWriteCopyRollbackJournal = null;
                history.TestBeforeCopyManifestPublish = null;
                history.TestBeforeCopyRollbackFile = null;
            }
            yield return (postJournalFailed && journalWriteCount == 3 && File.Exists(journalPostFailSample),
                "journal write failure after rollback: keeps pre-publish journal and blocked payload");

            var postJournalRecovery = new ProjectHistory("0.0.0-rel014");
            postJournalRecovery.OpenVersionAsCopy(src, journalPostFail, versionA!);
            yield return (postJournalRecovery.Read(journalPostFail).Head == versionA
                && File.Exists(journalPostFailSample)
                && !LeftoverStaging(journalPostFail),
                "journal write failure after rollback: retry recovers using pre-publish journal and succeeds");

            // ---- P1-1: Real multi-process contention must not roll back an in-flight publish ----
            string multiProcDst = Path.Combine(root, "MultiProcessLock.nota");
            Directory.CreateDirectory(multiProcDst);
            string multiProcSample = Path.Combine(multiProcDst, uniqueSampleRel);
            int childExitCode = 0;
            bool payloadIntactAfterChild = false;
            history.TestBeforeCopyManifestPublish = destination =>
            {
                string smokeDll = typeof(Rel014HistoryCopyRetryTests).Assembly.Location;
                var psi = new ProcessStartInfo("dotnet")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                psi.ArgumentList.Add(smokeDll);
                psi.ArgumentList.Add("--rel-014-worker");
                psi.ArgumentList.Add(src);
                psi.ArgumentList.Add(destination);
                psi.ArgumentList.Add(versionA!);
                using var child = Process.Start(psi) ?? throw new IOException("Failed to start worker process.");
                if (!child.WaitForExit(15_000))
                {
                    try { child.Kill(entireProcessTree: true); } catch { /* best-effort */ }
                    throw new IOException("Multi-process worker timed out.");
                }
                childExitCode = child.ExitCode;
                payloadIntactAfterChild = File.Exists(multiProcSample)
                    && File.Exists(Path.Combine(destination, ProjectHistory.HistoryDir, "versions.json"));
            };
            try { history.OpenVersionAsCopy(src, multiProcDst, versionA!); }
            finally { history.TestBeforeCopyManifestPublish = null; }
            yield return (childExitCode != 0 && payloadIntactAfterChild
                && history.Read(multiProcDst).Head == versionA
                && File.Exists(multiProcSample)
                && !LeftoverStaging(multiProcDst),
                "multi-process lock: a second OS process cannot roll back an in-flight publish");

            // ---- P1-2: Unknown entries inside a journal directory are preserved, never deleted ----
            string unknownJournalEntryDst = Path.Combine(root, "UnknownJournalEntry.nota");
            Directory.CreateDirectory(unknownJournalEntryDst);
            string unknownJournalSample = Path.GetFullPath(Path.Combine(unknownJournalEntryDst, uniqueSampleRel));
            history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publish failure");
            history.TestBeforeCopyRollbackFile = path =>
            {
                if (string.Equals(Path.GetFullPath(path), unknownJournalSample, pathComparison))
                    throw new IOException("simulated rollback lock");
            };
            try { history.OpenVersionAsCopy(src, unknownJournalEntryDst, versionA!); }
            catch (IOException) { /* expected */ }
            finally
            {
                history.TestBeforeCopyManifestPublish = null;
                history.TestBeforeCopyRollbackFile = null;
            }
            string journalDirWithExtra = Directory.GetDirectories(unknownJournalEntryDst, ProjectHistory.OpenCopyStagingPrefix + "*").Single();
            string unexpectedUserFile = Path.Combine(journalDirWithExtra, "unrelated-user-data.txt");
            File.WriteAllText(unexpectedUserFile, "keep unrelated data");

            bool unknownEntryRefused = false;
            try { new ProjectHistory("0.0.0-rel014").OpenVersionAsCopy(src, unknownJournalEntryDst, versionA!); }
            catch (IOException) { unknownEntryRefused = true; }
            yield return (unknownEntryRefused
                && !File.Exists(unknownJournalSample)
                && File.Exists(unexpectedUserFile)
                && File.ReadAllText(unexpectedUserFile) == "keep unrelated data",
                "journal cleanup: unknown files inside a journal directory are preserved and reported as I/O failure");

            // ---- P2-1: Fail-closed directory ownership (never delete a directory without verified identity) ----
            string missingDirIdDst = Path.Combine(root, "FailClosedDirOwnership.nota");
            Directory.CreateDirectory(missingDirIdDst);
            string foreignEmptyDir = Path.Combine(missingDirIdDst, "foreign-empty-dir");
            Directory.CreateDirectory(foreignEmptyDir);
            string syntheticJournalDir = Path.Combine(missingDirIdDst, ProjectHistory.OpenCopyStagingPrefix + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(syntheticJournalDir);
            File.WriteAllText(Path.Combine(syntheticJournalDir, "rollback.json"),
                """{"format":2,"files":[],"directories":[{"relativePath":"foreign-empty-dir"}]}""");

            bool failClosedDirKept = false;
            try { new ProjectHistory("0.0.0-rel014").OpenVersionAsCopy(src, missingDirIdDst, versionA!); }
            catch (ProjectHistoryException ex) when (ex.DestinationInUse) { failClosedDirKept = true; }
            yield return (failClosedDirKept && Directory.Exists(foreignEmptyDir) && !LeftoverStaging(missingDirIdDst),
                "directory rollback: fail-closed preserves an empty directory whose recorded identity is missing");

            // ---- P2-2: Crash after manifest publish leaves committed copy intact and cleans journal ----
            string postManifestCrashDst = Path.Combine(root, "PostManifestCrash.nota");
            Directory.CreateDirectory(postManifestCrashDst);
            history.TestAfterCopyManifestPublish = _ => throw new IOException("simulated crash after manifest publish");
            bool postManifestAborted = false;
            try { history.OpenVersionAsCopy(src, postManifestCrashDst, versionA!); }
            catch (IOException) { postManifestAborted = true; }
            finally { history.TestAfterCopyManifestPublish = null; }
            yield return (postManifestAborted && LeftoverStaging(postManifestCrashDst)
                && File.Exists(Path.Combine(postManifestCrashDst, ProjectService.ManifestName)),
                "post-manifest crash: committed manifest and leftover journal coexist before recovery");

            bool committedCopyProtected = false;
            var postCrashHistory = new ProjectHistory("0.0.0-rel014");
            try { postCrashHistory.OpenVersionAsCopy(src, postManifestCrashDst, versionA!); }
            catch (ProjectHistoryException ex) when (ex.DestinationInUse) { committedCopyProtected = true; }
            yield return (committedCopyProtected
                && postCrashHistory.Read(postManifestCrashDst).Head == versionA
                && File.Exists(Path.Combine(postManifestCrashDst, uniqueSampleRel))
                && !LeftoverStaging(postManifestCrashDst),
                "post-manifest crash: recovery treats the published copy as committed and only cleans the journal");

            // ---- Symlink destination: aligned publish & recovery; unusable links rejected before writing ----
            string symlinkTarget = Path.Combine(root, "SymlinkTarget.nota");
            string symlinkDest = Path.Combine(root, "SymlinkDest.nota");
            Directory.CreateDirectory(symlinkTarget);
            bool symlinksSupported = false;
            try
            {
                Directory.CreateSymbolicLink(symlinkDest, symlinkTarget);
                symlinksSupported = true;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows() && (ex is UnauthorizedAccessException or IOException))
            {
                // Windows without Developer Mode or SeCreateSymbolicLinkPrivilege.
            }

            if (symlinksSupported)
            {
                string symlinkBlockedSample = Path.GetFullPath(Path.Combine(symlinkDest, uniqueSampleRel));
                history.TestBeforeCopyManifestPublish = _ => throw new IOException("simulated publish failure via symlink");
                history.TestBeforeCopyRollbackFile = path =>
                {
                    if (string.Equals(Path.GetFullPath(path), symlinkBlockedSample, pathComparison))
                        throw new IOException("simulated rollback lock via symlink");
                };
                bool symlinkBlockedFailed = false;
                try { history.OpenVersionAsCopy(src, symlinkDest, versionA!); }
                catch (IOException) { symlinkBlockedFailed = true; }
                finally
                {
                    history.TestBeforeCopyManifestPublish = null;
                    history.TestBeforeCopyRollbackFile = null;
                }
                yield return (symlinkBlockedFailed && File.Exists(symlinkBlockedSample),
                    "symlink destination: failed rollback preserves recovery state through directory symlink");

                var symlinkRecovery = new ProjectHistory("0.0.0-rel014");
                symlinkRecovery.OpenVersionAsCopy(src, symlinkDest, versionA!);
                yield return (symlinkRecovery.Read(symlinkDest).Head == versionA
                    && File.Exists(symlinkBlockedSample)
                    && !LeftoverStaging(symlinkDest)
                    && new DirectoryInfo(symlinkDest).LinkTarget is not null,
                    "symlink destination: retry recovers failed rollback and succeeds via the same symlink");

                string brokenLink = Path.Combine(root, "BrokenLink.nota");
                Directory.CreateSymbolicLink(brokenLink, Path.Combine(root, "MissingTarget.nota"));
                bool brokenRejected = false;
                try { history.OpenVersionAsCopy(src, brokenLink, versionA!); }
                catch (ProjectHistoryException ex) when (ex.DestinationInUse) { brokenRejected = true; }
                yield return (brokenRejected && !LeftoverStaging(root),
                    "broken symlink destination: rejected before staging or writing");

                string fileTarget = Path.Combine(root, "LinkFileTarget.txt");
                File.WriteAllText(fileTarget, "keep target file");
                string fileLink = Path.Combine(root, "FileLink.nota");
                File.CreateSymbolicLink(fileLink, fileTarget);
                bool fileLinkRejected = false;
                try { history.OpenVersionAsCopy(src, fileLink, versionA!); }
                catch (ProjectHistoryException ex) when (ex.DestinationInUse) { fileLinkRejected = true; }
                yield return (fileLinkRejected && File.ReadAllText(fileTarget) == "keep target file" && !LeftoverStaging(root),
                    "file symlink destination: rejected before staging or writing");
            }

            // ---- Open write handle writing after final check: parked file is preserved, not deleted ----
            string openHandleDst = Path.Combine(root, "OpenHandleWrite.nota");
            Directory.CreateDirectory(openHandleDst);
            string openHandleSample = Path.GetFullPath(Path.Combine(openHandleDst, uniqueSampleRel));
            FileStream? openWriter = null;
            history.TestBeforeCopyManifestPublish = _ =>
            {
                openWriter = new FileStream(openHandleSample, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                throw new IOException("simulated publish failure with open write handle");
            };
            bool openHandleFailed = false;
            try { history.OpenVersionAsCopy(src, openHandleDst, versionA!); }
            catch (IOException) { openHandleFailed = true; }
            finally { history.TestBeforeCopyManifestPublish = null; }

            string? parkedOpenHandleFile = Directory.EnumerateDirectories(openHandleDst, ProjectHistory.OpenCopyStagingPrefix + "*")
                .SelectMany(directory => Directory.EnumerateFiles(directory, "rb-*")).SingleOrDefault();
            if (openWriter is not null)
            {
                byte[] latePayload = Encoding.UTF8.GetBytes("written through open handle after final check");
                openWriter.Seek(0, SeekOrigin.Begin);
                openWriter.SetLength(latePayload.Length);
                openWriter.Write(latePayload);
                openWriter.Flush(flushToDisk: true);
                openWriter.Dispose();
                openWriter = null;
            }
            yield return (openHandleFailed && parkedOpenHandleFile is not null && File.Exists(parkedOpenHandleFile)
                && File.ReadAllText(parkedOpenHandleFile) == "written through open handle after final check",
                "open write handle: parked file is kept instead of deleted so a post-check write is not lost");

            var openHandleRecovery = new ProjectHistory("0.0.0-rel014");
            bool openHandleRestored = false;
            try { openHandleRecovery.OpenVersionAsCopy(src, openHandleDst, versionA!); }
            catch (ProjectHistoryException ex) when (ex.DestinationInUse) { openHandleRestored = true; }
            yield return (openHandleRestored && File.Exists(openHandleSample)
                && File.ReadAllText(openHandleSample) == "written through open handle after final check"
                && !LeftoverStaging(openHandleDst),
                "open write handle: recovery restores the post-check write to its original path");

            // Closing an open write handle without modifying the file lets the next retry delete and succeed.
            string openHandleCleanDst = Path.Combine(root, "OpenHandleClean.nota");
            Directory.CreateDirectory(openHandleCleanDst);
            string openHandleCleanSample = Path.GetFullPath(Path.Combine(openHandleCleanDst, uniqueSampleRel));
            FileStream? openUnmodifiedWriter = null;
            history.TestBeforeCopyManifestPublish = _ =>
            {
                openUnmodifiedWriter = new FileStream(openHandleCleanSample, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                throw new IOException("simulated publish failure with unmodified open write handle");
            };
            bool openHandleCleanFailed = false;
            try { history.OpenVersionAsCopy(src, openHandleCleanDst, versionA!); }
            catch (IOException) { openHandleCleanFailed = true; }
            finally
            {
                history.TestBeforeCopyManifestPublish = null;
                openUnmodifiedWriter?.Dispose();
                openUnmodifiedWriter = null;
            }
            var openHandleCleanRecovery = new ProjectHistory("0.0.0-rel014");
            openHandleCleanRecovery.OpenVersionAsCopy(src, openHandleCleanDst, versionA!);
            yield return (openHandleCleanFailed && openHandleCleanRecovery.Read(openHandleCleanDst).Head == versionA
                && File.Exists(openHandleCleanSample)
                && !LeftoverStaging(openHandleCleanDst),
                "open write handle: closing an unmodified handle lets retry recover and succeed");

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

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] ReadAcl(DirectoryInfo directory)
        => directory.GetAccessControl(AccessControlSections.Access).GetSecurityDescriptorBinaryForm();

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
