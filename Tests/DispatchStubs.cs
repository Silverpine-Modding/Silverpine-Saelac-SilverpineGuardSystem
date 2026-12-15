// Minimal game surface for executing the actual witnessed-crime entry point.
namespace UnityEngine
{
    public readonly record struct Vector2Int(int x, int y)
    {
        public Vector2Int GetVector2IntPosition() => this;
    }
}

public sealed class RoutineArgument_GuardResponse { }
public sealed record NPCRoutine(string Title, string Activity, string Description,
    UnityEngine.Vector2Int Target, RoutineArgument_GuardResponse? Response);

public sealed class NPCRoutineExecutor
{
    public NPCRoutine currentRoutine = new("", "", "", default, null);
    public bool Reject { get; set; }
    public void StartOverrideRoutine(NPCRoutine routine)
    {
        if (!Reject) currentRoutine = routine;
    }
}

public sealed class NeuralNPC(string name, int x, int y)
{
    public readonly string npcName = name;
    public readonly UnityEngine.Vector2Int transform = new(x, y);
    public NeuralNPC gameObject => this;
    public bool activeInHierarchy = true;
    public readonly NPCRoutineExecutor Executor = new();
    public T GetComponent<T>() => (T)(object)Executor;
    public string GetFinalName() => npcName;
    public readonly List<string> Memories = new();
    public void AddThingThatHappened(string text, bool overwrite) => Memories.Add(text);
}

public static class PersistenceZoneName { public const int Silverpine = 1; }
public static class PersistenceZone
{
    public static bool IsNPCInsidePersistenceZone(int zone, string npc) => true;
}
public sealed class Player
{
    public static readonly Player Instance = new();
    public string playerName => "Player";
}
public sealed class AnimationHelper
{
    public static readonly AnimationHelper Instance = new();
    public int Alerts;
    public void SpawnFloatingText(string text, UnityEngine.Vector2Int location) => Alerts++;
}

namespace SilverpineGuardSystem
{
    public sealed partial class Plugin
    {
        public static readonly Plugin Instance = new();
        public readonly List<NeuralNPC> Guards = new();
        public readonly Dictionary<string, GuardIncident> pendingGuardIncidents = new();
        public sealed class GuardIncident { public string callerName = "", reason = ""; }
        public static class Log { public static void LogInfo(string message) { } }
        private readonly object currentSave = new();
        private void RefreshSaveIdentity() { }
        private static string GetNpcKey(NeuralNPC npc) => npc.npcName;
        private bool IsConfiguredGuard(NeuralNPC npc) => Guards.Contains(npc);
        private bool IsManagedGuardResponse(NeuralNPC npc) => npc.Executor.currentRoutine.Response != null;
        private IEnumerable<NeuralNPC> GetRespondingGuards(NeuralNPC caller) =>
            Guards.Where(npc => npc != caller && npc.activeInHierarchy);
    }
}
