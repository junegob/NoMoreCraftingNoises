using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Sound;
using FFXIVClientStructs.FFXIV.Client.System.Resource;
using FFXIVClientStructs.FFXIV.Client.System.Resource.Handle;

namespace NoMoreCraftingNoises;

/// <summary>
/// Filters mapped crafting sound effects at the point where the game starts them.
/// Suppression happens synchronously inside the sound hook, so the sound is never
/// mixed (which used to produce clipped/glitchy audio when sounds were stopped a
/// frame later). Optional diagnostics record mapped sounds as they are started.
/// </summary>
internal sealed unsafe class SoundPathDiagnostics : IDisposable
{
    private const int MaxCapturedEntries = 500;
    private const int MaxInternalTraceEntries = 5000;
    private const int ResourceDataPointerOffset = 176;
    private const long InternalCraftVfxWindowMs = 2000;
    private const uint InternalCraftVfxIndex = 46;
    private const long DetourErrorLogIntervalMs = 5000;

    private delegate void* PlaySpecificSoundDelegate(long soundInfo, int soundIndex);

    [StructLayout(LayoutKind.Explicit)]
    private unsafe struct GetResourceParameters
    {
        [FieldOffset(16)] public uint SegmentOffset;
        [FieldOffset(20)] public uint SegmentLength;
    }

    private unsafe delegate ResourceHandle* GetResourceSyncDelegate(
        ResourceManager* resourceManager,
        void* categoryId,
        void* resourceType,
        int* resourceHash,
        byte* path,
        GetResourceParameters* getResParams,
        nint unk7,
        uint unk8);

    private unsafe delegate ResourceHandle* GetResourceAsyncDelegate(
        ResourceManager* resourceManager,
        void* categoryId,
        void* resourceType,
        int* resourceHash,
        byte* path,
        GetResourceParameters* getResParams,
        byte isUnknown,
        nint unk8,
        uint unk9);

    private delegate nint LoadSoundFileDelegate(nint resourceHandle, uint a2);

    // Taken from SoundPyon, which is known to work on this game build. These hook
    // the resource loaders so a sound's in-memory blob can be mapped to its .scd path.
    private const string GetResourceSyncSignature = "E8 ?? ?? ?? ?? 48 8B C8 8B C3 F0 0F C0 81";
    private const string GetResourceAsyncSignature = "E8 ?? ?? ?? 00 48 8B D8 EB ?? F0 FF 83 ?? ?? 00 00";
    private const string LoadSoundFileSignature = "E8 ?? ?? ?? ?? 48 85 C0 75 12 B0 F6";

    // Starts one sound from an in-memory .scd bank. This is where filtering happens.
    private const string PlaySpecificSoundSignature = "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 20 33 F6 8B DA 48 8B F9 0F BA E2 0F";

    private readonly IGameInteropProvider interopProvider;
    private readonly IPluginLog log;
    private readonly HashSet<string> mappedSoundPaths;
    private readonly string exportDirectory;
    private readonly byte[]? noSoundScd;
    private nint noSoundPtr;
    private nint noSoundInfoPtr;
    private readonly ConcurrentDictionary<string, byte> capturedPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> capturedCategories = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> suppressedSounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> internalBankIndices = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<nint, string> scdPaths = new();
    private readonly ConcurrentQueue<string> internalTrace = new();

    private Hook<PlaySpecificSoundDelegate>? internalHook;
    private Hook<GetResourceSyncDelegate>? getResourceSyncHook;
    private Hook<GetResourceAsyncDelegate>? getResourceAsyncHook;
    private Hook<LoadSoundFileDelegate>? loadSoundFileHook;

    private string? hookStatus;
    private volatile bool captureEnabled;
    private volatile bool filterEnabled;
    private volatile bool diagnosticDisableInternalSuppression;
    private volatile bool diagnosticDisableInternalHook;
    private long lastDetourErrorLogTicks;
    private long captureStartTicks;
    private long internalProbeCalls;
    private long internalMappedMatches;
    private long internalSuppressedCount;
    private long lastRemoteCraftInternalTicks;
    private long internalOwnerFound;
    private long internalOwnerMissing;

    public SoundPathDiagnostics(IGameInteropProvider interopProvider, IPluginLog log, string mappingsFilePath, string noSoundFilePath, string exportDirectory)
    {
        this.interopProvider = interopProvider;
        this.log = log;
        this.exportDirectory = exportDirectory;
        mappedSoundPaths = LoadMappedSoundPaths(mappingsFilePath);
        noSoundScd = LoadNoSoundScd(noSoundFilePath);
        SetUpNoSound();
        GameVersion = TryReadGameVersion() ?? "unknown";
    }

    private static byte[]? LoadNoSoundScd(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private void SetUpNoSound()
    {
        if (noSoundScd is not { Length: > 0 })
        {
            log.Warning("Silent sound stub (nosound.scd) was not found; internal crafting VFX cannot be suppressed.");
            return;
        }

        try
        {
            noSoundPtr = Marshal.AllocHGlobal(noSoundScd.Length);
            Marshal.Copy(noSoundScd, 0, noSoundPtr, noSoundScd.Length);
            noSoundInfoPtr = Marshal.AllocHGlobal(256);
            Marshal.WriteIntPtr(noSoundInfoPtr + 8, noSoundPtr);
            Marshal.WriteInt32(noSoundInfoPtr + 136, 84);
            Marshal.WriteInt16(noSoundInfoPtr + 148, 0);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Could not set up the silent sound stub.");
            FreeNoSound();
        }
    }

    private void FreeNoSound()
    {
        if (noSoundInfoPtr != nint.Zero)
        {
            Marshal.FreeHGlobal(noSoundInfoPtr);
            noSoundInfoPtr = nint.Zero;
        }

        if (noSoundPtr != nint.Zero)
        {
            Marshal.FreeHGlobal(noSoundPtr);
            noSoundPtr = nint.Zero;
        }
    }

    public bool IsCapturing => captureEnabled;
    public bool IsFilterActive => filterEnabled
                                  && noSoundInfoPtr != nint.Zero
                                  && mappedSoundPaths.Count > 0
                                  && !diagnosticDisableInternalSuppression
                                  && !diagnosticDisableInternalHook;

    public string GameVersion { get; }
    public string? StatusMessage
    {
        get
        {
            if (!filterEnabled)
                return hookStatus;
            if (noSoundInfoPtr == nint.Zero)
                return "The silent sound file (nosound.scd) could not be loaded, so nothing can be muted. Try reinstalling the plugin.";
            if (mappedSoundPaths.Count == 0)
                return "No sound paths were loaded from mappings.json, so nothing can be muted. Try reinstalling the plugin.";
            if (diagnosticDisableInternalSuppression || diagnosticDisableInternalHook)
                return "Muting is turned off by a diagnostic checkbox below.";
            return hookStatus;
        }
    }

    public IReadOnlyList<string> CapturedPaths => capturedPaths.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> CapturedCategories => capturedCategories.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> SuppressedSounds => suppressedSounds.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> InternalBankIndices => internalBankIndices.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> InternalTrace => internalTrace.ToArray();
    public int MappedSoundPathCount => mappedSoundPaths.Count;
    public int InternalSuppressedCount => (int)Interlocked.Read(ref internalSuppressedCount);
    public string ExportDirectory => exportDirectory;
    public string? LastExportPath { get; private set; }

    public bool DiagnosticDisableInternalSuppression
    {
        get => diagnosticDisableInternalSuppression;
        set => diagnosticDisableInternalSuppression = value;
    }

    public bool DiagnosticDisableInternalHook
    {
        get => diagnosticDisableInternalHook;
        set
        {
            diagnosticDisableInternalHook = value;
            ApplyHookStates();
        }
    }

    private void ApplyHookStates()
    {
        SetHookState(internalHook, diagnosticDisableInternalHook);
    }

    private static void SetHookState<T>(Hook<T>? hook, bool disabled) where T : Delegate
    {
        if (hook is null)
            return;

        if (disabled)
            hook.Disable();
        else
            hook.Enable();
    }

    public bool Enable() => EnableHooks();

    public void SetCaptureEnabled(bool enabled)
    {
        captureEnabled = enabled;
        if (enabled)
        {
            if (!EnableHooks())
            {
                captureEnabled = false;
                return;
            }

            Interlocked.Exchange(ref captureStartTicks, Environment.TickCount64);
        }
    }

    private void EnableInternalHook()
    {
        if (internalHook != null)
            return;

        try
        {
            internalHook = interopProvider.HookFromSignature<PlaySpecificSoundDelegate>(
                PlaySpecificSoundSignature,
                OnInternalPlayback);
            internalHook.Enable();
            log.Information("Internal sound hook enabled.");
        }
        catch (Exception ex)
        {
            internalHook?.Dispose();
            internalHook = null;
            log.Warning(ex, "Internal sound hook was not available; layered crafting VFX cannot be suppressed.");
        }
    }

    // The hook fields are deliberately not cleared on disposal: a detour may still be
    // running on another thread and needs its hook to reach the original function.
    private void DisableInternalHook() => internalHook?.Dispose();

    private unsafe ResourceHandle* OnGetResourceSync(
        ResourceManager* resourceManager,
        void* categoryId,
        void* resourceType,
        int* resourceHash,
        byte* path,
        GetResourceParameters* getResParams,
        nint unk7,
        uint unk8)
    {
        var handle = getResourceSyncHook!.OriginalDisposeSafe(
            resourceManager, categoryId, resourceType, resourceHash, path, getResParams, unk7, unk8);
        RememberScdResource(handle, path);
        return handle;
    }

    private unsafe ResourceHandle* OnGetResourceAsync(
        ResourceManager* resourceManager,
        void* categoryId,
        void* resourceType,
        int* resourceHash,
        byte* path,
        GetResourceParameters* getResParams,
        byte isUnknown,
        nint unk8,
        uint unk9)
    {
        var handle = getResourceAsyncHook!.OriginalDisposeSafe(
            resourceManager, categoryId, resourceType, resourceHash, path, getResParams, isUnknown, unk8, unk9);
        RememberScdResource(handle, path);
        return handle;
    }

    private nint OnLoadSoundFile(nint resourceHandle, uint a2)
    {
        var result = loadSoundFileHook!.OriginalDisposeSafe(resourceHandle, a2);
        try
        {
            if (resourceHandle != nint.Zero)
                RememberScdResource((ResourceHandle*)resourceHandle, ((ResourceHandle*)resourceHandle)->FileName.ToString());
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "LoadSoundFile");
        }

        return result;
    }

    private unsafe void RememberScdResource(ResourceHandle* handle, byte* path)
    {
        if (handle == null || path == null)
            return;

        try
        {
            RememberScdResource(handle, ReadTerminatedString(path));
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "GetResource");
        }
    }

    private unsafe void RememberScdResource(ResourceHandle* handle, string? path)
    {
        if (handle == null || string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var normalized = NormalizePath(path);
            if (!normalized.EndsWith(".scd", StringComparison.OrdinalIgnoreCase))
                return;

            var blob = Marshal.ReadIntPtr((nint)handle + ResourceDataPointerOffset);
            if (blob != nint.Zero)
                scdPaths[(nint)blob] = normalized;

            if (handle->Blob != null)
                scdPaths[(nint)handle->Blob] = normalized;
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "RememberScd");
        }
    }

    private static unsafe string ReadTerminatedString(byte* ptr)
    {
        if (ptr == null)
            return string.Empty;

        var length = 0;
        while (length < 512 && ptr[length] != 0)
            length++;

        return System.Text.Encoding.UTF8.GetString(ptr, length);
    }

    private bool ShouldSuppressInternalPath(string path)
    {
        // se_vfx_common.scd is shared with pets, ambient and combat effects and must
        // never be filtered wholesale.
        if (IsSharedVfxPath(path))
            return false;

        if (IsEmotePath(path))
            return false;

        return IsMappedSoundPath(path);
    }

    /// <summary>
    /// The internal play call has no actor information, so find the SoundData that
    /// owns the blob currently being played. Local/player sounds are category
    /// <see cref="SoundVolumeCategory.Player"/>; party members' effects are
    /// <see cref="SoundVolumeCategory.Party"/> and everyone else's are
    /// <see cref="SoundVolumeCategory.Other"/>.
    /// </summary>
    private unsafe SoundData* FindActiveSoundData(nint dataPointer)
    {
        try
        {
            var manager = SoundManager.Instance();
            if (manager == null)
                return null;

            var node = manager->ActiveSoundDataListHead;
            var guard = 0;
            while (node != null && guard++ < 512)
            {
                var handle = node->SoundResourceHandle;
                if (handle != null)
                {
                    if ((nint)handle->Blob == dataPointer)
                        return node;

                    var legacy = Marshal.ReadIntPtr((nint)handle + ResourceDataPointerOffset);
                    if (legacy == dataPointer)
                        return node;
                }

                node = (SoundData*)node->Next;
            }
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "FindActiveSoundData");
        }

        return null;
    }

    private bool IsRecentRemoteCraft()
    {
        var last = Interlocked.Read(ref lastRemoteCraftInternalTicks);
        return last != 0 && Environment.TickCount64 - last <= InternalCraftVfxWindowMs;
    }

    private void* OnInternalPlayback(long soundInfo, int soundIndex)
    {
        try
        {
            Interlocked.Increment(ref internalProbeCalls);

            if (diagnosticDisableInternalSuppression || diagnosticDisableInternalHook)
                return internalHook!.OriginalDisposeSafe(soundInfo, soundIndex);

            long dataPointer = 0;
            if (soundInfo != 0)
                dataPointer = (long)(*(nint*)(soundInfo + 8));

            string? mappedPath = null;
            if (dataPointer != 0 && scdPaths.TryGetValue((nint)dataPointer, out var scdPath))
                mappedPath = scdPath;

            if (filterEnabled
                && noSoundInfoPtr != nint.Zero
                && mappedPath != null)
            {
                var isMappedCraft = ShouldSuppressInternalPath(mappedPath);
                var isCraftVfxLayer = IsSharedVfxPath(mappedPath)
                                      && soundIndex == InternalCraftVfxIndex
                                      && IsRecentRemoteCraft();

                // Avoid walking the active sound list for sounds we can never mute.
                if (!isMappedCraft && !isCraftVfxLayer)
                {
                    if (captureEnabled)
                        RecordInternalTrace(mappedPath, soundIndex, dataPointer, suppressed: false);
                    return internalHook!.OriginalDisposeSafe(soundInfo, soundIndex);
                }

                var owner = FindActiveSoundData((nint)dataPointer);
                if (owner != null)
                    Interlocked.Increment(ref internalOwnerFound);
                else
                    Interlocked.Increment(ref internalOwnerMissing);

                // Unknown owner: keep the old (mute) behaviour so remote crafting
                // layers are still filtered.
                var isRemote = owner == null
                               || owner->VolumeCategory is SoundVolumeCategory.Other or SoundVolumeCategory.Party;

                if (captureEnabled)
                    RecordPlayback(mappedPath, soundIndex, owner, isRemote);

                if (isRemote)
                {
                    var suppressed = Interlocked.Increment(ref internalSuppressedCount);
                    if (suppressed <= 10)
                    {
                        var category = owner != null ? owner->VolumeCategory.ToString() : "?";
                        log.Information(
                            $"[filter] suppressed {mappedPath}/{soundIndex} (ownerFound={owner != null}, category={category}).");
                    }

                    if (!IsSharedVfxPath(mappedPath))
                        Interlocked.Exchange(ref lastRemoteCraftInternalTicks, Environment.TickCount64);

                    if (captureEnabled)
                        RecordInternalTrace(mappedPath, soundIndex, dataPointer, suppressed: true);
                    suppressedSounds.TryAdd($"{mappedPath}/{soundIndex}", 0);
                    return SuppressInternal();
                }
            }

            if (dataPointer != 0 && mappedPath != null)
            {
                Interlocked.Increment(ref internalMappedMatches);
                if (internalBankIndices.Count < MaxCapturedEntries)
                    internalBankIndices.TryAdd($"{mappedPath} -> 0x{dataPointer:X}:{soundIndex}", 0);
                if (captureEnabled)
                    RecordInternalTrace(mappedPath, soundIndex, dataPointer, suppressed: false);
            }
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "PlaySpecificSound");
        }

        return internalHook!.OriginalDisposeSafe(soundInfo, soundIndex);
    }

    private void* SuppressInternal()
    {
        return internalHook!.OriginalDisposeSafe((long)noSoundInfoPtr, 0);
    }

    private void RecordInternalTrace(string path, int soundIndex, long dataPointer, bool suppressed)
    {
        if (!captureEnabled || !IsRelevantInternalPath(path))
            return;

        var elapsed = Environment.TickCount64 - Interlocked.Read(ref captureStartTicks);
        var suffix = suppressed ? " (suppressed)" : string.Empty;
        internalTrace.Enqueue($"+{elapsed}ms internal {path}/{soundIndex} (0x{dataPointer:X}){suffix}");
        while (internalTrace.Count > MaxInternalTraceEntries)
            internalTrace.TryDequeue(out _);
    }

    private void RecordPlayback(string path, int soundIndex, SoundData* owner, bool muted)
    {
        var entry = $"{path}/{soundIndex}";
        if (capturedPaths.Count < MaxCapturedEntries)
            capturedPaths.TryAdd(entry, 0);

        if (capturedCategories.Count < MaxCapturedEntries)
        {
            var source = owner == null
                ? "unknown owner"
                : $"{owner->VolumeCategory} | {(owner->IsLocalPlayer ? "local" : "not-local")}";
            capturedCategories.TryAdd($"{entry} | {source}{(muted ? " | muted" : string.Empty)}", 0);
        }
    }

    private bool EnableHooks()
    {
        if (filterEnabled)
            return true;

        if (GameVersion == "unknown")
            log.Warning("Could not read ffxivgame.ver; enabling sound hooks without a game build check.");

        var hooksEnabled = false;
        var failures = new List<string>();

        try
        {
            getResourceSyncHook = interopProvider.HookFromSignature<GetResourceSyncDelegate>(
                GetResourceSyncSignature,
                OnGetResourceSync);
            getResourceSyncHook.Enable();
            hooksEnabled = true;
        }
        catch (Exception ex)
        {
            getResourceSyncHook?.Dispose();
            getResourceSyncHook = null;
            failures.Add("GetResourceSync");
            log.Error(ex, "Could not hook ResourceManager.GetResourceSync.");
        }

        try
        {
            getResourceAsyncHook = interopProvider.HookFromSignature<GetResourceAsyncDelegate>(
                GetResourceAsyncSignature,
                OnGetResourceAsync);
            getResourceAsyncHook.Enable();
            hooksEnabled = true;
        }
        catch (Exception ex)
        {
            getResourceAsyncHook?.Dispose();
            getResourceAsyncHook = null;
            failures.Add("GetResourceAsync");
            log.Error(ex, "Could not hook ResourceManager.GetResourceAsync.");
        }

        try
        {
            loadSoundFileHook = interopProvider.HookFromSignature<LoadSoundFileDelegate>(
                LoadSoundFileSignature,
                OnLoadSoundFile);
            loadSoundFileHook.Enable();
            hooksEnabled = true;
        }
        catch (Exception ex)
        {
            loadSoundFileHook?.Dispose();
            loadSoundFileHook = null;
            failures.Add("LoadSoundFile");
            log.Error(ex, "Could not hook the sound file loader.");
        }

        if (!hooksEnabled)
        {
            hookStatus = "No game sound hooks could be resolved. This game build is probably not supported yet.";
            log.Warning(hookStatus);
            DisposeHooks();
            return false;
        }

        if (failures.Count > 0)
            log.Warning($"Some sound hooks were unavailable for game build {GameVersion}: {string.Join(", ", failures)}.");

        filterEnabled = true;
        EnableInternalHook();
        if (internalHook is null)
        {
            filterEnabled = false;
            hookStatus = "The internal sound hook could not be resolved. This game build is probably not supported yet.";
            log.Warning(hookStatus);
            DisposeHooks();
            return false;
        }

        hookStatus = failures.Count == 0
            ? $"Filtering sounds for game build {GameVersion}."
            : $"Filtering sounds for game build {GameVersion} (unavailable hooks: {string.Join(", ", failures)}).";
        log.Information($"Sound filter enabled for game build {GameVersion}.");
        return true;
    }

    private void DisposeHooks()
    {
        getResourceSyncHook?.Dispose();
        getResourceAsyncHook?.Dispose();
        loadSoundFileHook?.Dispose();
    }

    public List<string> BuildReport(string? label = null, string? job = null, string? zone = null)
    {
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(label))
            lines.Add($"Session: {label}");
        if (!string.IsNullOrWhiteSpace(job))
            lines.Add($"Job: {job}");
        if (!string.IsNullOrWhiteSpace(zone))
            lines.Add($"Zone: {zone}");
        lines.Add($"Timestamp: {DateTime.Now:O}");
        lines.Add($"Filter active: {IsFilterActive}");
        lines.Add($"Game version: {GameVersion}");
        lines.Add($"Mapped paths: {MappedSoundPathCount}");
        lines.Add($"Mapped SCD blobs: {scdPaths.Count}");
        lines.Add($"Internal probe calls: {Interlocked.Read(ref internalProbeCalls)}");
        lines.Add($"Internal mapped matches: {Interlocked.Read(ref internalMappedMatches)}");
        lines.Add($"Internal suppressed (craft/46): {Interlocked.Read(ref internalSuppressedCount)}");
        lines.Add($"Internal owner found: {Interlocked.Read(ref internalOwnerFound)}");
        lines.Add($"Internal owner missing: {Interlocked.Read(ref internalOwnerMissing)}");

        var paths = CapturedPaths;
        lines.Add($"Observed playback paths ({paths.Count}):");
        lines.AddRange(paths);

        var categories = CapturedCategories;
        lines.Add($"Observed playback categories ({categories.Count}):");
        lines.AddRange(categories);

        var suppressed = SuppressedSounds;
        lines.Add($"Suppressed mapped sounds ({suppressed.Count}):");
        lines.AddRange(suppressed);

        var internalIndices = InternalBankIndices;
        lines.Add($"Internal bank indices ({internalIndices.Count}):");
        lines.AddRange(internalIndices);

        var internalTraceLines = InternalTrace;
        lines.Add($"Internal trace ({internalTraceLines.Count}):");
        lines.AddRange(internalTraceLines);

        return lines;
    }

    public string ExportSession(string label, string job, string zone)
    {
        Directory.CreateDirectory(exportDirectory);
        var safeLabel = SanitizeFileName(label);
        var fileName = $"{DateTime.Now:yyyyMMdd_HHmmss}_{safeLabel}_{job}_{zone}.txt";
        var path = Path.Combine(exportDirectory, fileName);
        File.WriteAllLines(path, BuildReport(label, job, zone));
        LastExportPath = path;
        log.Information($"Exported sound diagnostics session to {path}.");
        return path;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => invalid.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray();
        var result = new string(chars).Trim('_');
        return string.IsNullOrEmpty(result) ? "session" : result;
    }

    public void ClearCapturedPaths()
    {
        capturedPaths.Clear();
        capturedCategories.Clear();
        suppressedSounds.Clear();
        internalBankIndices.Clear();
        internalTrace.Clear();
        Interlocked.Exchange(ref internalProbeCalls, 0);
        Interlocked.Exchange(ref internalMappedMatches, 0);
        Interlocked.Exchange(ref internalSuppressedCount, 0);
        Interlocked.Exchange(ref internalOwnerFound, 0);
        Interlocked.Exchange(ref internalOwnerMissing, 0);
        Interlocked.Exchange(ref captureStartTicks, Environment.TickCount64);
    }

    public void Dispose()
    {
        captureEnabled = false;
        filterEnabled = false;
        DisableInternalHook();
        DisposeHooks();

        // The silent sound stub (under 1 KB) is deliberately not freed: the game may still
        // be reading it, and freeing it here could crash the game on unload.
    }

    private bool IsRelevantInternalPath(string path)
    {
        return IsMappedSoundPath(path)
               || path.StartsWith("sound/battle/live/se_craft_", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("sound/vfx/live/se_vfx_live_", StringComparison.OrdinalIgnoreCase);
    }

    private void LogDetourFailure(Exception ex, string location)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref lastDetourErrorLogTicks);
        if (now - last < DetourErrorLogIntervalMs)
            return;

        Interlocked.Exchange(ref lastDetourErrorLogTicks, now);
        log.Error(ex, $"Error while processing a sound in {location}; the call was let through.");
    }

    private bool IsMappedSoundPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var normalized = NormalizePath(path);
        if (mappedSoundPaths.Contains(normalized))
            return true;

        var soundPathStart = normalized.IndexOf("sound/", StringComparison.OrdinalIgnoreCase);
        return soundPathStart >= 0 && mappedSoundPaths.Contains(normalized[soundPathStart..]);
    }

    private static bool IsEmotePath(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
               && path.Contains("emot", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSharedVfxPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        return NormalizePath(path) == "sound/vfx/se_vfx_common.scd";
    }

    private static string NormalizePath(string path) => path.Replace('\\', '/').TrimStart('/').ToLowerInvariant();

    private HashSet<string> LoadMappedSoundPaths(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                log.Warning($"Sound mapping file not found: {path}. Filtering will be inactive until mappings.json is deployed beside the plugin.");
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            var mappings = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path));
            var paths = mappings?.Keys
                .Where(key => !string.IsNullOrWhiteSpace(key))
                .Select(NormalizePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)
                ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            log.Information($"Loaded {paths.Count} sound paths from mappings.json.");
            return paths;
        }
        catch (Exception ex)
        {
            log.Error(ex, "Could not load mappings.json; sound filtering will remain inactive.");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string? TryReadGameVersion()
    {
        try
        {
            var processPath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(processPath))
                processPath = Process.GetCurrentProcess().MainModule?.FileName;

            if (string.IsNullOrEmpty(processPath))
                return null;

            var versionPath = Path.Combine(Path.GetDirectoryName(processPath)!, "ffxivgame.ver");
            return File.Exists(versionPath) ? File.ReadAllText(versionPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }
}
