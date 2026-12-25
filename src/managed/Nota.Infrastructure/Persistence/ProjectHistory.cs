// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// Project version history, kept inside the bundle:
//
//   MySong.nota/
//     project.json, *.json            working copy: the manifest + sidecars
//     samples/<hash>.wav              shared by every version (content-addressed, BundleContent)
//     plugin-states/<hash>.bin        shared by every version
//     .history/
//       versions.json                 the tree: versions, parents, head
//       objects/ab/cdef….br           manifests + sidecars of every version, Brotli
//
// A version is the set of top-level files (by content hash, stored in objects/) plus the
// list of binaries its manifest references (left where they are — a save already names them
// by content, so a sample shared by twenty versions is one file). Checkout writes a
// version's top-level files back; the binaries are already there. A save prunes binaries no
// version needs (BundleContent.PruneUnreferenced asks PinnedBinaries).
//
// OpenVersionAsCopy (#1098) validates checkout in private staging before publishing.
// Existing empty destinations keep their directory identity and access controls.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;
using Nota.Application.Localization;

namespace Nota.Infrastructure;

/// <summary>Where a test may abort <see cref="ProjectHistory.OpenVersionAsCopy"/> to
/// simulate a first-attempt failure without touching a real full disk.</summary>
public enum HistoryCopyFailPoint
{
    None,
    /// <summary>After history files are staged, before binaries are copied.</summary>
    AfterHistoryFiles,
    /// <summary>After the staged copy is complete, before checkout validates the version.</summary>
    BeforeCheckout,
    /// <summary>After checkout succeeds, before the staging folder is published.</summary>
    BeforePublish,
    /// <summary>After the first file is published into an existing destination.</summary>
    DuringPublish,
}

public sealed partial class ProjectHistory : IProjectHistory
{
    public const string HistoryDir = ".history";
    private const string VersionsFile = "versions.json";
    private const string ObjectsDir = "objects";
    private const int HistoryFormat = 1;
    // Version 2 can reference parked files that older cleanup code would remove.
    private const int CopyRollbackFormat = 2;
    private const string CopyRollbackFile = "rollback.json";
    private const string CopyRollbackLockFile = "rollback.lock";
    /// <summary>Private staging prefix for <see cref="OpenVersionAsCopy"/>.</summary>
    public const string OpenCopyStagingPrefix = ".nota-opencopy-";

    private static readonly object Gate = new();

    /// <summary>Test hook: throw at this point so a first OpenVersionAsCopy fails and a
    /// retry (after clearing the hook) must succeed without restarting the process.</summary>
    public HistoryCopyFailPoint TestFailPoint { get; set; }

    /// <summary>Test hook: after confirming the destination has no unrelated entries,
    /// before publication or failure cleanup. A test can plant a concurrent file here.</summary>
    public Action<string>? TestAfterEmptyDestinationCheck { get; set; }

    /// <summary>Test hook: after publishing the payload into an existing destination,
    /// immediately before moving the manifest into place.</summary>
    public Action<string>? TestBeforeCopyManifestPublish { get; set; }

    /// <summary>Test hook: immediately before moving an owned published file out of the
    /// destination during failure rollback or retry recovery.</summary>
    public Action<string>? TestBeforeCopyRollbackFile { get; set; }

    /// <summary>Test hook: after moving a candidate to staging, before verifying its ownership there.</summary>
    public Action<string>? TestAfterCopyRollbackFileParked { get; set; }

    /// <summary>Test hook: immediately before persisting a copy rollback journal.</summary>
    public Action<string>? TestBeforeWriteCopyRollbackJournal { get; set; }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _appVersion;

    /// <param name="appVersion">Recorded on each version ("saved with Nota X").</param>
    public ProjectHistory(string appVersion) => _appVersion = appVersion;

    // --- on-disk model -----------------------------------------------------

    private sealed class HistoryDoc
    {
        public int HistoryFormat { get; set; } = ProjectHistory.HistoryFormat;
        public string? Head { get; set; }
        public List<Node> Versions { get; set; } = new();
    }

    private sealed class Node
    {
        public string Id { get; set; } = "";
        public string? Parent { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? Label { get; set; }
        public string? Note { get; set; }
        public bool Starred { get; set; }
        public string AppVersion { get; set; } = "";
        public int ProjectFormat { get; set; }
        public long AddedBytes { get; set; }
        /// <summary>Top-level file name -> object hash.</summary>
        public SortedDictionary<string, string> Files { get; set; } = new(StringComparer.Ordinal);
        /// <summary>Bundle-relative binaries the manifest references (samples/…, plugin-states/…).</summary>
        public List<string> Binaries { get; set; } = new();
        /// <summary>What changed against the parent (null for versions recorded before this existed).</summary>
        public VersionChanges? Changes { get; set; }
    }

    // --- IProjectHistory ---------------------------------------------------

    public ProjectHistoryState Read(string bundleDir)
    {
        lock (Gate)
        {
            var doc = Load(bundleDir);
            if (doc is null) return ProjectHistoryState.Empty;
            Backfill(bundleDir, doc);
            return new ProjectHistoryState(doc.Versions.Select(ToVersion).ToList(), doc.Head);
        }
    }

    public ProjectVersion? Commit(string bundleDir, string? note = null)
    {
        lock (Gate)
        {
            var doc = Load(bundleDir) ?? new HistoryDoc();
            var snap = TakeSnapshot(bundleDir);
            var head = Find(doc, doc.Head);
            if (head is not null && SameContent(head, snap)) return null;

            // What this version adds to the disk: objects not stored yet + binaries no
            // earlier version referenced (they'd have been pruned without this version).
            long added = 0;
            foreach (var (hash, bytes) in snap.Contents)
                if (WriteObject(bundleDir, hash, bytes) is long written) added += written;
            var known = new HashSet<string>(doc.Versions.SelectMany(v => v.Binaries), StringComparer.Ordinal);
            foreach (var rel in snap.Binaries)
                if (!known.Contains(rel)) added += FileSize(Path.Combine(bundleDir, rel));

            var node = new Node
            {
                Id = NewId(doc),
                Parent = head?.Id,
                CreatedAt = DateTimeOffset.UtcNow,
                Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
                AppVersion = _appVersion,
                ProjectFormat = snap.ProjectFormat,
                AddedBytes = added,
                Files = snap.Files,
                Binaries = snap.Binaries,
                Changes = Changes(bundleDir, head, snap.Files, snap.Binaries,
                    snap.Contents.GetValueOrDefault(snap.Files[ProjectService.ManifestName])),
            };
            doc.Versions.Add(node);
            doc.Head = node.Id;
            Store(bundleDir, doc);
            return ToVersion(node);
        }
    }

    public void Checkout(string bundleDir, string versionId)
    {
        lock (Gate) { CheckoutCore(bundleDir, versionId); }
    }

    public void SetLabel(string bundleDir, string versionId, string? label)
        => Edit(bundleDir, versionId, n => n.Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim());

    public void SetNote(string bundleDir, string versionId, string? note)
        => Edit(bundleDir, versionId, n => n.Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim());

    public void SetStarred(string bundleDir, string versionId, bool starred)
        => Edit(bundleDir, versionId, n => n.Starred = starred);

    public bool Exists(string bundleDir) => File.Exists(Path.Combine(bundleDir, HistoryDir, VersionsFile));

    public long Delete(string bundleDir, string versionId) => DeleteMany(bundleDir, [versionId]);

    public long DeleteMany(string bundleDir, IReadOnlyCollection<string> versionIds)
    {
        lock (Gate)
        {
            var doc = Load(bundleDir) ?? throw new ProjectHistoryException("This project has no version history.");
            var nodes = versionIds.Distinct().Select(id => Find(doc, id) ?? throw new ProjectHistoryException("That version no longer exists.")).ToList();
            if (nodes.Any(n => n.Id == doc.Head))
                throw new ProjectHistoryException("The current version can't be deleted — switch to another one first.");
            foreach (var node in nodes)
            {
                foreach (var child in doc.Versions.Where(v => v.Parent == node.Id))
                {
                    child.Parent = node.Parent;
                    child.Changes = null;   // re-described against its new parent on the next read
                }
                doc.Versions.Remove(node);
            }
            Store(bundleDir, doc);
            return Collect(bundleDir, doc);
        }
    }

    public long Erase(string bundleDir)
    {
        lock (Gate)
        {
            string dir = Path.Combine(bundleDir, HistoryDir);
            long freed = Directory.Exists(dir) ? DirSize(dir) : 0;
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            return freed + Collect(bundleDir, new HistoryDoc());
        }
    }

    public void CopyTo(string fromBundle, string toBundle)
    {
        lock (Gate) { CopyToCore(fromBundle, toBundle); }
    }

    private const UnixFileMode PrivateStagingMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

    public void OpenVersionAsCopy(string fromBundle, string toBundle, string versionId)
    {
        lock (Gate)
        {
            // Stage inside an existing directory so no writes to its parent are needed.
            // A new destination can still be published with a single same-volume move.
            toBundle = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toBundle));
            if (SamePath(fromBundle, toBundle) || SameResolvedPath(fromBundle, toBundle))
                throw DestinationInUseException();

            var destinationSnap = CopyPathIdentity.InspectNoFollow(toBundle);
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
            string stagingRoot = Path.Combine(container, OpenCopyStagingPrefix + Guid.NewGuid().ToString("N"));
            string staging = Path.Combine(stagingRoot, "bundle");
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(stagingRoot);
            else
                Directory.CreateDirectory(stagingRoot, PrivateStagingMode);

            bool DestinationHasOtherEntries() =>
                Directory.Exists(toBundle) && Directory.EnumerateFileSystemEntries(toBundle)
                    .Any(entry => !string.Equals(entry, stagingRoot, PathStringComparison));

            bool retainStagingForRecovery = false;
            try
            {
                Directory.CreateDirectory(staging);
                CopyToCore(fromBundle, staging, TestFailPoint);
                FailIf(HistoryCopyFailPoint.BeforeCheckout);
                CheckoutCore(staging, versionId);
                FailIf(HistoryCopyFailPoint.BeforePublish);

                if (existing && !DestinationHasOtherEntries())
                    TestAfterEmptyDestinationCheck?.Invoke(toBundle);
                if (DestinationHasOtherEntries() || (!existing && EntryExistsNoFollow(toBundle)))
                    throw DestinationInUseException();

                if (existing)
                    PublishIntoExistingDirectory(stagingRoot, staging, toBundle, out retainStagingForRecovery);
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
                if (!retainStagingForRecovery
                    && TestAfterEmptyDestinationCheck is { } plant && Directory.Exists(toBundle)
                    && !DestinationHasOtherEntries())
                    plant(toBundle);
                throw;
            }
            finally
            {
                if (!retainStagingForRecovery)
                    TryDeleteDir(stagingRoot);
            }
        }
    }

    private void PublishIntoExistingDirectory(
        string stagingRoot, string staging, string destination, out bool retainStagingForRecovery)
    {
        retainStagingForRecovery = false;
        string manifest = Path.Combine(staging, ProjectService.ManifestName);

        // Persist recovery metadata before creating any directory or moving any file into the
        // destination. If the journal cannot be written (e.g. full disk), abort without touching
        // the destination; if publication and post-rollback journal update both fail later, this
        // pre-publish journal remains intact on disk so a retry can still recover.
        var plannedDirectories = new List<PublishedDirectoryRecord>();
        var plannedFiles = new List<PublishedFileRecord>();
        var stagedRecords = new Dictionary<string, PublishedFileRecord>(StringComparer.Ordinal);
        CollectPlannedPublication(staging, destination);
        if (File.Exists(manifest))
        {
            var manifestRecord = CaptureStagedFileRecord(destination, manifest, Path.Combine(destination, ProjectService.ManifestName));
            stagedRecords[manifest] = manifestRecord;
            plannedFiles.Add(manifestRecord);
        }
        WriteRollbackJournal(stagingRoot, new CopyRollbackJournal
        {
            Files = plannedFiles,
            Directories = plannedDirectories,
        });

        var directories = new List<PublishedDirectoryRecord>();
        var files = new List<PublishedFileRecord>();
        try
        {
            PublishDirectory(staging, destination);
            // Readers can open the bundle once the manifest is present.
            TestBeforeCopyManifestPublish?.Invoke(destination);
            PublishFile(manifest, Path.Combine(destination, ProjectService.ManifestName));
            // Commit: remove the pre-publish journal so a completed copy can never be rolled
            // back even if cleaning up the empty staging directory fails afterwards.
            string journalPath = Path.Combine(stagingRoot, CopyRollbackFile);
            ClearReadOnlyFileIfWindows(journalPath);
            if (File.Exists(journalPath))
                File.Delete(journalPath);
        }
        catch (Exception publicationError)
        {
            // Roll back only items still confirmed owned by this attempt. If an owned item
            // cannot be rolled back (e.g. a concurrent handle without delete sharing), keep a
            // private rollback journal so a later retry can recover once the lock is cleared.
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
                TryDeleteDir(staging);
                // Keep parked files and the pre-publish journal even if I/O errors prevent
                // narrowing the journal to only unresolved items.
                retainStagingForRecovery = true;
                bool written = TryWriteRollbackJournal(stagingRoot, new CopyRollbackJournal
                {
                    Files = unresolvedFiles,
                    Directories = unresolvedDirs,
                });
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
                plannedDirectories.Add(new PublishedDirectoryRecord
                {
                    RelativePath = NormalizeRelativePath(Path.GetRelativePath(destination, child)),
                });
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

        void PublishDirectory(string source, string target)
        {
            foreach (string directory in Directory.GetDirectories(source))
            {
                string child = Path.Combine(target, Path.GetFileName(directory));
                if (EntryExistsNoFollow(child))
                    throw DestinationInUseException();
                Directory.CreateDirectory(child);
                var snapshot = CopyPathIdentity.InspectNoFollow(child);
                directories.Add(new PublishedDirectoryRecord
                {
                    RelativePath = NormalizeRelativePath(Path.GetRelativePath(destination, child)),
                    Identity = snapshot.Identity,
                });
                PublishDirectory(directory, child);
            }

            foreach (string file in Directory.GetFiles(source))
            {
                if (!string.Equals(file, manifest, StringComparison.Ordinal))
                    PublishFile(file, Path.Combine(target, Path.GetFileName(file)));
            }
        }

        void PublishFile(string source, string target)
        {
            var record = stagedRecords.TryGetValue(source, out var planned)
                ? planned
                : CaptureStagedFileRecord(destination, source, target);
            File.Move(source, target, overwrite: false);
            files.Add(record);
            FailIf(HistoryCopyFailPoint.DuringPublish);
        }
    }

    public ProjectHistorySize Size(string bundleDir)
    {
        lock (Gate)
        {
            string hist = Path.Combine(bundleDir, HistoryDir);
            long historyDir = Directory.Exists(hist) ? DirSize(hist) : 0;
            var working = WorkingBinaries(bundleDir);
            long binaries = 0, historyOnly = historyDir;
            foreach (var (rel, size) in BinaryFiles(bundleDir))
            {
                binaries += size;
                if (!working.Contains(rel)) historyOnly += size;
            }
            return new ProjectHistorySize(binaries + historyDir, historyOnly);
        }
    }

    /// <summary>Does the bundle keep a version history?</summary>
    internal static bool HasHistory(string bundleDir) => File.Exists(Path.Combine(bundleDir, HistoryDir, VersionsFile));

    /// <summary>Binaries any version references, for the save's prune to keep. Empty when
    /// there is no history; null when it can't be read — then nothing may be pruned.</summary>
    internal static IReadOnlySet<string>? PinnedBinaries(string bundleDir)
    {
        lock (Gate)
        {
            try
            {
                var doc = Load(bundleDir);
                return doc is null
                    ? new HashSet<string>()
                    : new HashSet<string>(doc.Versions.SelectMany(v => v.Binaries), StringComparer.Ordinal);
            }
            catch (ProjectHistoryException) { return null; }
        }
    }

    // --- snapshot ----------------------------------------------------------

    private sealed record Snapshot(
        SortedDictionary<string, string> Files, List<string> Binaries, int ProjectFormat,
        Dictionary<string, byte[]> Contents);

    private static Snapshot TakeSnapshot(string bundleDir)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var name in SnapshotFileNames(bundleDir))
        {
            var bytes = File.ReadAllBytes(Path.Combine(bundleDir, name));
            string hash = BundleContent.BlobHash(bytes);
            files[name] = hash;
            contents[hash] = bytes;
        }
        if (!files.ContainsKey(ProjectService.ManifestName))
            throw new ProjectHistoryException("The project hasn't been saved yet.");

        var manifest = ParseManifest(bundleDir);
        var binaries = new List<string>();
        foreach (var rel in ManifestBinaries(manifest).Distinct().Order(StringComparer.Ordinal))
        {
            // History relies on a name meaning one content forever (stage-1 bundles).
            if (!ContentNamedRx().IsMatch(rel))
                throw new ProjectHistoryException("Save the project once more before recording a version.");
            if (File.Exists(Path.Combine(bundleDir, rel))) binaries.Add(rel);   // a sample that failed to write stays missing
        }
        int format = manifest?["formatVersion"]?.GetValue<int>() ?? 1;
        return new Snapshot(files, binaries, format, contents);
    }

    // Top-level files that make up a version: the manifest and its sidecars. Hidden files
    // (.DS_Store), temp files and folders (samples/, analysis/, backups/, .history/) aren't.
    private static IEnumerable<string> SnapshotFileNames(string bundleDir)
        => Directory.EnumerateFiles(bundleDir)
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(n => !n.StartsWith('.') && !n.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal);

    private static bool SameContent(Node head, Snapshot snap)
        => head.Files.Count == snap.Files.Count
           && head.Files.All(kv => snap.Files.TryGetValue(kv.Key, out var h) && h == kv.Value)
           && head.Binaries.SequenceEqual(snap.Binaries, StringComparer.Ordinal);

    private static JsonNode? ParseManifest(string bundleDir)
    {
        string path = Path.Combine(bundleDir, ProjectService.ManifestName);
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) : null; }
        catch (JsonException) { return null; }
    }

    // Every string in the manifest that points into samples/ or plugin-states/.
    private static IEnumerable<string> ManifestBinaries(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, v) in o)
                    foreach (var s in ManifestBinaries(v)) yield return s;
                break;
            case JsonArray a:
                foreach (var v in a)
                    foreach (var s in ManifestBinaries(v)) yield return s;
                break;
            case JsonValue v when v.TryGetValue(out string? s)
                                  && (s.StartsWith(BundleContent.SamplesDir + "/", StringComparison.Ordinal)
                                      || s.StartsWith(BundleContent.StatesDir + "/", StringComparison.Ordinal)):
                yield return s;
                break;
        }
    }

    private static HashSet<string> WorkingBinaries(string bundleDir)
        => new(ManifestBinaries(ParseManifest(bundleDir)), StringComparer.Ordinal);

    // --- garbage collection ------------------------------------------------

    // Deletes objects no version uses and binaries neither a version nor the working copy
    // references. Returns the bytes freed.
    private static long Collect(string bundleDir, HistoryDoc doc)
    {
        long freed = 0;
        var liveObjects = new HashSet<string>(doc.Versions.SelectMany(v => v.Files.Values), StringComparer.Ordinal);
        string objects = Path.Combine(bundleDir, HistoryDir, ObjectsDir);
        if (Directory.Exists(objects))
            foreach (var file in Directory.EnumerateFiles(objects, "*", SearchOption.AllDirectories))
            {
                string hash = Path.GetFileName(Path.GetDirectoryName(file)) + Path.GetFileNameWithoutExtension(file);
                if (liveObjects.Contains(hash)) continue;
                freed += FileSize(file);
                TryDelete(file);
            }

        var liveBinaries = WorkingBinaries(bundleDir);
        liveBinaries.UnionWith(doc.Versions.SelectMany(v => v.Binaries));
        foreach (var (rel, size) in BinaryFiles(bundleDir))
        {
            if (liveBinaries.Contains(rel)) continue;
            freed += size;
            TryDelete(Path.Combine(bundleDir, rel));
        }
        return freed;
    }

    private static IEnumerable<(string Rel, long Size)> BinaryFiles(string bundleDir)
    {
        foreach (var dir in new[] { BundleContent.SamplesDir, BundleContent.StatesDir })
        {
            string full = Path.Combine(bundleDir, dir);
            if (!Directory.Exists(full)) continue;
            foreach (var file in Directory.EnumerateFiles(full))
            {
                string name = Path.GetFileName(file);
                if (BundleContent.IsSaveOutput(name, dir)) yield return ($"{dir}/{name}", FileSize(file));
            }
        }
    }

    // --- objects -----------------------------------------------------------

    private static string ObjectPath(string bundleDir, string hash)
        => Path.Combine(bundleDir, HistoryDir, ObjectsDir, hash[..2], hash[2..] + ".br");

    // Stores bytes under their hash unless already there. Returns the bytes written (null if present).
    private static long? WriteObject(string bundleDir, string hash, byte[] bytes)
    {
        string path = ObjectPath(bundleDir, hash);
        if (File.Exists(path)) return null;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        BundleContent.WriteAtomic(path, tmp =>
        {
            using var fs = File.Create(tmp);
            using var br = new BrotliStream(fs, CompressionLevel.Optimal);
            br.Write(bytes);
        });
        return FileSize(path);
    }

    // The object's bytes, or null if missing or not matching its hash.
    private static byte[]? ReadObject(string bundleDir, string hash)
    {
        string path = ObjectPath(bundleDir, hash);
        if (!File.Exists(path)) return null;
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BrotliStream(fs, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            br.CopyTo(ms);
            var bytes = ms.ToArray();
            return BundleContent.BlobHash(bytes) == hash ? bytes : null;
        }
        catch (Exception e) when (e is IOException or InvalidDataException) { return null; }
    }

    // --- versions.json -----------------------------------------------------

    private static HistoryDoc? Load(string bundleDir)
    {
        string path = Path.Combine(bundleDir, HistoryDir, VersionsFile);
        if (!File.Exists(path)) return null;
        HistoryDoc? doc;
        try { doc = JsonSerializer.Deserialize<HistoryDoc>(File.ReadAllText(path), JsonOpts); }
        catch (Exception e) when (e is JsonException or IOException)
        {
            throw new ProjectHistoryException("The version history of this project is damaged.", e);
        }
        if (doc is null) throw new ProjectHistoryException("The version history of this project is damaged.");
        if (doc.HistoryFormat > HistoryFormat)
            throw new ProjectHistoryException("This project's version history was written by a newer Nota. Update Nota to use it.");
        return doc;
    }

    private static void Store(string bundleDir, HistoryDoc doc)
    {
        string dir = Path.Combine(bundleDir, HistoryDir);
        Directory.CreateDirectory(dir);
        string json = JsonSerializer.Serialize(doc, JsonOpts);
        BundleContent.WriteAtomic(Path.Combine(dir, VersionsFile), tmp => File.WriteAllText(tmp, json));
    }

    private void Edit(string bundleDir, string versionId, Action<Node> change)
    {
        lock (Gate)
        {
            var doc = Load(bundleDir) ?? throw new ProjectHistoryException("This project has no version history.");
            var node = Find(doc, versionId) ?? throw new ProjectHistoryException("That version no longer exists.");
            change(node);
            Store(bundleDir, doc);
        }
    }

    // --- helpers -----------------------------------------------------------

    private void CopyToCore(string fromBundle, string toBundle, HistoryCopyFailPoint failAt = HistoryCopyFailPoint.None)
    {
        var doc = Load(fromBundle);
        if (doc is null) return;
        string src = Path.Combine(fromBundle, HistoryDir), dst = Path.Combine(toBundle, HistoryDir);
        foreach (var file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            string to = Path.Combine(dst, Path.GetRelativePath(src, file));
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            if (!File.Exists(to)) File.Copy(file, to);
        }
        File.Copy(Path.Combine(src, VersionsFile), Path.Combine(dst, VersionsFile), overwrite: true);
        if (failAt == HistoryCopyFailPoint.AfterHistoryFiles)
            throw new IOException($"history copy test barrier: {failAt}");
        foreach (var rel in doc.Versions.SelectMany(v => v.Binaries).Distinct())
        {
            string from = Path.Combine(fromBundle, rel), to = Path.Combine(toBundle, rel);
            if (File.Exists(to) || !File.Exists(from)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            BundleContent.WriteAtomic(to, tmp => File.Copy(from, tmp));
        }
    }

    private static void CheckoutCore(string bundleDir, string versionId)
    {
        var doc = Load(bundleDir) ?? throw new ProjectHistoryException("This project has no version history.");
        var node = Find(doc, versionId) ?? throw new ProjectHistoryException("That version no longer exists.");
        if (node.ProjectFormat > ProjectService.CurrentFormatVersion)
            throw new ProjectHistoryException(
                Loc.F("persistence.project_history.this_version_was_saved_by", node.AppVersion));

        // Read and check everything before touching the working copy.
        var contents = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        int missing = 0;
        foreach (var (name, hash) in node.Files)
        {
            var bytes = ReadObject(bundleDir, hash);
            if (bytes is null) missing++;
            else contents[name] = bytes;
        }
        missing += node.Binaries.Count(rel => !File.Exists(Path.Combine(bundleDir, rel)));
        if (missing > 0)
            throw new ProjectHistoryException($"This version can't be restored: {missing} of its files are missing.");

        foreach (var name in SnapshotFileNames(bundleDir))
            if (!contents.ContainsKey(name))
                File.Delete(Path.Combine(bundleDir, name));   // a sidecar this version didn't have
        foreach (var (name, bytes) in contents.Where(kv => kv.Key != ProjectService.ManifestName))
            BundleContent.WriteAtomic(Path.Combine(bundleDir, name), tmp => File.WriteAllBytes(tmp, bytes));
        // The manifest last: until it lands, the bundle still opens as the previous state.
        if (contents.TryGetValue(ProjectService.ManifestName, out var manifest))
            BundleContent.WriteAtomic(Path.Combine(bundleDir, ProjectService.ManifestName), tmp => File.WriteAllBytes(tmp, manifest));

        doc.Head = node.Id;
        Store(bundleDir, doc);
    }

    private void FailIf(HistoryCopyFailPoint point)
    {
        if (TestFailPoint == point)
            throw new IOException($"history copy test barrier: {point}");
    }

    private static ProjectHistoryException DestinationInUseException()
        => new("Choose a new name for the copy.") { DestinationInUse = true };

    private static bool EntryExistsNoFollow(string path) => CopyPathIdentity.InspectNoFollow(path).Exists;

    private static bool DestinationHasEntries(string bundleDir)
        => Directory.Exists(bundleDir) && Directory.EnumerateFileSystemEntries(bundleDir).Any();

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         PathStringComparison);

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

    private static bool IsExistingDestinationDirectory(in PathSnapshot snap, string destination)
        => snap.Exists && ((snap.IsDirectory && !snap.IsReparsePoint)
                           || (snap.IsReparsePoint && Directory.Exists(destination)));

    private static StringComparison PathStringComparison
        => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private static void TryDeleteDir(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            if (!Directory.Exists(path)) return;
            ClearReadOnlyAttributesIfWindows(path);
            Directory.Delete(path, recursive: true);
        }
        catch { /* best-effort */ }
    }

    private static void ClearReadOnlyAttributesIfWindows(string directory)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory, "*", SearchOption.AllDirectories))
                ClearReadOnlyFileIfWindows(entry);
            ClearReadOnlyFileIfWindows(directory);
        }
        catch { /* best-effort */ }
    }

    private static void ClearReadOnlyFileIfWindows(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* best-effort */ }
    }

    // --- copy rollback ownership & recovery --------------------------------

    private readonly record struct FsObjectId(ulong Volume, ulong High, ulong Low);

    private readonly record struct PathSnapshot(
        bool Exists, bool IsRegularFile, bool IsDirectory, bool IsReparsePoint,
        FsObjectId? Identity, long Length, long LastWriteStamp)
    {
        public static readonly PathSnapshot NotFound = default;
    }

    private sealed class PublishedFileRecord
    {
        public string RelativePath { get; set; } = "";
        public FsObjectId? Identity { get; set; }
        public long Length { get; set; }
        public long LastWriteStamp { get; set; }
        public string Sha256 { get; set; } = "";
        public string? ParkedName { get; set; }
    }

    private sealed class PublishedDirectoryRecord
    {
        public string RelativePath { get; set; } = "";
        public FsObjectId? Identity { get; set; }
    }

    private sealed class CopyRollbackJournal
    {
        public int Format { get; set; } = CopyRollbackFormat;
        public List<PublishedFileRecord> Files { get; set; } = new();
        public List<PublishedDirectoryRecord> Directories { get; set; } = new();
    }

    private enum RollbackResult { Removed, Foreign, Blocked }
    private enum FileOwnership { Missing, Owned, Foreign, Blocked }
    private enum ParentStatus { Ok, Missing, Foreign, Blocked }

    private static string NormalizeRelativePath(string relativePath) => relativePath.Replace('\\', '/');

    private static PublishedFileRecord CaptureStagedFileRecord(string destination, string stagedSource, string target)
    {
        var snapshot = CopyPathIdentity.InspectNoFollow(stagedSource);
        using var stream = new FileStream(stagedSource, FileMode.Open, FileAccess.Read, FileShare.Read);
        string sha256 = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return new PublishedFileRecord
        {
            RelativePath = NormalizeRelativePath(Path.GetRelativePath(destination, target)),
            Identity = snapshot.Identity,
            Length = snapshot.Length,
            LastWriteStamp = snapshot.LastWriteStamp,
            Sha256 = sha256,
        };
    }

    private void WriteRollbackJournal(string journalDir, CopyRollbackJournal journal)
    {
        TestBeforeWriteCopyRollbackJournal?.Invoke(journalDir);
        Directory.CreateDirectory(journalDir);
        string json = JsonSerializer.Serialize(journal, JsonOpts);
        BundleContent.WriteAtomic(Path.Combine(journalDir, CopyRollbackFile), tmp => File.WriteAllText(tmp, json));
    }

    private bool TryWriteRollbackJournal(string journalDir, CopyRollbackJournal journal)
    {
        try
        {
            WriteRollbackJournal(journalDir, journal);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void RecoverFailedCopyRollbacks(string destination)
    {
        PathSnapshot rootSnap;
        try { rootSnap = CopyPathIdentity.InspectNoFollow(destination); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        if (!IsExistingDestinationDirectory(rootSnap, destination)) return;

        string[] candidates;
        try { candidates = Directory.GetDirectories(destination, OpenCopyStagingPrefix + "*"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
        Array.Sort(candidates, StringComparer.Ordinal);

        foreach (string journalDir in candidates)
        {
            PathSnapshot dirSnap, fileSnap;
            try
            {
                dirSnap = CopyPathIdentity.InspectNoFollow(journalDir);
                if (!dirSnap.Exists || dirSnap.IsReparsePoint || !dirSnap.IsDirectory) continue;
                fileSnap = CopyPathIdentity.InspectNoFollow(Path.Combine(journalDir, CopyRollbackFile));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (!fileSnap.Exists || fileSnap.IsReparsePoint || !fileSnap.IsRegularFile) continue;

            string journalPath = Path.Combine(journalDir, CopyRollbackFile);
            string lockPath = Path.Combine(journalDir, CopyRollbackLockFile);
            var lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                var lockedSnap = CopyPathIdentity.InspectNoFollow(journalPath);
                if (!lockedSnap.Exists) continue;
                if (lockedSnap.IsReparsePoint || !lockedSnap.IsRegularFile) continue;

                CopyRollbackJournal? journal;
                try { journal = JsonSerializer.Deserialize<CopyRollbackJournal>(File.ReadAllText(journalPath), JsonOpts); }
                catch (JsonException) { continue; }
                if (journal is null || journal.Format is not (1 or CopyRollbackFormat) || !AllJournalPathsValid(journal))
                    continue;

                TryDeleteDir(Path.Combine(journalDir, "bundle"));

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
                    TryWriteRollbackJournal(journalDir, new CopyRollbackJournal
                    {
                        Files = unresolvedFiles,
                        Directories = unresolvedDirs,
                    });
                    throw firstError ?? new IOException("Unable to finish rolling back the previous failed copy.");
                }
            }
            finally
            {
                lockStream.Dispose();
            }

            DeleteRecoveredJournalDirectory(journalDir, journalPath);
        }
    }

    private void DeleteRecoveredJournalDirectory(string journalDir, string journalPath)
    {
        if (Directory.EnumerateFileSystemEntries(journalDir, "rb-*").Any())
            throw new IOException($"Unresolved history copy files were preserved in '{journalDir}'.");

        foreach (string entry in Directory.EnumerateFileSystemEntries(journalDir))
        {
            if (SamePath(entry, journalPath)) continue;
            if (Directory.Exists(entry) && !CopyPathIdentity.InspectNoFollow(entry).IsReparsePoint)
            {
                ClearReadOnlyAttributesIfWindows(entry);
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                ClearReadOnlyFileIfWindows(entry);
                File.Delete(entry);
            }
        }
        ClearReadOnlyFileIfWindows(journalPath);
        File.Delete(journalPath);
        try
        {
            ClearReadOnlyFileIfWindows(journalDir);
            Directory.Delete(journalDir, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryWriteRollbackJournal(journalDir, new CopyRollbackJournal());
            throw;
        }
    }

    private static bool AllJournalPathsValid(CopyRollbackJournal journal)
        => journal.Files.All(f => TrySplitSafeRelativeSegments(f.RelativePath, out _)
            && (f.ParkedName is null || (f.ParkedName.StartsWith("rb-", StringComparison.Ordinal)
                && Guid.TryParseExact(f.ParkedName[3..], "N", out _))))
           && journal.Directories.All(d => TrySplitSafeRelativeSegments(d.RelativePath, out _));

    private static bool TrySplitSafeRelativeSegments(string relativePath, out string[] segments)
    {
        segments = [];
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
            return false;
        string[] parts = relativePath.Split(['/', '\\']);
        if (parts.Length == 0 || parts[0].StartsWith(OpenCopyStagingPrefix, PathStringComparison))
            return false;
        foreach (string part in parts)
        {
            if (string.IsNullOrEmpty(part) || part is "." or "..")
                return false;
        }
        segments = parts;
        return true;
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
            try { snap = CopyPathIdentity.InspectNoFollow(current); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                return ParentStatus.Blocked;
            }
            if (!snap.Exists) return ParentStatus.Missing;
            if (snap.IsReparsePoint || !snap.IsDirectory) return ParentStatus.Foreign;

            var known = knownDirectories.FirstOrDefault(d => string.Equals(d.RelativePath, currentRel, PathStringComparison));
            if (known?.Identity is { } expectedId && snap.Identity is { } actualId && actualId != expectedId)
                return ParentStatus.Foreign;
        }
        return ParentStatus.Ok;
    }

    private RollbackResult RollbackOwnedFile(
        string destination, string scratchDir, IReadOnlyList<PublishedDirectoryRecord> knownDirectories,
        PublishedFileRecord record, out Exception? error)
    {
        error = null;
        if (!TrySplitSafeRelativeSegments(record.RelativePath, out var segments))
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

        switch (InspectFileOwnership(fullPath, record, out error))
        {
            case FileOwnership.Missing: return RollbackResult.Removed;
            case FileOwnership.Foreign: return RollbackResult.Foreign;
            case FileOwnership.Blocked: return RollbackResult.Blocked;
        }

        string parkedName = "rb-" + Guid.NewGuid().ToString("N");
        string parked = Path.Combine(scratchDir, parkedName);
        try
        {
            TestBeforeCopyRollbackFile?.Invoke(fullPath);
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

        TestAfterCopyRollbackFileParked?.Invoke(fullPath);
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
        var initial = InspectFileOwnership(parkedPath, record, out error);
        if (initial != FileOwnership.Owned)
            return initial;

        return CopyPathIdentity.TryVerifyAndDeleteOwned(parkedPath, record, out error);
    }

    private static FileOwnership InspectFileOwnership(string path, PublishedFileRecord record, out Exception? error)
    {
        error = null;
        try
        {
            var before = CopyPathIdentity.InspectNoFollow(path);
            if (!before.Exists) return FileOwnership.Missing;
            if (!MatchesFileMetadata(before, record)) return FileOwnership.Foreign;

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length != record.Length) return FileOwnership.Foreign;
                string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                if (!string.Equals(sha, record.Sha256, StringComparison.Ordinal))
                    return FileOwnership.Foreign;
            }

            var after = CopyPathIdentity.InspectNoFollow(path);
            if (!after.Exists) return FileOwnership.Missing;
            return MatchesFileMetadata(after, record) ? FileOwnership.Owned : FileOwnership.Foreign;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileOwnership.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return FileOwnership.Blocked;
        }
    }

    private static bool MatchesFileMetadata(in PathSnapshot actual, PublishedFileRecord expected)
    {
        if (actual.IsReparsePoint || !actual.IsRegularFile) return false;
        if (expected.Identity is not { } expectedId || actual.Identity != expectedId)
            return false;
        return actual.Length == expected.Length && actual.LastWriteStamp == expected.LastWriteStamp;
    }

    private static RollbackResult RollbackOwnedDirectory(
        string destination, IReadOnlyList<PublishedDirectoryRecord> knownDirectories,
        PublishedDirectoryRecord dirRecord,
        IReadOnlyList<PublishedFileRecord> unresolvedFiles,
        IReadOnlyList<PublishedDirectoryRecord> unresolvedDirs,
        out Exception? error)
    {
        error = null;
        if (!TrySplitSafeRelativeSegments(dirRecord.RelativePath, out var segments))
            return RollbackResult.Foreign;

        switch (CheckContainedParents(destination, segments, knownDirectories, out error))
        {
            case ParentStatus.Missing: return RollbackResult.Removed;
            case ParentStatus.Foreign: return RollbackResult.Foreign;
            case ParentStatus.Blocked: return RollbackResult.Blocked;
        }

        string fullPath = Path.Combine(destination, Path.Combine(segments));
        PathSnapshot snap;
        try { snap = CopyPathIdentity.InspectNoFollow(fullPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex;
            return RollbackResult.Blocked;
        }
        if (!snap.Exists) return RollbackResult.Removed;
        if (snap.IsReparsePoint || !snap.IsDirectory) return RollbackResult.Foreign;
        if (dirRecord.Identity is { } expectedId && snap.Identity is { } actualId && actualId != expectedId)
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
            return RollbackResult.Foreign; // holds only concurrent / replaced entries owned elsewhere

        try
        {
            ClearReadOnlyFileIfWindows(fullPath);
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
        return unresolvedFiles.Any(f => f.RelativePath.StartsWith(prefix, PathStringComparison))
               || unresolvedDirs.Any(d => d.RelativePath.StartsWith(prefix, PathStringComparison));
    }

    private static unsafe partial class CopyPathIdentity
    {
        public static PathSnapshot InspectNoFollow(string path)
        {
            if (OperatingSystem.IsLinux()) return InspectLinux(path);
            if (OperatingSystem.IsMacOS()) return InspectMac(path);
            if (OperatingSystem.IsWindows()) return InspectWindows(path);
            return InspectFallback(path);
        }

        public static FileOwnership TryVerifyAndDeleteOwned(string path, PublishedFileRecord record, out Exception? error)
        {
            error = null;
            try
            {
                if (OperatingSystem.IsLinux()) return TryVerifyAndDeleteLinux(path, record, out error);
                if (OperatingSystem.IsMacOS()) return TryVerifyAndDeleteMac(path, record, out error);
                if (OperatingSystem.IsWindows()) return TryVerifyAndDeleteWindows(path, record, out error);
                error = new IOException($"Cannot exclude concurrent writes before deleting '{path}' on this platform.");
                return FileOwnership.Blocked;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return FileOwnership.Missing;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                error = ex;
                return FileOwnership.Blocked;
            }
        }

        private static bool VerifyStreamContent(SafeFileHandle handle, PublishedFileRecord record)
        {
            using var stream = new FileStream(handle, FileAccess.Read);
            if (stream.Length != record.Length)
                return false;
            string sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            return string.Equals(sha, record.Sha256, StringComparison.Ordinal);
        }

        // --- Linux: statx + open(O_NOFOLLOW) + fcntl(F_SETLEASE, F_RDLCK) --

        private const int AtFdCwd = -100;
        private const int AtSymlinkNoFollow = 0x100;
        private const int AtEmptyPath = 0x1000;
        private const uint StatxType = 0x0001u;
        private const uint StatxMtime = 0x0040u;
        private const uint StatxIno = 0x0100u;
        private const uint StatxSize = 0x0200u;
        private const int LinuxORdOnly = 0;
        private const int LinuxOCloExec = 0x80000;
        private const int LinuxFSetLease = 1024;
        private const int LinuxFRdLck = 0;
        private const int LinuxFUnlck = 2;

        private static int LinuxONoFollow
            => RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm
                ? 0x10000
                : 0x20000;

        [StructLayout(LayoutKind.Sequential)]
        private struct LinuxStatxTimestamp
        {
            public long Sec;
            public uint Nsec;
            public int Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct LinuxStatx
        {
            public uint Mask;
            public uint Blksize;
            public ulong Attributes;
            public uint Nlink;
            public uint Uid;
            public uint Gid;
            public ushort Mode;
            public ushort Spare0;
            public ulong Ino;
            public ulong Size;
            public ulong Blocks;
            public ulong AttributesMask;
            public LinuxStatxTimestamp Atime;
            public LinuxStatxTimestamp Btime;
            public LinuxStatxTimestamp Ctime;
            public LinuxStatxTimestamp Mtime;
            public uint RdevMajor;
            public uint RdevMinor;
            public uint DevMajor;
            public uint DevMinor;
            public ulong MntId;
            public uint DioMemAlign;
            public uint DioOffsetAlign;
            public fixed ulong Spare3[12];
        }

        [LibraryImport("libc", EntryPoint = "statx", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int LinuxStatxCall(int dirfd, string pathname, int flags, uint mask, out LinuxStatx buf);

        [LibraryImport("libc", EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int LinuxOpen(string pathname, int flags);

        [LibraryImport("libc", EntryPoint = "close", SetLastError = true)]
        private static partial int LinuxClose(int fd);

        [LibraryImport("libc", EntryPoint = "fcntl", SetLastError = true)]
        private static partial int LinuxFcntlInt(int fd, int cmd, int arg);

        private static PathSnapshot SnapshotFromLinuxStatx(in LinuxStatx stx)
        {
            ushort kind = (ushort)(stx.Mode & 0xF000);
            bool isLink = kind == 0xA000;
            bool isDir = kind == 0x4000;
            bool isReg = kind == 0x8000;
            ulong dev = ((ulong)stx.DevMajor << 32) | stx.DevMinor;
            FsObjectId? id = (stx.Mask & StatxIno) != 0 && stx.Ino != 0 ? new FsObjectId(dev, 0, stx.Ino) : null;
            long mtime = unchecked(stx.Mtime.Sec * 1_000_000_000L + stx.Mtime.Nsec);
            return new PathSnapshot(true, isReg, isDir, isLink, id, (long)stx.Size, mtime);
        }

        private static PathSnapshot InspectLinux(string path)
        {
            const uint want = StatxType | StatxIno | StatxSize | StatxMtime;
            if (LinuxStatxCall(AtFdCwd, path, AtSymlinkNoFollow, want, out var stx) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno is 2 or 20) return PathSnapshot.NotFound; // ENOENT, ENOTDIR
                if (errno is 1 or 13) throw new UnauthorizedAccessException($"Access denied inspecting '{path}' (errno {errno}).");
                throw new IOException($"Failed inspecting '{path}' (errno {errno}).");
            }
            return SnapshotFromLinuxStatx(stx);
        }

        private static FileOwnership TryVerifyAndDeleteLinux(string path, PublishedFileRecord record, out Exception? error)
        {
            error = null;
            int fd = LinuxOpen(path, LinuxORdOnly | LinuxONoFollow | LinuxOCloExec);
            if (fd < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno is 2 or 20) return FileOwnership.Missing; // ENOENT, ENOTDIR
                if (errno == 40) return FileOwnership.Foreign; // ELOOP (symlink)
                error = new IOException($"Failed opening '{path}' for verified delete (errno {errno}).");
                return FileOwnership.Blocked;
            }

            bool leaseHeld = false;
            try
            {
                // F_SETLEASE(F_RDLCK) succeeds only when no process holds a write fd on this inode,
                // and blocks new write opens while the lease is held.
                if (LinuxFcntlInt(fd, LinuxFSetLease, LinuxFRdLck) != 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    error = new IOException($"Cannot exclude concurrent writes before deleting '{path}' (errno {errno}).");
                    return FileOwnership.Blocked;
                }
                leaseHeld = true;

                const uint want = StatxType | StatxIno | StatxSize | StatxMtime;
                if (LinuxStatxCall(fd, "", AtEmptyPath, want, out var beforeStx) != 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    error = new IOException($"Failed inspecting open descriptor for '{path}' (errno {errno}).");
                    return FileOwnership.Blocked;
                }
                if (!MatchesFileMetadata(SnapshotFromLinuxStatx(beforeStx), record))
                    return FileOwnership.Foreign;

                using (var nonOwning = new SafeFileHandle((nint)fd, ownsHandle: false))
                {
                    if (!VerifyStreamContent(nonOwning, record))
                        return FileOwnership.Foreign;
                }

                if (LinuxStatxCall(fd, "", AtEmptyPath, want, out var afterStx) != 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    error = new IOException($"Failed re-inspecting open descriptor for '{path}' (errno {errno}).");
                    return FileOwnership.Blocked;
                }
                if (!MatchesFileMetadata(SnapshotFromLinuxStatx(afterStx), record))
                    return FileOwnership.Foreign;

                File.Delete(path);
                return FileOwnership.Owned;
            }
            finally
            {
                if (leaseHeld)
                    _ = LinuxFcntlInt(fd, LinuxFSetLease, LinuxFUnlck);
                _ = LinuxClose(fd);
            }
        }

        // --- macOS: getattrlist(..., FSOPT_NOFOLLOW) + proc_pidfdinfo ------

        private const string MacSystemLibrary = "/usr/lib/libSystem.B.dylib";
        private const ushort AttrBitMapCount = 5;
        private const uint AttrCmnDevId = 0x00000002u;
        private const uint AttrCmnObjType = 0x00000008u;
        private const uint AttrCmnFileId = 0x02000000u;
        private const uint FsOptNoFollow = 0x00000001u;
        private const int MacORdOnly = 0;
        private const int MacONoFollow = 0x0100;
        private const int MacOCloExec = 0x01000000;
        private const uint MacProcUidOnly = 4u;
        private const int MacProcPidListFds = 1;
        private const int MacProcPidFdVnodeInfo = 1;
        private const uint MacProxFdTypeVnode = 1u;
        private const uint MacFWrite = 0x0002u;

        [StructLayout(LayoutKind.Sequential)]
        private struct MacAttrList
        {
            public ushort BitmapCount;
            public ushort Reserved;
            public uint CommonAttr;
            public uint VolAttr;
            public uint DirAttr;
            public uint FileAttr;
            public uint ForkAttr;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        private struct MacAttrBuf
        {
            public uint Length;
            public int DevId;
            public uint ObjType;
            public ulong FileId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MacProcFdInfo
        {
            public int ProcFd;
            public uint ProcFdType;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MacProcFileInfo
        {
            public uint FiOpenFlags;
            public uint FiStatus;
            public long FiOffset;
            public int FiType;
            public uint FiGuardFlags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MacVinfoStat
        {
            public uint VstDev;
            public ushort VstMode;
            public ushort VstNlink;
            public ulong VstIno;
            public uint VstUid;
            public uint VstGid;
            public long VstAtime;
            public long VstAtimeNsec;
            public long VstMtime;
            public long VstMtimeNsec;
            public long VstCtime;
            public long VstCtimeNsec;
            public long VstBirthTime;
            public long VstBirthTimeNsec;
            public long VstSize;
            public long VstBlocks;
            public int VstBlkSize;
            public uint VstFlags;
            public uint VstGen;
            public uint VstRdev;
            public long VstQSpare0;
            public long VstQSpare1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MacVnodeInfo
        {
            public MacVinfoStat ViStat;
            public int ViType;
            public int ViPad;
            public int ViFsid0;
            public int ViFsid1;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MacVnodeFdInfo
        {
            public MacProcFileInfo Pfi;
            public MacVnodeInfo Pvi;
        }

        [LibraryImport(MacSystemLibrary, EntryPoint = "getattrlist", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int MacGetAttrList(string path, ref MacAttrList attrList, out MacAttrBuf attrBuf, nuint attrBufSize, uint options);

        [LibraryImport(MacSystemLibrary, EntryPoint = "fgetattrlist", SetLastError = true)]
        private static partial int MacFGetAttrList(int fd, ref MacAttrList attrList, out MacAttrBuf attrBuf, nuint attrBufSize, uint options);

        [LibraryImport(MacSystemLibrary, EntryPoint = "open", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
        private static partial int MacOpen(string path, int flags);

        [LibraryImport(MacSystemLibrary, EntryPoint = "close", SetLastError = true)]
        private static partial int MacClose(int fd);

        [LibraryImport(MacSystemLibrary, EntryPoint = "geteuid")]
        private static partial uint MacGetEuid();

        [LibraryImport(MacSystemLibrary, EntryPoint = "proc_listpids", SetLastError = true)]
        private static partial int MacProcListPids(uint type, uint typeinfo, int* buffer, int buffersize);

        [LibraryImport(MacSystemLibrary, EntryPoint = "proc_pidinfo", SetLastError = true)]
        private static partial int MacProcPidInfo(int pid, int flavor, ulong arg, void* buffer, int buffersize);

        [LibraryImport(MacSystemLibrary, EntryPoint = "proc_pidfdinfo", SetLastError = true)]
        private static partial int MacProcPidFdInfo(int pid, int fd, int flavor, out MacVnodeFdInfo buffer, int buffersize);

        private static PathSnapshot InspectMac(string path)
        {
            var list = new MacAttrList
            {
                BitmapCount = AttrBitMapCount,
                CommonAttr = AttrCmnDevId | AttrCmnObjType | AttrCmnFileId,
            };
            if (MacGetAttrList(path, ref list, out var buf, (nuint)sizeof(MacAttrBuf), FsOptNoFollow) != 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno is 2 or 20) return PathSnapshot.NotFound; // ENOENT, ENOTDIR
                if (errno is 1 or 13) throw new UnauthorizedAccessException($"Access denied inspecting '{path}' (errno {errno}).");
                throw new IOException($"Failed inspecting '{path}' (errno {errno}).");
            }
            // fsobj_type_t in <sys/vnode.h>: VREG = 1, VDIR = 2, VLNK = 5
            bool isReg = buf.ObjType == 1;
            bool isDir = buf.ObjType == 2;
            bool isLink = buf.ObjType == 5;
            FsObjectId? id = buf.FileId != 0 ? new FsObjectId((uint)buf.DevId, 0, buf.FileId) : null;
            long length = 0, mtime = 0;
            if (isReg)
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || fi.LinkTarget is not null) return new PathSnapshot(true, false, false, true, id, 0, 0);
                length = fi.Length;
                mtime = fi.LastWriteTimeUtc.Ticks;
            }
            return new PathSnapshot(true, isReg, isDir, isLink, id, length, mtime);
        }

        private static bool MacHasOpenWriteDescriptor(uint dev, ulong ino)
        {
            uint uid = MacGetEuid();
            int pidBytes = MacProcListPids(MacProcUidOnly, uid, null, 0);
            if (pidBytes <= 0)
                return true; // fail closed when process enumeration is unavailable

            int[] pids = new int[(pidBytes / sizeof(int)) + 32];
            fixed (int* pidPtr = pids)
            {
                int actualBytes = MacProcListPids(MacProcUidOnly, uid, pidPtr, pids.Length * sizeof(int));
                if (actualBytes <= 0)
                    return true;
                int pidCount = actualBytes / sizeof(int);
                for (int i = 0; i < pidCount; i++)
                {
                    int pid = pids[i];
                    if (pid <= 0) continue;
                    int fdBytes = MacProcPidInfo(pid, MacProcPidListFds, 0, null, 0);
                    if (fdBytes <= 0) continue;

                    var fds = new MacProcFdInfo[(fdBytes / sizeof(MacProcFdInfo)) + 16];
                    fixed (MacProcFdInfo* fdPtr = fds)
                    {
                        int actualFdBytes = MacProcPidInfo(pid, MacProcPidListFds, 0, fdPtr, fds.Length * sizeof(MacProcFdInfo));
                        if (actualFdBytes <= 0) continue;
                        int fdCount = actualFdBytes / sizeof(MacProcFdInfo);
                        for (int j = 0; j < fdCount; j++)
                        {
                            if (fds[j].ProcFdType != MacProxFdTypeVnode) continue;
                            int res = MacProcPidFdInfo(pid, fds[j].ProcFd, MacProcPidFdVnodeInfo, out var info, sizeof(MacVnodeFdInfo));
                            if (res != sizeof(MacVnodeFdInfo)) continue;
                            if ((info.Pfi.FiOpenFlags & MacFWrite) != 0
                                && info.Pvi.ViStat.VstDev == dev
                                && info.Pvi.ViStat.VstIno == ino)
                            {
                                return true;
                            }
                        }
                    }
                }
            }
            return false;
        }

        private static FileOwnership TryVerifyAndDeleteMac(string path, PublishedFileRecord record, out Exception? error)
        {
            error = null;
            int fd = MacOpen(path, MacORdOnly | MacONoFollow | MacOCloExec);
            if (fd < 0)
            {
                int errno = Marshal.GetLastPInvokeError();
                if (errno is 2 or 20) return FileOwnership.Missing;
                if (errno == 62) return FileOwnership.Foreign; // ELOOP
                error = new IOException($"Failed opening '{path}' for verified delete (errno {errno}).");
                return FileOwnership.Blocked;
            }

            try
            {
                var list = new MacAttrList
                {
                    BitmapCount = AttrBitMapCount,
                    CommonAttr = AttrCmnDevId | AttrCmnObjType | AttrCmnFileId,
                };
                if (MacFGetAttrList(fd, ref list, out var buf, (nuint)sizeof(MacAttrBuf), 0) != 0)
                {
                    int errno = Marshal.GetLastPInvokeError();
                    error = new IOException($"Failed inspecting open descriptor for '{path}' (errno {errno}).");
                    return FileOwnership.Blocked;
                }
                if (buf.ObjType != 1 || buf.FileId == 0)
                    return FileOwnership.Foreign;

                var id = new FsObjectId((uint)buf.DevId, 0, buf.FileId);
                if (record.Identity != id)
                    return FileOwnership.Foreign;

                using (var nonOwning = new SafeFileHandle((nint)fd, ownsHandle: false))
                {
                    if (File.GetLastWriteTimeUtc(nonOwning).Ticks != record.LastWriteStamp)
                        return FileOwnership.Foreign;
                    if (!VerifyStreamContent(nonOwning, record))
                        return FileOwnership.Foreign;
                    if (MacHasOpenWriteDescriptor((uint)buf.DevId, buf.FileId))
                    {
                        error = new IOException($"Cannot exclude concurrent writes before deleting '{path}'.");
                        return FileOwnership.Blocked;
                    }
                    if (File.GetLastWriteTimeUtc(nonOwning).Ticks != record.LastWriteStamp)
                        return FileOwnership.Foreign;
                    using var verifyLen = new FileStream(nonOwning, FileAccess.Read);
                    if (verifyLen.Length != record.Length)
                        return FileOwnership.Foreign;
                }

                File.Delete(path);
                return FileOwnership.Owned;
            }
            finally
            {
                _ = MacClose(fd);
            }
        }

        // --- Windows: CreateFileW(0, ..., BACKUP_SEMANTICS | OPEN_REPARSE_POINT)

        private const uint WinGenericRead = 0x80000000u;
        private const uint WinShareReadDelete = 0x00000001u | 0x00000004u;
        private const uint WinShareAll = 0x00000001u | 0x00000002u | 0x00000004u;
        private const uint WinOpenExisting = 3u;
        private const uint WinFlagOpenReparsePoint = 0x00200000u;
        private const uint WinFlagBackupAndReparse = 0x02000000u | WinFlagOpenReparsePoint;
        private const uint WinAttrDirectory = 0x00000010u;
        private const uint WinAttrReparsePoint = 0x00000400u;
        private const int WinFileIdInfoClass = 18;

        [StructLayout(LayoutKind.Sequential)]
        private struct WinByHandleFileInfo
        {
            public uint FileAttributes;
            public uint CreationTimeLow;
            public uint CreationTimeHigh;
            public uint LastAccessTimeLow;
            public uint LastAccessTimeHigh;
            public uint LastWriteTimeLow;
            public uint LastWriteTimeHigh;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct WinFileIdInfo
        {
            public ulong VolumeSerialNumber;
            public ulong IdLow;
            public ulong IdHigh;
        }

        [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
        private static partial SafeFileHandle WinCreateFile(
            string lpFileName, uint dwDesiredAccess, uint dwShareMode, nint lpSecurityAttributes,
            uint dwCreationDisposition, uint dwFlagsAndAttributes, nint hTemplateFile);

        [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool WinGetFileInfo(SafeFileHandle hFile, out WinByHandleFileInfo lpFileInformation);

        [LibraryImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static partial bool WinGetFileInfoEx(
            SafeFileHandle hFile, int fileInformationClass, out WinFileIdInfo lpFileInformation, uint dwBufferSize);

        private static PathSnapshot InspectWindowsHandle(SafeFileHandle handle, string path)
        {
            if (!WinGetFileInfo(handle, out var info))
            {
                int err = Marshal.GetLastPInvokeError();
                throw new IOException($"GetFileInformationByHandle failed for '{path}' (Win32 {err}).");
            }
            bool isReparse = (info.FileAttributes & WinAttrReparsePoint) != 0;
            bool isDir = !isReparse && (info.FileAttributes & WinAttrDirectory) != 0;
            bool isReg = !isReparse && !isDir;
            long size = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
            long mtime = ((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow;

            FsObjectId? id = null;
            if (WinGetFileInfoEx(handle, WinFileIdInfoClass, out var id128, (uint)sizeof(WinFileIdInfo))
                && (id128.IdHigh != 0 || id128.IdLow != 0))
            {
                id = new FsObjectId(id128.VolumeSerialNumber, id128.IdHigh, id128.IdLow);
            }
            else
            {
                ulong idx = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
                if (idx != 0) id = new FsObjectId(info.VolumeSerialNumber, 0, idx);
            }
            return new PathSnapshot(true, isReg, isDir, isReparse, id, size, mtime);
        }

        private static PathSnapshot InspectWindows(string path)
        {
            using var handle = WinCreateFile(path, 0, WinShareAll, nint.Zero, WinOpenExisting, WinFlagBackupAndReparse, nint.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err is 2 or 3) return PathSnapshot.NotFound; // ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND
                if (err == 5) throw new UnauthorizedAccessException($"Access denied inspecting '{path}' (Win32 {err}).");
                throw new IOException($"Failed inspecting '{path}' (Win32 {err}).");
            }
            return InspectWindowsHandle(handle, path);
        }

        private static FileOwnership TryVerifyAndDeleteWindows(string path, PublishedFileRecord record, out Exception? error)
        {
            error = null;
            // Opening without FILE_SHARE_WRITE fails with ERROR_SHARING_VIOLATION if any handle
            // already has write access, and blocks new write opens until this handle is closed.
            using var handle = WinCreateFile(
                path, WinGenericRead, WinShareReadDelete, nint.Zero, WinOpenExisting, WinFlagOpenReparsePoint, nint.Zero);
            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastPInvokeError();
                if (err is 2 or 3) return FileOwnership.Missing;
                error = new IOException($"Cannot exclude concurrent writes before deleting '{path}' (Win32 {err}).");
                return FileOwnership.Blocked;
            }

            var snap = InspectWindowsHandle(handle, path);
            if (!MatchesFileMetadata(snap, record))
                return FileOwnership.Foreign;

            bool addedRef = false;
            try
            {
                handle.DangerousAddRef(ref addedRef);
                using var nonOwning = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
                if (!VerifyStreamContent(nonOwning, record))
                    return FileOwnership.Foreign;
            }
            finally
            {
                if (addedRef)
                    handle.DangerousRelease();
            }

            ClearReadOnlyFileIfWindows(path);
            File.Delete(path);
            return FileOwnership.Owned;
        }

        private static PathSnapshot InspectFallback(string path)
        {
            var fi = new FileInfo(path);
            var di = new DirectoryInfo(path);
            if (fi.LinkTarget is not null || di.LinkTarget is not null)
                return new PathSnapshot(true, false, false, true, null, 0, 0);
            if (di.Exists)
            {
                bool reparse = (di.Attributes & FileAttributes.ReparsePoint) != 0;
                return new PathSnapshot(true, false, !reparse, reparse, null, 0, 0);
            }
            if (fi.Exists)
            {
                bool reparse = (fi.Attributes & FileAttributes.ReparsePoint) != 0;
                return new PathSnapshot(true, !reparse, false, reparse, null, fi.Length, fi.LastWriteTimeUtc.Ticks);
            }
            return PathSnapshot.NotFound;
        }
    }

    private static Node? Find(HistoryDoc doc, string? id)
        => id is null ? null : doc.Versions.FirstOrDefault(v => v.Id == id);

    private static ProjectVersion ToVersion(Node n)
        => new(n.Id, n.Parent, n.CreatedAt, n.Label, n.Note, n.Starred, n.AppVersion, n.ProjectFormat, n.AddedBytes,
               CanOpen: n.ProjectFormat <= ProjectService.CurrentFormatVersion) { Changes = n.Changes };

    // --- change summaries --------------------------------------------------

    // What `files` + `binaries` (a version's content; `manifest` its project.json bytes)
    // changed against `parent`. Null if a manifest can't be read.
    private static VersionChanges? Changes(string bundleDir, Node? parent, IReadOnlyDictionary<string, string> files,
                                           IReadOnlyCollection<string> binaries, byte[]? manifest)
    {
        try
        {
            manifest ??= files.TryGetValue(ProjectService.ManifestName, out var h) ? ReadObject(bundleDir, h) : null;
            if (manifest is null) return null;
            var after = JsonNode.Parse(manifest);
            if (parent is null) return VersionDiff.First(after);
            var before = parent.Files.TryGetValue(ProjectService.ManifestName, out var ph) && ReadObject(bundleDir, ph) is { } pb
                ? JsonNode.Parse(pb) : null;
            if (before is null) return null;
            var changedFiles = files.Keys.Union(parent.Files.Keys)
                .Where(f => f != ProjectService.ManifestName
                            && files.GetValueOrDefault(f) != parent.Files.GetValueOrDefault(f));
            var known = parent.Binaries.ToHashSet(StringComparer.Ordinal);
            int newAudio = binaries.Count(b => b.StartsWith(BundleContent.SamplesDir + "/", StringComparison.Ordinal) && !known.Contains(b));
            return VersionDiff.Compare(before, after, changedFiles, newAudio);
        }
        catch (Exception e) when (e is JsonException or IOException or InvalidOperationException) { return null; }
    }

    // Versions recorded before change summaries existed get one now (once: it is stored).
    private static void Backfill(string bundleDir, HistoryDoc doc)
    {
        bool any = false;
        foreach (var n in doc.Versions.Where(v => v.Changes is null))
        {
            n.Changes = Changes(bundleDir, Find(doc, n.Parent), n.Files, n.Binaries, manifest: null);
            any |= n.Changes is not null;
        }
        if (!any) return;
        try { Store(bundleDir, doc); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* read-only: work it out again next time */ }
    }

    private static string NewId(HistoryDoc doc)
    {
        string id;
        do id = $"v-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(2)).ToLowerInvariant()}";
        while (doc.Versions.Any(v => v.Id == id));
        return id;
    }

    private static long FileSize(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (IOException) { return 0; }
    }

    private static long DirSize(string dir)
        => Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(FileSize);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch { /* in use or read-only: the next collect retries */ }
    }

    [GeneratedRegex(@"^(samples/[0-9a-f]{32}\.wav|plugin-states/[0-9a-f]{32}\.bin)$")]
    private static partial Regex ContentNamedRx();
}
