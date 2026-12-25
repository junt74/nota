// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// REL-003: project-state comparison for reliability tests (#1378, #1037 and later
// save/restore/undo checks). Categorizes intentional differences in timbre, MIDI
// assignments, assets, routing, notes, automation, tempo and loop, while ignoring
// identity / presentation noise that would otherwise false-positive identical state.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Nota.Infrastructure;

/// <summary>Categories of musical / project state REL tests care about.</summary>
public enum ProjectStateCategory
{
    Timbre,
    MidiAssignments,
    Assets,
    Routing,
    Notes,
    Automation,
    Tempo,
    Loop,
}

/// <summary>One categorized difference between two project states.</summary>
public sealed record ProjectStateDiff(ProjectStateCategory Category, string Path, string Detail);

/// <summary>Result of comparing two project states.</summary>
public sealed class ProjectStateComparison
{
    public ProjectStateComparison(IReadOnlyList<ProjectStateDiff> diffs)
        => Diffs = diffs ?? Array.Empty<ProjectStateDiff>();

    public IReadOnlyList<ProjectStateDiff> Diffs { get; }
    public bool IsIdentical => Diffs.Count == 0;
    public bool Has(ProjectStateCategory category) => Diffs.Any(d => d.Category == category);
    public IReadOnlyList<ProjectStateCategory> Categories
        => Diffs.Select(d => d.Category).Distinct().OrderBy(c => c).ToArray();
}

/// <summary>
/// Compares two Nota project states (manifest + optional midimap / controlleroverrides
/// sidecars + optional binary content hashes) and reports differences by
/// <see cref="ProjectStateCategory"/>.
/// </summary>
/// <remarks>
/// <para><b>Array comparison policy</b></para>
/// <list type="bullet">
/// <item>
/// <b>Ordered / positional</b> (index matters): <c>tracks</c>, <c>midiClips</c>,
/// <c>audioClips</c>, <c>notes</c>, <c>points</c>, <c>params</c>, <c>sends</c>,
/// <c>sessionSlots</c>, <c>takes</c>, <c>scenes</c>, and any other array not listed
/// as unordered. Null / false / empty-object slots keep their index so
/// <c>[null, note]</c> ≠ <c>[note, null]</c>.
/// </item>
/// <item>
/// <b>Unordered / set-like</b> (matched by stable identity, not index):
/// <c>automation</c>, <c>masterVolumeAutomation</c>, <c>midiInputs</c>,
/// <c>midiFromTracks</c>, <c>modulators</c>, <c>cvLinks</c>, <c>controllers</c>,
/// <c>nestedSidechains</c>, <c>nestedCcRoutes</c>, <c>sections</c>,
/// <c>midiOutputRoles</c>, <c>voiceSamples</c>, <c>wavetables</c>, and the
/// <c>midimap.json</c> mapping list. Reordering alone is not a difference.
/// </item>
/// <item>
/// <b>Object properties</b>: missing ↔ empty array / <c>false</c> / empty object
/// still count as equal (forward-compat defaults), independent of array policy.
/// </item>
/// </list>
/// </remarks>
public static class ProjectStateComparer
{
    /// <summary>Float equality used for beats, BPM, gains and parameter values.</summary>
    public const double FloatEpsilon = 1e-5;

    /// <summary><see cref="Nota.Engine.AutomationTarget.Tempo"/> — read from lane JSON, not path text.</summary>
    private const int AutomationTargetTempo = 6;

    // Top-level / track members stripped before comparison (identity, UI chrome, runtime noise).
    private static readonly HashSet<string> IgnoredKeys = new(StringComparer.Ordinal)
    {
        "uid",            // project identity (specs/124); not musical state
        "app",            // writer label
        "formatVersion",  // migrations may bump without changing content meaning when both load
        "extra",          // unknown members preserved for forward-compat; not asserted here
        "colorIndex",     // presentation
        "color",
        "name",           // track/clip display names — renames are not a state category here
        "folded",         // UI strip state
        "pianoFold",
        "editLink",
        "armed",          // live session arming
        "monitor",
        "muteBeforeSolo",
        "cue",
        "tempoClamped",   // one-shot migration flag, never written back
        "clipSourceId",   // session-local id
        "source",         // optional absolute provenance path (specs/092); differs across machines
        "preview",        // plugin window JPEG path; presentation
    };

    /// <summary>Compare two in-memory manifests (and optional MIDI maps / blob hashes).</summary>
    public static ProjectStateComparison Compare(
        JsonNode? leftManifest,
        JsonNode? rightManifest,
        JsonNode? leftMidiMap = null,
        JsonNode? rightMidiMap = null,
        IReadOnlyDictionary<string, string>? leftBlobHashes = null,
        IReadOnlyDictionary<string, string>? rightBlobHashes = null)
    {
        var diffs = new List<ProjectStateDiff>();
        var left = Canonicalize(leftManifest?.DeepClone());
        var right = Canonicalize(rightManifest?.DeepClone());

        CompareNode(left, right, "$", diffs, leftBlobHashes, rightBlobHashes);
        CompareMidiMap(leftMidiMap, rightMidiMap, diffs);
        CompareBlobMultisets(leftBlobHashes, rightBlobHashes, diffs);
        return new ProjectStateComparison(diffs);
    }

    /// <summary>
    /// Compare the multiset of sample/plugin-state contents so a same-path byte change
    /// (or an unreferenced blob change) is still reported as Assets — even when the
    /// content-addressed filename was left unchanged.
    /// </summary>
    private static void CompareBlobMultisets(
        IReadOnlyDictionary<string, string>? leftBlobs,
        IReadOnlyDictionary<string, string>? rightBlobs,
        List<ProjectStateDiff> diffs)
    {
        if (leftBlobs is null || rightBlobs is null) return;
        static List<string> Bag(IReadOnlyDictionary<string, string> map)
            => map.Values.OrderBy(v => v, StringComparer.Ordinal).ToList();
        var L = Bag(leftBlobs);
        var R = Bag(rightBlobs);
        if (L.SequenceEqual(R)) return;
        // Already reported a path-level asset/timbre blob diff? Still add a summary if bags differ.
        if (diffs.Any(d => d.Category is ProjectStateCategory.Assets or ProjectStateCategory.Timbre
                           && d.Detail.Contains("blob content", StringComparison.Ordinal)))
            return;
        diffs.Add(new ProjectStateDiff(
            ProjectStateCategory.Assets,
            "$.samples|plugin-states",
            $"blob content multiset differs (left={L.Count}, right={R.Count})"));
    }

    /// <summary>Compare two on-disk <c>.nota</c> bundle directories (manifest + midimap +
    /// controlleroverrides + samples/plugin-states).</summary>
    public static ProjectStateComparison CompareBundles(string leftDir, string rightDir)
    {
        if (leftDir is null) throw new ArgumentNullException(nameof(leftDir));
        if (rightDir is null) throw new ArgumentNullException(nameof(rightDir));

        // midimap.json is optional (absent = empty mapping list); project.json is required.
        JsonNode? LoadMidiMap(string dir)
        {
            string path = Path.Combine(dir, "midimap.json");
            if (!File.Exists(path)) return null;
            return JsonNode.Parse(File.ReadAllText(path));
        }

        var comparison = Compare(
            LoadRequiredManifest(leftDir),
            LoadRequiredManifest(rightDir),
            LoadMidiMap(leftDir),
            LoadMidiMap(rightDir),
            HashBlobs(leftDir),
            HashBlobs(rightDir));

        // controlleroverrides.json: absent ≠ empty captured copy (#1101 / REL-006).
        var diffs = comparison.Diffs.ToList();
        CompareControllerOverrides(
            TryLoadJson(Path.Combine(leftDir, "controlleroverrides.json")),
            TryLoadJson(Path.Combine(rightDir, "controlleroverrides.json")),
            diffs);
        return new ProjectStateComparison(diffs);
    }

    private static JsonNode? TryLoadJson(string path)
    {
        if (!File.Exists(path)) return null;
        try { return JsonNode.Parse(File.ReadAllText(path)); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Load <c>project.json</c> or throw naming the missing path (never treat absence as empty).</summary>
    public static JsonNode LoadRequiredManifest(string bundleDir)
    {
        if (bundleDir is null) throw new ArgumentNullException(nameof(bundleDir));
        string path = Path.Combine(bundleDir, ProjectService.ManifestName);
        if (!File.Exists(path))
            throw new FileNotFoundException(
                $"Project manifest is required for comparison but was not found: {path}", path);
        return JsonNode.Parse(File.ReadAllText(path))
               ?? throw new InvalidDataException($"Empty or invalid project.json: {path}");
    }

    /// <summary>SHA-256 hex of every file under <c>samples/</c> and <c>plugin-states/</c>, keyed by bundle-relative path.</summary>
    public static Dictionary<string, string> HashBlobs(string bundleDir)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string sub in new[] { "samples", "plugin-states" })
        {
            string root = Path.Combine(bundleDir, sub);
            if (!Directory.Exists(root)) continue;
            foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(bundleDir, file).Replace('\\', '/');
                map[rel] = HashFile(file);
            }
        }
        return map;
    }

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    // ---- MIDI map ----------------------------------------------------------

    private static void CompareMidiMap(JsonNode? left, JsonNode? right, List<ProjectStateDiff> diffs)
    {
        string L = CanonicalMidiMap(left);
        string R = CanonicalMidiMap(right);
        if (L == R) return;
        diffs.Add(new ProjectStateDiff(
            ProjectStateCategory.MidiAssignments,
            "$.midimap",
            L.Length == 0 ? "mapping list added"
            : R.Length == 0 ? "mapping list removed"
            : "MIDI Learn assignments differ"));
    }

    // ---- Controller overrides (#1101) --------------------------------------
    // Absent file = never captured (inherit globals). Present file — including
    // empty with "global": true — is a project copy. Those must not compare equal.

    private static void CompareControllerOverrides(JsonNode? left, JsonNode? right, List<ProjectStateDiff> diffs)
    {
        bool leftPresent = left is not null;
        bool rightPresent = right is not null;
        if (!leftPresent && !rightPresent) return;
        if (leftPresent != rightPresent)
        {
            diffs.Add(new ProjectStateDiff(
                ProjectStateCategory.MidiAssignments,
                "$.controlleroverrides",
                leftPresent ? "controller overrides removed (project copy → unset)"
                            : "controller overrides added (unset → project copy)"));
            return;
        }

        string L = CanonicalControllerOverrides(left);
        string R = CanonicalControllerOverrides(right);
        if (L == R) return;
        diffs.Add(new ProjectStateDiff(
            ProjectStateCategory.MidiAssignments,
            "$.controlleroverrides",
            "controller override assignments differ"));
    }

    private static string CanonicalControllerOverrides(JsonNode? node)
    {
        if (node is not JsonObject obj) return "";
        bool global = obj["global"]?.GetValue<bool>() ?? false;
        static string TargetKey(JsonNode? t)
        {
            if (t is not JsonObject o) return "";
            return string.Join('|',
                o["kind"]?.ToJsonString() ?? "",
                o["track"]?.ToJsonString() ?? "-1",
                o["param"]?.ToJsonString() ?? "-1",
                o["device"]?.ToJsonString() ?? "-1",
                o["sub"]?.ToJsonString() ?? "-1");
        }
        var unbinds = new List<string>();
        if (obj["unbind"] is JsonArray ua)
            foreach (var u in ua) unbinds.Add(TargetKey(u));
        unbinds.Sort(StringComparer.Ordinal);
        var pins = new List<string>();
        if (obj["pin"] is JsonArray pa)
        {
            foreach (var p in pa)
            {
                if (p is not JsonObject po) continue;
                pins.Add(string.Join('|',
                    po["profile"]?.GetValue<string>() ?? "",
                    po["control"]?.GetValue<string>() ?? "",
                    TargetKey(po["target"])));
            }
        }
        pins.Sort(StringComparer.Ordinal);
        return $"g={(global ? 1 : 0)};u={string.Join(',', unbinds)};p={string.Join(',', pins)}";
    }

    // Sort mappings by a stable key so list order does not false-positive.
    private static string CanonicalMidiMap(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0) return "";
        var keys = new List<string>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject o) { keys.Add(item?.ToJsonString() ?? ""); continue; }
            var clone = (JsonObject)o.DeepClone()!;
            // Drop display-only fields that do not change the binding.
            clone.Remove("displayName");
            keys.Add(StableObjectKey(clone));
        }
        keys.Sort(StringComparer.Ordinal);
        return string.Join("\n", keys);
    }

    // ---- tree walk ---------------------------------------------------------

    private static void CompareNode(
        JsonNode? left,
        JsonNode? right,
        string path,
        List<ProjectStateDiff> diffs,
        IReadOnlyDictionary<string, string>? leftBlobs,
        IReadOnlyDictionary<string, string>? rightBlobs,
        ProjectStateCategory? categoryOverride = null)
    {
        left = Nullish(left);
        right = Nullish(right);
        if (SameScalar(left, right)) return;

        // Compare individual lanes even when canonicalization removed the last
        // lane, its empty master, or the entire empty manifest.
        if (left is null || right is null)
        {
            if ((left ?? right) is JsonArray && IsAutomationArray(path))
            {
                left ??= new JsonArray();
                right ??= new JsonArray();
            }
            else if ((left ?? right) is JsonObject && path is "$" or "$.master")
            {
                left ??= new JsonObject();
                right ??= new JsonObject();
            }
        }

        ProjectStateCategory Cat() => categoryOverride ?? CategoryForPath(path);

        if (left is null || right is null)
        {
            AddDiff(diffs, Cat(), path,
                left is null ? "value appeared" : "value disappeared");
            return;
        }

        if (left is JsonObject lo && right is JsonObject ro)
        {
            var keys = lo.Select(kv => kv.Key)
                .Union(ro.Select(kv => kv.Key), StringComparer.Ordinal)
                .Where(k => !IgnoredKeys.Contains(k))
                .OrderBy(k => k, StringComparer.Ordinal);
            foreach (string key in keys)
            {
                string child = path + "." + key;
                // Blob path references: compare content when hashes are available.
                if (IsBlobPathKey(key)
                    && TryCompareBlobRef(lo[key], ro[key], child, CategoryForBlobKey(path, key), diffs, leftBlobs, rightBlobs))
                    continue;
                CompareNode(lo[key], ro[key], child, diffs, leftBlobs, rightBlobs, categoryOverride);
            }
            return;
        }

        if (left is JsonArray la && right is JsonArray ra)
        {
            if (IsUnorderedObjectArray(path))
            {
                CompareUnorderedObjects(la, ra, path, diffs, leftBlobs, rightBlobs);
                return;
            }

            int n = Math.Max(la.Count, ra.Count);
            for (int i = 0; i < n; i++)
            {
                CompareNode(
                    i < la.Count ? la[i] : null,
                    i < ra.Count ? ra[i] : null,
                    $"{path}[{i}]",
                    diffs, leftBlobs, rightBlobs, categoryOverride);
            }
            return;
        }

        // Scalar mismatch (or type mismatch).
        AddDiff(diffs, Cat(), path, $"'{Fmt(left)}' → '{Fmt(right)}'");
    }

    private static bool TryCompareBlobRef(
        JsonNode? left,
        JsonNode? right,
        string path,
        ProjectStateCategory category,
        List<ProjectStateDiff> diffs,
        IReadOnlyDictionary<string, string>? leftBlobs,
        IReadOnlyDictionary<string, string>? rightBlobs)
    {
        string? lp = left?.GetValue<string>();
        string? rp = right?.GetValue<string>();
        if (string.IsNullOrEmpty(lp) && string.IsNullOrEmpty(rp)) return true;
        if (string.IsNullOrEmpty(lp) || string.IsNullOrEmpty(rp))
        {
            AddDiff(diffs, category, path,
                string.IsNullOrEmpty(lp) ? "blob reference appeared" : "blob reference disappeared");
            return true;
        }

        // Prefer content hash so sample-N.wav vs <hash>.wav does not false-positive.
        string? lh = ResolveBlobHash(lp, leftBlobs);
        string? rh = ResolveBlobHash(rp, rightBlobs);
        if (lh is not null && rh is not null)
        {
            if (!string.Equals(lh, rh, StringComparison.Ordinal))
                AddDiff(diffs, category, path, $"blob content {lh[..8]}… → {rh[..8]}…");
            return true;
        }

        // Fall back to normalized path (content-hash filenames already stable).
        if (!string.Equals(NormalizeBlobPath(lp), NormalizeBlobPath(rp), StringComparison.Ordinal))
            AddDiff(diffs, category, path, $"'{lp}' → '{rp}'");
        return true;
    }

    /// <summary>Instrument/device state blobs are timbre; audio samples and freeze renders are assets.</summary>
    private static ProjectStateCategory CategoryForBlobKey(string parentPath, string key)
    {
        if (key is "state")
        {
            if (parentPath.Contains(".instrument", StringComparison.Ordinal)
                || parentPath.Contains(".devices", StringComparison.Ordinal)
                || parentPath.Contains(".midiEffects", StringComparison.Ordinal)
                || parentPath.Contains(".master", StringComparison.Ordinal))
                return ProjectStateCategory.Timbre;
        }
        return ProjectStateCategory.Assets;
    }

    private static string? ResolveBlobHash(string relativePath, IReadOnlyDictionary<string, string>? blobs)
    {
        string key = relativePath.Replace('\\', '/');
        if (blobs is not null)
        {
            if (blobs.TryGetValue(key, out var h)) return h;
            // Session rename: same filename under a different folder entry.
            string file = Path.GetFileName(key);
            foreach (var kv in blobs)
                if (string.Equals(Path.GetFileName(kv.Key), file, StringComparison.Ordinal))
                    return kv.Value;
            return null;
        }
        // Manifest-only compare: a content-addressed filename is treated as the hash.
        string name = Path.GetFileNameWithoutExtension(key);
        return name.Length == 32 && name.All(Uri.IsHexDigit) ? name : null;
    }

    private static string NormalizeBlobPath(string path) => path.Replace('\\', '/');

    private static bool IsBlobPathKey(string key) =>
        key is "sample" or "state" or "frozenState";

    // Set-like arrays: matched by stable identity fields, not by index (see class remarks).
    private static bool IsUnorderedObjectArray(string path)
    {
        string leaf = ArrayLeaf(path);
        return leaf is "automation" or "midiInputs" or "midiFromTracks"
            or "modulators" or "cvLinks" or "controllers" or "nestedSidechains"
            or "nestedCcRoutes" or "masterVolumeAutomation" or "sections"
            or "midiOutputRoles" or "voiceSamples" or "wavetables";
    }

    private static bool IsAutomationArray(string path)
    {
        string leaf = ArrayLeaf(path);
        return leaf is "automation" or "masterVolumeAutomation";
    }

    private static string ArrayLeaf(string path)
    {
        string leaf = path.Split('.').LastOrDefault() ?? "";
        int bracket = leaf.IndexOf('[');
        if (bracket >= 0) leaf = leaf[..bracket];
        int brace = leaf.IndexOf('{');
        if (brace >= 0) leaf = leaf[..brace];
        return leaf;
    }

    private static void CompareUnorderedObjects(
        JsonArray left,
        JsonArray right,
        string path,
        List<ProjectStateDiff> diffs,
        IReadOnlyDictionary<string, string>? leftBlobs,
        IReadOnlyDictionary<string, string>? rightBlobs)
    {
        bool automation = IsAutomationArray(path);
        var leftMap = IndexByStableKey(left);
        var rightMap = IndexByStableKey(right);
        foreach (var key in leftMap.Keys.Union(rightMap.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            leftMap.TryGetValue(key, out var l);
            rightMap.TryGetValue(key, out var r);
            // Tempo vs other automation: read the lane's target field (AutomationTarget.Tempo = 6),
            // never substring-search the alphabetically sorted stable key.
            ProjectStateCategory? laneCat = null;
            if (automation)
                laneCat = AutomationLaneCategory(l as JsonObject ?? r as JsonObject);
            CompareNode(l, r, $"{path}{{{key}}}", diffs, leftBlobs, rightBlobs, laneCat);
        }
    }

    /// <summary>Category for one automation lane from its <c>target</c> value; null if unknown.</summary>
    private static ProjectStateCategory? AutomationLaneCategory(JsonObject? lane)
    {
        if (lane is null) return ProjectStateCategory.Automation;
        if (lane.TryGetPropertyValue("target", out var t) && t is JsonValue v)
        {
            if (v.TryGetValue(out int ti) && ti == AutomationTargetTempo)
                return ProjectStateCategory.Tempo;
            if (v.TryGetValue(out double td) && (int)td == AutomationTargetTempo)
                return ProjectStateCategory.Tempo;
        }
        // masterVolumeAutomation points have no target — they are volume automation.
        return ProjectStateCategory.Automation;
    }

    private static Dictionary<string, JsonNode?> IndexByStableKey(JsonArray arr)
    {
        var map = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        int i = 0;
        foreach (var item in arr)
        {
            string key = item is JsonObject o ? StableObjectKey(IdentityFields(o)) : $"#{i}";
            // Disambiguate duplicates.
            string unique = key;
            int n = 1;
            while (map.ContainsKey(unique)) unique = key + "#" + n++;
            map[unique] = item;
            i++;
        }
        return map;
    }

    private static JsonObject IdentityFields(JsonObject o)
    {
        // Prefer stable identity fields; fall back to a reduced clone without points/params.
        var id = new JsonObject();
        foreach (string k in new[]
                 {
                     "target", "deviceIndex", "paramIndex", "pluginParamId", "chain", "slot",
                     "ctl", "uid", "id", "kind", "source", "sourceKind", "osc", "voice",
                     "host", "index", "destDevice", "param",
                 })
        {
            if (o.TryGetPropertyValue(k, out var v) && v is not null)
                id[k] = v.DeepClone();
        }
        if (id.Count > 0) return id;
        // Points-only arrays (masterVolumeAutomation): key by first beat.
        if (o.TryGetPropertyValue("beat", out var beat) && beat is not null)
            id["beat"] = beat.DeepClone();
        return id.Count > 0 ? id : (JsonObject)o.DeepClone()!;
    }

    private static string StableObjectKey(JsonObject o)
    {
        var parts = o.OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => kv.Key + "=" + (kv.Value?.ToJsonString() ?? "null"));
        return string.Join(";", parts);
    }

    // ---- categorization ----------------------------------------------------

    private static ProjectStateCategory CategoryForPath(string path)
    {
        // Midi map handled separately.
        if (path.Contains(".midimap", StringComparison.Ordinal)) return ProjectStateCategory.MidiAssignments;

        // Transport tempo / meter (lane-level Tempo uses categoryOverride from AutomationLaneCategory).
        if (ContainsSegment(path, "bpm")
            || path.Contains("timeSig", StringComparison.Ordinal)
            || path.Contains("meterMarkers", StringComparison.Ordinal))
            return ProjectStateCategory.Tempo;

        if (ContainsSegment(path, "loopOn")
            || ContainsSegment(path, "loopStart")
            || ContainsSegment(path, "loopEnd")
            || ContainsSegment(path, "loop")
            || ContainsSegment(path, "loopTiming")
            || ContainsSegment(path, "warpPlayStart")
            || ContainsSegment(path, "warpPlayEnd"))
            return ProjectStateCategory.Loop;

        if (ContainsSegment(path, "midiClips")
            || ContainsSegment(path, "notes")
            || (ContainsSegment(path, "sessionSlots") && (ContainsSegment(path, "notes") || path.EndsWith(".lengthBeats", StringComparison.Ordinal))))
            return ProjectStateCategory.Notes;

        if (ContainsSegment(path, "automation")
            || ContainsSegment(path, "masterVolumeAutomation")
            || ContainsSegment(path, "volumeEnvelope")
            || ContainsSegment(path, "panEnvelope")
            || ContainsSegment(path, "velocityEnvelope")
            || ContainsSegment(path, "controllers")
            || ContainsSegment(path, "points"))
            return ProjectStateCategory.Automation;

        if (ContainsSegment(path, "midiFrom")
            || ContainsSegment(path, "midiFromTracks")
            || ContainsSegment(path, "mainOutput")
            || ContainsSegment(path, "sends")
            || ContainsSegment(path, "groupId")
            || ContainsSegment(path, "returnIndex")
            || ContainsSegment(path, "sidechain")
            || ContainsSegment(path, "recordInput")
            || ContainsSegment(path, "inputChannels")
            || ContainsSegment(path, "inputFirst")
            || ContainsSegment(path, "inputWidth")
            || ContainsSegment(path, "midiInput")
            || ContainsSegment(path, "midiInputs")
            || ContainsSegment(path, "midiOutputRoles")
            || ContainsSegment(path, "externalMidi")
            || ContainsSegment(path, "cvLinks")
            || ContainsSegment(path, "nestedSidechains")
            || ContainsSegment(path, "nestedCcRoutes")
            || ContainsSegment(path, "ccDest"))
            return ProjectStateCategory.Routing;

        if (ContainsSegment(path, "frozenState")
            || ContainsSegment(path, "audioClips")
            || ContainsSegment(path, "takes")
            || ContainsSegment(path, "voiceSamples")
            || ContainsSegment(path, "wavetables")
            || (ContainsSegment(path, "sampler") && ContainsSegment(path, "sample"))
            || (ContainsSegment(path, "sample") && !ContainsSegment(path, "sampler")))
            return ProjectStateCategory.Assets;

        // Instrument / device / MIDI FX parameter surface = timbre (incl. state blobs).
        if (ContainsSegment(path, "instrument")
            || ContainsSegment(path, "devices")
            || ContainsSegment(path, "midiEffects")
            || ContainsSegment(path, "params")
            || ContainsSegment(path, "bypassed")
            || ContainsSegment(path, "preset")
            || ContainsSegment(path, "modulators")
            || ContainsSegment(path, "adsr")
            || ContainsSegment(path, "sampler")
            || ContainsSegment(path, "state")
            || ContainsSegment(path, "masterVolume")
            || ContainsSegment(path, "volume")
            || ContainsSegment(path, "pan")
            || ContainsSegment(path, "mute")
            || ContainsSegment(path, "solo")
            || ContainsSegment(path, "gain")
            || ContainsSegment(path, "pitchSemitones")
            || ContainsSegment(path, "master"))
            return ProjectStateCategory.Timbre;

        // Default: treat remaining musical content as timbre (safer for #1378-style regressions).
        return ProjectStateCategory.Timbre;
    }

    private static bool ContainsSegment(string path, string segment)
    {
        // Match .segment / .segment[ / .segment{ / end
        int i = 0;
        while ((i = path.IndexOf(segment, i, StringComparison.Ordinal)) >= 0)
        {
            bool leftOk = i == 0 || path[i - 1] is '.' or '[' or '{' or '/';
            int end = i + segment.Length;
            bool rightOk = end >= path.Length || path[end] is '.' or '[' or '{' or '}' or '/' or '=';
            if (leftOk && rightOk) return true;
            i = end;
        }
        return false;
    }

    private static void AddDiff(List<ProjectStateDiff> diffs, ProjectStateCategory category, string path, string detail)
        => diffs.Add(new ProjectStateDiff(category, path, detail));

    // ---- canonicalize ------------------------------------------------------

    private static JsonNode? Canonicalize(JsonNode? node)
    {
        node = Nullish(node);
        if (node is null) return null;
        if (node is JsonObject obj)
        {
            var clean = new JsonObject();
            foreach (var kv in obj.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (IgnoredKeys.Contains(kv.Key)) continue;
                var child = Canonicalize(kv.Value);
                if (child is null) continue;
                clean[kv.Key] = child;
            }
            return clean.Count == 0 ? null : clean;
        }
        if (node is JsonArray arr)
        {
            // Positional arrays keep every slot (including null after Canonicalize of
            // false / empty object / null) so index shifts are not erased. Empty arrays
            // still collapse to null so a missing property and [] stay equivalent.
            var clean = new JsonArray();
            foreach (var item in arr)
                clean.Add(Canonicalize(item)); // may append null
            return clean.Count == 0 ? null : clean;
        }
        if (node is JsonValue v)
        {
            if (v.TryGetValue(out double d))
            {
                if (double.IsNaN(d) || double.IsInfinity(d)) return JsonValue.Create(d);
                // Quantize to ~1e-6 so capture/load float noise does not false-positive.
                double q = Math.Round(d, 6);
                if (Math.Abs(q) < FloatEpsilon) q = 0;
                return JsonValue.Create(q);
            }
            if (v.TryGetValue(out bool b) && !b) return null;
            if (v.TryGetValue(out string? s) && string.IsNullOrEmpty(s)) return null;
        }
        return node.DeepClone();
    }

    private static JsonNode? Nullish(JsonNode? n) => n switch
    {
        null => null,
        JsonArray { Count: 0 } => null,
        JsonObject { Count: 0 } => null,
        JsonValue v when v.TryGetValue(out bool flag) && !flag => null,
        _ => n,
    };

    private static bool SameScalar(JsonNode? a, JsonNode? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a is null && b is null) return true;
        if (a is null || b is null) return false;
        if (a is JsonValue va && b is JsonValue vb)
        {
            if (va.TryGetValue(out double da) && vb.TryGetValue(out double db))
                return Math.Abs(da - db) <= FloatEpsilon;
            if (va.TryGetValue(out string? sa) && vb.TryGetValue(out string? sb))
                return string.Equals(sa, sb, StringComparison.Ordinal);
            if (va.TryGetValue(out bool ba) && vb.TryGetValue(out bool bb))
                return ba == bb;
            if (va.TryGetValue(out long la) && vb.TryGetValue(out long lb))
                return la == lb;
        }
        // Structural equality for remaining identical JSON.
        return JsonNode.DeepEquals(a, b);
    }

    private static string Fmt(JsonNode? n) => n switch
    {
        null => "null",
        JsonValue v when v.TryGetValue(out double d) => d.ToString("G6"),
        JsonValue v when v.TryGetValue(out string? s) => s ?? "",
        _ => n.ToJsonString(),
    };
}
