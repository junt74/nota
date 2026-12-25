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
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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
            if (SamePath(fromBundle, toBundle))
                throw new ProjectHistoryException("Choose a new name for the copy.");
            if (DestinationHasEntries(toBundle))
                throw new ProjectHistoryException("Choose a new name for the copy.");

            // Stage inside an existing directory so no writes to its parent are needed.
            // A new destination can still be published with a single same-volume move.
            toBundle = Path.TrimEndingDirectorySeparator(Path.GetFullPath(toBundle));
            bool existing = Directory.Exists(toBundle);
            string container = existing ? toBundle : Path.GetDirectoryName(toBundle)
                ?? throw new ProjectHistoryException("Choose a new name for the copy.");
            string stagingRoot = Path.Combine(container, OpenCopyStagingPrefix + Guid.NewGuid().ToString("N"));
            string staging = Path.Combine(stagingRoot, "bundle");
            if (OperatingSystem.IsWindows())
                Directory.CreateDirectory(stagingRoot);
            else
                Directory.CreateDirectory(stagingRoot, PrivateStagingMode);

            bool DestinationHasOtherEntries() =>
                Directory.Exists(toBundle) && Directory.EnumerateFileSystemEntries(toBundle)
                    .Any(entry => !string.Equals(entry, stagingRoot, StringComparison.Ordinal));

            try
            {
                Directory.CreateDirectory(staging);
                CopyToCore(fromBundle, staging, TestFailPoint);
                FailIf(HistoryCopyFailPoint.BeforeCheckout);
                CheckoutCore(staging, versionId);
                FailIf(HistoryCopyFailPoint.BeforePublish);

                if (existing && !DestinationHasOtherEntries())
                    TestAfterEmptyDestinationCheck?.Invoke(toBundle);
                if (DestinationHasOtherEntries() || (!existing && Path.Exists(toBundle)))
                    throw new ProjectHistoryException("Choose a new name for the copy.");

                if (existing)
                    PublishIntoExistingDirectory(staging, toBundle);
                else
                {
                    try { Directory.Move(staging, toBundle); }
                    catch (IOException) when (Path.Exists(toBundle))
                    {
                        throw new ProjectHistoryException("Choose a new name for the copy.");
                    }
                }
            }
            catch
            {
                if (TestAfterEmptyDestinationCheck is { } plant && Directory.Exists(toBundle)
                    && !DestinationHasOtherEntries())
                    plant(toBundle);
                throw;
            }
            finally
            {
                TryDeleteDir(stagingRoot);
            }
        }
    }

    private void PublishIntoExistingDirectory(string staging, string destination)
    {
        var directories = new List<string>();
        var files = new List<(string Published, string Staged)>();
        string manifest = Path.Combine(staging, ProjectService.ManifestName);
        try
        {
            PublishDirectory(staging, destination);
            // Readers can open the bundle once the manifest is present.
            TestBeforeCopyManifestPublish?.Invoke(destination);
            PublishFile(manifest, Path.Combine(destination, ProjectService.ManifestName));
        }
        catch
        {
            // Move only files this attempt published back to staging. Remove directories
            // non-recursively so concurrent additions keep their contents and location.
            for (int index = files.Count - 1; index >= 0; index--)
            {
                var (published, staged) = files[index];
                try { File.Move(published, staged); }
                catch (IOException) { /* best-effort rollback */ }
                catch (UnauthorizedAccessException) { /* best-effort rollback */ }
            }
            for (int index = directories.Count - 1; index >= 0; index--)
            {
                try { Directory.Delete(directories[index], recursive: false); }
                catch (IOException) { /* may contain concurrent additions */ }
                catch (UnauthorizedAccessException) { /* best-effort rollback */ }
            }
            throw;
        }

        void PublishDirectory(string source, string target)
        {
            foreach (string directory in Directory.GetDirectories(source))
            {
                string child = Path.Combine(target, Path.GetFileName(directory));
                if (Path.Exists(child))
                    throw new ProjectHistoryException("Choose a new name for the copy.");
                Directory.CreateDirectory(child);
                directories.Add(child);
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
            File.Move(source, target, overwrite: false);
            files.Add((target, source));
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

    private static bool DestinationHasEntries(string bundleDir)
        => Directory.Exists(bundleDir) && Directory.EnumerateFileSystemEntries(bundleDir).Any();

    private static bool SamePath(string a, string b)
        => string.Equals(Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                         OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

    private static void TryDeleteDir(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { /* best-effort */ }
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
