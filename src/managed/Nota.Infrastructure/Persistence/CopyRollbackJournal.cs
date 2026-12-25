// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// Persistent rollback journal model, validation, and safe journal-directory cleanup
// for DirectoryCopyTransaction.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Nota.Infrastructure;

internal sealed class PublishedFileRecord
{
    public string RelativePath { get; set; } = "";
    public FsObjectId? Identity { get; set; }
    public long Length { get; set; }
    public long LastWriteStamp { get; set; }
    public string Sha256 { get; set; } = "";
    public string? ParkedName { get; set; }
}

internal sealed class PublishedDirectoryRecord
{
    public string RelativePath { get; set; } = "";
    public FsObjectId? Identity { get; set; }
}

internal sealed class CopyRollbackJournal
{
    // Version 2 can reference parked files and manifest commit metadata that older cleanup code
    // must not silently discard.
    public const int CurrentFormat = 2;

    public int Format { get; set; } = CurrentFormat;
    public List<PublishedFileRecord> Files { get; set; } = new();
    public List<PublishedDirectoryRecord> Directories { get; set; } = new();
    /// <summary>Manifest record published last as the atomic commit point; null once a failed
    /// attempt has already been rolled back into a recovery-only journal.</summary>
    public PublishedFileRecord? Manifest { get; set; }
}

internal sealed class CopyRollbackStore
{
    public const string JournalFileName = "rollback.json";
    public const string JournalTempFileName = JournalFileName + ".tmp";
    public const string LockFileName = "rollback.lock";
    public const string BundleDirName = "bundle";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly StringComparison PathComparison
        = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private readonly Action<string>? _beforeWriteHook;

    public CopyRollbackStore(Action<string>? beforeWriteHook = null)
        => _beforeWriteHook = beforeWriteHook;

    public static string NormalizeRelativePath(string relativePath) => relativePath.Replace('\\', '/');

    public static bool AllJournalPathsValid(CopyRollbackJournal journal)
        => journal.Files.All(IsValidFileRecord)
           && journal.Directories.All(d => TrySplitSafeRelativeSegments(d.RelativePath, out _))
           && (journal.Manifest is null || IsValidFileRecord(journal.Manifest));

    private static bool IsValidFileRecord(PublishedFileRecord record)
        => TrySplitSafeRelativeSegments(record.RelativePath, out _)
           && (record.ParkedName is null
               || (record.ParkedName.StartsWith("rb-", StringComparison.Ordinal)
                   && Guid.TryParseExact(record.ParkedName[3..], "N", out _)));

    public static bool TrySplitSafeRelativeSegments(string relativePath, out string[] segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return false;
        string[] parts = relativePath.Split(['/', '\\']);
        if (parts.Length == 0 || parts[0].StartsWith(ProjectHistory.OpenCopyStagingPrefix, PathComparison))
            return false;
        foreach (string part in parts)
        {
            if (string.IsNullOrEmpty(part) || part is "." or "..")
                return false;
        }
        segments = parts;
        return true;
    }

    public void Write(string journalDir, CopyRollbackJournal journal)
    {
        _beforeWriteHook?.Invoke(journalDir);
        Directory.CreateDirectory(journalDir);
        string json = JsonSerializer.Serialize(journal, JsonOpts);
        BundleContent.WriteAtomic(Path.Combine(journalDir, JournalFileName), tmp => File.WriteAllText(tmp, json));
    }

    public bool TryWrite(string journalDir, CopyRollbackJournal journal)
    {
        try
        {
            Write(journalDir, journal);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static CopyRollbackJournal? TryRead(string journalPath)
    {
        CopyRollbackJournal? journal;
        try { journal = JsonSerializer.Deserialize<CopyRollbackJournal>(File.ReadAllText(journalPath), JsonOpts); }
        catch (JsonException) { return null; }
        if (journal is null || journal.Format is not (1 or CopyRollbackJournal.CurrentFormat) || !AllJournalPathsValid(journal))
            return null;
        return journal;
    }

    public static void DeleteJournalFile(string journalDir)
    {
        string journalPath = Path.Combine(journalDir, JournalFileName);
        var snap = FileSystemIdentity.InspectNoFollow(journalPath);
        if (!snap.Exists) return;
        if (snap.IsReparsePoint || !snap.IsRegularFile)
            throw new IOException($"Refusing to delete unexpected rollback journal entry '{journalPath}'.");
        FileSystemIdentity.ClearReadOnlyFileIfWindows(journalPath);
        File.Delete(journalPath);
    }

    public static void TryDeleteStagedBundle(string journalDir)
    {
        string bundleDir = Path.Combine(journalDir, BundleDirName);
        try
        {
            var snap = FileSystemIdentity.InspectNoFollow(bundleDir);
            if (!snap.Exists || snap.IsReparsePoint || !snap.IsDirectory) return;
            FileSystemIdentity.ClearReadOnlyAttributesIfWindows(bundleDir);
            Directory.Delete(bundleDir, recursive: true);
        }
        catch { /* best-effort */ }
    }

    /// <summary>Deletes only known transaction-owned files inside <paramref name="journalDir"/>
    /// and removes the directory non-recursively. Any parked (<c>rb-*</c>) or unknown entry is
    /// left intact and reported as an <see cref="IOException"/>.</summary>
    public void DeleteRecoveredJournalDirectory(string journalDir, string journalPath)
    {
        if (Directory.EnumerateFileSystemEntries(journalDir, "rb-*").Any())
            throw new IOException($"Unresolved history copy files were preserved in '{journalDir}'.");

        var ownedToDelete = new List<string>();
        foreach (string entry in Directory.EnumerateFileSystemEntries(journalDir))
        {
            string name = Path.GetFileName(entry);
            if (string.Equals(name, JournalFileName, PathComparison))
                continue;
            if (!string.Equals(name, LockFileName, PathComparison)
                && !string.Equals(name, JournalTempFileName, PathComparison))
            {
                throw new IOException($"Unexpected entry '{name}' was preserved in '{journalDir}'.");
            }
            var snap = FileSystemIdentity.InspectNoFollow(entry);
            if (snap.IsReparsePoint || !snap.IsRegularFile)
                throw new IOException($"Unexpected non-file entry '{name}' was preserved in '{journalDir}'.");
            ownedToDelete.Add(entry);
        }

        foreach (string entry in ownedToDelete)
        {
            FileSystemIdentity.ClearReadOnlyFileIfWindows(entry);
            File.Delete(entry);
        }

        var journalSnap = FileSystemIdentity.InspectNoFollow(journalPath);
        if (journalSnap.Exists)
        {
            if (journalSnap.IsReparsePoint || !journalSnap.IsRegularFile)
                throw new IOException($"Unexpected rollback journal entry was preserved in '{journalDir}'.");
            FileSystemIdentity.ClearReadOnlyFileIfWindows(journalPath);
            File.Delete(journalPath);
        }

        try
        {
            FileSystemIdentity.ClearReadOnlyFileIfWindows(journalDir);
            Directory.Delete(journalDir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryWrite(journalDir, new CopyRollbackJournal());
            throw;
        }
    }
}
