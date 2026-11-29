using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;

namespace NoMoreCraftingNoises.Windows;

public class MainWindow : Window, IDisposable
{
    private readonly Plugin plugin;
    private string sessionLabel = "inn-craft";
    private bool diagnosticDisableInternalSuppression;
    private bool diagnosticDisableInternalHook;

    public MainWindow(Plugin plugin)
        : base("No More Crafting Noises###NoMoreCraftingNoisesMain", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(440, 390),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue)
        };

        this.plugin = plugin;
    }

    public void Dispose() { }

    public override void Draw()
    {
        ImGui.Text("Crafting audio filter");
        ImGui.Separator();

        var filterEnabled = plugin.SoundDiagnostics.IsFilterActive;
        ImGui.Text(filterEnabled ? "Filter: ON" : "Filter: OFF");
        ImGui.SameLine();
        ImGui.TextDisabled($"{plugin.SoundDiagnostics.MappedSoundPathCount} mapped paths");
        ImGui.SameLine();
        ImGui.TextDisabled($"game {plugin.SoundDiagnostics.GameVersion}");

        ImGui.TextWrapped("The filter mutes mapped crafting-specific sounds classified as Other at the moment the game starts them, so they never reach the mixer. Shared banks such as se_vfx_common.scd are excluded because they contain unrelated effects such as pets and combat. Player-category sounds are left alone.");
        if (!filterEnabled)
            ImGui.TextWrapped(plugin.SoundDiagnostics.StatusMessage ?? "The filter could not start. Check the plugin log for signature or hook errors.");

        if (plugin.SoundDiagnostics.IsCapturing)
        {
            if (ImGui.Button("Stop diagnostics"))
            {
                plugin.SoundDiagnostics.SetCaptureEnabled(false);
                ExportSession();
            }
        }
        else if (ImGui.Button("Start diagnostics"))
        {
            plugin.SoundDiagnostics.SetCaptureEnabled(true);
        }

        ImGui.SameLine();
        if (ImGui.Button("Clear report"))
            plugin.SoundDiagnostics.ClearCapturedPaths();

        var capturedPaths = plugin.SoundDiagnostics.CapturedPaths;
        var capturedCategories = plugin.SoundDiagnostics.CapturedCategories;
        var suppressedSounds = plugin.SoundDiagnostics.SuppressedSounds;
        var internalBankIndices = plugin.SoundDiagnostics.InternalBankIndices;
        var internalTrace = plugin.SoundDiagnostics.InternalTrace;
        var playTrace = plugin.SoundDiagnostics.PlayTrace;
        ImGui.SameLine();
        if (ImGui.Button("Copy report"))
            ImGui.SetClipboardText(string.Join(Environment.NewLine, plugin.SoundDiagnostics.BuildReport(sessionLabel)));

        ImGui.SameLine();
        if (ImGui.Button("Export session"))
            ExportSession();

        ImGui.SetNextItemWidth(260);
        ImGui.InputText("Session label", ref sessionLabel, 96);
        if (ImGui.Checkbox("Diagnostic: disable internal suppression", ref diagnosticDisableInternalSuppression))
            plugin.SoundDiagnostics.DiagnosticDisableInternalSuppression = diagnosticDisableInternalSuppression;
        ImGui.SameLine();
        if (ImGui.Checkbox("Diagnostic: disable internal hook", ref diagnosticDisableInternalHook))
            plugin.SoundDiagnostics.DiagnosticDisableInternalHook = diagnosticDisableInternalHook;
        ImGui.SameLine();
        ImGui.TextDisabled("i.e. temporarily turn the muting off");
        ImGui.TextDisabled($"Export folder: {plugin.SoundDiagnostics.ExportDirectory}");
        if (plugin.SoundDiagnostics.LastExportPath is { } lastExport)
            ImGui.TextDisabled($"Last export: {lastExport}");

        ImGui.Spacing();
        ImGui.Text($"Diagnostics: {(plugin.SoundDiagnostics.IsCapturing ? "capturing" : "stopped")}  |  Suppressed {plugin.SoundDiagnostics.InternalSuppressedCount} internal plays  |  {plugin.SoundDiagnostics.MappedSoundPathCount} mapped paths");
        using var report = ImRaii.Child("CaptureReport", Vector2.Zero, true);
        if (!report.Success)
            return;

        if (capturedPaths.Count == 0 && capturedCategories.Count == 0 && suppressedSounds.Count == 0 && playTrace.Count == 0)
        {
            ImGui.TextDisabled("No matching sound activity captured yet.");
            return;
        }

        ImGui.Text("Observed playback paths");
        foreach (var path in capturedPaths.TakeLast(20))
            ImGui.BulletText(path);

        ImGui.Spacing();
        ImGui.Text("Observed playback categories");
        foreach (var sound in capturedCategories.TakeLast(30))
            ImGui.BulletText(sound);

        ImGui.Spacing();
        ImGui.Text("Muted sounds");
        foreach (var sound in suppressedSounds.TakeLast(20))
            ImGui.BulletText(sound);

        if (internalBankIndices.Count > 0)
        {
            ImGui.Spacing();
            ImGui.Text("Internal bank indices");
            foreach (var line in internalBankIndices.TakeLast(30))
                ImGui.BulletText(line);
        }

        if (internalTrace.Count > 0)
        {
            ImGui.Spacing();
            ImGui.Text("Internal trace (last 50)");
            foreach (var line in internalTrace.TakeLast(50))
                ImGui.TextUnformatted(line);
        }

        if (playTrace.Count > 0)
        {
            ImGui.Spacing();
            ImGui.Text("Play trace (chronological, last 100)");
            foreach (var line in playTrace.TakeLast(100))
                ImGui.TextUnformatted(line);
        }
    }

    private void ExportSession()
    {
        var job = Plugin.PlayerState.IsLoaded ? Plugin.PlayerState.ClassJob.RowId.ToString() : "unknown";
        var zone = Plugin.ClientState.TerritoryType.ToString();
        plugin.SoundDiagnostics.ExportSession(sessionLabel, job, zone);
    }
}
