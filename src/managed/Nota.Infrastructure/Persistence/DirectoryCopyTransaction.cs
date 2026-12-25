// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// Transactional staging, inter-process locking, 2-phase publication, ownership-verified
// rollback, and crash recovery for ProjectHistory.OpenVersionAsCopy (#1098).

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;

namespace Nota.Infrastructure;

internal readonly record struct CopyTransactionHooks(
    HistoryCopyFailPoint FailPoint,
    Action<string>? AfterEmptyDestinationCheck,
    Action<string>? BeforeCopyManifestPublish,
    Action<string>? AfterCopyManifestPublish,
    Action<string>? BeforeCopyRollbackFile,
    Action<string>? AfterCopyRollbackFileParked,
    Action<string>? BeforeWriteCopyRollbackJournal);

internal sealed class DirectoryCopyTransaction
{
    private const UnixFileMode PrivateStagingMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    private static readonly StringComparison PathComparison
        = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private enum RollbackResult { Removed, Foreign, Blocked }
    private enum ParentStatus { Ok, Missing, Foreign, Blocked }

    private readonly CopyTransactionHooks _hooks;
    private readonly CopyRollbackStore _journalStore;

    public DirectoryCopyTransaction(CopyTransactionHooks hooks)
    {
        _hooks = hooks;
        _journalStore = new CopyRollbackStore(hooks.BeforeWriteCopyRollbackJournal);
    }

    public void Execute(string fromBundle, string toBundle, Action<string> stageContent)
    {
        // Stage inside an existing directory so no writes to its parent are needed.
        // A new destination can still be published with a single same-volume move.
        toBundle = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toBundle));
        if (SamePath(fromBundle, toBundle) || SameResolvedPath(fromBundle, toBundle))
            throw DestinationInUseException();

        var destinationSnap = FileSystemIdentity.InspectNoFollow(toBundle);
        bool existing;
        if (!destinationSnap.Exists)
        {
            existing = false;
        }
        else if (IsExistingDestinationDirectory(destinationSnap, toBundle))
        {
            existing = true;
            RecoverFailedCopyRollbacks(toBundle);
        }
        else
        {
            // Reject regular files, broken symlinks, symlink loops, and links to
            // non-directories before staging or writing anything.
            throw DestinationInUseException();
        }

        if (DestinationHasEntries(toBundle))
            throw DestinationInUseException();

        string container = existing ? toBundle : Path.GetDirectoryName(toBundle)
            ?? throw DestinationInUseException();
        string stagingRoot = Path.Combine(container, ProjectHistory.OpenCopyStagingPrefix + Guid.NewGuid().ToString("N"));
        string staging = Path.Combine(stagingRoot, CopyRollbackStore.BundleDirName);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(stagingRoot);
        else
            Directory.CreateDirectory(stagingRoot, PrivateStagingMode);

        // Hold the shared inter-process rollback lock for the entire transaction lifetime so
        // another process running recovery cannot treat an in-flight publish as failed.
        FileStream? transactionLock = null;
        bool retainStagingForRecovery = false;
        bool committed = false;

        bool DestinationHasOtherEntries() =>
            Directory.Exists(toBundle) && Directory.EnumerateFileSystemEntries(toBundle)
                .Any(entry => !string.Equals(entry, stagingRoot, PathComparison));

        try
        {
            if (existing)
            {
                string lockPath = Path.Combine(stagingRoot, CopyRollbackStore.LockFileName);
                transactionLock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }

            Directory.CreateDirectory(staging);
            stageContent(staging);

            if (existing && !DestinationHasOtherEntries())
                _hooks.AfterEmptyDestinationCheck?.Invoke(toBundle);
            if (DestinationHasOtherEntries() || (!existing && EntryExistsNoFollow(toBundle)))
                throw DestinationInUseException();

            if (existing)
                PublishIntoExistingDirectory(stagingRoot, staging, toBundle, out retainStagingForRecovery, out committed);
            else
            {
                try { Directory.Move(staging, toBundle); }
                catch (IOException) when (EntryExistsNoFollow(toBundle))
                {
                    throw DestinationInUseException();
                }
            }
        }
        catch
        {
            if (!retainStagingForRecovery && !committed
                && _hooks.AfterEmptyDestinationCheck is { } plant && Directory.Exists(toBundle)
                && !DestinationHasOtherEntries())
                plant(toBundle);
            throw;
        }
        finally
        {
            if (!retainStagingForRecovery)
            {
                // Delete rollback.json while still holding rollback.lock so no concurrent
                // recovery can observe an active journal during staging teardown.
                try { CopyRollbackStore.DeleteJournalFile(stagingRoot); }
                catch { /* best-effort */ }
            }
            transactionLock?.Dispose();
            if (!retainStagingForRecovery)
                TryDeleteDir(stagingRoot);
        }
    }

    private void PublishIntoExistingDirectory(
        string stagingRoot, string staging, string destination,
        out bool retainStagingForRecovery, out bool committed)
    {
        retainStagingForRecovery = false;
        committed = false;
        string manifest = Path.Combine(staging, ProjectService.ManifestName);

        // Collect all staged files and directories before touching the destination.
        var plannedDirectories = new List<string>();
        var plannedFiles = new List<PublishedFileRecord>();
        var stagedRecords = new Dictionary<string, PublishedFileRecord>(StringComparer.Ordinal);
        CollectPlannedPublication(staging, destination);
        PublishedFileRecord? manifestRecord = File.Exists(manifest)
            ? CaptureStagedFileRecord(destination, manifest, Path.Combine(destination, ProjectService.ManifestName))
            : null;
        if (manifestRecord is not null)
            stagedRecords[manifest] = manifestRecord;

        // Phase 0: Persist the initial journal before creating any directory or moving any file.
        // If this fails (e.g. full disk), abort without touching the destination.
        _journalStore.Write(stagingRoot, new CopyRollbackJournal
        {
            Files = plannedFiles,
            Directories = new List<PublishedDirectoryRecord>(),
            Manifest = manifestRecord,
        });

        var directories = new List<PublishedDirectoryRecord>();
        var files = new List<PublishedFileRecord>();
        try
        {
            // Phase 1: Create all planned directories and capture their real OS identities.
            foreach (string relativeDir in plannedDirectories)
            {
                string child = Path.Combine(destination, relativeDir.Replace('/', Path.DirectorySeparatorChar));
                if (EntryExistsNoFollow(child))
                    throw DestinationInUseException();
                Directory.CreateDirectory(child);
                var snapshot = FileSystemIdentity.InspectNoFollow(child);
                directories.Add(new PublishedDirectoryRecord
                {
                    RelativePath = relativeDir,
                    Identity = snapshot.Identity,
                });
            }

            // Persist the real directory identities before moving any file so fail-closed
            // directory rollback can always verify ownership even if a later journal update fails.
            if (directories.Count > 0)
            {
                _journalStore.Write(stagingRoot, new CopyRollbackJournal
                {
                    Files = plannedFiles,
                    Directories = directories,
                    Manifest = manifestRecord,
                });
            }

            // Phase 2: Move all payload files into place.
            PublishPayloadFiles(staging, destination);

            // Phase 3 (atomic commit point): Move the manifest last. Once this succeeds,
            // readers can open the bundle and crash recovery treats the transaction as committed.
            _hooks.BeforeCopyManifestPublish?.Invoke(destination);
            if (File.Exists(manifest))
            {
                File.Move(manifest, Path.Combine(destination, ProjectService.ManifestName), overwrite: false);
                committed = true;
            }
            _hooks.AfterCopyManifestPublish?.Invoke(destination);

            // Clean up the journal immediately after commit while still holding rollback.lock.
            CopyRollbackStore.DeleteJournalFile(stagingRoot);
        }
        catch (Exception publicationError)
        {
            if (committed)
            {
                // Manifest was already atomically moved into place: never roll back a committed
                // copy. Retain staging only if a post-commit hook aborted before journal deletion
                // so a subsequent recovery can observe and clean up the committed journal safely.
                retainStagingForRecovery = true;
                throw;
            }

            // Roll back only items still confirmed owned by this attempt.
            var unresolvedFiles = new List<PublishedFileRecord>();
            for (int index = files.Count - 1; index >= 0; index--)
            {
                var record = files[index];
                if (RollbackOwnedFile(destination, stagingRoot, directories, record, out _) == RollbackResult.Blocked)
                    unresolvedFiles.Add(record);
            }
            unresolvedFiles.Reverse();

            var unresolvedDirs = new List<PublishedDirectoryRecord>();
            for (int index = directories.Count - 1; index >= 0; index--)
            {
                var dirRecord = directories[index];
                if (RollbackOwnedDirectory(destination, directories, dirRecord, unresolvedFiles, unresolvedDirs, out _)
                    == RollbackResult.Blocked)
                    unresolvedDirs.Add(dirRecord);
            }
            unresolvedDirs.Reverse();

            if (unresolvedFiles.Count > 0 || unresolvedDirs.Count > 0)
            {
                // Keep parked files and recovery state. Only delete staging/bundle after updating
                // rollback.json with Manifest = null so a failed update still preserves
                // staging/bundle/project.json as proof that the transaction was never committed.
                retainStagingForRecovery = true;
                bool written = _journalStore.TryWrite(stagingRoot, new CopyRollbackJournal
                {
                    Files = unresolvedFiles,
                    Directories = unresolvedDirs,
                    Manifest = null,
                });
                if (written)
                    CopyRollbackStore.TryDeleteStagedBundle(stagingRoot);
                if (!written || unresolvedFiles.Any(file => file.ParkedName is not null))
                    throw new IOException($"The history copy could not finish recovery. Files were preserved in '{stagingRoot}'.",
                        publicationError);
            }
            throw;
        }

        void CollectPlannedPublication(string source, string target)
        {
            foreach (string directory in Directory.GetDirectories(source))
            {
                string child = Path.Combine(target, Path.GetFileName(directory));
                plannedDirectories.Add(CopyRollbackStore.NormalizeRelativePath(Path.GetRelativePath(destination, child)));
                CollectPlannedPublication(directory, child);
            }

            foreach (string file in Directory.GetFiles(source))
            {
                if (string.Equals(file, manifest, StringComparison.Ordinal))
                    continue;
                var record = CaptureStagedFileRecord(destination, file, Path.Combine(target, Path.GetFileName(file)));
                stagedRecords[file] = record;
                plannedFiles.Add(record);
            }
        }

        void PublishPayloadFiles(string source, string target)
        {
            foreach (string directory in Directory.GetDirectories(source))
            {
                string child = Path.Combine(target, Path.GetFileName(directory));
                PublishPayloadFiles(directory, child);
            }

            foreach (string file in Directory.GetFiles(source))
            {
                if (string.Equals(file, manifest, StringComparison.Ordinal))
                    continue;
                var record = stagedRecords.TryGetValue(file, out var planned)
                    ? planned
                    : CaptureStagedFileRecord(destination, file, Path.Combine(target, Path.GetFileName(file)));
                File.Move(file, Path.Combine(target, Path.GetFileName(file)), overwrite: false);
                files.Add(record);
                if (_hooks.FailPoint == HistoryCopyFailPoint.DuringPublish)
                    throw new IOException($"history copy test barrier: {_hooks.FailPoint}");
            }
        }
    }

    private void RecoverFailedCopyRollbacks(string destination)
    {
        PathSnapshot rootSnap;
        try { rootSnap = FileSystemIdentity.InspectNoFollow(destination); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        if (!IsExistingDestinationDirectory(rootSnap, destination)) return;

        string[] candidates;
        try { candidates = Directory.GetDirectories(destination, ProjectHistory.OpenCopyStagingPrefix + "*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        Array.Sort(candidates, StringComparer.Ordinal);

        foreach (string journalDir in candidates)
        {
            PathSnapshot dirSnap, fileSnap;
            try
            {
                dirSnap = FileSystemIdentity.InspectNoFollow(journalDir);
                if (!dirSnap.Exists || dirSnap.IsReparsePoint || !dirSnap.IsDirectory) continue;
                fileSnap = FileSystemIdentity.InspectNoFollow(Path.Combine(journalDir, CopyRollbackStore.JournalFileName));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (!fileSnap.Exists || fileSnap.IsReparsePoint || !fileSnap.IsRegularFile) continue;

            string journalPath = Path.Combine(journalDir, CopyRollbackStore.JournalFileName);
            string lockPath = Path.Combine(journalDir, CopyRollbackStore.LockFileName);
            // Fails with IOException if another process is actively running a copy or recovery
            // in this staging directory — never rolls back an in-flight transaction.
            var lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                var lockedSnap = FileSystemIdentity.InspectNoFollow(journalPath);
                if (!lockedSnap.Exists) continue;
                if (lockedSnap.IsReparsePoint || !lockedSnap.IsRegularFile) continue;

                var journal = CopyRollbackStore.TryRead(journalPath);
                if (journal is null) continue;

                if (IsCommittedTransaction(destination, journalDir, journal))
                {
                    // The manifest was already atomically moved into place before a crash.
                    // Never roll back committed files; only clean up the leftover journal dir.
                    CopyRollbackStore.TryDeleteStagedBundle(journalDir);
                }
                else
                {
                    CopyRollbackStore.TryDeleteStagedBundle(journalDir);

                    Exception? firstError = null;
                    var unresolvedFiles = new List<PublishedFileRecord>();
                    for (int i = journal.Files.Count - 1; i >= 0; i--)
                    {
                        var record = journal.Files[i];
                        if (RollbackOwnedFile(destination, journalDir, journal.Directories, record, out var err)
                            == RollbackResult.Blocked)
                        {
                            unresolvedFiles.Add(record);
                            firstError ??= err;
                        }
                    }
                    unresolvedFiles.Reverse();

                    var unresolvedDirs = new List<PublishedDirectoryRecord>();
                    for (int i = journal.Directories.Count - 1; i >= 0; i--)
                    {
                        var dirRecord = journal.Directories[i];
                        if (RollbackOwnedDirectory(destination, journal.Directories, dirRecord, unresolvedFiles, unresolvedDirs, out var err)
                            == RollbackResult.Blocked)
                        {
                            unresolvedDirs.Add(dirRecord);
                            firstError ??= err;
                        }
                    }
                    unresolvedDirs.Reverse();

                    if (unresolvedFiles.Count > 0 || unresolvedDirs.Count > 0)
                    {
                        _journalStore.TryWrite(journalDir, new CopyRollbackJournal
                        {
                            Files = unresolvedFiles,
                            Directories = unresolvedDirs,
                            Manifest = null,
                        });
                        throw firstError ?? new IOException("Unable to finish rolling back the previous failed copy.");
                    }
                }
            }
            finally
            {
                lockStream.Dispose();
            }

            _journalStore.DeleteRecoveredJournalDirectory(journalDir, journalPath);
        }
    }

    private static bool IsCommittedTransaction(string destination, string journalDir, CopyRollbackJournal journal)
    {
        if (journal.Manifest is not { } manifest)
            return false;

        string destManifest = Path.Combine(destination, ProjectService.ManifestName);
        if (FileSystemIdentity.InspectFileOwnership(destManifest, manifest, out _) == FileOwnership.Owned)
            return true;

        // If the manifest was moved atomically out of staging/bundle and a destination manifest
        // exists (even if already modified by a user who opened the committed copy), the
        // transaction committed. Failed attempts clear Manifest to null before deleting staging.
        string stagedManifest = Path.Combine(journalDir, CopyRollbackStore.BundleDirName, ProjectService.ManifestName);
        return !FileSystemIdentity.InspectNoFollow(stagedManifest).Exists
               && FileSystemIdentity.InspectNoFollow(destManifest).Exists;
    }

    private static PublishedFileRecord CaptureStagedFileRecord(string destination, string stagedSource, string target)
    {
        var snapshot = FileSystemIdentity.InspectNoFollow(stagedSource);
        using var stream = new FileStream(stagedSource, FileMode.Open, FileAccess.Read, FileShare.Read);
        string sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return new PublishedFileRecord
        {
            RelativePath = CopyRollbackStore.NormalizeRelativePath(Path.GetRelativePath(destination, target)),
            Identity = snapshot.Identity,
            Length = snapshot.Length,
            LastWriteStamp = snapshot.LastWriteStamp,
            Sha256 = sha256,
        };
    }

    private static ParentStatus CheckContainedParents(
        string destination, string[] segments, IReadOnlyList<PublishedDirectoryRecord> knownDirectories, out Exception? error)
    {
        error = null;
        string current = destination;
        string currentRel = "";
        for (int i = 0; i < segments.Length - 1; i++)
        {
            current = Path.Combine(current, segments[i]);
            currentRel = i == 0 ? segments[i] : currentRel + "/" + segments[i];
            PathSnapshot snap;
            try { snap = FileSystemIdentity.InspectNoFollow(current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                return ParentStatus.Blocked;
            }
            if (!snap.Exists) return ParentStatus.Missing;
            if (snap.IsReparsePoint || !snap.IsDirectory) return ParentStatus.Foreign;

            var known = knownDirectories.FirstOrDefault(d => string.Equals(d.RelativePath, currentRel, PathComparison));
            if (known is not null && (known.Identity is not { } expectedId || snap.Identity is not { } actualId || actualId != expectedId))
                return ParentStatus.Foreign;
        }
        return ParentStatus.Ok;
    }

    private RollbackResult RollbackOwnedFile(
        string destination, string scratchDir, IReadOnlyList<PublishedDirectoryRecord> knownDirectories,
        PublishedFileRecord record, out Exception? error)
    {
        error = null;
        if (!CopyRollbackStore.TrySplitSafeRelativeSegments(record.RelativePath, out var segments))
            return RollbackResult.Foreign;

        string fullPath = Path.Combine(destination, Path.Combine(segments));
        if (record.ParkedName is not null)
        {
            var result = FinishParkedRollback(destination, scratchDir, knownDirectories, record, segments, fullPath, out error);
            if (result != RollbackResult.Removed)
                return result;
            // A failed move can leave a link at both paths. After handling the parked
            // link, inspect the original path again instead of assuming it is gone.
        }

        switch (CheckContainedParents(destination, segments, knownDirectories, out error))
        {
            case ParentStatus.Missing: return RollbackResult.Removed;
            case ParentStatus.Foreign: return RollbackResult.Foreign;
            case ParentStatus.Blocked: return RollbackResult.Blocked;
        }

        switch (FileSystemIdentity.InspectFileOwnership(fullPath, record, out error))
        {
            case FileOwnership.Missing: return RollbackResult.Removed;
            case FileOwnership.Foreign: return RollbackResult.Foreign;
            case FileOwnership.Blocked: return RollbackResult.Blocked;
        }

        string parkedName = "rb-" + Guid.NewGuid().ToString("N");
        string parked = Path.Combine(scratchDir, parkedName);
        try
        {
            _hooks.BeforeCopyRollbackFile?.Invoke(fullPath);
            // Some filesystems can create the target link successfully and then fail
            // to unlink the source. Record the candidate even if File.Move throws.
            record.ParkedName = parkedName;
            File.Move(fullPath, parked, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return RollbackResult.Blocked;
        }

        _hooks.AfterCopyRollbackFileParked?.Invoke(fullPath);
        return FinishParkedRollback(destination, scratchDir, knownDirectories, record, segments, fullPath, out error);
    }

    private static RollbackResult FinishParkedRollback(
        string destination, string scratchDir, IReadOnlyList<PublishedDirectoryRecord> knownDirectories,
        PublishedFileRecord record, string[] segments, string originalPath, out Exception? error)
    {
        string parked = Path.Combine(scratchDir, record.ParkedName!);
        var ownership = TryDeleteOwnedParkedFile(parked, record, out error);
        if (ownership is FileOwnership.Missing or FileOwnership.Owned)
        {
            record.ParkedName = null;
            return RollbackResult.Removed;
        }
        if (ownership == FileOwnership.Blocked)
            return RollbackResult.Blocked;

        try
        {
            // Another writer replaced or modified the file. If it is no longer safe to
            // restore the path, let recovery retry without losing it.
            if (CheckContainedParents(destination, segments, knownDirectories, out error) != ParentStatus.Ok)
            {
                error ??= new IOException($"A history copy file could not be restored from '{parked}'.");
                return RollbackResult.Blocked;
            }
            File.Move(parked, originalPath, overwrite: false);
            record.ParkedName = null;
            return RollbackResult.Foreign;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = new IOException($"A history copy file could not be recovered from '{parked}'.", ex);
            return RollbackResult.Blocked;
        }
    }

    private static FileOwnership TryDeleteOwnedParkedFile(string parkedPath, PublishedFileRecord record, out Exception? error)
    {
        var initial = FileSystemIdentity.InspectFileOwnership(parkedPath, record, out error);
        if (initial != FileOwnership.Owned)
            return initial;

        return FileSystemIdentity.TryVerifyAndDeleteOwned(parkedPath, record, out error);
    }

    private static RollbackResult RollbackOwnedDirectory(
        string destination, IReadOnlyList<PublishedDirectoryRecord> knownDirectories,
        PublishedDirectoryRecord dirRecord,
        IReadOnlyList<PublishedFileRecord> unresolvedFiles,
        IReadOnlyList<PublishedDirectoryRecord> unresolvedDirs,
        out Exception? error)
    {
        error = null;
        if (!CopyRollbackStore.TrySplitSafeRelativeSegments(dirRecord.RelativePath, out var segments))
            return RollbackResult.Foreign;

        switch (CheckContainedParents(destination, segments, knownDirectories, out error))
        {
            case ParentStatus.Missing: return RollbackResult.Removed;
            case ParentStatus.Foreign: return RollbackResult.Foreign;
            case ParentStatus.Blocked: return RollbackResult.Blocked;
        }

        string fullPath = Path.Combine(destination, Path.Combine(segments));
        PathSnapshot snap;
        try { snap = FileSystemIdentity.InspectNoFollow(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return RollbackResult.Blocked;
        }
        if (!snap.Exists) return RollbackResult.Removed;
        if (snap.IsReparsePoint || !snap.IsDirectory) return RollbackResult.Foreign;
        // Fail-closed: never delete a directory unless both expected and actual OS identities
        // are present and match.
        if (dirRecord.Identity is not { } expectedId || snap.Identity is not { } actualId || actualId != expectedId)
            return RollbackResult.Foreign;

        if (HasUnresolvedDescendant(dirRecord.RelativePath, unresolvedFiles, unresolvedDirs))
            return RollbackResult.Blocked;

        bool hasEntries;
        try { hasEntries = Directory.EnumerateFileSystemEntries(fullPath).Any(); }
        catch (Exception ex) when (ex is DirectoryNotFoundException) { return RollbackResult.Removed; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return RollbackResult.Blocked;
        }
        if (hasEntries)
            return RollbackResult.Foreign;

        try
        {
            FileSystemIdentity.ClearReadOnlyFileIfWindows(fullPath);
            Directory.Delete(fullPath, recursive: false);
            return RollbackResult.Removed;
        }
        catch (DirectoryNotFoundException)
        {
            return RollbackResult.Removed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                if (Directory.Exists(fullPath) && Directory.EnumerateFileSystemEntries(fullPath).Any())
                    return RollbackResult.Foreign;
            }
            catch { /* directory itself is locked or unreadable */ }
            error = ex;
            return RollbackResult.Blocked;
        }
    }

    private static bool HasUnresolvedDescendant(
        string directoryRelativePath,
        IReadOnlyList<PublishedFileRecord> unresolvedFiles,
        IReadOnlyList<PublishedDirectoryRecord> unresolvedDirs)
    {
        string prefix = directoryRelativePath + "/";
        return unresolvedFiles.Any(f => f.RelativePath.StartsWith(prefix, PathComparison))
               || unresolvedDirs.Any(d => d.RelativePath.StartsWith(prefix, PathComparison));
    }

    private static ProjectHistoryException DestinationInUseException()
        => new("Choose a new name for the copy.") { DestinationInUse = true };

    private static bool EntryExistsNoFollow(string path) => FileSystemIdentity.InspectNoFollow(path).Exists;

    private static bool DestinationHasEntries(string bundleDir)
        => Directory.Exists(bundleDir) && Directory.EnumerateFileSystemEntries(bundleDir).Any();

    private static bool IsExistingDestinationDirectory(in PathSnapshot snap, string destination)
        => snap.Exists && ((snap.IsDirectory && !snap.IsReparsePoint)
                           || (snap.IsReparsePoint && Directory.Exists(destination)));

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         PathComparison);

    private static bool SameResolvedPath(string a, string b)
    {
        string? ra = TryResolveFinalPath(a);
        string? rb = TryResolveFinalPath(b);
        return ra is not null && rb is not null && SamePath(ra, rb);
    }

    private static string? TryResolveFinalPath(string path)
    {
        try
        {
            var resolved = Directory.ResolveLinkTarget(path, returnFinalTarget: true)
                           ?? File.ResolveLinkTarget(path, returnFinalTarget: true);
            return resolved?.FullName ?? Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void TryDeleteDir(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (!Directory.Exists(path)) return;
            FileSystemIdentity.ClearReadOnlyAttributesIfWindows(path);
            Directory.Delete(path, recursive: true);
        }
        catch { /* best-effort */ }
    }
}
