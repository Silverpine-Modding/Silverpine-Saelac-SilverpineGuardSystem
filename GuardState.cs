#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SilverpineGuardSystem;

internal sealed class GuardDatabase
{
    public int menuEntryCleanupVersion;
    public Dictionary<string, GuardSave> saves =
        new(StringComparer.OrdinalIgnoreCase);

    internal void Normalize()
    {
        saves ??= new Dictionary<string, GuardSave>(
            StringComparer.OrdinalIgnoreCase);
        foreach (string id in saves.Keys.ToList())
        {
            if (string.IsNullOrWhiteSpace(id) || saves[id] == null)
                saves.Remove(id);
            else
                saves[id].Normalize();
        }
    }
}

internal sealed class GuardSave
{
    private const string DefaultGuard = "Darian";

    public List<string> guardKeys = new();
    public bool playerIsGuard;
    public List<JailCellSave> jailCells = new();
    public string selectedJailCellId = "";
    public int playerReleaseTurn = -1;
    public string playerSentenceCellId = "";
    public List<NpcSentenceSave> npcSentences = new();

    // Legacy single-cell fields retained only for automatic v1.0 migration.
    public List<string> jailDoorKeys = new();
    public bool hasJailCell;
    public int jailCellX = 0;
    public int jailCellY = 0;
    public bool useBaseGameFine = true;
    public int fineAmount = 100;
    public bool useFineBasedSentence = true;
    public int fixedSentenceHours = 24;
    public int goldPerJailHour = 5;
    public int releaseTurn = -1;
    public List<string> pendingReleaseDoorKeys = new();

    internal int SentenceHours(int fine) => useFineBasedSentence
        ? Math.Max(1, (Math.Clamp(fine, 0, 1000) + goldPerJailHour - 1) / goldPerJailHour)
        : fixedSentenceHours;

    internal bool IsOccupied(JailCellSave cell, int turn)
    {
        if (playerReleaseTurn > turn && string.Equals(
                playerSentenceCellId, cell.id, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (NpcSentenceSave sentence in npcSentences)
            if (sentence.releaseTurn > turn && string.Equals(
                    sentence.cellId, cell.id, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    internal IEnumerable<JailCellSave> FreeCells(int turn)
    {
        JailCellSave? selected = jailCells.FirstOrDefault(cell => string.Equals(
            cell.id, selectedJailCellId, StringComparison.OrdinalIgnoreCase));
        if (selected != null && !IsOccupied(selected, turn))
            yield return selected;

        foreach (JailCellSave cell in jailCells)
            if (cell != selected && !IsOccupied(cell, turn))
                yield return cell;
    }

    internal static GuardSave CreateDefault()
    {
        GuardSave save = new();
        save.guardKeys.Add(DefaultGuard);
        return save;
    }

    internal void Normalize()
    {
        guardKeys ??= new List<string>();
        guardKeys = guardKeys.Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        jailCells ??= new List<JailCellSave>();
        jailCells.RemoveAll(cell => cell == null);
        npcSentences ??= new List<NpcSentenceSave>();
        jailDoorKeys ??= new List<string>();
        pendingReleaseDoorKeys ??= new List<string>();
        selectedJailCellId ??= "";
        playerSentenceCellId ??= "";

        if (jailCells.Count == 0
            && (hasJailCell
                || jailDoorKeys.Count > 0
                || pendingReleaseDoorKeys.Count > 0
                || releaseTurn >= 0))
        {
            JailCellSave migrated = new()
            {
                id = "legacy-cell",
                name = "Cell 1",
                hasDestination = hasJailCell,
                destinationX = jailCellX,
                destinationY = jailCellY,
                doorKeys = new List<string>(jailDoorKeys),
                pendingReleaseDoorKeys =
                    new List<string>(pendingReleaseDoorKeys)
            };
            jailCells.Add(migrated);
            selectedJailCellId = migrated.id;
            if (releaseTurn >= 0)
            {
                playerReleaseTurn = releaseTurn;
                playerSentenceCellId = migrated.id;
            }
        }

        var cellIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < jailCells.Count; index++)
        {
            JailCellSave cell = jailCells[index];
            cell.Normalize(index + 1);
            // Preserve the first owner of an existing sentence reference.
            while (!cellIds.Add(cell.id))
                cell.id = Guid.NewGuid().ToString("N");
        }
        HashSet<string> assignedDoors =
            new(StringComparer.OrdinalIgnoreCase);
        foreach (JailCellSave cell in jailCells)
        {
            cell.doorKeys.RemoveAll(key => !assignedDoors.Add(key));
            cell.pendingReleaseDoorKeys.RemoveAll(key =>
                !cell.doorKeys.Any(doorKey => string.Equals(
                    doorKey,
                    key,
                    StringComparison.OrdinalIgnoreCase)));
        }
        npcSentences.RemoveAll(sentence => sentence == null
            || string.IsNullOrWhiteSpace(sentence.npcKey)
            || !cellIds.Contains(sentence.cellId));
        if (!cellIds.Contains(playerSentenceCellId))
        {
            playerSentenceCellId = "";
            playerReleaseTurn = -1;
        }
        foreach (NpcSentenceSave sentence in npcSentences)
            sentence.Normalize();

        if (jailCells.Count > 0
            && !jailCells.Any(cell => string.Equals(
                cell.id,
                selectedJailCellId,
                StringComparison.OrdinalIgnoreCase)))
        {
            selectedJailCellId = jailCells[0].id;
        }

        jailDoorKeys.Clear();
        pendingReleaseDoorKeys.Clear();
        hasJailCell = false;
        releaseTurn = -1;
        fineAmount = Math.Clamp(fineAmount, 1, 1000);
        fixedSentenceHours = Math.Clamp(fixedSentenceHours, 1, 1000);
        goldPerJailHour = Math.Clamp(goldPerJailHour, 1, 1000);
    }

    internal bool IsUntouchedDefault()
    {
        return guardKeys.Count == 1
            && string.Equals(
                guardKeys[0],
                DefaultGuard,
                StringComparison.OrdinalIgnoreCase)
            && !playerIsGuard
            && jailCells.Count == 0
            && playerReleaseTurn < 0
            && npcSentences.Count == 0
            && useBaseGameFine
            && fineAmount == 100
            && useFineBasedSentence
            && fixedSentenceHours == 24
            && goldPerJailHour == 5;
    }
}

internal sealed class JailCellSave
{
    public string id = "";
    public string name = "";
    public bool hasDestination;
    public int destinationX;
    public int destinationY;
    public List<string> doorKeys = new();
    public List<string> pendingReleaseDoorKeys = new();

    internal void Normalize(int index)
    {
        if (string.IsNullOrWhiteSpace(id))
            id = Guid.NewGuid().ToString("N");
        if (string.IsNullOrWhiteSpace(name))
            name = "Cell " + index;
        doorKeys ??= new List<string>();
        pendingReleaseDoorKeys ??= new List<string>();
        doorKeys = doorKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        pendingReleaseDoorKeys = pendingReleaseDoorKeys
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

internal sealed class NpcSentenceSave
{
    public string npcKey = "";
    public string npcName = "";
    public string cellId = "";
    public int releaseTurn = -1;
    public int fineAmount;
    public string law = "";

    internal void Normalize()
    {
        npcKey ??= "";
        npcName ??= "";
        cellId ??= "";
        law ??= "";
        fineAmount = Math.Clamp(fineAmount, 0, 1000);
    }
}
