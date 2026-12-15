#nullable enable

using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Newtonsoft.Json;
using Silverpine.ModdingTools;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using UnityEngine;

namespace SilverpineGuardSystem;

[BepInPlugin(PluginGuid, PluginName, PluginVersion)]
[BepInDependency(
    Silverpine.ModdingTools.Plugin.PluginGuid,
    BepInDependency.DependencyFlags.HardDependency)]
public sealed partial class Plugin : BaseUnityPlugin
{
    public const string PluginGuid = "renegadex.silverpine.guardsystem";
    public const string PluginName = "Silverpine Guard System";
    public const string PluginVersion = "1.3.6";

    private static readonly FieldInfo ForbiddenFunctionsField =
        AccessTools.Field(typeof(NeuralNPC), "forbiddenNPCFunctions");
    private static readonly FieldInfo RunIdField =
        AccessTools.Field(typeof(SaveUI), "runID");
    private static readonly FieldInfo StaticIdField =
        AccessTools.Field(typeof(StaticIdentifier), "id");
    private static readonly MethodInfo DoorCanCloseMethod =
        AccessTools.Method(typeof(Door), "CanBeClosed");
    private static readonly MethodInfo DoorCloseMethod =
        AccessTools.Method(typeof(Door), "Close");
    private static readonly MethodInfo DoorOpenMethod =
        AccessTools.Method(typeof(Door), "Open");

    internal static Plugin Instance = null!;
    internal static ManualLogSource Log = null!;

    private GuardDatabase database = new();
    private GuardSave? currentSave;
    private string currentRunId = "";
    private Harmony harmony = null!;
    private float nextMaintenanceTime;
    private TaskCompletionSource<bool>? activeJusticePrompt;
    private NeuralNPC? activeJusticeGuard;
    private int sessionVersion;
    private int markedRosterCount = -1;
    private bool databaseWriteBlocked;
    private bool databaseDirty;
    private float nextDatabaseRetry;
    private readonly Dictionary<string, NeuralNPC> rosterByKey = new(StringComparer.OrdinalIgnoreCase);
    private int activePromptFineAmount = 100;
    private readonly Dictionary<string, GuardIncident> pendingGuardIncidents =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> suppressedDialogRumorKeys =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> playerGuardOpenedJailDoorKeys =
        new(StringComparer.OrdinalIgnoreCase);

    internal bool HasActiveSave => currentSave != null;

    private string DatabasePath => Path.Combine(
        Paths.ConfigPath,
        "SilverpineGuardSystem",
        "guards.json");

    private void Awake()
    {
        Instance = this;
        Log = Logger;
        DontDestroyOnLoad(gameObject);
        LoadDatabase();

        InventoryModTools.RegisterSession(
            PluginGuid + ".manager",
            "Guard & Jail Manager",
            GuardManagerWindow.Open,
            order: 310);

        harmony = new Harmony(PluginGuid);
        harmony.PatchAll(typeof(Plugin).Assembly);
        SerializationManager.OnFinishedLoadingSave -= HandleFinishedLoadingSave;
        SerializationManager.OnFinishedLoadingSave += HandleFinishedLoadingSave;
        Log.LogInfo("Registered Guard & Jail Manager in the ModTools inventory tab.");
    }

    // Silverpine can destroy the BepInEx startup object on a menu transition.
    // Keep the managed service alive through the game's live player instead.
    internal void RunManagedUpdate()
    {
        if (Time.unscaledTime < nextMaintenanceTime)
            return;

        nextMaintenanceTime = Time.unscaledTime + 0.5f;
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        if (markedRosterCount != NeuralNPC.neuralNPCs?.Count)
            ApplyGuardMarkers();
        MaintainSentence();
        if (databaseDirty && Time.unscaledTime >= nextDatabaseRetry)
            WriteDatabase();
    }

    internal void InvalidateRoster()
    {
        markedRosterCount = -1;
        indexedRosterCount = -1;
        rosterByKey.Clear();
        lastSentenceTurn = -1;
    }

    private void OnApplicationQuit()
    {
        CompleteJusticePrompt();
        GuardManagerWindow.CloseCurrent();
        if (databaseDirty)
            WriteDatabase();
    }

    private static void HandleFinishedLoadingSave()
    {
        if (ReferenceEquals(Instance, null))
            return;

        Instance.RefreshSaveIdentity(force: true);
        Instance.nextMaintenanceTime = 0;
    }

    private void ResetSession()
    {
        retryDoorClose = false;
        sessionVersion++;
        CompleteJusticePrompt();
        ResetPlayerGuardCase();
        pendingGuardIncidents.Clear();
        suppressedDialogRumorKeys.Clear();
        playerGuardOpenedJailDoorKeys.Clear();
        InvalidateRoster();
        InvalidateDoors();
        currentSave = null;
        currentRunId = "";
    }

    internal void RefreshSaveIdentity(bool force = false)
    {
        string? runId = !SerializationManager.loadingSave
            && MainMenuUI.Instance != null && !MainMenuUI.Instance.IsOpen()
            && SaveUI.Instance != null
                ? RunIdField?.GetValue(SaveUI.Instance) as string
                : null;
        if (!force && currentSave != null && runId == currentRunId)
            return;

        if (currentSave != null || force)
            ResetSession();
        if (string.IsNullOrWhiteSpace(runId))
            return;

        currentRunId = runId!;
        // A temporary run ID can exist before a game has actually started.
        // Register a new run in guards.json only on its first real change.
        currentSave = database.saves.TryGetValue(currentRunId, out GuardSave save)
            ? save : GuardSave.CreateDefault();
    }

    internal IReadOnlyList<NeuralNPC> GetLoadedNpcs()
    {
        if (NeuralNPC.neuralNPCs == null)
            return Array.Empty<NeuralNPC>();

        return NeuralNPC.neuralNPCs.Values
            .Where(npc => npc != null)
            .OrderBy(npc => npc.GetFinalName(), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    internal static string GetNpcKey(NeuralNPC npc) =>
        npc.IsCustomNPC()
            ? "custom:" + npc.GetFinalName()
            : npc.npcName.ToString();

    internal bool IsConfiguredGuard(NeuralNPC? npc)
    {
        return npc != null
            && currentSave != null
            && Contains(currentSave.guardKeys, GetNpcKey(npc));
    }

    internal void ToggleGuard(NeuralNPC npc)
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        string key = GetNpcKey(npc);
        if (!Remove(currentSave.guardKeys, key))
            currentSave.guardKeys.Add(key);
        else
            StopGuardResponse(npc);

        ApplyGuardMarker(npc);
        SaveDatabase();
    }

    private int indexedRosterCount = -1;

    private void IndexRoster()
    {
        rosterByKey.Clear();
        foreach (NeuralNPC npc in NeuralNPC.neuralNPCs.Values)
            if (npc != null)
                rosterByKey[GetNpcKey(npc)] = npc;
        indexedRosterCount = NeuralNPC.neuralNPCs.Count;
    }

    private void ApplyGuardMarkers()
    {
        if (currentSave == null || NeuralNPC.neuralNPCs == null)
            return;

        if (indexedRosterCount != NeuralNPC.neuralNPCs.Count)
            IndexRoster();
        foreach (NeuralNPC npc in NeuralNPC.neuralNPCs.Values)
        {
            if (npc == null)
                continue;
            EnsureExpandedCallGuardsFunction(npc);
            ApplyGuardMarker(npc);
        }
        markedRosterCount = NeuralNPC.neuralNPCs.Count;
        lastSentenceTurn = -1;
    }

    internal static void EnsureExpandedCallGuardsFunction(NeuralNPC npc)
    {
        int index = npc.npcFunctions.FindIndex(function =>
            function != null
            && function.GetType() == typeof(NPCFunction_CallGuards));
        if (index < 0)
            return;

        // GetActiveNPCFunctions checks the forbidden list by exact type.
        if (ForbiddenFunctionsField?.GetValue(npc) is List<Type> forbidden
            && forbidden.Contains(typeof(NPCFunction_CallGuards)))
            return;

        npc.npcFunctions[index] = new ExpandedCallGuardsFunction
        {
            owner = npc
        };
    }

    private void ApplyGuardMarker(NeuralNPC npc)
    {
        GuardJusticeDescription? marker =
            npc.GetComponent<GuardJusticeDescription>();
        if (IsConfiguredGuard(npc))
        {
            if (marker == null)
                npc.gameObject.AddComponent<GuardJusticeDescription>();
            if (!npc.npcFunctions.Any(function =>
                    function is GuardJusticeChoiceFunction))
            {
                npc.AddNPCFunction(new GuardJusticeChoiceFunction());
            }
            if (!npc.npcFunctions.Any(function =>
                    function is CustomNeuralFunctionCallFine.NPCFunction_LetGo
                    || function is GuardLetGoWithoutFineFunction))
            {
                npc.AddNPCFunction(new GuardLetGoWithoutFineFunction());
            }
        }
        else if (marker != null)
        {
            Destroy(marker);
            npc.RemoveNPCFunctionOfType<GuardJusticeChoiceFunction>();
            npc.RemoveNPCFunctionOfType<GuardLetGoWithoutFineFunction>();
        }
    }

    internal bool IsCallGuardAvailable(NeuralNPC caller)
    {
        if (currentSave == null
            || DialogBox.Instance == null
            || HasPendingPlayerGuardAccusation
            || IsPlayerGuardSetupActive
            || caller == null || caller.GetComponent<NPCRoutineExecutor>()?.currentRoutine == null
            || !DialogBox.Instance.IsEndDialogAllowed(caller))
        {
            return false;
        }

        if (!PersistenceZone.IsNPCInsidePersistenceZone(
                PersistenceZoneName.Silverpine,
                caller.npcName))
        {
            return false;
        }

        foreach (NeuralNPC guard in GetRespondingGuards(caller))
        {
            NPCRoutineExecutor executor = guard.GetComponent<NPCRoutineExecutor>();
            if (executor != null && executor.currentRoutine != null
                && executor.currentRoutine.GetRoutineArgument<RoutineArgument_GuardResponse>() == null)
                return true;
        }
        return false;
    }

    private IEnumerable<NeuralNPC> GetRespondingGuards(NeuralNPC caller)
    {
        if (currentSave == null || NeuralNPC.neuralNPCs == null)
            yield break;
        if (indexedRosterCount != NeuralNPC.neuralNPCs.Count)
            IndexRoster();

        foreach (string key in currentSave.guardKeys)
        {
            if (rosterByKey.TryGetValue(key, out NeuralNPC npc) && npc != null
                && npc != caller && npc.gameObject.activeInHierarchy && !IsNpcJailed(npc)
                && !HasSuspendedGuardResponse(npc.GetComponent<NPCRoutineExecutor>()))
                yield return npc;
        }
    }

    internal async Task InvokeCallGuards(NeuralNPC caller)
    {
        try
        {
            if (!IsCallGuardAvailable(caller) || Player.Instance == null)
                return;
            int version = sessionVersion;
            DialogBox dialog = DialogBox.Instance;
            foreach (NeuralNPC participant in GetPlayerGuardConversationParticipants(caller))
                SuppressJusticeDialogRumors(participant);
            string reason = await caller.AskQuestion(
                "What is " + caller.GetFinalName() + " calling the guards on "
                + Player.Instance.playerName + " for?",
                deterministic: false,
                -1,
                "root ::= [A-Za-z0-9 .,!?'-]*",
                caller.GetFinalName() + " is calling the guards on "
                + Player.Instance.playerName + " because "
                + Player.Instance.playerName + " ");
            RefreshSaveIdentity();
            if (version != sessionVersion || dialog == null || dialog != DialogBox.Instance
                || !dialog.isOpen || dialog.endDialogQueued || caller == null
                || !IsConversationParticipant(caller) || !IsCallGuardAvailable(caller))
                return;
            if (InferenceServerSetupHandler.Instance.apiMode)
            {
                reason = APIModelHandler.EnforceSimpleTextGrammar(
                    reason,
                    trimNewLine: true);
            }

            reason = reason.Trim().TrimEnd('.').TrimEnd();
            if (reason.Length == 0)
                reason = "was accused of breaking the law";
            Vector2Int incident = Player.Instance.transform.GetVector2IntPosition();
            NeuralNPC? guard = ClosestResponder(caller, incident);
            if (!TryDispatchGuard(caller, guard, reason, incident))
            {
                UpperNotificationUI.Instance?.OneOff("No guard could answer the call.");
                return;
            }

            AnimationHelper.Instance.SpawnFloatingText(
                "<color=\"red\">Called the guards!</color>",
                caller.transform);
            dialog.QueueDialogEnd();
        }
        catch (Exception exception)
        {
            Log.LogError("Expanded call_guards failed: " + exception);
            UpperNotificationUI.Instance?.OneOff(
                "The guards could not answer the call.");
        }
    }

    private static bool HasSuspendedGuardResponse(NPCRoutineExecutor executor)
    {
        if (executor == null)
            return false;
        foreach (NPCRoutine routine in executor.preOverrideRoutines)
            if (routine?.GetRoutineArgument<RoutineArgument_GuardResponse>() != null)
                return true;
        return false;
    }

    internal bool IsManagedGuardResponse(NeuralNPC? npc)
    {
        if (!IsConfiguredGuard(npc) || npc == null)
            return false;

        NPCRoutineExecutor executor = npc.GetComponent<NPCRoutineExecutor>();
        return executor != null
            && executor.currentRoutine != null
            && executor.currentRoutine
                .GetRoutineArgument<RoutineArgument_GuardResponse>() != null;
    }

    internal bool IsConfiguredGuardDialog(NeuralNPC? npc)
    {
        return npc != null
            && IsManagedGuardResponse(npc)
            && DialogBox.Instance != null
            && DialogBox.Instance.isOpen && !DialogBox.Instance.endDialogQueued
            && NeuralNPC.currentActiveDialogNeuralNPC == npc;
    }

    internal int FineAmount => currentSave?.fineAmount ?? 100;

    internal bool UsesBaseGameFine => currentSave?.useBaseGameFine ?? true;

    internal string FineModeLabel => UsesBaseGameFine
        ? "Base game determines"
        : FineAmount + " gold override";

    internal bool UsesFineBasedSentence =>
        currentSave?.useFineBasedSentence ?? true;

    internal int FixedSentenceHours => currentSave?.fixedSentenceHours ?? 24;

    internal int GoldPerJailHour => currentSave?.goldPerJailHour ?? 5;

    internal string SentenceModeLabel => UsesFineBasedSentence
        ? "Fine-based"
        : "Fixed";

    internal string SentenceValueLabel => UsesFineBasedSentence
        ? GoldPerJailHour + " gold = 1 hour"
        : FixedSentenceHours + " hours";

    internal void SetFineAmount(int amount)
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        currentSave.useBaseGameFine = false;
        currentSave.fineAmount = Mathf.Clamp(amount, 1, 1000);
        SaveDatabase();
    }

    internal void UseBaseGameFine()
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        currentSave.useBaseGameFine = true;
        SaveDatabase();
    }

    internal void ToggleSentenceMode()
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        currentSave.useFineBasedSentence = !currentSave.useFineBasedSentence;
        SaveDatabase();
    }

    internal void SetGoldPerJailHour(int amount)
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        currentSave.goldPerJailHour = Mathf.Clamp(amount, 1, 1000);
        SaveDatabase();
    }

    internal void SetFixedSentenceHours(int hours)
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        currentSave.fixedSentenceHours = Mathf.Clamp(hours, 1, 1000);
        SaveDatabase();
    }

    internal int GetSentenceHours(int fineAmount) =>
        currentSave?.SentenceHours(fineAmount) ?? 24;

    private void PayFine(NeuralNPC guard, TaskCompletionSource<bool> prompt)
    {
        if (activeJusticePrompt != prompt || activeJusticeGuard != guard
            || !IsConfiguredGuardDialog(guard) || Player.Instance == null)
            return;

        int amount = activePromptFineAmount;
        int availableGold = Player.Instance.worldInventory.inventory.gold;
        if (availableGold < amount)
        {
            if (!IsJailReady(out string unavailable))
            {
                UpperNotificationUI.Instance.OneOff(
                    "You cannot afford the " + amount
                    + " gold fine. Arrest cannot begin: " + unavailable);
                ShowFineOrJailPrompt(guard);
                return;
            }

            UpperNotificationUI.Instance.OneOff(
                "You cannot afford the " + amount
                + " gold fine. You are being arrested.");
            AcceptJail(guard, forcedByInsufficientFunds: true);
            return;
        }

        Player.Instance.worldInventory.inventory.gold -= amount;

        AnimationHelper.Instance.SpawnFloatingGoldText(
            -amount,
            Player.Instance.transform);
        guard.AddThingThatHappened(
            Player.Instance.playerName + " paid a " + amount
            + " gold fine and was released by " + guard.GetFinalName() + ".");
        PublishPlayerJusticeOutcome(
            guard,
            "was fined " + amount + " gold");
        SuppressJusticeDialogRumors(guard);
        CompleteJusticePrompt();
        DialogBox.Instance.QueueDialogEnd();
    }

    internal Task OfferFineOrJail(NeuralNPC guard)
    {
        if (!IsConfiguredGuardDialog(guard))
            return Task.CompletedTask;

        if (activeJusticePrompt != null)
            return activeJusticePrompt.Task;

        // Publish the promise before pricing. A fixed-price arrest can complete
        // synchronously and must not leave a completed task cached for the next case.
        var prompt = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        activeJusticeGuard = guard;
        activeJusticePrompt = prompt;
        _ = CreateFineOrJailOffer(guard, prompt);
        return prompt.Task;
    }

    private async Task CreateFineOrJailOffer(
        NeuralNPC guard, TaskCompletionSource<bool> prompt)
    {
        try
        {
            int amount = await DetermineFineAmount(guard);
            if (activeJusticePrompt != prompt)
                return;
            if (!IsConfiguredGuardDialog(guard) || Player.Instance == null)
            {
                CompleteJusticePrompt();
                return;
            }

            activePromptFineAmount = amount;
            if (Player.Instance.worldInventory.inventory.gold < amount && IsJailReady(out _))
                AcceptJail(guard, forcedByInsufficientFunds: true);
            else
                ShowFineOrJailPrompt(guard);
        }
        catch (Exception exception)
        {
            Log.LogError("Could not present the guard decision: " + exception);
            if (activeJusticePrompt == prompt)
                CompleteJusticePrompt();
        }
    }

    private static int ParseFine(string answer) =>
        Math.Abs(Mathf.Clamp(APIModelHandler.HandleNoGrammarInt(answer, 100), -1000, 1000));

    private async Task<int> DetermineFineAmount(NeuralNPC guard)
    {
        if (!UsesBaseGameFine)
            return FineAmount;

        string answer = await guard.AskQuestion(
            "How much is " + guard.GetFinalName() + " fining "
            + Player.Instance.playerName + " for? Answer with just the cost "
            + "of the fine. 100 if not specified.",
            deterministic: true,
            6,
            "root ::= \"0\" | non-zero-number | \"1000\"\n"
            + "non-zero-number ::= [1-9] [0-9]{0,2}");
        return ParseFine(answer);
    }

    internal Task LetGoWithoutFine(NeuralNPC guard)
    {
        if (!IsConfiguredGuardDialog(guard))
            return Task.CompletedTask;

        guard.AddThingThatHappened(
            guard.GetFinalName() + " concluded that "
            + Player.Instance.playerName
            + " had not committed a crime and released "
            + Player.Instance.pronouns.Him() + " without a fine.");
        Log.LogInfo(
            guard.GetFinalName()
            + " released the player without a fine after the guard dialogue.");
        pendingGuardIncidents.Remove(GetNpcKey(guard));
        SuppressJusticeDialogRumors(guard);
        CompleteJusticePrompt();
        DialogBox.Instance.QueueDialogEnd();
        DialogBox.Instance.EndDialog();
        return Task.CompletedTask;
    }

    private void ShowFineOrJailPrompt(NeuralNPC guard)
    {
        if (activeJusticePrompt == null
            || activeJusticeGuard != guard
            || DialogBox.Instance == null)
        {
            return;
        }

        bool jailReady = IsJailReady(out string unavailableReason);
        int fineAmount = activePromptFineAmount;
        int sentenceHours = GetSentenceHours(fineAmount);
        var prompt = activeJusticePrompt;
        DialogOption pay = new(
            "Pay Fine (" + fineAmount + " gold)",
            () => PayFine(guard, prompt),
            endDialog: false);
        DialogOption jail = new(
            jailReady ? "Accept Jail (" + sentenceHours + " hours)" : "Continue Conversation",
            () =>
            {
                if (activeJusticePrompt != prompt || !IsConfiguredGuardDialog(guard))
                    return;
                if (jailReady)
                {
                    AcceptJail(guard);
                    return;
                }
                CompleteJusticePrompt();
                guard.GenerateSystemDialog(
                    "There is no available jail cell. No penalty was applied. "
                    + "Continue discussing the charge and the fine.");
            },
            endDialog: false);

        string instructions = jailReady
            ? "Pay the " + fineAmount + " gold fine or serve " + sentenceHours
                + " game hours in jail. If you cannot pay, you will be arrested."
            : "The fine is " + fineAmount + " gold. Jail is unavailable: "
                + unavailableReason + " You can continue discussing the charge.";
        DialogBox.Instance.DisplayTextNoDialog(
            guard.GetFinalName() + " has detained you. " + instructions, pay, jail);
    }

    private void CompleteJusticePrompt()
    {
        TaskCompletionSource<bool>? prompt = activeJusticePrompt;
        activeJusticePrompt = null;
        activeJusticeGuard = null;
        activePromptFineAmount = FineAmount;
        prompt?.TrySetResult(true);
    }

    internal bool IsJailReady(out string reason)
    {
        return TryGetAvailableJailCell(out _, out reason);
    }

    private bool TryGetAvailableJailCell(
        out JailCellSave cell,
        out string reason)
    {
        cell = null!;
        reason = "";
        if (currentSave == null)
        {
            reason = "No loaded save is active.";
            return false;
        }
        if (currentSave.jailCells.Count == 0)
        {
            reason = "No jail cells are configured.";
            return false;
        }

        foreach (JailCellSave candidate in AvailableCells())
        {
            cell = candidate;
            return true;
        }

        JailCellSave selected = GetSelectedJailCell()!;
        if (!IsCellConfigured(selected, out reason))
            return false;

        reason = "Every configured jail cell is currently occupied.";
        return false;
    }

    private IEnumerable<JailCellSave> AvailableCells()
    {
        if (currentSave == null || WorldInfoManager.Instance == null)
            yield break;
        foreach (JailCellSave cell in currentSave.FreeCells(WorldInfoManager.Instance.TotalTurnCount))
            if (IsCellConfigured(cell, out _))
                yield return cell;
    }

    private bool IsCellConfigured(JailCellSave cell, out string reason)
    {
        reason = "";
        if (!cell.hasDestination)
        {
            reason = cell.name + " has no destination tile.";
            return false;
        }
        if (cell.doorKeys.Count == 0)
        {
            reason = cell.name + " has no connected jail doors.";
            return false;
        }

        Vector2Int destination = new(cell.destinationX, cell.destinationY);
        if (!Turfs.IsValidTurf(destination))
        {
            reason = cell.name + " is not currently loaded.";
            return false;
        }
        if (Turfs.TryGetTurfComponent<Door>(destination, out _))
        {
            reason = cell.name + " needs a destination off the doorway.";
            return false;
        }
        if (TurfCollider.HasImpassableCollider(destination))
        {
            reason = cell.name + " has a blocked destination tile.";
            return false;
        }
        if (!GetConfiguredLoadedDoors(cell).Any())
        {
            reason = cell.name + " has no connected door currently loaded.";
            return false;
        }
        return true;
    }

    private bool IsCellOccupied(JailCellSave cell) =>
        currentSave != null && WorldInfoManager.Instance != null
        && currentSave.IsOccupied(cell, WorldInfoManager.Instance.TotalTurnCount);

    private void AcceptJail(
        NeuralNPC guard,
        bool forcedByInsufficientFunds = false)
    {
        if (activeJusticePrompt == null || activeJusticeGuard != guard
            || !IsConfiguredGuardDialog(guard)
            || currentSave == null
            || WorldInfoManager.Instance == null)
        {
            return;
        }

        if (currentSave.playerReleaseTurn
            > WorldInfoManager.Instance.TotalTurnCount)
        {
            UpperNotificationUI.Instance.OneOff(
                "You are already serving a jail sentence.");
            CompleteJusticePrompt();
            DialogBox.Instance.QueueDialogEnd();
            return;
        }

        if (!TryGetAvailableJailCell(out JailCellSave cell, out string reason))
        {
            UpperNotificationUI.Instance.OneOff(reason);
            ShowFineOrJailPrompt(guard);
            return;
        }

        Vector2Int destination = new(cell.destinationX, cell.destinationY);
        int fineAmount = activePromptFineAmount;
        int sentenceHours = GetSentenceHours(fineAmount);
        int sentenceTurns = sentenceHours * WorldInfoManager.HOUR_TURN_LENGTH;
        currentSave.playerReleaseTurn =
            WorldInfoManager.Instance.TotalTurnCount + sentenceTurns;
        currentSave.playerSentenceCellId = cell.id;
        cell.pendingReleaseDoorKeys.Clear();
        Player.Instance.entityMover.Teleport(destination);
        CloseAndLockCellDoors(cell);
        guard.AddThingThatHappened(
            Player.Instance.playerName
            + (forcedByInsufficientFunds
                ? " could not afford the " + fineAmount
                    + " gold fine and was arrested for "
                : " accepted a ")
            + sentenceHours + " hour jail sentence"
            + (forcedByInsufficientFunds
                ? "."
                : " instead of paying the " + fineAmount + " gold fine."));
        PublishPlayerJusticeOutcome(
            guard,
            "was jailed for " + sentenceHours + " game hours");
        SuppressJusticeDialogRumors(guard);
        CompleteJusticePrompt();
        SaveDatabase();
        UpperNotificationUI.Instance.OneOff(
            (forcedByInsufficientFunds
                ? "Unable to pay the " + fineAmount
                    + " gold fine. Arrested for "
                : "Jailed for ")
            + sentenceHours
            + " game hours. The jail will unlock automatically.");
        DialogBox.Instance.QueueDialogEnd();
        DialogBox.Instance.EndDialog();
    }

    private readonly Dictionary<string, Door> loadedDoors = new(StringComparer.OrdinalIgnoreCase);
    private int indexedDoorCount = -1;
    private int lastSentenceTurn = -1;
    private bool retryDoorClose;

    internal void InvalidateDoors()
    {
        loadedDoors.Clear();
        indexedDoorCount = -1;
        lastSentenceTurn = -1;
    }

    private void IndexDoors()
    {
        if (indexedDoorCount == Door.allDoors.Count)
            return;
        loadedDoors.Clear();
        foreach (Door door in Door.allDoors)
            if (door != null)
                loadedDoors[GetDoorKey(door)] = door;
        indexedDoorCount = Door.allDoors.Count;
    }

    internal bool IsJailDoorLockedDown(Door door)
    {
        // Door interactions also run for ordinary NPC navigation and during
        // deserialization. The load callback and player tick own save identity.
        if (SerializationManager.loadingSave)
            return false;
        if (currentSave == null || (currentSave.playerReleaseTurn < 0
            && currentSave.npcSentences.Count == 0))
            return false;
        string key = GetDoorKey(door);
        foreach (JailCellSave cell in currentSave.jailCells)
            if (Contains(cell.doorKeys, key))
                return IsCellOccupied(cell);
        return false;
    }

    internal bool CanPlayerGuardOperateJailDoor(GameObject caller) =>
        PlayerIsGuard && RemainingSentenceHours == 0 && Player.Instance != null
        && caller == Player.Instance.gameObject;

    internal void MarkPlayerGuardOpenedJailDoor(Door door)
    {
        if (!door.IsOpen)
            return;
        playerGuardOpenedJailDoorKeys.Add(GetDoorKey(door));
        // Also close abandoned doors if the guard turns away without crossing.
        door.MarkForClosing(3);
    }

    private void MaintainSentence()
    {
        if (currentSave == null || WorldInfoManager.Instance == null)
            return;

        int turn = WorldInfoManager.Instance.TotalTurnCount;
        bool changed = false;
        if (currentSave.playerReleaseTurn >= 0 && turn >= currentSave.playerReleaseTurn)
        {
            ReleasePlayerPrisoner();
            changed = true;
        }

        bool active = currentSave.npcSentences.Count != 0 || currentSave.playerReleaseTurn >= 0;
        if (active && (lastSentenceTurn != turn || retryDoorClose
            || indexedDoorCount != Door.allDoors.Count))
        {
            lastSentenceTurn = turn;
            retryDoorClose = false;
            if (currentSave.npcSentences.Count != 0)
            {
                for (int i = currentSave.npcSentences.Count - 1; i >= 0; i--)
                {
                    NpcSentenceSave sentence = currentSave.npcSentences[i];
                    rosterByKey.TryGetValue(sentence.npcKey, out NeuralNPC npc);
                    if (turn >= sentence.releaseTurn)
                    {
                        ReleaseNpcPrisoner(sentence, npc);
                        changed = true;
                    }
                    else if (npc != null)
                        EnsureNpcJailRoutine(sentence, npc);
                }
            }
            foreach (JailCellSave cell in currentSave.jailCells)
                if (IsCellOccupied(cell))
                    CloseAndLockCellDoors(cell, preservePlayerGuardOpenedDoor: true);
        }

        changed |= ApplyPendingDoorReleases();
        if (changed)
            SaveDatabase();
    }

    private void ReleasePlayerPrisoner()
    {
        if (currentSave == null)
            return;

        JailCellSave? cell = GetCell(currentSave.playerSentenceCellId);
        currentSave.playerReleaseTurn = -1;
        currentSave.playerSentenceCellId = "";
        if (cell != null)
            AddPendingDoorReleases(cell);
        UpperNotificationUI.Instance?.OneOff("Your jail sentence is complete.");
    }

    private void CloseAndLockCellDoors(
        JailCellSave cell,
        bool preservePlayerGuardOpenedDoor = false)
    {
        foreach (Door door in GetConfiguredLoadedDoors(cell))
        {
            try
            {
                door.isLocked = true;
                if (!door.IsOpen)
                    continue;
                string key = GetDoorKey(door);
                if (preservePlayerGuardOpenedDoor
                    && playerGuardOpenedJailDoorKeys.Contains(key))
                {
                    continue;
                }

                playerGuardOpenedJailDoorKeys.Remove(key);
                if (!(bool)DoorCanCloseMethod.Invoke(door, null))
                {
                    retryDoorClose = true;
                    door.MarkForClosing(1);
                    continue;
                }
                DoorCloseMethod.Invoke(
                    door,
                    new object[] { door.gameObject, true });
            }
            catch (Exception exception)
            {
                Log.LogWarning(
                    "Could not close jail door " + GetDoorDisplayName(door)
                    + ": " + exception.Message);
            }
        }
    }

    private bool ApplyPendingDoorReleases()
    {
        if (currentSave == null)
            return false;

        bool changed = false;
        foreach (JailCellSave cell in currentSave.jailCells)
        {
            if (cell.pendingReleaseDoorKeys.Count == 0 || IsCellOccupied(cell))
                continue;

            IndexDoors();
            for (int i = cell.pendingReleaseDoorKeys.Count - 1; i >= 0; i--)
            {
                string key = cell.pendingReleaseDoorKeys[i];
                if (!loadedDoors.TryGetValue(key, out Door door) || door == null
                    || !UnlockAndOpenDoor(door))
                    continue;
                playerGuardOpenedJailDoorKeys.Remove(key);
                cell.pendingReleaseDoorKeys.RemoveAt(i);
                changed = true;
            }
        }
        return changed;
    }

    private static void AddPendingDoorReleases(JailCellSave cell)
    {
        foreach (string key in cell.doorKeys)
        {
            if (!Contains(cell.pendingReleaseDoorKeys, key))
                cell.pendingReleaseDoorKeys.Add(key);
        }
    }

    private static bool UnlockAndOpenDoor(Door door)
    {
        try
        {
            door.MarkForClosing(0);
            door.isLocked = false;
            if (!door.IsOpen)
                DoorOpenMethod.Invoke(door, new object[] { door.gameObject, true });
            return door.IsOpen && !door.isLocked;
        }
        catch (Exception exception)
        {
            Log.LogWarning(
                "Could not open released jail door "
                + GetDoorDisplayName(door) + ": " + exception.Message);
            return false;
        }
    }

    internal int RemainingSentenceHours
    {
        get
        {
            if (currentSave == null
                || currentSave.playerReleaseTurn < 0
                || WorldInfoManager.Instance == null)
            {
                return 0;
            }

            int turns = Math.Max(
                0,
                currentSave.playerReleaseTurn
                    - WorldInfoManager.Instance.TotalTurnCount);
            return Mathf.CeilToInt(
                turns / (float)WorldInfoManager.HOUR_TURN_LENGTH);
        }
    }

    internal int JailDoorCount => currentSave?.jailCells
        .SelectMany(cell => cell.doorKeys)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Count() ?? 0;

    internal int JailCellCount => currentSave?.jailCells.Count ?? 0;

    internal int NpcPrisonerCount => currentSave?.npcSentences.Count ?? 0;

    internal string SelectedJailCellLabel =>
        GetSelectedJailCell()?.name ?? "none";

    internal void AddJailCell()
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        int cellNumber = 1;
        while (currentSave.jailCells.Any(existing => string.Equals(
            existing.name,
            "Cell " + cellNumber,
            StringComparison.OrdinalIgnoreCase)))
        {
            cellNumber++;
        }

        JailCellSave cell = new()
        {
            id = Guid.NewGuid().ToString("N"),
            name = "Cell " + cellNumber
        };
        currentSave.jailCells.Add(cell);
        currentSave.selectedJailCellId = cell.id;
        SaveDatabase();
    }

    internal void SelectNextJailCell()
    {
        RefreshSaveIdentity();
        if (currentSave == null || currentSave.jailCells.Count == 0)
            return;

        int index = currentSave.jailCells.FindIndex(cell =>
            string.Equals(
                cell.id,
                currentSave.selectedJailCellId,
                StringComparison.OrdinalIgnoreCase));
        index = (index + 1) % currentSave.jailCells.Count;
        currentSave.selectedJailCellId = currentSave.jailCells[index].id;
        SaveDatabase();
    }

    internal bool RemoveSelectedJailCell(out string reason)
    {
        reason = "";
        RefreshSaveIdentity();
        JailCellSave? cell = GetSelectedJailCell();
        if (currentSave == null || cell == null)
        {
            reason = "No jail cell is selected.";
            return false;
        }
        if (IsCellOccupied(cell))
        {
            reason = cell.name + " cannot be removed while occupied.";
            return false;
        }

        List<Door> loadedDoors = GetConfiguredLoadedDoors(cell).ToList();
        if (loadedDoors.Count < cell.doorKeys.Count)
        {
            reason = "Load every door connected to " + cell.name
                + " before removing it, so each door can be unlocked safely.";
            return false;
        }

        foreach (Door door in loadedDoors)
        {
            if (!UnlockAndOpenDoor(door))
            {
                reason = "Could not open " + GetDoorDisplayName(door) + ".";
                return false;
            }
        }
        currentSave.jailCells.Remove(cell);
        currentSave.selectedJailCellId =
            currentSave.jailCells.FirstOrDefault()?.id ?? "";
        SaveDatabase();
        return true;
    }

    internal string ToggleJailDoor(Door door)
    {
        RefreshSaveIdentity();
        JailCellSave? selected = GetSelectedJailCell();
        if (currentSave == null || selected == null)
            return "Add or select a jail cell first.";
        if (selected.hasDestination && door.transform.GetVector2IntPosition()
            == new Vector2Int(selected.destinationX, selected.destinationY)
            && !Contains(selected.doorKeys, GetDoorKey(door)))
            return "Move the cell destination off this doorway first.";

        string key = GetDoorKey(door);
        JailCellSave? owner = currentSave.jailCells.FirstOrDefault(cell =>
            Contains(cell.doorKeys, key));
        if (owner != null && IsCellOccupied(owner))
            return owner.name + " is occupied; its doors cannot be reassigned.";

        if (owner != null && (owner == selected || Contains(owner.pendingReleaseDoorKeys, key))
            && !UnlockAndOpenDoor(door))
            return "Could not safely disconnect " + GetDoorDisplayName(door) + ".";

        if (owner == selected)
        {
            Remove(selected.doorKeys, key);
            Remove(selected.pendingReleaseDoorKeys, key);
            SaveDatabase();
            return GetDoorDisplayName(door) + " was disconnected from "
                + selected.name + ".";
        }

        if (owner != null)
        {
            Remove(owner.doorKeys, key);
            Remove(owner.pendingReleaseDoorKeys, key);
        }
        selected.doorKeys.Add(key);
        if (IsCellOccupied(selected))
            CloseAndLockCellDoors(selected);
        SaveDatabase();
        return GetDoorDisplayName(door) + " is now connected to "
            + selected.name + ".";
    }

    internal string SetJailCell(Vector2Int position)
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return "No loaded save is active.";
        JailCellSave? cell = GetSelectedJailCell();
        if (cell != null && IsCellOccupied(cell))
            return cell.name + " cannot be moved while occupied.";
        if (Turfs.TryGetTurfComponent<Door>(position, out _))
            return "Choose a tile inside the cell, clear of the doorway.";
        foreach (JailCellSave other in currentSave.jailCells)
            if (other != cell && other.hasDestination && other.destinationX == position.x
                && other.destinationY == position.y)
                return other.name + " already uses this destination.";
        if (cell == null)
        {
            AddJailCell();
            cell = GetSelectedJailCell()!;
        }
        cell.hasDestination = true;
        cell.destinationX = position.x;
        cell.destinationY = position.y;
        SaveDatabase();
        return cell.name + " destination set to " + position.x + ", " + position.y + ".";
    }

    internal bool TryGetJailCell(out Vector2Int position)
    {
        position = default;
        JailCellSave? cell = GetSelectedJailCell();
        if (cell == null || !cell.hasDestination)
            return false;

        position = new Vector2Int(cell.destinationX, cell.destinationY);
        return true;
    }

    private JailCellSave? GetSelectedJailCell()
    {
        if (currentSave == null)
            return null;
        return GetCell(currentSave.selectedJailCellId)
            ?? currentSave.jailCells.FirstOrDefault();
    }

    private JailCellSave? GetCell(string id)
    {
        return currentSave?.jailCells.FirstOrDefault(cell =>
            string.Equals(cell.id, id, StringComparison.OrdinalIgnoreCase));
    }

    private IEnumerable<Door> GetConfiguredLoadedDoors(JailCellSave cell)
    {
        IndexDoors();
        foreach (string key in cell.doorKeys)
            if (loadedDoors.TryGetValue(key, out Door door) && door != null)
                yield return door;
    }

    internal static string GetDoorKey(Door door)
    {
        StaticIdentifier identifier = door.GetComponent<StaticIdentifier>();
        string id = identifier != null
            ? StaticIdField.GetValue(identifier) as string ?? ""
            : "";
        if (!string.IsNullOrWhiteSpace(id))
            return "static:" + id;

        Vector2Int position = door.transform.GetVector2IntPosition();
        return "tile:" + position.x + "," + position.y;
    }

    internal static string GetDoorDisplayName(Door door)
    {
        Vector2Int position = door.transform.GetVector2IntPosition();
        string label = string.IsNullOrWhiteSpace(door.designation)
            ? "Door"
            : door.designation;
        return label + " at " + position.x + ", " + position.y;
    }

    private void StopGuardResponse(NeuralNPC guard)
    {
        pendingGuardIncidents.Remove(GetNpcKey(guard));
        NPCRoutineExecutor executor = guard.GetComponent<NPCRoutineExecutor>();
        if (executor == null || executor.currentRoutine == null)
            return;
        NPCRoutine? response = executor.GetCurrentAndPreOverrideRoutines()
            .FirstOrDefault(routine => routine?.GetRoutineArgument<RoutineArgument_GuardResponse>() != null);
        if (response != null)
            RestoreNpcSchedule(executor, response);
    }

    private void LoadDatabase()
    {
        try
        {
            if (!File.Exists(DatabasePath))
                return;
            database = JsonConvert.DeserializeObject<GuardDatabase>(
                File.ReadAllText(DatabasePath))
                ?? throw new InvalidDataException("Empty guard database.");
            database.Normalize();
        }
        catch (Exception exception)
        {
            database = new GuardDatabase();
            databaseWriteBlocked = true;
            Log.LogError("Could not load guard configuration. Writes disabled to protect "
                + DatabasePath + ": " + exception);
            return;
        }

        try
        {
            PruneLegacyMainMenuEntries();
        }
        catch (Exception exception)
        {
            Log.LogWarning("Skipped legacy menu cleanup: " + exception.Message);
        }
    }

    private void PruneLegacyMainMenuEntries()
    {
        if (database.menuEntryCleanupVersion >= 1)
            return;

        string saveDirectory = Path.Combine(
            Application.persistentDataPath,
            "Saves");
        if (!Directory.Exists(saveDirectory))
            return;

        List<string> candidates = database.saves
            .Where(pair => pair.Value.IsUntouchedDefault())
            .Select(pair => pair.Key)
            .ToList();
        if (candidates.Count == 0)
        {
            database.menuEntryCleanupVersion = 1;
            return;
        }
        HashSet<string> realRunIds =
            new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, byte[]> needles = candidates.ToDictionary(
            id => id,
            Encoding.ASCII.GetBytes,
            StringComparer.OrdinalIgnoreCase);

        foreach (string file in Directory.EnumerateFiles(saveDirectory)
                     .Where(path =>
                         string.Equals(
                             Path.GetExtension(path),
                             ".sav",
                             StringComparison.OrdinalIgnoreCase)
                         || string.Equals(
                             Path.GetExtension(path),
                             ".savmeta",
                             StringComparison.OrdinalIgnoreCase)))
        {
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(file);
            }
            catch (Exception exception)
            {
                Log.LogWarning(
                    "Could not inspect save while cleaning old menu entries: "
                    + exception.Message);
                return;
            }

            foreach (string id in candidates)
            {
                if (!realRunIds.Contains(id)
                    && ContainsBytes(bytes, needles[id]))
                {
                    realRunIds.Add(id);
                }
            }
        }

        if (realRunIds.Count == 0)
            return;

        int removed = 0;
        foreach (string id in candidates.Where(id => !realRunIds.Contains(id)))
        {
            if (database.saves.Remove(id))
                removed++;
        }

        database.menuEntryCleanupVersion = 1;
        SaveDatabase();
        if (removed > 0)
        {
            Log.LogInfo(
                "Removed " + removed
                + " legacy default-only main-menu guard configurations.");
        }
    }

    private static bool ContainsBytes(byte[] haystack, byte[] needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length)
            return false;

        for (int index = 0; index <= haystack.Length - needle.Length; index++)
        {
            if (haystack[index] != needle[0])
                continue;

            int offset = 1;
            while (offset < needle.Length
                && haystack[index + offset] == needle[offset])
            {
                offset++;
            }
            if (offset == needle.Length)
                return true;
        }
        return false;
    }

    private void SaveDatabase()
    {
        if (currentSave != null)
            database.saves[currentRunId] = currentSave;
        WriteDatabase();
    }

    private void WriteDatabase()
    {
        if (databaseWriteBlocked)
            return;
        try
        {
            string path = DatabasePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temporary = path + ".tmp";
            File.WriteAllText(temporary,
                JsonConvert.SerializeObject(database, Formatting.Indented));
            if (File.Exists(path))
                File.Replace(temporary, path, path + ".bak");
            else
                File.Move(temporary, path);
            databaseDirty = false;
        }
        catch (Exception exception)
        {
            if (!databaseDirty)
                Log.LogError("Could not save guard configuration: " + exception);
            databaseDirty = true;
            nextDatabaseRetry = Time.unscaledTime + 30f;
        }
    }

    private static bool Contains(List<string> values, string value)
    {
        foreach (string item in values)
            if (string.Equals(item, value, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static bool Remove(ICollection<string> values, string value)
    {
        string? existing = values.FirstOrDefault(item => string.Equals(
            item,
            value,
            StringComparison.OrdinalIgnoreCase));
        return existing != null && values.Remove(existing);
    }
}

internal sealed class GuardJusticeDescription :
    MonoBehaviour,
    IAdditionalCharacterDescriptionProvider
{
    public AdditionalCharacterDescriptionElement GetAdditionalCharacterDescription()
    {
        NeuralNPC npc = GetComponent<NeuralNPC>();
        if (!ReferenceEquals(Plugin.Instance, null)
            && Plugin.Instance.IsManagedGuardResponse(npc))
        {
            return new AdditionalCharacterDescriptionElement(
                secret: true,
                npc.GetFinalName() + " is acting as a Silverpine guard. "
                + Player.Instance.playerName + " cannot leave until the guard "
                + "is genuinely convinced no crime occurred and releases the "
                + "player without a fine, or the player uses the guard controls "
                + "to pay the fine or accept the configured jail sentence. If "
                + "the player cannot afford the fine, the player is arrested "
                + "and serves that jail sentence. The guard "
                + "must not claim an outcome has already happened and should "
                + "only release the player when persuaded of innocence.");
        }
        return AdditionalCharacterDescriptionElement.empty;
    }
}

internal sealed class GuardJusticeChoiceFunction : NPCFunction
{
    public override string Name =>
        "In this excerpt, did " + owner.GetFinalName() + " require "
        + Player.Instance.playerName + " to choose between paying a fine "
        + "and serving a jail sentence?";

    public override string APIName => "offer_fine_or_jail";

    public override bool IsActive(string result)
    {
        return IsAPIActive()
            && result.ContainsAnyWordIgnoreCase(
                "fine",
                "jail",
                "prison",
                "sentence",
                "penalty",
                "guilty");
    }

    public override bool IsAPIActive() =>
        Plugin.Instance.IsManagedGuardResponse(owner);

    public override bool IsOncePerDialogOnly() => true;

    public override bool IsConflicting() => true;

    public override Task Invoke() =>
        Plugin.Instance.OfferFineOrJail(owner);
}

internal sealed class GuardLetGoWithoutFineFunction : NPCFunction
{
    public override string Name =>
        "In this excerpt, did " + owner.GetFinalName() + " conclude that "
        + Player.Instance.playerName + " committed no crime and explicitly "
        + "release " + Player.Instance.pronouns.Him() + " without a fine?";

    public override string APIName =>
        "let_" + Player.Instance.playerName.ToLower()
        + "_go_without_fine";

    public override bool IsActive(string result) => IsAPIActive();

    public override bool IsAPIActive() =>
        Plugin.Instance.IsManagedGuardResponse(owner);

    public override bool IsOncePerDialogOnly() => true;

    public override bool IsConflicting() => true;

    public override Task Invoke() =>
        Plugin.Instance.LetGoWithoutFine(owner);
}

internal sealed class ExpandedCallGuardsFunction : NPCFunction_CallGuards
{
    public override bool IsActive(string result)
    {
        return IsAPIActive()
            && result.ContainsAnyWordIgnoreCase(
                "call",
                "guard",
                "guards",
                "help");
    }

    public override bool IsAPIActive()
    {
        if (ReferenceEquals(Plugin.Instance, null))
            return false;
        Plugin.Instance.RefreshSaveIdentity();
        return Plugin.Instance.IsCallGuardAvailable(owner);
    }

    public override Task Invoke() =>
        Plugin.Instance.InvokeCallGuards(owner);
}

[HarmonyPatch(typeof(Player), "Update")]
internal static class GuardMaintenancePatch
{
    [HarmonyPostfix]
    private static void Tick()
    {
        if (!ReferenceEquals(Plugin.Instance, null))
            Plugin.Instance.RunManagedUpdate();
    }
}

[HarmonyPatch(typeof(NeuralNPC), "Awake")]
internal static class NeuralNpcCallGuardsInstallPatch
{
    [HarmonyPostfix]
    private static void InstallExpandedDispatcher(NeuralNPC __instance)
    {
        Plugin.Instance.InvalidateRoster();
        Plugin.EnsureExpandedCallGuardsFunction(__instance);
    }
}

[HarmonyPatch(typeof(NeuralNPC), "GetActiveNPCFunctions")]
internal static class NeuralNpcActiveFunctionsPatch
{
    [HarmonyPrefix]
    private static void EnsureExpandedDispatcher(NeuralNPC __instance)
    {
        Plugin.EnsureExpandedCallGuardsFunction(__instance);
    }
}

[HarmonyPatch(typeof(Door), nameof(Door.OnInteract))]
internal static class JailDoorInteractionLockdownPatch
{
    [HarmonyPrefix]
    private static bool BlockPublicAccessDuringSentence(
        Door __instance,
        GameObject caller)
    {
        if (ReferenceEquals(Plugin.Instance, null)
            || __instance.IsOpen || !Plugin.Instance.IsJailDoorLockedDown(__instance))
        {
            return true;
        }

        if (Plugin.Instance.CanPlayerGuardOperateJailDoor(caller))
        {
            return true;
        }

        if (Player.Instance != null
            && caller == Player.Instance.gameObject
            && DialogBox.Instance != null)
        {
            DialogBox.Instance.DisplayTextNoDialog(
                "This jail cell is locked until its sentence is complete.");
        }
        return false;
    }
}

[HarmonyPatch(typeof(Door), "Open")]
internal static class JailDoorOpenLockdownPatch
{
    [HarmonyPrefix]
    private static bool BlockEveryOpenPathDuringSentence(
        Door __instance,
        GameObject caller,
        ref bool __state)
    {
        __state = false;
        if (ReferenceEquals(Plugin.Instance, null)
            || !Plugin.Instance.IsJailDoorLockedDown(__instance))
        {
            return true;
        }

        if (!Plugin.Instance.CanPlayerGuardOperateJailDoor(caller))
        {
            return false;
        }

        __state = true;
        __instance.isLocked = false;
        return true;
    }

    [HarmonyFinalizer]
    private static void RestoreGuardOpenedDoorLock(
        Door __instance,
        bool __state)
    {
        if (!__state || ReferenceEquals(Plugin.Instance, null))
            return;

        if (__instance != null && Plugin.Instance.IsJailDoorLockedDown(__instance))
        {
            __instance.isLocked = true;
            Plugin.Instance.MarkPlayerGuardOpenedJailDoor(__instance);
        }
    }
}

[HarmonyPatch(typeof(Door), nameof(Door.OnSteppedOn))]
internal static class PlayerGuardJailDoorAutoClosePatch
{
    [HarmonyPrefix]
    private static bool CloseAfterPlayerGuardPassesThrough(Door __instance, GameObject caller)
    {
        if (ReferenceEquals(Plugin.Instance, null) || !__instance.IsOpen
            || !Plugin.Instance.IsJailDoorLockedDown(__instance)
            || !Plugin.Instance.CanPlayerGuardOperateJailDoor(caller))
            return true;

        __instance.MarkForClosing(1);
        return false; // Authorized passage is not trespassing.
    }
}

[HarmonyPatch(typeof(Door), nameof(Door.TryUnlock))]
internal static class JailDoorUnlockPatch
{
    [HarmonyPrefix]
    private static bool KeepOccupiedCellLocked(Door __instance, ref bool __result)
    {
        if (!Plugin.Instance.IsJailDoorLockedDown(__instance))
            return true;
        __result = false;
        return false;
    }
}

[HarmonyPatch(typeof(Door), "Start")]
internal static class JailDoorIndexPatch
{
    [HarmonyPostfix]
    private static void DoorLoaded() => Plugin.Instance.InvalidateDoors();
}

[HarmonyPatch(
    typeof(NPCRoutineExecutor),
    nameof(NPCRoutineExecutor.StartOverrideRoutine))]
internal static class JailedNpcOverrideRoutinePatch
{
    [HarmonyPrefix]
    private static bool HaltNewRoutinesWhileJailed(
        NPCRoutineExecutor __instance,
        NPCRoutine npcRoutine)
    {
        return ReferenceEquals(Plugin.Instance, null)
            || !Plugin.Instance.ShouldBlockNpcRoutineWhileJailed(
                __instance,
                npcRoutine);
    }
}

internal sealed class GuardIncident
{
    public string callerName = "";
    public string reason = "";
}

[HarmonyPatch(typeof(NPCFunction_CallGuards), nameof(NPCFunction_CallGuards.IsAPIActive))]
internal static class CallGuardsActivePatch
{
    [HarmonyPrefix]
    private static bool UseConfiguredGuards(
        NPCFunction_CallGuards __instance,
        ref bool __result)
    {
        Plugin.Instance.RefreshSaveIdentity();
        if (!Plugin.Instance.HasActiveSave)
            return true;

        __result = Plugin.Instance.IsCallGuardAvailable(__instance.owner);
        return false;
    }
}

[HarmonyPatch(typeof(NPCFunction_CallGuards), nameof(NPCFunction_CallGuards.Invoke))]
internal static class CallGuardsInvokePatch
{
    [HarmonyPrefix]
    private static bool DispatchConfiguredGuards(
        NPCFunction_CallGuards __instance,
        ref Task __result)
    {
        Plugin.Instance.RefreshSaveIdentity();
        if (!Plugin.Instance.HasActiveSave)
            return true;

        __result = Plugin.Instance.InvokeCallGuards(__instance.owner);
        return false;
    }
}

[HarmonyPatch(typeof(DialogBox), "DrawUpperButtons")]
internal static class GuardResolutionButtonsPatch
{
    [HarmonyPrefix]
    private static void AddResolutionChoices(
        List<UpperButtonOption> upperButtonOptions)
    {
        // AddUpperButtonOption feeds a copy of the prior options back to Draw.
        upperButtonOptions.RemoveAll(option =>
            option.label == "Resolve Fine or Jail"
            || option.label == "Guard: Decide Punishment"
            || option.label == "Guard: Accuse of Lawbreaking"
            || (option.label.StartsWith("Guard: Release ", StringComparison.Ordinal)
                && option.label.EndsWith(" Early", StringComparison.Ordinal)));
        NeuralNPC target = NeuralNPC.currentActiveDialogNeuralNPC;
        if (target == null || DialogBox.Instance.endDialogQueued)
            return;
        Plugin.Instance.RefreshSaveIdentity();

        if (Plugin.Instance.IsManagedGuardResponse(target))
        {
            Plugin.Instance.SuppressJusticeDialogRumors(target);
            upperButtonOptions.Add(new UpperButtonOption(
                "Resolve Fine or Jail",
                () => _ = Plugin.Instance.OfferFineOrJail(target)));
        }

        if (Plugin.Instance.HasPendingPlayerGuardAccusation)
        {
            if (Plugin.Instance.PendingPlayerGuardResponsesComplete)
            {
                upperButtonOptions.Add(new UpperButtonOption(
                    "Guard: Decide Punishment",
                    Plugin.Instance.BeginPlayerGuardPunishmentDecision));
            }
            return;
        }

        IReadOnlyList<NeuralNPC> releaseCandidates =
            Plugin.Instance.GetPlayerGuardEarlyReleaseCandidates(target);
        foreach (NeuralNPC prisoner in releaseCandidates)
        {
            string label = NeuralNPC.multiDialogParticipants == null
                ? "Guard: Release Prisoner Early"
                : "Guard: Release " + prisoner.GetFinalName() + " Early";
            upperButtonOptions.Add(new UpperButtonOption(
                label,
                () => Plugin.Instance.ReleaseNpcPrisonerEarly(prisoner)));
        }

        if (!Plugin.Instance.IsPlayerGuardSetupActive && Plugin.Instance.CanAccuseParticipant(target))
        {
            upperButtonOptions.Add(new UpperButtonOption(
                "Guard: Accuse of Lawbreaking",
                () => Plugin.Instance.BeginPlayerGuardJustice(target)));
        }
    }

    [HarmonyPostfix]
    [HarmonyPriority(Priority.Last)]
    private static void LockLeaveForPendingCase(DialogBox __instance)
    {
        if (!ReferenceEquals(Plugin.Instance, null))
            Plugin.Instance.ApplyPendingPlayerGuardLeaveLock(__instance);
    }
}

[HarmonyPatch(typeof(NPCRoutineExecutor), "OnPostProcessTurn")]
internal static class JailRoutineTurnPatch
{
    [HarmonyPrefix]
    private static bool ProcessTurn(NPCRoutineExecutor __instance) =>
        Plugin.Instance.ProcessJailTurn(__instance);
}

[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.SendInput))]
internal static class GuardLawInputPatch
{
    [HarmonyPrefix]
    private static void PreventLawTextTransfers(TMPro.TMP_InputField ___inputField)
    {
        // Silverpine interprets *give 20 gold* as a real transaction before
        // invoking the text callback. A law is plain text, not a player action.
        if (Plugin.Instance.IsEnteringGuardLaw && ___inputField != null
            && ___inputField.text.IndexOf('*') >= 0)
            ___inputField.SetTextWithoutNotify(___inputField.text.Replace('*', ' '));
    }
}

[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.SetTalkAllowedState))]
internal static class GuardResponseReadyPatch
{
    [HarmonyPostfix]
    private static void OnTalkStateChanged(DialogBox __instance, bool state)
    {
        if (state)
            Plugin.Instance.OnTalkRestored(__instance);
    }
}

[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.QueueDialogEnd))]
internal static class GuardDialogEndPatch
{
    [HarmonyPrefix]
    private static void CancelPendingActions() => Plugin.Instance.OnDialogEnding();
}

[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.CloseBox))]
internal static class GuardDialogClosedPatch
{
    [HarmonyPrefix]
    private static void CancelPendingActions() => Plugin.Instance.OnDialogEnding();
}

[HarmonyPatch(typeof(DialogBox), nameof(DialogBox.StopContinueOnlyMode))]
internal static class PendingPlayerGuardLeaveLockPatch
{
    [HarmonyPostfix]
    private static void KeepLeaveLocked(DialogBox __instance)
    {
        if (!ReferenceEquals(Plugin.Instance, null))
            Plugin.Instance.ApplyPendingPlayerGuardLeaveLock(__instance);
    }
}

[HarmonyPatch(typeof(NeuralNPC), nameof(NeuralNPC.GenerateRumor))]
internal static class SuppressUnresolvedJusticeRumorPatch
{
    [HarmonyPrefix]
    private static bool SuppressJusticeRumor(NeuralNPC __instance)
    {
        return ReferenceEquals(Plugin.Instance, null)
            || !Plugin.Instance.IsJusticeDialogRumorSuppressed(__instance);
    }
}

[HarmonyPatch(typeof(NeuralNPC), nameof(NeuralNPC.EndOfDialogCleanup))]
internal static class SuppressJusticeConversationBroadcastPatch
{
    [HarmonyPrefix]
    private static void SuppressConversationBroadcast(
        NeuralNPC __instance,
        ref bool broadcastConversation,
        out bool __state)
    {
        __state = !ReferenceEquals(Plugin.Instance, null)
            && Plugin.Instance.IsJusticeDialogRumorSuppressed(__instance);
        if (__state)
            broadcastConversation = false;
    }

    [HarmonyPostfix]
    private static void ClearSuppression(NeuralNPC __instance, bool __state)
    {
        if (ReferenceEquals(Plugin.Instance, null))
            return;
        Plugin.Instance.ClearPlayerGuardLawEntry(__instance);
        if (__state)
            Plugin.Instance.ClearJusticeDialogRumorSuppression(__instance);
    }
}

[HarmonyPatch(
    typeof(CustomNeuralFunctionCallFine.NPCFunction_Fine),
    nameof(CustomNeuralFunctionCallFine.NPCFunction_Fine.Invoke))]
internal static class ReplaceAutomaticGuardFinePatch
{
    [HarmonyPrefix]
    private static bool RequirePlayerChoice(
        CustomNeuralFunctionCallFine.NPCFunction_Fine __instance,
        ref Task __result)
    {
        if (!Plugin.Instance.IsConfiguredGuard(__instance.owner))
            return true;

        // A delayed native result must never charge gold after the case ended.
        __result = Plugin.Instance.OfferFineOrJail(__instance.owner);
        return false;
    }
}

[HarmonyPatch(
    typeof(CustomNeuralFunctionCallFine.NPCFunction_LetGo),
    nameof(CustomNeuralFunctionCallFine.NPCFunction_LetGo.Invoke))]
internal static class ReplaceAutomaticGuardReleasePatch
{
    [HarmonyPrefix]
    private static bool RequirePlayerChoice(
        CustomNeuralFunctionCallFine.NPCFunction_LetGo __instance,
        ref Task __result)
    {
        if (!Plugin.Instance.IsConfiguredGuard(__instance.owner))
            return true;

        __result = Plugin.Instance.LetGoWithoutFine(__instance.owner);
        return false;
    }
}
