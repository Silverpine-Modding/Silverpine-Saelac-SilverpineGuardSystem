#nullable enable annotations

using System;
using UnityEngine;

namespace SilverpineGuardSystem;

public sealed partial class Plugin
{
    /// <summary>
    /// Dispatch configured guards for an observed crime outside dialogue. The reason
    /// completes "the player ...". Uses the same pending incident and justice flow as
    /// call_guards, without asking the language model or ending unrelated dialogue.
    /// Returns false when this save/location has no available configured responder
    /// or the responder is already busy or cannot accept the new response routine.
    /// Must be called on Unity's main thread.
    /// </summary>
    public static bool TryReportWitnessedCrime(NeuralNPC caller, string reason, Vector2Int incident)
    {
        if (ReferenceEquals(Instance, null) || caller == null || Player.Instance == null
            || !caller.gameObject.activeInHierarchy || string.IsNullOrWhiteSpace(reason)) return false;
        Instance.RefreshSaveIdentity();
        if (Instance.currentSave == null || !PersistenceZone.IsNPCInsidePersistenceZone(
                PersistenceZoneName.Silverpine, caller.npcName)) return false;

        reason = reason.Trim().TrimEnd('.').TrimEnd();
        if (reason.Length == 0) return false;
        NeuralNPC? guard = Instance.IsConfiguredGuard(caller)
            && caller.GetComponent<NPCRoutineExecutor>() != null
                ? caller : ClosestResponder(caller, incident);
        bool dispatched = TryDispatchGuard(caller, guard, reason, incident);
        if (dispatched)
            AnimationHelper.Instance.SpawnFloatingText("<color=\"red\">Called the guards!</color>", caller.transform);
        return dispatched;
    }

    private static NeuralNPC? ClosestResponder(NeuralNPC caller, Vector2Int incident)
    {
        NeuralNPC? closest = null;
        long best = long.MaxValue;
        foreach (NeuralNPC candidate in Instance.GetRespondingGuards(caller))
        {
            NPCRoutineExecutor executor = candidate.GetComponent<NPCRoutineExecutor>();
            if (executor == null || executor.currentRoutine == null
                || Instance.IsManagedGuardResponse(candidate)) continue;

            Vector2Int position = candidate.transform.GetVector2IntPosition();
            long distance = Math.Abs((long)position.x - incident.x)
                + Math.Abs((long)position.y - incident.y);
            if (closest == null || distance < best || (distance == best
                && StringComparer.OrdinalIgnoreCase.Compare(
                    candidate.GetFinalName(), closest.GetFinalName()) < 0))
            {
                best = distance;
                closest = candidate;
            }
        }
        return closest;
    }

    private static bool TryDispatchGuard(NeuralNPC caller, NeuralNPC? guard,
        string reason, Vector2Int incident)
    {
        if (guard == null || Instance.IsManagedGuardResponse(guard)) return false;
        NPCRoutineExecutor executor = guard.GetComponent<NPCRoutineExecutor>();
        if (executor == null || executor.currentRoutine == null) return false;

        string activity = "responding to " + caller.GetFinalName() + " calling the guards because "
            + Player.Instance.playerName + " " + reason;
        var response = new NPCRoutine(activity, activity, activity, incident, new RoutineArgument_GuardResponse());
        executor.StartOverrideRoutine(response);
        if (!ReferenceEquals(executor.currentRoutine, response)) return false;

        Instance.pendingGuardIncidents[GetNpcKey(guard)] = new GuardIncident
        {
            callerName = caller.GetFinalName(), reason = reason
        };
        guard.AddThingThatHappened(activity + ".", overwrite: true);
        Log.LogInfo("Witnessed crime from " + caller.GetFinalName() + " dispatched " + guard.GetFinalName() + ": " + reason);
        return true;
    }
}
