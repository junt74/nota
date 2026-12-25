// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (c) 2026 Egor Khindikaynen (Nota). See LICENSES/ for license terms.
//
// M7-7: crash recovery. A session marker is written at launch and cleared on a
// clean quit; if it survives to the next launch the previous session crashed.
// Meanwhile the app periodically autosaves a recovery snapshot (a full .nota
// bundle) here, but only when the project actually changed (manifest diff), so
// idle sessions cost no disk churn. On a detected crash the app offers to
// restore the snapshot. Reuses ProjectService for all serialization; no engine
// changes. Lives in Nota.Interop so it is unit-testable without the UI.
//
// Project MIDI Learn mappings ride in midimap.json beside the manifest (same as a
// normal Save). The recovery tick must write that sidecar too (#1037); otherwise
// Recover clears live mappings and a later Save can persist the empty list.
//
// Manifest + midimap are committed as one generation (#1037 review): write into
// project.nota.staging/, plant a Ready marker only after both files are complete,
// then swap staging into project.nota (retiring the previous live bundle to
// project.nota.prev first). PendingRecovery never offers an incomplete staging
// directory; if the live swap is interrupted it falls back to .prev.
//
// Crash-safety notes (same volume):
// - File.Move(src, dest, overwrite: true) is an atomic replace on Windows
//   (MoveFileEx MOVEFILE_REPLACE_EXISTING) and a rename on POSIX — used for the
//   Ready marker and for individual ProjectService/BundleContent writes.
// - Directory.Move cannot replace on Windows; the live↔prev↔staging dance below
//   never overwrites a directory in place. A crash between retiring live and
//   promoting staging leaves only .prev, which PendingRecovery still accepts.

using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using Nota.Engine;

namespace Nota.Infrastructure;

/// <summary>Where a test may abort an autosave to simulate a crash mid-generation.</summary>
public enum RecoveryFailPoint
{
    None,
    /// <summary>After the staging manifest (and blobs) are written, before midimap.</summary>
    AfterStagingManifest,
    /// <summary>After a torn midimap body is on disk, before the Ready marker.</summary>
    MidMidimapWrite,
    /// <summary>After staging is complete (Ready marker present), before the directory swap.</summary>
    BeforeCommit,
}

public sealed class RecoveryService : IRecoveryStore
{
    public const string MidimapSidecarName = "midimap.json";
    public const string LiveBundleName = "project.nota";
    public const string PrevBundleName = "project.nota.prev";
    public const string StagingBundleName = "project.nota.staging";
    /// <summary>Present only when a generation's manifest (+ optional midimap) finished writing.</summary>
    public const string ReadyMarkerName = ".generation-complete";

    private sealed class Meta
    {
        public string? OriginalPath { get; set; }
        public string SavedAt { get; set; } = "";
    }

    private static readonly JsonSerializerOptions MetaOpts = new() { WriteIndented = true };

    private readonly ProjectStore? _project;
    private readonly AudioIo? _audio;
    private readonly string _dir;      // recovery folder
    private readonly string _meta;     // recovery/meta.json
    private readonly string _marker;   // recovery/session.active

    private string? _lastManifest;     // last committed manifest JSON (in-memory diff)
    private string? _lastMidimap;      // last committed midimap.json body (null = not written)

    /// <summary>Test hook: throw after reaching this point so the next PendingRecovery
    /// must fall back to the previous complete generation.</summary>
    public RecoveryFailPoint TestFailPoint { get; set; }

    /// <summary>Uses the default app-support recovery folder, or an override (tests).</summary>
    public RecoveryService(ProjectStore project, AudioIo audio) : this()
    {
        _project = project;
        _audio = audio;
    }

    public RecoveryService(string? recoveryDir = null)
    {
        _dir = recoveryDir ?? NotaPaths.SubDir("recovery");
        _meta = Path.Combine(_dir, "meta.json");
        _marker = Path.Combine(_dir, "session.active");
    }

    public string LiveBundlePath => Path.Combine(_dir, LiveBundleName);
    public string PrevBundlePath => Path.Combine(_dir, PrevBundleName);
    public string StagingBundlePath => Path.Combine(_dir, StagingBundleName);

    /// <summary>True if the previous session left a marker behind (i.e. did not exit
    /// cleanly). Call BEFORE <see cref="BeginSession"/>.</summary>
    public bool CrashDetected() => File.Exists(_marker);

    /// <summary>The recoverable snapshot if a crash was detected and a snapshot exists.</summary>
    public RecoveryInfo? PendingRecovery()
    {
        if (!CrashDetected()) return null;
        string? bundle = PreferCompleteBundle();
        if (bundle is null) return null;
        Meta? meta = null;
        try { if (File.Exists(_meta)) meta = JsonSerializer.Deserialize<Meta>(File.ReadAllText(_meta)); }
        catch { /* missing/corrupt meta -> treat as unknown origin */ }
        return new RecoveryInfo(bundle, meta?.OriginalPath, meta?.SavedAt ?? "");
    }

    /// <summary>Marks this session as running. Call once at launch after the crash check.</summary>
    public void BeginSession()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(_marker, DateTime.Now.ToString("o"));
    }

    /// <summary>Clears the marker on a clean shutdown so the next launch offers nothing.</summary>
    public void EndSessionClean()
    {
        try { if (File.Exists(_marker)) File.Delete(_marker); } catch { /* best-effort */ }
    }

    /// <summary>Removes the recovery snapshot (after the user restores or discards it).</summary>
    public void ClearRecovery()
    {
        TryDeleteDir(LiveBundlePath);
        TryDeleteDir(PrevBundlePath);
        TryDeleteDir(StagingBundlePath);
        try { if (File.Exists(_meta)) File.Delete(_meta); } catch { }
        _lastManifest = null;
        _lastMidimap = null;
    }

    /// <summary>Autosaves the snapshot if the project or its MIDI Learn map changed since
    /// the last autosave. Returns true if a write happened. <paramref name="originalPath"/>
    /// is the real bundle path (null if the session was never saved).
    /// <paramref name="midimapJson"/> is the project <c>midimap.json</c> body to store with
    /// the snapshot (pass <c>[]</c> for a deliberate empty map). When null, the sidecar is
    /// not written — the legacy path that dropped mappings on recover (#1037).</summary>
    public bool Autosave(ProjectDocument doc, AudioIo audio, string? originalPath, string? midimapJson = null)
    {
        string manifest = ProjectService.SerializeManifest(doc);
        bool manifestChanged = manifest != _lastManifest;
        bool midimapChanged = midimapJson != _lastMidimap;
        if (!manifestChanged && !midimapChanged) return false; // unchanged since last snapshot

        string staging = StagingBundlePath;
        TryDeleteDir(staging);
        Directory.CreateDirectory(_dir);

        // Always rewrite the whole generation so manifest + midimap stay one unit.
        ProjectService.Save(doc, staging, audio);
        FailIf(RecoveryFailPoint.AfterStagingManifest);

        if (midimapJson is not null)
        {
            string mapPath = Path.Combine(staging, MidimapSidecarName);
            if (TestFailPoint == RecoveryFailPoint.MidMidimapWrite)
            {
                // Torn write: partial JSON, no Ready marker — must not be offered.
                File.WriteAllText(mapPath, midimapJson.Length > 8 ? midimapJson[..8] : "[");
                FailIf(RecoveryFailPoint.MidMidimapWrite);
            }
            BundleContent.WriteAtomic(mapPath, tmp => File.WriteAllText(tmp, midimapJson));
        }

        // Ready marker last: only then is the staging tree a complete generation.
        string generationId = DateTime.UtcNow.ToString("o") + " " + Guid.NewGuid().ToString("N");
        BundleContent.WriteAtomic(Path.Combine(staging, ReadyMarkerName),
            tmp => File.WriteAllText(tmp, generationId));

        FailIf(RecoveryFailPoint.BeforeCommit);
        CommitStaging();

        var meta = new Meta { OriginalPath = originalPath, SavedAt = DateTime.Now.ToString("o") };
        BundleContent.WriteAtomic(_meta, tmp => File.WriteAllText(tmp, JsonSerializer.Serialize(meta, MetaOpts)));
        _lastManifest = manifest;
        _lastMidimap = midimapJson;
        return true;
    }

    void IRecoveryStore.Autosave(TransportState transport, string? originalPath, string? midimapJson)
    {
        if (_project is null || _audio is null) throw new InvalidOperationException("Recovery is not bound to a project.");
        Autosave(_project.CaptureRecovery(transport), _audio, originalPath, midimapJson);
    }

    /// <summary>Prefer the live complete generation; if it is missing or torn, the previous
    /// complete one. Staging is never offered. Pre-atomic snapshots (manifest present, no
    /// Ready marker) are still accepted so older recovery folders remain recoverable —
    /// midimap may be absent there (unknown mapping state, distinct from Ready + <c>[]</c>).</summary>
    private string? PreferCompleteBundle()
    {
        if (IsCompleteGeneration(LiveBundlePath)) return LiveBundlePath;
        if (IsCompleteGeneration(PrevBundlePath)) return PrevBundlePath;
        return null;
    }

    /// <summary>Whether <paramref name="bundle"/> is safe to recover from.</summary>
    public static bool IsCompleteGeneration(string bundle)
    {
        if (!Directory.Exists(bundle)) return false;
        if (!File.Exists(Path.Combine(bundle, ProjectService.ManifestName))) return false;

        string ready = Path.Combine(bundle, ReadyMarkerName);
        if (File.Exists(ready))
        {
            string map = Path.Combine(bundle, MidimapSidecarName);
            if (!File.Exists(map)) return true; // midimap deliberately omitted (legacy Autosave API)
            try { return JsonNode.Parse(File.ReadAllText(map)) is JsonArray; }
            catch (Exception e) when (e is JsonException or IOException)
            {
                // Torn / corrupt midimap with a Ready marker must not load: fall back.
                return false;
            }
        }

        // Pre-fix / pre-atomic snapshot: manifest alone is enough to offer recovery.
        // midimap may be missing (unknown) — not the same as Ready + [].
        return true;
    }

    private void CommitStaging()
    {
        string staging = StagingBundlePath;
        string live = LiveBundlePath;
        string prev = PrevBundlePath;

        // Retire the previous live generation so a crash before promotion still has .prev.
        if (Directory.Exists(live))
        {
            TryDeleteDir(prev);
            Directory.Move(live, prev);
        }

        Directory.Move(staging, live);

        // Live is complete; the retired copy is no longer needed.
        TryDeleteDir(prev);
    }

    private void FailIf(RecoveryFailPoint point)
    {
        if (TestFailPoint == point)
            throw new IOException($"recovery test barrier: {point}");
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { /* best-effort */ }
    }
}
