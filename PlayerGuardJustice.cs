#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace SilverpineGuardSystem;

public sealed partial class Plugin
{
    private const string NpcJailActivityPrefix =
        "serving a Silverpine jail sentence in ";
    private const string NpcJailHoldingActivityPrefix =
        "held for a Silverpine jail sentence in ";

    private enum PlayerGuardOutcome
    {
        Undecided,
        Fine,
        Jail,
        Release
    }

    private sealed class PlayerGuardAccusation
    {
        internal readonly List<NeuralNPC> targets = new();
        internal readonly List<NeuralNPC> participants = new();
        internal readonly Dictionary<NeuralNPC, int> fineAmounts = new();
        internal readonly Dictionary<NeuralNPC, PlayerGuardOutcome> outcomes =
            new();
        internal string law = "";
        internal TaskCompletionSource<bool>? responseReady;
        internal bool responseDisplayed;
        internal bool responsesComplete;
        internal bool calculatingFines;
    }

    private static readonly System.Reflection.FieldInfo ButtonLayoutField =
        HarmonyLib.AccessTools.Field(typeof(DialogBox), "buttonOptionsLayoutGroup");
    private Button? lockedLeaveButton;
    private TextMeshProUGUI? lockedLeaveLabel;
    private Color originalLeaveColor;
    private bool originalLeaveState;
    private bool playerGuardTargetSelectionActive;
    private List<NeuralNPC>? activePlayerGuardLawTargets;
    private PlayerGuardAccusation? activePlayerGuardAccusation;

    internal bool PlayerIsGuard => currentSave?.playerIsGuard ?? false;

    internal void TogglePlayerGuard()
    {
        RefreshSaveIdentity();
        if (currentSave == null)
            return;

        currentSave.playerIsGuard = !currentSave.playerIsGuard;
        if (!currentSave.playerIsGuard)
            ResetPlayerGuardCase();
        SaveDatabase();
    }

    private static bool IsConversationParticipant(NeuralNPC target) =>
        NeuralNPC.currentActiveDialogNeuralNPC == target
        || NeuralNPC.multiDialogParticipants?.Contains(target) == true;

    internal bool CanAccuseParticipant(NeuralNPC target) =>
        CanPlayerGuardActOn(target) && (!IsNpcJailed(target)
            || NeuralNPC.multiDialogParticipants?.Any(npc =>
                npc != null && !IsNpcJailed(npc) && !IsManagedGuardResponse(npc)) == true);

    internal bool CanPlayerGuardActOn(NeuralNPC? target)
    {
        return PlayerIsGuard
            && target != null
            && DialogBox.Instance != null
            && DialogBox.Instance.isOpen
            && !DialogBox.Instance.endDialogQueued && RemainingSentenceHours == 0
            && IsConversationParticipant(target)
            && !IsManagedGuardResponse(target);
    }

    internal bool HasPendingPlayerGuardAccusation =>
        activePlayerGuardAccusation != null;

    internal bool PendingPlayerGuardResponsesComplete =>
        activePlayerGuardAccusation?.responsesComplete == true;

    internal bool IsEnteringGuardLaw => activePlayerGuardLawTargets != null;

    internal bool IsPlayerGuardSetupActive =>
        playerGuardTargetSelectionActive
        || activePlayerGuardLawTargets != null;

    internal void BeginPlayerGuardJustice(NeuralNPC target)
    {
        RefreshSaveIdentity();
        if (!CanPlayerGuardActOn(target))
        {
            Log.LogWarning(
                "Player guard action was clicked after its conversation "
                + "context was no longer active.");
            UpperNotificationUI.Instance?.OneOff(
                "The guard action is no longer available in this conversation.");
            return;
        }
        if (HasPendingPlayerGuardAccusation || IsPlayerGuardSetupActive)
            return;

        List<NeuralNPC> candidates = GetPlayerGuardConversationParticipants(
            target)
            .Where(candidate => !IsNpcJailed(candidate) && !IsManagedGuardResponse(candidate))
            .ToList();
        if (candidates.Count == 0)
        {
            UpperNotificationUI.Instance.OneOff(
                "Every NPC in this conversation is already serving a sentence.");
            return;
        }

        if (candidates.Count > 1)
        {
            playerGuardTargetSelectionActive = true;
            ShowPlayerGuardTargetSelection(
                target,
                candidates,
                new HashSet<NeuralNPC>());
            return;
        }

        BeginPlayerGuardLawEntry(candidates);
    }

    private List<NeuralNPC> GetPlayerGuardConversationParticipants(
        NeuralNPC fallback)
    {
        if (NeuralNPC.multiDialogParticipants != null
            && NeuralNPC.multiDialogParticipants.Count > 0)
        {
            return NeuralNPC.multiDialogParticipants
                .Where(npc => npc != null)
                .Distinct()
                .ToList();
        }
        return new List<NeuralNPC> { fallback };
    }

    private void ShowPlayerGuardTargetSelection(
        NeuralNPC anchor,
        IReadOnlyList<NeuralNPC> candidates,
        HashSet<NeuralNPC> selected)
    {
        if (!CanPlayerGuardActOn(anchor))
        {
            playerGuardTargetSelectionActive = false;
            return;
        }

        List<DialogOption> options = new();
        foreach (NeuralNPC candidate in candidates)
        {
            NeuralNPC captured = candidate;
            options.Add(new DialogOption(
                (selected.Contains(captured) ? "[ACCUSED] " : "[ ] ")
                + captured.GetFinalName(),
                () =>
                {
                    if (!selected.Add(captured))
                        selected.Remove(captured);
                    ShowPlayerGuardTargetSelection(
                        anchor,
                        candidates,
                        selected);
                },
                endDialog: false));
        }

        options.Add(new DialogOption(
            "Confirm Accused (" + selected.Count + ")",
            () =>
            {
                if (selected.Count == 0)
                {
                    UpperNotificationUI.Instance.OneOff(
                        "Select at least one NPC to accuse.");
                    ShowPlayerGuardTargetSelection(
                        anchor,
                        candidates,
                        selected);
                    return;
                }
                playerGuardTargetSelectionActive = false;
                BeginPlayerGuardLawEntry(candidates
                    .Where(selected.Contains)
                    .ToList());
            },
            endDialog: false));
        options.Add(new DialogOption(
            "Cancel Accusation",
            () =>
            {
                playerGuardTargetSelectionActive = false;
                anchor.GenerateSystemDialog(
                    Player.Instance.playerName
                    + " decided not to make a formal accusation.");
            },
            endDialog: false));

        DialogBox.Instance.DisplayTextNoDialog(
            "Select every NPC accused of the same crime. Multiple defendants "
            + "may be selected.",
            options.ToArray());
    }

    private void BeginPlayerGuardLawEntry(List<NeuralNPC> targets)
    {
        if (targets.Count == 0 || !CanPlayerGuardActOn(targets[0]))
            return;

        activePlayerGuardLawTargets = targets;
        string names = FormatNpcNames(targets);
        Log.LogInfo(
            "Opened the player guard law prompt for " + names + ".");
        DialogBox.Instance.DisplayText(
            "State the law " + names
            + (targets.Count == 1 ? " is" : " are")
            + " accused of breaking. Type the law in the Talk field below "
            + "and submit it. Choose Leave to cancel.",
            text => SubmitPlayerGuardLaw(targets, text),
            new List<UpperButtonOption>());
    }

    private void SubmitPlayerGuardLaw(
        IReadOnlyList<NeuralNPC> targets,
        string text)
    {
        if (!ReferenceEquals(targets, activePlayerGuardLawTargets))
        {
            return;
        }

        activePlayerGuardLawTargets = null;
        if (targets.Count == 0 || targets.Any(target => !CanPlayerGuardActOn(target)))
        {
            Log.LogWarning(
                "Player guard law submission lost its active conversation.");
            UpperNotificationUI.Instance?.OneOff(
                "The conversation ended before the law could be submitted.");
            return;
        }

        string law = NormalizeLaw(text);
        if (string.IsNullOrWhiteSpace(law))
        {
            UpperNotificationUI.Instance?.OneOff(
                "Write a law before submitting the guard action.");
            BeginPlayerGuardLawEntry(targets.ToList());
            return;
        }

        PlayerGuardAccusation accusation = new()
        {
            law = law
        };
        accusation.targets.AddRange(targets.Where(npc => npc != null));
        accusation.participants.AddRange(
            GetPlayerGuardConversationParticipants(targets[0]));
        foreach (NeuralNPC accused in accusation.targets)
            accusation.outcomes[accused] = PlayerGuardOutcome.Undecided;
        activePlayerGuardAccusation = accusation;
        ApplyPendingPlayerGuardLeaveLock(DialogBox.Instance);
        foreach (NeuralNPC participant in accusation.participants)
            SuppressJusticeDialogRumors(participant);

        Log.LogInfo(
            "Player guard accusation submitted against "
            + FormatNpcNames(accusation.targets) + ".");
        _ = GeneratePlayerGuardAccusationResponses(accusation);
    }

    private async Task GeneratePlayerGuardAccusationResponses(
        PlayerGuardAccusation accusation)
    {
        try
        {
            string accusedNames = FormatNpcNames(accusation.targets);
            foreach (NeuralNPC accused in accusation.targets)
            {
                if (!IsPlayerGuardAccusationConversationActive(accusation))
                    return;
                if (!CanPlayerGuardActOn(accused))
                {
                    ResetPlayerGuardCase();
                    return;
                }

                var ready = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                accusation.responseReady = ready;
                accusation.responseDisplayed = false;
                accused.GenerateSystemDialog(
                    "Formal guard accusation: " + Player.Instance.playerName
                    + " has accused " + accusedNames
                    + " of breaking this law: " + accusation.law + ". "
                    + accused.GetFinalName()
                    + " must now respond directly to the accusation, "
                    + "explaining " + accused.Pronouns.His()
                    + " defense or admission. Do not decide the punishment; "
                    + "the player guard will decide it later.",
                    () => accusation.responseDisplayed = true);

                // QueryNPCFunctions restores talk controls in its finally block,
                // after display and the speaker's function calls have finished.
                if (!await ready.Task)
                    return;
            }

            if (!IsPlayerGuardAccusationConversationActive(accusation))
                return;

            accusation.responsesComplete = true;
            DialogBox.Instance.AddUpperButtonOption(new UpperButtonOption(
                "Guard: Decide Punishment",
                BeginPlayerGuardPunishmentDecision), shake: true);
            ApplyPendingPlayerGuardLeaveLock(DialogBox.Instance);
            Log.LogInfo(
                "All accused NPCs responded; punishment decision is "
                + "available.");
        }
        catch (Exception exception)
        {
            Log.LogError(
                "Generating player guard accusation responses failed: "
                + exception);
            if (!ReferenceEquals(activePlayerGuardAccusation, accusation))
                return;

            accusation.responsesComplete = true;
            if (DialogBox.Instance?.isOpen == true)
            {
                DialogBox.Instance.AddUpperButtonOption(new UpperButtonOption(
                    "Guard: Decide Punishment",
                    BeginPlayerGuardPunishmentDecision), shake: true);
                ApplyPendingPlayerGuardLeaveLock(DialogBox.Instance);
            }
            UpperNotificationUI.Instance?.OneOff(
                "The accused could not finish responding; the punishment "
                + "decision is still available.");
        }
    }

    internal void BeginPlayerGuardPunishmentDecision()
    {
        PlayerGuardAccusation? accusation = activePlayerGuardAccusation;
        if (accusation == null
            || !accusation.responsesComplete
            || accusation.calculatingFines
            || !IsPlayerGuardAccusationConversationActive(accusation))
        {
            return;
        }
        _ = PreparePlayerGuardPunishmentDecision(accusation);
    }

    private async Task PreparePlayerGuardPunishmentDecision(
        PlayerGuardAccusation accusation)
    {
        try
        {
            accusation.calculatingFines = true;
            DialogBox.Instance.DisplayLoadingNoDialog();
            foreach (NeuralNPC accused in accusation.targets)
            {
                if (!ReferenceEquals(activePlayerGuardAccusation, accusation))
                    return;
                if (!accusation.fineAmounts.ContainsKey(accused))
                {
                    accusation.fineAmounts[accused] =
                        await DetermineNpcFineAmount(accused, accusation.law);
                }
            }

            if (!ReferenceEquals(activePlayerGuardAccusation, accusation)
                || !IsPlayerGuardAccusationConversationActive(accusation))
            {
                return;
            }
            ShowPlayerGuardPunishmentChoices(accusation);
        }
        catch (Exception exception)
        {
            if (!IsPlayerGuardAccusationConversationActive(accusation))
                return;
            Log.LogError("Player guard punishment decision failed: " + exception);
            UpperNotificationUI.Instance?.OneOff(
                "The punishment decision could not be prepared.");
            NeuralNPC? speaker = NeuralNPC.currentActiveDialogNeuralNPC;
            if (speaker != null && DialogBox.Instance?.isOpen == true)
            {
                speaker.GenerateSystemDialog(
                    "The punishment decision was delayed. The conversation "
                    + "continues while the player guard considers the case.");
            }
        }
        finally
        {
            accusation.calculatingFines = false;
        }
    }

    private async Task<int> DetermineNpcFineAmount(
        NeuralNPC target,
        string law)
    {
        if (!UsesBaseGameFine)
            return FineAmount;

        string answer = await target.AskQuestion(
            "How much should " + target.GetFinalName() + " be fined for "
            + "breaking this law: " + law + "? Answer with just the cost of "
            + "the fine. 100 if not specified.",
            deterministic: true,
            6,
            "root ::= \"0\" | non-zero-number | \"1000\"\n"
            + "non-zero-number ::= [1-9] [0-9]{0,2}");
        return ParseFine(answer);
    }

    private void ShowPlayerGuardPunishmentChoices(
        PlayerGuardAccusation accusation)
    {
        if (!ReferenceEquals(activePlayerGuardAccusation, accusation)
            || !IsPlayerGuardAccusationConversationActive(accusation))
        {
            return;
        }

        if (accusation.targets.Count == 1)
        {
            ShowSinglePlayerGuardPunishmentChoice(accusation);
            return;
        }

        List<DialogOption> options = new();
        foreach (NeuralNPC accused in accusation.targets)
        {
            NeuralNPC captured = accused;
            options.Add(new DialogOption(
                GetPlayerGuardOutcomeLabel(accusation, captured),
                () =>
                {
                    accusation.outcomes[captured] =
                        GetNextPlayerGuardOutcome(
                            accusation.outcomes[captured]);
                    ShowPlayerGuardPunishmentChoices(accusation);
                },
                endDialog: false));
        }
        options.Add(new DialogOption(
            "Confirm All Decisions",
            () => ApplyPlayerGuardPunishments(accusation),
            endDialog: false));

        DialogBox.Instance.DisplayTextNoDialog(
            "Decide each defendant's outcome for the law: "
            + accusation.law
            + "\n\nClick each NPC to cycle UNDECIDED, FINE, JAIL, and "
            + "RELEASE. Confirm after every outcome is assigned.",
            options.ToArray());
    }

    private void ShowSinglePlayerGuardPunishmentChoice(
        PlayerGuardAccusation accusation)
    {
        NeuralNPC accused = accusation.targets[0];
        int fineAmount = accusation.fineAmounts[accused];
        int sentenceHours = GetSentenceHours(fineAmount);
        bool jailReady = IsJailReady(out _);
        DialogBox.Instance.DisplayTextNoDialog(
            "Decide " + accused.GetFinalName() + "'s outcome for breaking "
            + "the law: " + accusation.law,
            new DialogOption(
                "Fine " + accused.GetFinalName() + " ("
                + fineAmount + " gold)",
                () =>
                {
                    accusation.outcomes[accused] = PlayerGuardOutcome.Fine;
                    ApplyPlayerGuardPunishments(accusation);
                },
                endDialog: false),
            new DialogOption(
                jailReady
                    ? "Jail " + accused.GetFinalName() + " ("
                        + sentenceHours + " hours)"
                    : "Jail Unavailable",
                () =>
                {
                    accusation.outcomes[accused] = PlayerGuardOutcome.Jail;
                    ApplyPlayerGuardPunishments(accusation);
                },
                endDialog: false),
            new DialogOption(
                "Release (No Violation)",
                () =>
                {
                    accusation.outcomes[accused] = PlayerGuardOutcome.Release;
                    ApplyPlayerGuardPunishments(accusation);
                },
                endDialog: false));
    }

    private string GetPlayerGuardOutcomeLabel(
        PlayerGuardAccusation accusation,
        NeuralNPC accused)
    {
        int fine = accusation.fineAmounts[accused];
        return accusation.outcomes[accused] switch
        {
            PlayerGuardOutcome.Fine =>
                "[FINE " + fine + "g] " + accused.GetFinalName(),
            PlayerGuardOutcome.Jail =>
                "[JAIL " + GetSentenceHours(fine) + "h] "
                + accused.GetFinalName(),
            PlayerGuardOutcome.Release =>
                "[RELEASE] " + accused.GetFinalName(),
            _ => "[UNDECIDED] " + accused.GetFinalName()
        };
    }

    private static PlayerGuardOutcome GetNextPlayerGuardOutcome(
        PlayerGuardOutcome outcome) => outcome switch
        {
            PlayerGuardOutcome.Undecided => PlayerGuardOutcome.Fine,
            PlayerGuardOutcome.Fine => PlayerGuardOutcome.Jail,
            PlayerGuardOutcome.Jail => PlayerGuardOutcome.Release,
            _ => PlayerGuardOutcome.Undecided
        };

    private void ApplyPlayerGuardPunishments(PlayerGuardAccusation accusation)
    {
        if (!ReferenceEquals(activePlayerGuardAccusation, accusation)
            || !IsPlayerGuardAccusationConversationActive(accusation))
        {
            return;
        }
        if (accusation.targets.Any(accused =>
                accusation.outcomes[accused]
                    == PlayerGuardOutcome.Undecided))
        {
            UpperNotificationUI.Instance.OneOff(
                "Choose an outcome for every accused NPC.");
            ShowPlayerGuardPunishmentChoices(accusation);
            return;
        }

        // Reserve all cells before charging anyone or moving the first prisoner.
        int requiredCells = 0;
        var prisoners = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (NeuralNPC accused in accusation.targets)
        {
            if (!CanPlayerGuardActOn(accused) || IsNpcJailed(accused))
            {
                ResetPlayerGuardCase();
                UpperNotificationUI.Instance.OneOff("The defendants changed. The case was cancelled.");
                DialogBox.Instance.QueueDialogEnd();
                return;
            }
            if (accusation.outcomes[accused] != PlayerGuardOutcome.Jail)
                continue;
            if (accused.GetComponent<EntityMover>() == null
                || accused.GetComponent<NPCRoutineExecutor>() == null
                || !prisoners.Add(GetNpcKey(accused)))
            {
                UpperNotificationUI.Instance.OneOff(
                    "Cannot detain " + accused.GetFinalName() + ". Choose fine or release.");
                ShowPlayerGuardPunishmentChoices(accusation);
                return;
            }
            requiredCells++;
        }

        var cells = new Queue<JailCellSave>();
        if (requiredCells > 0)
        {
            var destinations = new HashSet<Vector2Int>();
            foreach (JailCellSave cell in AvailableCells())
            {
                if (destinations.Add(new Vector2Int(cell.destinationX, cell.destinationY)))
                    cells.Enqueue(cell);
                if (cells.Count == requiredCells)
                    break;
            }
            if (cells.Count < requiredCells)
            {
                UpperNotificationUI.Instance.OneOff(
                    requiredCells + " jail cells are required, but only "
                    + cells.Count + " configured cells are available.");
                ShowPlayerGuardPunishmentChoices(accusation);
                return;
            }
        }

        bool allReleased = accusation.targets.All(accused =>
            accusation.outcomes[accused] == PlayerGuardOutcome.Release);
        foreach (NeuralNPC accused in accusation.targets)
        {
            int fineAmount = accusation.fineAmounts[accused];
            switch (accusation.outcomes[accused])
            {
                case PlayerGuardOutcome.Fine:
                    ApplyNpcFine(
                        accused,
                        accusation.law,
                        fineAmount);
                    break;
                case PlayerGuardOutcome.Jail:
                    ApplyNpcJail(
                        accused,
                        accusation.law,
                        fineAmount,
                        cells.Dequeue());
                    break;
                case PlayerGuardOutcome.Release:
                    RecordNpcRelease(accused, accusation.law);
                    break;
            }
        }

        ResetPlayerGuardCase();
        if (requiredCells > 0)
            SaveDatabase();
        if (allReleased)
        {
            NeuralNPC speaker = NeuralNPC.currentActiveDialogNeuralNPC
                ?? accusation.targets[0];
            speaker.GenerateSystemDialog(
                Player.Instance.playerName + " found no proven violation and "
                + "released " + FormatNpcNames(accusation.targets)
                + " without punishment. The conversation continues normally.");
            return;
        }

        DialogBox.Instance.QueueDialogEnd();
        DialogBox.Instance.EndDialog();
    }

    private static void ApplyNpcFine(NeuralNPC target, string law, int fineAmount)
    {
        // NPC fines are paid immediately, even for characters without an inventory.
        WorldInventory inventory = target.GetComponent<WorldInventory>();
        if (inventory != null && inventory.inventory != null)
            inventory.inventory.gold = inventory.inventory.gold <= fineAmount
                ? 0 : inventory.inventory.gold - fineAmount;
        AnimationHelper.Instance.SpawnFloatingGoldText(
            -fineAmount,
            target.transform);
        target.AddThingThatHappened(
            Player.Instance.playerName + " fined " + target.GetFinalName()
            + " " + fineAmount + " gold for breaking the law: " + law + ".");
        PublishNpcJusticeOutcome(
            target,
            "was fined " + fineAmount + " gold",
            law);
    }

    private void ApplyNpcJail(
        NeuralNPC target, string law, int fineAmount, JailCellSave cell)
    {
        int sentenceHours = GetSentenceHours(fineAmount);
        NpcSentenceSave sentence = new()
        {
            npcKey = GetNpcKey(target),
            npcName = target.GetFinalName(),
            cellId = cell.id,
            fineAmount = fineAmount,
            law = law,
            releaseTurn = WorldInfoManager.Instance.TotalTurnCount
                + sentenceHours * WorldInfoManager.HOUR_TURN_LENGTH
        };
        currentSave!.npcSentences.Add(sentence);
        cell.pendingReleaseDoorKeys.Clear();
        EnsureNpcJailRoutine(sentence, target);
        CloseAndLockCellDoors(cell);

        UpperNotificationUI.Instance.OneOff(
            target.GetFinalName()
            + " was jailed for " + sentenceHours + " game hours in " + cell.name + ".");
        target.AddThingThatHappened(
            Player.Instance.playerName + " sentenced " + target.GetFinalName()
            + " to " + sentenceHours + " game hours in jail for breaking "
            + "the law: " + law + ".");
        PublishNpcJusticeOutcome(
            target,
            "was jailed for " + sentenceHours + " game hours",
            law);
    }

    private static void RecordNpcRelease(NeuralNPC target, string law)
    {
        target.AddThingThatHappened(
            Player.Instance.playerName + " considered whether "
            + target.GetFinalName() + " violated the law, concluded no "
            + "violation was proven, and released " + target.Pronouns.Him()
            + ". The alleged law was: " + law + ".");
    }

    private bool IsPlayerGuardAccusationConversationActive(
        PlayerGuardAccusation accusation)
    {
        NeuralNPC? speaker = NeuralNPC.currentActiveDialogNeuralNPC;
        return ReferenceEquals(activePlayerGuardAccusation, accusation)
            && PlayerIsGuard
            && DialogBox.Instance != null && !DialogBox.Instance.endDialogQueued
            && DialogBox.Instance.isOpen
            && speaker != null
            && accusation.participants.Contains(speaker);
    }

    internal void OnTalkRestored(DialogBox dialog)
    {
        var accusation = activePlayerGuardAccusation;
        if (accusation?.responseDisplayed != true || accusation.responseReady == null)
            return;
        accusation.responseDisplayed = false;
        // The game's no-function path can restore Talk before text animation
        // finishes. Wait on this live dialog, never the BepInEx startup object.
        if (dialog.isAnimatingText)
            dialog.StartCoroutine(WaitForResponseText(dialog, accusation));
        else
            FinishResponse(accusation);
    }

    private System.Collections.IEnumerator WaitForResponseText(
        DialogBox dialog, PlayerGuardAccusation accusation)
    {
        while (dialog.isAnimatingText && IsPlayerGuardAccusationConversationActive(accusation))
            yield return null;
        FinishResponse(accusation);
    }

    private void FinishResponse(PlayerGuardAccusation accusation)
    {
        if (!ReferenceEquals(activePlayerGuardAccusation, accusation))
            return;
        if (!IsPlayerGuardAccusationConversationActive(accusation))
        {
            ResetPlayerGuardCase();
            return;
        }
        accusation.responseReady?.TrySetResult(true);
        accusation.responseReady = null;
    }

    internal void ApplyPendingPlayerGuardLeaveLock(DialogBox dialog)
    {
        if (activePlayerGuardAccusation == null || dialog == null)
            return;
        var layout = ButtonLayoutField?.GetValue(dialog) as LayoutGroup;
        if (layout == null)
            return;

        // Unity destroys old buttons at frame end. The last Leave is the live one.
        for (int i = layout.transform.childCount - 1; i >= 0; i--)
        {
            Transform child = layout.transform.GetChild(i);
            var label = child.GetComponentInChildren<TextMeshProUGUI>(true);
            if (label == null || !string.Equals(label.text, "Leave", StringComparison.OrdinalIgnoreCase))
                continue;
            var button = child.GetComponent<Button>();
            if (button == null)
                continue;
            if (lockedLeaveButton != button)
            {
                originalLeaveState = button.interactable;
                originalLeaveColor = label.color;
                lockedLeaveButton = button;
                lockedLeaveLabel = label;
            }
            button.interactable = false;
            Color color = label.color;
            color.a = 0.5f;
            label.color = color;
            break;
        }
    }

    private void ResetPlayerGuardCase()
    {
        playerGuardTargetSelectionActive = false;
        activePlayerGuardLawTargets = null;
        activePlayerGuardAccusation?.responseReady?.TrySetResult(false);
        activePlayerGuardAccusation = null;
        if (lockedLeaveButton != null)
            lockedLeaveButton.interactable = originalLeaveState;
        if (lockedLeaveLabel != null)
            lockedLeaveLabel.color = originalLeaveColor;
        lockedLeaveButton = null;
        lockedLeaveLabel = null;
    }

    internal void OnDialogEnding()
    {
        sessionVersion++;
        CompleteJusticePrompt();
        ResetPlayerGuardCase();
    }

    private static string FormatNpcNames(IEnumerable<NeuralNPC> npcs) =>
        NeuralNPC.ToAnd(npcs
            .Where(npc => npc != null)
            .Select(npc => npc.GetFinalName())
            .ToList());

    internal void ClearPlayerGuardLawEntry(NeuralNPC target)
    {
        if (activePlayerGuardAccusation?.participants.Contains(target) == true
            || activePlayerGuardLawTargets?.Contains(target) == true)
            ResetPlayerGuardCase();
        if (activeJusticeGuard == target)
            CompleteJusticePrompt();
        if (pendingGuardIncidents.Count != 0 && !IsManagedGuardResponse(target)
            && !HasSuspendedGuardResponse(target.GetComponent<NPCRoutineExecutor>()))
            pendingGuardIncidents.Remove(GetNpcKey(target));
    }

    private void EnsureNpcJailRoutine(NpcSentenceSave sentence, NeuralNPC npc)
    {
        JailCellSave? cell = GetCell(sentence.cellId);
        if (npc == null || cell == null || !cell.hasDestination)
            return;

        NPCRoutineExecutor executor = npc.GetComponent<NPCRoutineExecutor>();
        if (executor == null)
            return;

        Vector2Int destination = new(cell.destinationX, cell.destinationY);
        if (npc.transform.GetVector2IntPosition() != destination)
        {
            if (!Turfs.IsValidTurf(destination) || TurfCollider.HasImpassableCollider(destination))
                return;
            EntityMover mover = npc.GetComponent<EntityMover>();
            if (mover == null)
                return;
            mover.Teleport(destination);
        }
        string activity = NpcJailActivityPrefix + cell.id;
        if (executor.currentRoutine != null
            && string.Equals(
                executor.currentRoutine.activity,
                activity,
                StringComparison.Ordinal))
        {
            return;
        }

        int remainingTurns = Math.Max(
            1,
            sentence.releaseTurn
                - WorldInfoManager.Instance.TotalTurnCount);
        executor.preOverrideRoutines.Clear();
        executor.StartNPCRoutine(new NPCRoutine(
            "being held in " + cell.name,
            NpcJailHoldingActivityPrefix + cell.id,
            "being held in jail",
            destination));
        executor.StartOverrideRoutine(new NPCRoutine(
            "being taken to " + cell.name,
            activity,
            "serving a jail sentence",
            destination,
            new RoutineArgument_EndOverrideIf_AfterTurns(remainingTurns)));
        Log.LogInfo(
            "Halted existing routines on jailed NPC "
            + npc.GetFinalName() + ".");
    }

    internal bool ShouldBlockNpcRoutineWhileJailed(
        NPCRoutineExecutor executor,
        NPCRoutine npcRoutine)
    {
        if (SerializationManager.loadingSave || executor == null || executor.neuralNPC == null
            || npcRoutine == null || IsJailRoutine(npcRoutine))
            return false;
        if (npcRoutine.GetRoutineArgument<RoutineArgument_GuardResponse>() != null
            && HasSuspendedGuardResponse(executor))
            return true;
        return IsNpcJailed(executor.neuralNPC);
    }

    internal static bool IsJailRoutine(NPCRoutine? routine) =>
        routine?.activity?.StartsWith(NpcJailActivityPrefix, StringComparison.Ordinal) == true;

    private bool IsNpcJailed(NeuralNPC npc) =>
        FindNpcSentence(npc) is NpcSentenceSave sentence && WorldInfoManager.Instance != null
        && sentence.releaseTurn > WorldInfoManager.Instance.TotalTurnCount;

    internal bool ProcessJailTurn(NPCRoutineExecutor executor)
    {
        if (!IsJailRoutine(executor.currentRoutine))
            return true;
        // The native emergency reset teleports even stationary prisoners after
        // 3120 turns. Only world time should advance our own holding routine.
        if (currentSave != null && !SerializationManager.loadingSave
            && executor.neuralNPC != null && FindNpcSentence(executor.neuralNPC) == null)
            RestoreNpcSchedule(executor, executor.currentRoutine);
        return false;
    }

    private static void RestoreNpcSchedule(NPCRoutineExecutor executor, NPCRoutine routine)
    {
        if (executor.preOverrideRoutines.Count != 0)
            executor.StopOverrideRoutine(routine);
        else
            executor.CheckRoutine(WorldInfoManager.Instance.GetCurrentHourOfDay(), false);
    }

    internal IReadOnlyList<NeuralNPC> GetPlayerGuardEarlyReleaseCandidates(
        NeuralNPC fallback)
    {
        if (!CanPlayerGuardActOn(fallback)
            || currentSave == null || currentSave.npcSentences.Count == 0
            || DialogBox.Instance?.isOpen != true
            || HasPendingPlayerGuardAccusation
            || IsPlayerGuardSetupActive)
        {
            return Array.Empty<NeuralNPC>();
        }

        return GetPlayerGuardConversationParticipants(fallback)
            .Where(candidate => FindNpcSentence(candidate) != null)
            .ToList();
    }

    internal void ReleaseNpcPrisonerEarly(NeuralNPC target)
    {
        RefreshSaveIdentity();
        if (!CanPlayerGuardActOn(target)
            || HasPendingPlayerGuardAccusation
            || IsPlayerGuardSetupActive)
        {
            return;
        }

        NpcSentenceSave? sentence = FindNpcSentence(target);
        if (sentence == null)
        {
            UpperNotificationUI.Instance?.OneOff(
                target.GetFinalName() + " is no longer serving a sentence.");
            return;
        }

        string cellName = GetCell(sentence.cellId)?.name ?? "jail";
        ReleaseNpcPrisoner(sentence, target, releasedEarlyByPlayerGuard: true);
        ApplyPendingDoorReleases();
        SaveDatabase();
        UpperNotificationUI.Instance?.OneOff(
            target.GetFinalName() + " was released early from "
            + cellName + ".");
        target.GenerateSystemDialog(
            Player.Instance.playerName + " used guard authority to release "
            + target.GetFinalName() + " early from " + cellName
            + ". The original sentence was for breaking this law: "
            + sentence.law + ". Respond directly to being released early; "
            + "the conversation then continues normally.");
    }

    private NpcSentenceSave? FindNpcSentence(NeuralNPC npc)
    {
        if (currentSave == null || currentSave.npcSentences.Count == 0)
            return null;
        string npcKey = GetNpcKey(npc);
        foreach (NpcSentenceSave sentence in currentSave.npcSentences)
            if (string.Equals(sentence.npcKey, npcKey, StringComparison.OrdinalIgnoreCase))
                return sentence;
        return null;
    }

    private void ReleaseNpcPrisoner(
        NpcSentenceSave sentence, NeuralNPC? npc,
        bool releasedEarlyByPlayerGuard = false)
    {
        if (currentSave == null || !currentSave.npcSentences.Remove(sentence))
            return;
        JailCellSave? cell = GetCell(sentence.cellId);
        if (cell != null)
            AddPendingDoorReleases(cell);
        if (npc != null)
        {
            NPCRoutineExecutor executor = npc.GetComponent<NPCRoutineExecutor>();
            NPCRoutine? jailRoutine = executor?
                .GetCurrentAndPreOverrideRoutines()
                .FirstOrDefault(IsJailRoutine);
            if (executor != null && jailRoutine != null)
                RestoreNpcSchedule(executor, jailRoutine);
            if (releasedEarlyByPlayerGuard)
            {
                npc.AddThingThatHappened(
                    Player.Instance.playerName + " used guard authority to "
                    + "release " + npc.GetFinalName()
                    + " before the end of " + npc.Pronouns.His()
                    + " jail sentence for breaking the law: "
                    + sentence.law + ".");
            }
            else
            {
                npc.AddThingThatHappened(
                    npc.GetFinalName() + " completed "
                    + npc.Pronouns.His()
                    + " jail sentence and was released.");
            }
        }
    }

    private void PublishPlayerJusticeOutcome(
        NeuralNPC guard,
        string outcome)
    {
        pendingGuardIncidents.TryGetValue(
            GetNpcKey(guard),
            out GuardIncident? incident);
        string context = incident == null
            ? ""
            : " after " + incident.callerName + " reported that "
                + Player.Instance.playerName + " " + incident.reason;
        string memory = Player.Instance.playerName + " " + outcome + " by "
            + guard.GetFinalName() + context + ".";
        NeuralNPC.AddGlobalMemory(
            memory,
            npc => npc.faction == Faction.Silverpine);
        pendingGuardIncidents.Remove(GetNpcKey(guard));
    }

    private static void PublishNpcJusticeOutcome(
        NeuralNPC target,
        string outcome,
        string law)
    {
        string memory = target.GetFinalName() + " " + outcome + " by "
            + Player.Instance.playerName + " for breaking the law: " + law
            + ".";
        NeuralNPC.AddGlobalMemory(
            memory,
            npc => npc.faction == Faction.Silverpine);
    }

    internal void SuppressJusticeDialogRumors(NeuralNPC npc)
    {
        suppressedDialogRumorKeys.Add(GetNpcKey(npc));
    }

    internal bool IsJusticeDialogRumorSuppressed(NeuralNPC npc)
    {
        return suppressedDialogRumorKeys.Count != 0
            && suppressedDialogRumorKeys.Contains(GetNpcKey(npc));
    }

    internal void ClearJusticeDialogRumorSuppression(NeuralNPC npc)
    {
        suppressedDialogRumorKeys.Remove(GetNpcKey(npc));
    }

    private static string NormalizeLaw(string law)
    {
        string normalized = law.Trim().TrimEnd('.');
        return normalized.Length <= 500
            ? normalized
            : normalized.Substring(0, 500).TrimEnd();
    }
}
