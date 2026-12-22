using HarmonyLib;
using OpenHand.Client;
using OpenHand.Common;
using OpenHand.Patches;
using OpenHand.Server;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Server;

namespace OpenHand;

public sealed class OpenHandModSystem : ModSystem
{
    private const string HarmonyId = "openhand.vs1227";
    private Harmony? harmony;
    private OpenHandClientController? clientController;
    private OpenHandServerController? serverController;
    private OpenHandClientConfig clientConfig = new();
    private OpenHandSettingsDialog? settingsDialog;

    internal static ICoreClientAPI? ClientApi { get; private set; }

    // Side-agnostic handle for shared services that need the mod loader on
    // either side (CarryOnInterop's carry-state resolution). Set by whichever
    // Start method runs; single-player keeps the client value.
    internal static ICoreAPI? AnyApi { get; private set; }

    /// <summary>
    /// Current hotbar centering translation in screen pixels, or zero when
    /// inactive. Client renderers may add this to hotbar-attached coordinates.
    /// Read during rendering; do not cache across frames or world transitions.
    /// </summary>
    public static int HotbarCenteringOffsetX => HudHotbarPatch.CenteringOffsetX;

    internal static HashSet<string> AppliedPatches { get; } = new();

    internal static HashSet<string> FailedPatches { get; } = new();

    public override void StartClientSide(ICoreClientAPI api)
    {
        ClientApi = api;
        AnyApi = api;
        ApplyPatches(api);
        ApplyClientConfig(api);
        clientController = new OpenHandClientController(
            api, () => ToggleSettingsDialog(api),
            () => clientConfig.ShowIndicator,
            () => clientConfig.DoubleTapHotbarKey,
            () => clientConfig.MainHandEnabled,
            () => clientConfig.EmptyOffhandEnabled);
        ReportClientConflicts();

        // GL texture IDs change across world transitions and texture reloads;
        // drop the cached indicator texture so it is re-uploaded next render.
        api.Event.LeftWorld += Patches.HudHotbarPatch.OnLeftWorld;
        api.Event.LeftWorld += Patches.CarryOnHudPatch.ResetLastGeometry;
        api.Event.ReloadTextures += Patches.HudHotbarPatch.ResetIconTexture;

        RegisterStatusCommand(api);

        if (api.ModLoader.IsModEnabled("foreverempty"))
        {
            Mod.Logger.Warning("Forever Empty is enabled. Remove it before using Open Hand; the two selected-hand implementations are incompatible.");
        }
    }

    public override void StartServerSide(ICoreServerAPI api)
    {
        AnyApi = api;
        ApplyPatches(api);
        serverController = new OpenHandServerController(api);
        RegisterServerStatusCommand(api);

        if (api.ModLoader.IsModEnabled("foreverempty"))
        {
            Mod.Logger.Warning("Forever Empty is enabled. Remove it before using Open Hand; the two selected-hand implementations are incompatible.");
        }
    }

    // Applied one patch class at a time so a single mismatched game-version
    // target can never disable the remaining verified substitution patches.
    private static readonly Type[] PatchTypes =
    [
        typeof(ActiveHandPatch),
        typeof(HudHotbarPatch),
        typeof(OffhandInventoryPatch),
        typeof(OffhandEntityPatch),
        typeof(OffhandFlipPatch),
        typeof(CarryOnHudPatch),
        typeof(CarryOnRenderOrderPatch)
    ];

    private void ApplyPatches(ICoreAPI api)
    {
        harmony ??= new Harmony(HarmonyId);
        foreach (Type patchType in PatchTypes)
        {
            try
            {
                // Single-player starts both sides in one process. Harmony
                // appends duplicate patch methods if registered twice.
                System.Reflection.MethodBase? target = patchType.Name switch
                {
                    nameof(ActiveHandPatch) => ActiveHandPatch.TargetMethod(),
                    nameof(HudHotbarPatch) => HudHotbarPatch.TargetMethod(),
                    nameof(OffhandInventoryPatch) => OffhandInventoryPatch.TargetMethod(),
                    nameof(OffhandEntityPatch) => OffhandEntityPatch.TargetMethod(),
                    nameof(OffhandFlipPatch) => OffhandFlipPatch.TargetMethod(),
                    nameof(CarryOnHudPatch) => CarryOnHudPatch.TargetMethod(),
                    nameof(CarryOnRenderOrderPatch) => CarryOnRenderOrderPatch.TargetMethod(),
                    _ => null
                };
                if (target is null)
                {
                    // Harmony throws for a null TargetMethod(); report the
                    // graceful skip in one line instead of an Error with a
                    // stack trace. The CarryOn targets are null whenever
                    // CarryOn is not installed — the normal case on game
                    // lines CarryOn has not shipped for yet.
                    FailedPatches.Add(patchType.Name);
                    bool optional = patchType == typeof(CarryOnHudPatch) || patchType == typeof(CarryOnRenderOrderPatch);
                    if (optional)
                        api.Logger.Notification(
                            "Open Hand skipped the optional {0} patch: CarryOn's target is not present (CarryOn not installed, or its internals were renamed).",
                            patchType.Name);
                    else
                        api.Logger.Warning(
                            "Open Hand skipped the {0} patch: its Vintage Story target was not found in this game version.",
                            patchType.Name);
                    continue;
                }
                if (Harmony.GetPatchInfo(target)?.Owners.Contains(HarmonyId) == true)
                {
                    AppliedPatches.Add(patchType.Name);
                    continue;
                }
                harmony.CreateClassProcessor(patchType).Patch();
                AppliedPatches.Add(patchType.Name);
            }
            catch (Exception exception)
            {
                FailedPatches.Add(patchType.Name);
                api.Logger.Error(
                    "Open Hand skipped the {0} patch because its Vintage Story target could not be applied: {1}",
                    patchType.Name,
                    exception);
            }
        }
    }

    // Client-only indicator and wheel-entry preference; selection sync is unchanged.
    private void ApplyClientConfig(ICoreClientAPI api)
    {
        OpenHandClientConfig? loadedConfig;
        try
        {
            loadedConfig = api.LoadModConfig<OpenHandClientConfig>(OpenHandClientConfig.ConfigFileName);
        }
        catch (Exception exception)
        {
            Mod.Logger.Error("Open Hand client config could not be parsed; using defaults: {0}", exception.Message);
            loadedConfig = null;
        }

        clientConfig = loadedConfig ?? new OpenHandClientConfig();
        IconAnchorMode anchorMode = OpenHandClientConfig.ParseIconAnchor(clientConfig.IconAnchor);
        if (!OpenHandClientConfig.IsKnownIconAnchor(clientConfig.IconAnchor))
        {
            Mod.Logger.Warning(
                "Open Hand client config has unknown iconAnchor '{0}'; using 'auto'. Expected auto, offhandGap, left, or right.",
                clientConfig.IconAnchor ?? "");
        }

        HudHotbarPatch.ApplyConfig(clientConfig, anchorMode);

        try
        {
            // Persists defaults on first run; existing files are re-written
            // unchanged (configs here carry no comments to preserve).
            api.StoreModConfig(clientConfig, OpenHandClientConfig.ConfigFileName);
        }
        catch (Exception exception)
        {
            Mod.Logger.Error("Open Hand client config could not be saved: {0}", exception.Message);
        }
    }

    // Shared by the chat commands and the settings dialog: mutate, push to
    // runtime, persist. UI surfaces decide their own feedback.
    internal void ApplyAndSaveClientConfig(Action<OpenHandClientConfig> mutate)
    {
        bool wasMainHandEnabled = clientConfig.MainHandEnabled;
        bool wasEmptyOffhandEnabled = clientConfig.EmptyOffhandEnabled;
        mutate(clientConfig);
        HudHotbarPatch.ApplyConfig(
            clientConfig,
            OpenHandClientConfig.ParseIconAnchor(clientConfig.IconAnchor));
        if (wasMainHandEnabled && !clientConfig.MainHandEnabled)
        {
            clientController?.DisableMainHand();
        }

        // The feature switch gates the live substitution too: turning it off
        // while the offhand is substituted drops the substitution at once.
        if (wasEmptyOffhandEnabled && !clientConfig.EmptyOffhandEnabled)
        {
            clientController?.DisableEmptyOffhand();
        }

        try
        {
            ClientApi?.StoreModConfig(clientConfig, OpenHandClientConfig.ConfigFileName);
        }
        catch (Exception exception)
        {
            Mod.Logger.Error("Open Hand client config could not be saved: {0}", exception.Message);
        }
    }

    private void ToggleSettingsDialog(ICoreClientAPI api)
    {
        settingsDialog ??= new OpenHandSettingsDialog(
            api, () => clientConfig, ApplyAndSaveClientConfig);
        settingsDialog.Toggle();
    }

    private void SetIndicatorVisibility(ICoreClientAPI api, bool showIndicator)
    {
        clientConfig.ShowIndicator = showIndicator;
        HudHotbarPatch.ApplyConfig(
            clientConfig,
            OpenHandClientConfig.ParseIconAnchor(clientConfig.IconAnchor));

        try
        {
            api.StoreModConfig(clientConfig, OpenHandClientConfig.ConfigFileName);
            api.ShowChatMessage(
                $"Open Hand visual indicator is now {(showIndicator ? "on" : "off")}.");
        }
        catch (Exception exception)
        {
            Mod.Logger.Error(
                "Open Hand client config could not be saved after changing indicator visibility: {0}",
                exception.Message);
            api.ShowChatMessage(
                $"Open Hand visual indicator is now {(showIndicator ? "on" : "off")}, but the setting could not be saved.");
        }
    }

    private TextCommandResult SetHotbarCentering(ICoreClientAPI api, bool enabled)
    {
        clientConfig.CenterHotbar = enabled;
        HudHotbarPatch.ApplyConfig(clientConfig, OpenHandClientConfig.ParseIconAnchor(clientConfig.IconAnchor));
        string message = enabled
            ? "Open Hand centering enabled for compatible layouts. Use .openhand status to check whether it is active."
            : "Open Hand centering disabled.";
        try
        {
            api.StoreModConfig(clientConfig, OpenHandClientConfig.ConfigFileName);
        }
        catch (Exception exception)
        {
            Mod.Logger.Error("Open Hand centering preference could not be saved: {0}", exception.Message);
            message += " The setting could not be saved.";
        }
        return TextCommandResult.Success(message);
    }

    // Double-tap affects only the client controller's enabled check, which
    // reads the live config, so no runtime push is needed here.
    private TextCommandResult SetDoubleTap(bool enabled)
    {
        clientConfig.DoubleTapHotbarKey = enabled;
        string message = enabled
            ? "Open Hand double-tap enabled: pressing the active slot's number key selects the empty hand."
            : "Open Hand double-tap disabled.";
        try
        {
            ClientApi?.StoreModConfig(clientConfig, OpenHandClientConfig.ConfigFileName);
        }
        catch (Exception exception)
        {
            Mod.Logger.Error("Open Hand double-tap preference could not be saved: {0}", exception.Message);
            message += " The setting could not be saved.";
        }
        return TextCommandResult.Success(message);
    }

    private TextCommandResult SetMainHand(bool enabled)
    {
        ApplyAndSaveClientConfig(c => c.MainHandEnabled = enabled);
        string message = enabled
            ? "Open Hand main-hand selection enabled."
            : "Open Hand main-hand selection disabled.";
        ClientApi?.ShowChatMessage(message);
        return TextCommandResult.Success(message);
    }

    // Client-side feature switch for the empty offhand; mirrors SetDoubleTap.
    // Disabling here also drops any live substitution.
    private TextCommandResult SetEmptyOffhand(bool enabled)
    {
        ApplyAndSaveClientConfig(c => c.EmptyOffhandEnabled = enabled);
        string message = enabled
            ? "Open Hand empty offhand enabled: the toggle hotkey is active."
            : "Open Hand empty offhand disabled.";
        ClientApi?.ShowChatMessage(message);
        return TextCommandResult.Success(message);
    }

    // Generic conflict detection: WHO patches the methods Open Hand relies on
    // (via Harmony patch ownership), never WHAT mod it is. Behavior never
    // branches on these names; they only shape warning text.
    private static OpenHandConflictScanner.ConflictReport ScanConflicts()
    {
        return OpenHandConflictScanner.Scan(
            Patches.ActiveHandPatch.TargetMethod(),
            Patches.HudHotbarPatch.TargetMethod(),
            HarmonyId);
    }

    private void ReportClientConflicts()
    {
        OpenHandConflictScanner.ConflictReport report = ScanConflicts();
        foreach (string owner in report.SelectionPatchOwners)
        {
            Mod.Logger.Warning(
                "Another mod ({0}) patches the hotbar slot resolution Open Hand substitutes: {1}",
                owner,
                OpenHandConflictScanner.HintFor(owner, selectionPatch: true));
        }

        foreach (string owner in report.HudPatchOwners)
        {
            Mod.Logger.Notification(
                "Another mod ({0}) customizes the hotbar HUD. If the Open Hand indicator overlaps other cells, set IconAnchor or IconOffsetX/IconOffsetY in openhand.json. ({1})",
                owner,
                OpenHandConflictScanner.HintFor(owner, selectionPatch: false));
        }
    }

    // The chat command is registered on BOTH sides: client commands live under
    // the '.' prefix while '/' reaches the server's registry, so the
    // documented `/openhand status` form only exists if the server knows the
    // command too. In single-player the client runs in-process, letting the
    // server handler surface the client-side HUD diagnostics as well.
    private void RegisterServerStatusCommand(ICoreServerAPI api)
    {
        api.ChatCommands.Create("openhand")
            .WithDescription("Open Hand diagnostics")
            .RequiresPrivilege(Privilege.chat)
            .BeginSubCommand("status")
            .WithDescription("Reports the current Open Hand selection and integration status")
            .HandleWith(args =>
            {
                var lines = new List<string>();
                IPlayer? player = args.Caller.Player;
                if (player is null)
                {
                    lines.Add("No player is loaded.");
                }
                else
                {
                    OpenHandSelectionState state = OpenHandRuntime.Get(player);
                    lines.Add($"Selected: {(state.IsSelected ? "yes" : "no")}");
                    lines.Add($"Remembered hotbar slot: {state.RememberedHotbarSlot}");
                    lines.Add($"Server revision: {state.Revision}");
                    lines.Add($"Empty offhand: {(OpenHandRuntime.IsOffhandEmpty(player) ? "active" : "off")} (revision {OpenHandRuntime.GetOffhandState(player).Revision})");
                    lines.Add(CarryOnInterop.Describe());
                    if (CarryOnInterop.IsCarryingHands(player.Entity))
                    {
                        lines.Add("Hands carry: ACTIVE — selection and the empty-offhand toggle are locked until the block is placed or dropped.");
                    }
                }

                lines.Add($"Applied patches: {(AppliedPatches.Count > 0 ? string.Join(", ", AppliedPatches) : "none")}");
                lines.Add($"Failed patches: {(FailedPatches.Count > 0 ? string.Join(", ", FailedPatches) : "none")}");
                lines.Add($"Forever Empty conflict: {(api.ModLoader.IsModEnabled("foreverempty") ? "DETECTED - remove it" : "none")}");

                // Single-player only: the client HUD runs in this process.
                if (ClientApi is not null)
                {
                    lines.Add($"Icon placement: {Patches.HudHotbarPatch.DescribeIconPlacement()}");
                    OpenHandConflictScanner.ConflictReport clientReport = ScanConflicts();
                    lines.Add($"HUD patch owners: {(clientReport.HudPatchOwners.Count > 0 ? string.Join(", ", clientReport.HudPatchOwners) : "none")}");
                }

                return TextCommandResult.Success(string.Join("\n", lines), "openhand-status");
            })
            .EndSubCommand();
    }

    private void RegisterStatusCommand(ICoreClientAPI api)
    {
        api.ChatCommands.Create("openhand")
            .WithDescription("Open Hand diagnostics")
            .BeginSubCommand("status")
            .WithDescription("Reports the current Open Hand selection and integration status")
            .HandleWith(_ =>
            {
                var lines = new List<string>();
                IClientPlayer? player = api.World?.Player;
                if (player is null)
                {
                    lines.Add("No world or player is loaded.");
                }
                else
                {
                    OpenHandSelectionState state = OpenHandRuntime.Get(player);
                    lines.Add($"Selected: {(state.IsSelected ? "yes" : "no")}");
                    lines.Add($"Remembered hotbar slot: {state.RememberedHotbarSlot}");
                    lines.Add($"Server revision: {state.Revision}");
                    lines.Add($"Empty offhand: {(OpenHandRuntime.IsOffhandEmpty(player) ? "active" : "off")} (revision {OpenHandRuntime.GetOffhandState(player).Revision})");
                    lines.Add(CarryOnInterop.Describe());
                    if (CarryOnInterop.IsCarryingHands(player.Entity))
                    {
                        lines.Add("Hands carry: ACTIVE — selection and the empty-offhand toggle are locked until the block is placed or dropped.");
                    }
                }

                lines.Add($"Applied patches: {(AppliedPatches.Count > 0 ? string.Join(", ", AppliedPatches) : "none")}");
                lines.Add($"Failed patches: {(FailedPatches.Count > 0 ? string.Join(", ", FailedPatches) : "none")}");
                lines.Add($"Forever Empty conflict: {(api.ModLoader.IsModEnabled("foreverempty") ? "DETECTED - remove it" : "none")}");
                lines.Add($"Icon placement: {Patches.HudHotbarPatch.DescribeIconPlacement()}");
                OpenHandConflictScanner.ConflictReport report = ScanConflicts();
                lines.Add($"Selection patch owners: {(report.SelectionPatchOwners.Count > 0 ? string.Join(", ", report.SelectionPatchOwners) : "none")}");
                lines.Add($"HUD patch owners: {(report.HudPatchOwners.Count > 0 ? string.Join(", ", report.HudPatchOwners) : "none")}");
                api.ShowChatMessage(string.Join("\n", lines));
                return TextCommandResult.Success("", "openhand-status");
            })
            .EndSubCommand()
            .BeginSubCommand("indicator")
            .WithDescription("Controls the client-only Open Hand visual indicator")
            .BeginSubCommand("on")
            .WithDescription("Shows the Open Hand visual indicator")
            .HandleWith(_ =>
            {
                SetIndicatorVisibility(api, true);
                return TextCommandResult.Success("", "openhand-indicator-on");
            })
            .EndSubCommand()
            .BeginSubCommand("off")
            .WithDescription("Hides the Open Hand visual indicator")
            .HandleWith(_ =>
            {
                SetIndicatorVisibility(api, false);
                return TextCommandResult.Success("", "openhand-indicator-off");
            })
            .EndSubCommand()
            .BeginSubCommand("toggle")
            .WithDescription("Toggles the Open Hand visual indicator")
            .HandleWith(_ =>
            {
                SetIndicatorVisibility(api, !clientConfig.ShowIndicator);
                return TextCommandResult.Success("", "openhand-indicator-toggle");
            })
            .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("center")
            .WithDescription("Opts into centering the visible automatic hotbar extension")
            .BeginSubCommand("on")
            .WithDescription("Enables centering for compatible layouts")
            .HandleWith(_ => SetHotbarCentering(api, true))
            .EndSubCommand()
            .BeginSubCommand("off")
            .WithDescription("Restores the original hotbar position")
            .HandleWith(_ => SetHotbarCentering(api, false))
            .EndSubCommand()
            .BeginSubCommand("toggle")
            .WithDescription("Toggles the saved hotbar centering preference")
            .HandleWith(_ => SetHotbarCentering(api, !clientConfig.CenterHotbar))
            .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("doubletap")
            .WithDescription("Controls re-tap hotbar slot key entry into Open Hand")
            .BeginSubCommand("on")
            .WithDescription("Selects Open Hand when the active slot's number key is pressed again")
            .HandleWith(_ => SetDoubleTap(true))
            .EndSubCommand()
            .BeginSubCommand("off")
            .WithDescription("Restores vanilla same-slot key behavior")
            .HandleWith(_ => SetDoubleTap(false))
            .EndSubCommand()
            .BeginSubCommand("toggle")
            .WithDescription("Toggles the saved double-tap preference")
            .HandleWith(_ => SetDoubleTap(!clientConfig.DoubleTapHotbarKey))
            .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("mainhand")
            .WithDescription("Controls the main-hand Open Hand feature")
            .BeginSubCommand("on")
            .WithDescription("Enables Open Hand selection")
            .HandleWith(_ => SetMainHand(true))
            .EndSubCommand()
            .BeginSubCommand("off")
            .WithDescription("Disables Open Hand selection and drops an active selection when safe")
            .HandleWith(_ => SetMainHand(false))
            .EndSubCommand()
            .BeginSubCommand("toggle")
            .WithDescription("Toggles the saved main-hand feature switch")
            .HandleWith(_ => SetMainHand(!clientConfig.MainHandEnabled))
            .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("offhand")
            .WithDescription("Controls the empty-offhand toggle feature")
            .BeginSubCommand("on")
            .WithDescription("Enables the empty-offhand toggle hotkey")
            .HandleWith(_ => SetEmptyOffhand(true))
            .EndSubCommand()
            .BeginSubCommand("off")
            .WithDescription("Disables the empty-offhand toggle hotkey and drops any active substitution")
            .HandleWith(_ => SetEmptyOffhand(false))
            .EndSubCommand()
            .BeginSubCommand("toggle")
            .WithDescription("Toggles the saved empty-offhand preference")
            .HandleWith(_ => SetEmptyOffhand(!clientConfig.EmptyOffhandEnabled))
            .EndSubCommand()
            .EndSubCommand();
    }

    public override void Dispose()
    {
        settingsDialog?.Dispose();
        settingsDialog = null;
        HudHotbarPatch.DetachContinuousBackground();
        HudHotbarPatch.ResetIconTexture();
        clientController?.Dispose();
        serverController?.Dispose();
        harmony?.UnpatchAll(HarmonyId);

        // These are static so ScanConflicts/status reporting can read them
        // without an instance reference, but that means they otherwise
        // outlive this instance: a later world's ApplyPatches would only add
        // to whatever this session left behind, so a patch that applied here
        // but fails in the next world would misreport as both applied and
        // failed. Clear on dispose so each new session starts from a clean
        // diagnostic slate.
        AppliedPatches.Clear();
        FailedPatches.Clear();

        ICoreClientAPI? clientApi = ClientApi;
        if (clientApi is not null)
        {
            clientApi.Event.LeftWorld -= Patches.HudHotbarPatch.OnLeftWorld;
            clientApi.Event.LeftWorld -= Patches.CarryOnHudPatch.ResetLastGeometry;
            clientApi.Event.ReloadTextures -= Patches.HudHotbarPatch.ResetIconTexture;
        }

        ClientApi = null;
        AnyApi = null;
    }
}
