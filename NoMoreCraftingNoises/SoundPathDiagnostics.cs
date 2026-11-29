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
using InteropGenerator.Runtime;

namespace NoMoreCraftingNoises;

/// <summary>
/// Filters mapped crafting sound effects at the point where the game starts them.
/// Suppression happens synchronously inside the sound hook, so the sound is never
/// mixed (which used to produce clipped/glitchy audio when sounds were stopped a
/// frame later). Optional diagnostics record every mapped playback call.
/// </summary>
internal sealed unsafe class SoundPathDiagnostics : IDisposable
{
    /// <summary>
    /// Game build the hooks and the FFXIVClientStructs layouts were verified against.
    /// Dalamud only invalidates plugins when its own API level changes, not on every
    /// game patch, so a stale build would keep loading with stale offsets. Refuse to
    /// touch sound data unless the running game matches this build.
    /// </summary>
    private const string SupportedGameVersion = "2026.11.03.0000.0000";

    private const int MaxCapturedEntries = 500;
    private const int MaxTraceEntries = 20000;
    private const int MaxInternalTraceEntries = 5000;
    private const int ResourceDataPointerOffset = 176;
    private const long InternalCraftSuppressionWindowMs = 5000;
    private const long InternalCraftVfxWindowMs = 2000;
    private const uint InternalCraftVfxIndex = 46;
    private const long DetourErrorLogIntervalMs = 5000;

    private delegate SoundData* PlaySoundDelegate(
        SoundManager* thisPtr,
        CStringPointer path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float speed,
        int a9,
        uint soundNumber,
        bool autoRelease,
        SoundVolumeCategory volumeCategory,
        bool a13,
        int midiNote,
        bool a15,
        bool defaultFadeOut,
        bool isPositional,
        bool a18);

    private delegate SoundData* PlayClipSoundDelegate(
        SoundManager* thisPtr,
        CStringPointer path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float playbackSpeed,
        int a9,
        uint soundNumber,
        bool autoRelease,
        bool a12);

    private delegate SoundData* PlaySystemSoundDelegate(
        SoundManager* thisPtr,
        CStringPointer path,
        float volume,
        uint soundNumber,
        uint fadeInDuration,
        bool autoRelease,
        SoundVolumeCategory volumeCategory);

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

    // Diagnostic-only hook used to attribute internal per-bank plays to the public
    // PlaySound call they were nested in. Never used for filtering.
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
    private readonly ConcurrentDictionary<nint, (string Path, long Ticks)> pathByDataPointer = new();
    private readonly ConcurrentDictionary<nint, (float VolumeBeforeMute, long Ticks)> mutedSoundData = new();
    private readonly ConcurrentDictionary<nint, string> scdPaths = new();
    private readonly ConcurrentQueue<string> playTrace = new();
    private readonly ConcurrentQueue<string> internalTrace = new();
    [ThreadStatic] private static List<string>? currentInternalIndices;
    [ThreadStatic] private static bool currentSuppressingCraft;

    private Hook<PlaySoundDelegate>? playSoundHook;
    private Hook<PlayClipSoundDelegate>? playClipSoundHook;
    private Hook<PlaySystemSoundDelegate>? playSystemSoundHook;
    private Hook<PlaySpecificSoundDelegate>? internalHook;
    private Hook<GetResourceSyncDelegate>? getResourceSyncHook;
    private Hook<GetResourceAsyncDelegate>? getResourceAsyncHook;
    private Hook<LoadSoundFileDelegate>? loadSoundFileHook;

    private volatile bool captureEnabled;
    private volatile bool filterEnabled;
    private volatile bool diagnosticMuteAllPlayerNoises;
    private volatile bool diagnosticDisableInternalSuppression;
    private volatile bool diagnosticDisableTopLevelFilter;
    private volatile bool diagnosticDisableInternalHook;
    private volatile bool diagnosticDisablePlaySoundHook;
    private volatile bool diagnosticDisablePlayClipSoundHook;
    private volatile bool diagnosticDisablePlaySystemSoundHook;
    private volatile bool diagnosticDisableAllHooks;
    private int mutedPlaybackCount;
    private int restoredVolumeCount;
    private int emoteDiagnosticCount;
    private long lastDetourErrorLogTicks;
    private long traceSequence;
    private long captureStartTicks;
    private long internalProbeCalls;
    private long internalMappedMatches;
    private long internalSuppressedCount;
    private long lastMutedRemoteCraftTicks;
    private long lastRemoteCraftInternalTicks;
    private long internalOwnerFound;
    private long internalOwnerMissing;
    private long emoteContextUntil;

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

    public bool IsEnabled => filterEnabled;
    public bool IsCapturing => captureEnabled;
    public bool IsFilterActive => filterEnabled;

    public string GameVersion { get; }
    public string? StatusMessage { get; private set; }

    public IReadOnlyList<string> CapturedPaths => capturedPaths.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> CapturedCategories => capturedCategories.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> SuppressedSounds => suppressedSounds.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> InternalBankIndices => internalBankIndices.Keys.OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToArray();
    public IReadOnlyList<string> PlayTrace => playTrace.ToArray();
    public IReadOnlyList<string> InternalTrace => internalTrace.ToArray();
    public int MappedSoundPathCount => mappedSoundPaths.Count;
    public int MutedPlaybackCount => Volatile.Read(ref mutedPlaybackCount);
    public int InternalSuppressedCount => (int)Interlocked.Read(ref internalSuppressedCount);
    public string ExportDirectory => exportDirectory;
    public string? LastExportPath { get; private set; }

    /// <summary>
    /// Diagnostic isolation switch: mutes every sound category except the UI/system
    /// bypass buses, and suppresses all internal bank plays. Used to determine whether
    /// a remaining noise is player-originated at all.
    /// </summary>
    public bool DiagnosticMuteAllPlayerNoises
    {
        get => diagnosticMuteAllPlayerNoises;
        set => diagnosticMuteAllPlayerNoises = value;
    }

    public bool DiagnosticDisableInternalSuppression
    {
        get => diagnosticDisableInternalSuppression;
        set => diagnosticDisableInternalSuppression = value;
    }

    public bool DiagnosticDisableTopLevelFilter
    {
        get => diagnosticDisableTopLevelFilter;
        set => diagnosticDisableTopLevelFilter = value;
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

    public bool DiagnosticDisablePlaySoundHook
    {
        get => diagnosticDisablePlaySoundHook;
        set
        {
            diagnosticDisablePlaySoundHook = value;
            ApplyHookStates();
        }
    }

    public bool DiagnosticDisablePlayClipSoundHook
    {
        get => diagnosticDisablePlayClipSoundHook;
        set
        {
            diagnosticDisablePlayClipSoundHook = value;
            ApplyHookStates();
        }
    }

    public bool DiagnosticDisablePlaySystemSoundHook
    {
        get => diagnosticDisablePlaySystemSoundHook;
        set
        {
            diagnosticDisablePlaySystemSoundHook = value;
            ApplyHookStates();
        }
    }

    public bool DiagnosticDisableAllHooks
    {
        get => diagnosticDisableAllHooks;
        set
        {
            diagnosticDisableAllHooks = value;
            ApplyHookStates();
        }
    }

    private void ApplyHookStates()
    {
        SetHookState(playSoundHook, diagnosticDisableAllHooks || diagnosticDisablePlaySoundHook);
        SetHookState(playClipSoundHook, diagnosticDisableAllHooks || diagnosticDisablePlayClipSoundHook);
        SetHookState(playSystemSoundHook, diagnosticDisableAllHooks || diagnosticDisablePlaySystemSoundHook);
        SetHookState(internalHook, diagnosticDisableAllHooks || diagnosticDisableInternalHook);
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

    private void DisableInternalHook()
    {
        internalHook?.Dispose();
        internalHook = null;
    }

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
        var handle = getResourceSyncHook!.Original(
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
        var handle = getResourceAsyncHook!.Original(
            resourceManager, categoryId, resourceType, resourceHash, path, getResParams, isUnknown, unk8, unk9);
        RememberScdResource(handle, path);
        return handle;
    }

    private nint OnLoadSoundFile(nint resourceHandle, uint a2)
    {
        var result = loadSoundFileHook!.Original(resourceHandle, a2);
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
    /// <see cref="SoundVolumeCategory.Player"/>; other characters' effects are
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
                return internalHook!.Original(soundInfo, soundIndex);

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
                    return internalHook!.Original(soundInfo, soundIndex);
                }

                var owner = FindActiveSoundData((nint)dataPointer);
                if (owner != null)
                    Interlocked.Increment(ref internalOwnerFound);
                else
                    Interlocked.Increment(ref internalOwnerMissing);

                // Unknown owner: keep the old (mute) behaviour so remote crafting
                // layers are still filtered.
                var isRemoteOther = owner == null || owner->VolumeCategory == SoundVolumeCategory.Other;

                if (isRemoteOther)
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

                if (captureEnabled)
                    RecordInternalTrace(mappedPath, soundIndex, dataPointer, suppressed: false);
            }

            if (currentInternalIndices != null)
                currentInternalIndices.Add($"0x{dataPointer:X}:{soundIndex}");

            if (dataPointer != 0 && mappedPath != null && internalBankIndices.Count < MaxTraceEntries)
            {
                Interlocked.Increment(ref internalMappedMatches);
                internalBankIndices.TryAdd($"{mappedPath} -> 0x{dataPointer:X}:{soundIndex}", 0);
                if (captureEnabled)
                    RecordInternalTrace(mappedPath, soundIndex, dataPointer, suppressed: false);
            }
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "PlaySpecificSound");
        }

        return internalHook!.Original(soundInfo, soundIndex);
    }

    private void* SuppressInternal()
    {
        return internalHook!.Original((long)noSoundInfoPtr, 0);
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

    private bool EnableHooks()
    {
        if (filterEnabled)
            return true;

        if (GameVersion != "unknown" && !string.Equals(GameVersion, SupportedGameVersion, StringComparison.OrdinalIgnoreCase))
        {
            StatusMessage =
                $"The filter is disabled because the game build is {GameVersion}, but this plugin was verified against {SupportedGameVersion}. " +
                "Update the plugin after the game patch.";
            log.Warning(StatusMessage);
            return false;
        }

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
            StatusMessage = "No game sound hooks could be resolved. This game build is probably not supported yet.";
            log.Warning(StatusMessage);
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
            StatusMessage = "The internal sound hook could not be resolved. This game build is probably not supported yet.";
            log.Warning(StatusMessage);
            DisposeHooks();
            return false;
        }

        StatusMessage = failures.Count == 0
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
        getResourceSyncHook = null;
        getResourceAsyncHook = null;
        loadSoundFileHook = null;

        playSoundHook?.Dispose();
        playClipSoundHook?.Dispose();
        playSystemSoundHook?.Dispose();
        playSoundHook = null;
        playClipSoundHook = null;
        playSystemSoundHook = null;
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
        lines.Add($"Muted playbacks: {MutedPlaybackCount}");
        lines.Add($"Restored recycled volumes: {Volatile.Read(ref restoredVolumeCount)}");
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

        var trace = PlayTrace;
        lines.Add($"Play trace ({trace.Count}):");
        lines.AddRange(trace);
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
        pathByDataPointer.Clear();
        playTrace.Clear();
        internalTrace.Clear();
        Interlocked.Exchange(ref mutedPlaybackCount, 0);
        Interlocked.Exchange(ref traceSequence, 0);
        Interlocked.Exchange(ref internalProbeCalls, 0);
        Interlocked.Exchange(ref internalMappedMatches, 0);
        Interlocked.Exchange(ref internalSuppressedCount, 0);
        Interlocked.Exchange(ref lastMutedRemoteCraftTicks, 0);
        Interlocked.Exchange(ref emoteContextUntil, 0);
        Interlocked.Exchange(ref captureStartTicks, Environment.TickCount64);
    }

    public void Dispose()
    {
        captureEnabled = false;
        filterEnabled = false;
        DisableInternalHook();
        DisposeHooks();
        FreeNoSound();
    }

    private SoundData* OnPlaySound(
        SoundManager* thisPtr,
        CStringPointer path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float speed,
        int a9,
        uint soundNumber,
        bool autoRelease,
        SoundVolumeCategory volumeCategory,
        bool a13,
        int midiNote,
        bool a15,
        bool defaultFadeOut,
        bool isPositional,
        bool a18)
    {
        var hook = playSoundHook;
        if (hook is null)
            return null;

        var resourcePath = SafePathToString(path);
        if (IsEmotePath(resourcePath))
            Interlocked.Exchange(ref emoteContextUntil, Environment.TickCount64 + 3000);
        var suppress = ShouldSuppress(resourcePath, soundNumber, volumeCategory);
        var suppressInternals = suppress
                                && volumeCategory == SoundVolumeCategory.Other
                                && IsPrimaryCraftingSoundPath(resourcePath);
        var previousSuppressingCraft = currentSuppressingCraft;
        if (suppressInternals)
            currentSuppressingCraft = true;

        var traceSeq = 0L;
        List<string>? internalIndices = null;
        var previousIndices = currentInternalIndices;
        if (captureEnabled)
        {
            traceSeq = Interlocked.Increment(ref traceSequence);
            internalIndices = new List<string>(4);
            currentInternalIndices = internalIndices;
        }

        try
        {
            if (!suppress && !IsMappedSoundPath(resourcePath))
            {
                var passthrough = hook.Original(
                    thisPtr,
                    path,
                    volume,
                    fadeInDuration,
                    posX,
                    posY,
                    posZ,
                    speed,
                    a9,
                    soundNumber,
                    autoRelease,
                    volumeCategory,
                    a13,
                    midiNote,
                    a15,
                    defaultFadeOut,
                    isPositional,
                    a18);

                if (passthrough != null)
                {
                    var recycled = RestoreReusedVolume(passthrough, volume, force: true);
                    LogEmoteDiagnostic(resourcePath, volume, passthrough, recycled);
                }
                return passthrough;
            }

            // Play at the original volume so the engine initialises positional/random
            // sounds normally, then mute in FinishPlayback before the next mix. Passing
            // volume 0 here can leave point sounds without a valid random-sound bank.
            var result = hook.Original(
                thisPtr,
                path,
                volume,
                fadeInDuration,
                posX,
                posY,
                posZ,
                speed,
                a9,
                soundNumber,
                autoRelease,
                volumeCategory,
                a13,
                midiNote,
                a15,
                defaultFadeOut,
                isPositional,
                a18);

            return FinishPlayback(result, resourcePath, suppress, "PlaySound", traceSeq, internalIndices, volume);
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "PlaySound");
            return null;
        }
        finally
        {
            currentInternalIndices = previousIndices;
            currentSuppressingCraft = previousSuppressingCraft;
        }
    }

    private SoundData* OnPlayClipSound(
        SoundManager* thisPtr,
        CStringPointer path,
        float volume,
        uint fadeInDuration,
        float posX,
        float posY,
        float posZ,
        float playbackSpeed,
        int a9,
        uint soundNumber,
        bool autoRelease,
        bool a12)
    {
        var hook = playClipSoundHook;
        if (hook is null)
            return null;

        var resourcePath = SafePathToString(path);
        if (IsEmotePath(resourcePath))
            Interlocked.Exchange(ref emoteContextUntil, Environment.TickCount64 + 3000);

        if (!diagnosticMuteAllPlayerNoises && !IsMappedSoundPath(resourcePath))
        {
            var passthrough = hook.Original(
                thisPtr,
                path,
                volume,
                fadeInDuration,
                posX,
                posY,
                posZ,
                playbackSpeed,
                a9,
                soundNumber,
                autoRelease,
                a12);

            if (passthrough != null)
            {
                var recycled = RestoreReusedVolume(passthrough, volume, force: true);
                LogEmoteDiagnostic(resourcePath, volume, passthrough, recycled);
            }
            return passthrough;
        }

        var traceSeq = 0L;
        List<string>? internalIndices = null;
        var previousIndices = currentInternalIndices;
        if (captureEnabled)
        {
            traceSeq = Interlocked.Increment(ref traceSequence);
            internalIndices = new List<string>(4);
            currentInternalIndices = internalIndices;
        }

        try
        {
            var result = hook.Original(
                thisPtr,
                path,
                volume,
                fadeInDuration,
                posX,
                posY,
                posZ,
                playbackSpeed,
                a9,
                soundNumber,
                autoRelease,
                a12);

            // PlayClipSound has no volume category argument, so decide after the
            // sound data has been filled in and mute it before the next mix.
            return FinishPlayback(result, resourcePath, suppress: false, "PlayClipSound", traceSeq, internalIndices, volume);
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "PlayClipSound");
            return null;
        }
        finally
        {
            currentInternalIndices = previousIndices;
        }
    }

    private SoundData* OnPlaySystemSound(
        SoundManager* thisPtr,
        CStringPointer path,
        float volume,
        uint soundNumber,
        uint fadeInDuration,
        bool autoRelease,
        SoundVolumeCategory volumeCategory)
    {
        var hook = playSystemSoundHook;
        if (hook is null)
            return null;

        var resourcePath = SafePathToString(path);
        if (IsEmotePath(resourcePath))
            Interlocked.Exchange(ref emoteContextUntil, Environment.TickCount64 + 3000);
        var suppress = ShouldSuppress(resourcePath, soundNumber, volumeCategory);
        var suppressInternals = suppress
                                && volumeCategory == SoundVolumeCategory.Other
                                && IsPrimaryCraftingSoundPath(resourcePath);
        var previousSuppressingCraft = currentSuppressingCraft;
        if (suppressInternals)
            currentSuppressingCraft = true;

        var traceSeq = 0L;
        List<string>? internalIndices = null;
        var previousIndices = currentInternalIndices;
        if (captureEnabled)
        {
            traceSeq = Interlocked.Increment(ref traceSequence);
            internalIndices = new List<string>(4);
            currentInternalIndices = internalIndices;
        }

        try
        {
            if (!suppress && !IsMappedSoundPath(resourcePath))
            {
                var passthrough = hook.Original(
                    thisPtr,
                    path,
                    volume,
                    soundNumber,
                    fadeInDuration,
                    autoRelease,
                    volumeCategory);

                if (passthrough != null)
                {
                    var recycled = RestoreReusedVolume(passthrough, volume, force: true);
                    LogEmoteDiagnostic(resourcePath, volume, passthrough, recycled);
                }
                return passthrough;
            }

            var result = hook.Original(
                thisPtr,
                path,
                volume,
                soundNumber,
                fadeInDuration,
                autoRelease,
                volumeCategory);

            return FinishPlayback(result, resourcePath, suppress, "PlaySystemSound", traceSeq, internalIndices, volume);
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "PlaySystemSound");
            return null;
        }
        finally
        {
            currentInternalIndices = previousIndices;
            currentSuppressingCraft = previousSuppressingCraft;
        }
    }

    private SoundData* FinishPlayback(
        SoundData* result,
        string? resourcePath,
        bool suppress,
        string source,
        long traceSeq,
        List<string>? internalIndices,
        float requestedVolume)
    {
        if (result is null)
            return null;

        try
        {
            var category = result->VolumeCategory;
            var muted = suppress || ShouldSuppress(resourcePath, result->SoundNumber, category);

            RememberDataPointer(result, resourcePath);

            if (muted)
            {
                var volumeBeforeMute = result->GetVolume();
                if (volumeBeforeMute <= 0f)
                    volumeBeforeMute = requestedVolume;
                if (volumeBeforeMute <= 0f)
                    volumeBeforeMute = 1f;

                mutedSoundData[(nint)result] = (volumeBeforeMute, Environment.TickCount64);
                result->SetVolume(0f, 0);
                Interlocked.Increment(ref mutedPlaybackCount);

                if (category == SoundVolumeCategory.Other
                    && !result->IsLocalPlayer
                    && IsPrimaryCraftingSoundPath(resourcePath))
                {
                    Interlocked.Exchange(ref lastMutedRemoteCraftTicks, Environment.TickCount64);
                }
            }
            else
            {
                RestoreReusedVolume(result, requestedVolume);
            }

            RecordPlayback(resourcePath, result->SoundNumber, category, result->IsLocalPlayer, source, muted);
            RecordTrace(source, resourcePath, result->SoundNumber, category, result->IsLocalPlayer, muted, traceSeq, internalIndices, requestedVolume);
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "FinishPlayback");
        }

        return result;
    }

    /// <summary>
    /// The game recycles SoundData nodes. A craft sound muted with SetVolume(0)
    /// can hand the same node to an unrelated sound (emote, instrument, UI), which
    /// would then stay silent even though it was never muted. Restore the volume the
    /// caller asked for whenever a previously muted node is reused.
    /// </summary>
    private bool RestoreReusedVolume(SoundData* sound, float requestedVolume, bool force = false)
    {
        if (sound is null)
            return false;

        try
        {
            var previouslyMuted = mutedSoundData.TryRemove((nint)sound, out var muted);
            var target = requestedVolume;
            if (previouslyMuted && target <= 0f)
                target = muted.VolumeBeforeMute;

            if (target <= 0f)
                return previouslyMuted;

            var silent = sound->GetVolume() <= 0f;
            if (force || previouslyMuted || silent)
            {
                sound->SetVolume(target, 0);
                if (previouslyMuted)
                    Interlocked.Increment(ref restoredVolumeCount);
            }
            else
            {
                return previouslyMuted;
            }

            if (mutedSoundData.Count > 1024)
            {
                var cutoff = Environment.TickCount64 - 60_000;
                foreach (var pair in mutedSoundData)
                {
                    if (pair.Value.Ticks < cutoff)
                        mutedSoundData.TryRemove(pair.Key, out _);
                }
            }

            return previouslyMuted;
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "RestoreReusedVolume");
            return false;
        }
    }

    private void LogEmoteDiagnostic(string? path, float requestedVolume, SoundData* sound, bool recycled)
    {
        if (!IsEmotePath(path))
            return;

        if (Interlocked.Increment(ref emoteDiagnosticCount) > 20)
            return;

        var current = -1f;
        try
        {
            current = sound->GetVolume();
        }
        catch
        {
            // Diagnostic only.
        }

        log.Information(
            $"[emote] {path} requested={requestedVolume:F3} current={current:F3} recycled={recycled} ptr=0x{(nint)sound:X}");
    }

    private static bool IsRelevantInternalPath(string path)
    {
        return path.StartsWith("sound/battle/live/se_craft_", StringComparison.OrdinalIgnoreCase)
               || path.StartsWith("sound/vfx/live/se_vfx_live_", StringComparison.OrdinalIgnoreCase)
               || path.Equals("sound/vfx/se_vfx_common.scd", StringComparison.OrdinalIgnoreCase);
    }

    private void RememberDataPointer(SoundData* sound, string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var handle = sound->SoundResourceHandle;
            if (handle == null)
                return;

            var now = Environment.TickCount64;
            if (handle->Blob != null)
                pathByDataPointer[(nint)handle->Blob] = (NormalizePath(path), now);

            var legacyPointer = Marshal.ReadIntPtr((nint)handle + ResourceDataPointerOffset);
            if (legacyPointer != nint.Zero)
                pathByDataPointer[legacyPointer] = (NormalizePath(path), now);
        }
        catch (Exception ex)
        {
            LogDetourFailure(ex, "RememberDataPointer");
        }
    }

    private void RecordTrace(        string source,
        string? path,
        uint soundNumber,
        SoundVolumeCategory category,
        bool isLocalPlayer,
        bool muted,
        long traceSeq,
        List<string>? internalIndices,
        float requestedVolume)
    {
        if (!captureEnabled || traceSeq == 0)
            return;

        var elapsed = Environment.TickCount64 - Interlocked.Read(ref captureStartTicks);
        var normalized = string.IsNullOrWhiteSpace(path) ? "?" : NormalizePath(path);
        var indices = internalIndices is { Count: > 0 }
            ? string.Join(",", internalIndices.Distinct())
            : "-";

        playTrace.Enqueue(
            $"#{traceSeq} +{elapsed}ms {source} {normalized}/{soundNumber} | {category} | {(isLocalPlayer ? "local" : "not-local")} | muted={muted} | vol={requestedVolume:F3} | internal=[{indices}]");

        while (playTrace.Count > MaxTraceEntries)
            playTrace.TryDequeue(out _);
    }

    private void RecordPlayback(string? path, uint soundNumber, SoundVolumeCategory category, bool isLocalPlayer, string source, bool muted)
    {
        if (!captureEnabled || string.IsNullOrWhiteSpace(path) || !IsMappedSoundPath(path))
            return;

        var normalized = NormalizePath(path);
        var entry = $"{normalized}/{soundNumber}";
        if (capturedPaths.Count < MaxCapturedEntries)
            capturedPaths.TryAdd(entry, 0);

        if (muted && suppressedSounds.Count < MaxCapturedEntries)
            suppressedSounds.TryAdd(entry, 0);

        if (capturedCategories.Count < MaxCapturedEntries)
        {
            var row = $"{entry} | {category} | {(isLocalPlayer ? "local" : "not-local")} | {source}";
            capturedCategories.TryAdd(muted ? $"{row} | muted" : row, 0);
        }
    }

    private bool ShouldSuppress(string? path, uint soundNumber, SoundVolumeCategory category)
    {
        if (!filterEnabled || diagnosticDisableTopLevelFilter)
            return false;

        if (diagnosticMuteAllPlayerNoises)
            return category != SoundVolumeCategory.BypassVolumeRules
                   && category != SoundVolumeCategory.NoPlay;

        if (category != SoundVolumeCategory.Other)
            return false;

        // se_vfx_common.scd is shared with pets, combat and other unrelated effects,
        // so it is deliberately never filtered by path/index.
        return IsPrimaryCraftingSoundPath(path);
    }

    private static string? SafePathToString(CStringPointer path)
    {
        if (!path.HasValue)
            return null;

        try
        {
            return path.ToString();
        }
        catch
        {
            return null;
        }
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

    private bool IsPrimaryCraftingSoundPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;

        var normalized = NormalizePath(path);
        if (!IsMappedSoundPath(normalized) || IsSharedVfxPath(normalized))
            return false;

        if (normalized.StartsWith("sound/battle/live/se_craft_", StringComparison.OrdinalIgnoreCase))
            return true;

        return normalized.StartsWith("sound/vfx/live/se_vfx_live_", StringComparison.OrdinalIgnoreCase)
               && (normalized.Contains("makeball_", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("make_finish_", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("make_fail", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("baf_craft", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("craft_success", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("action_success", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("action_great", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("action_fail", StringComparison.OrdinalIgnoreCase)
                   || normalized.Contains("observe", StringComparison.OrdinalIgnoreCase));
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
