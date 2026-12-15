using Mono.Cecil;
using Newtonsoft.Json;
using SilverpineGuardSystem;

int checks = 0;
void Check(bool passed, string message)
{
    if (!passed) throw new Exception(message);
    checks++;
}

GuardSave save = GuardSave.CreateDefault();
Check(save.IsUntouchedDefault() && save.guardKeys.SequenceEqual(["Darian"]), "Fresh save");
save.playerIsGuard = true;
Check(!save.IsUntouchedDefault(), "Player guard status protects a save from cleanup");
var db = new GuardDatabase { menuEntryCleanupVersion = 1 };
db.saves["valid"] = save;
db.saves["null"] = null!;
db.Normalize();
Check(db.saves.Count == 1 && db.saves["valid"] == save && db.menuEntryCleanupVersion == 1,
    "Null entry invalidated other runs");
save.guardKeys.AddRange(["darian", "", "custom:Ulrike", "custom:ULRIKE"]);
save.jailCells.Add(null!);
save.hasJailCell = true;
save.jailCellX = 21;
save.jailCellY = -12;
save.jailDoorKeys.AddRange(["static:A", "STATIC:a"]);
save.pendingReleaseDoorKeys.AddRange(["static:A", "stale"]);
save.releaseTurn = 120;
save.Normalize();
save.Normalize();
var first = save.jailCells.Single();
Check(save.guardKeys.SequenceEqual(["Darian", "custom:Ulrike"]), "Roster cleanup");
Check(first.destinationX == 21 && first.destinationY == -12 && first.hasDestination, "Legacy destination");
Check(first.doorKeys.SequenceEqual(["static:A"]) && first.pendingReleaseDoorKeys.SequenceEqual(["static:A"]), "Legacy door migration");
Check(save.IsOccupied(first, 119) && !save.IsOccupied(first, 120), "Player release boundary");
var second = new JailCellSave { id = "B", doorKeys = ["static:a", "static:B"] };
var third = new JailCellSave { id = "b", doorKeys = ["static:C"] };
save.jailCells.AddRange([second, third]);
save.selectedJailCellId = "b";
save.npcSentences.Add(new NpcSentenceSave { npcKey = "custom:Oriana", cellId = "B", releaseTurn = 160 });
save.Normalize();
Check(second.doorKeys.SequenceEqual(["static:B"]) && third.id != "b", "Exclusive door and cell IDs");
Check(save.FreeCells(119).SequenceEqual([third]), "Both player and NPC cells reserved");
Check(save.FreeCells(120).SequenceEqual([first, third]), "Occupied preferred cell fallback");
Check(save.FreeCells(160).SequenceEqual([second, first, third]), "Selected cell priority at expiry");
save.npcSentences.Add(new NpcSentenceSave { npcKey = "missing", cellId = "gone", releaseTurn = 900 });
save.goldPerJailHour = 0;
save.fixedSentenceHours = 2000;
save.Normalize();
Check(save.npcSentences.Count == 1 && save.goldPerJailHour == 1 && save.fixedSentenceHours == 1000, "Invalid save recovery");
save.useFineBasedSentence = false;
Check(save.SentenceHours(0) == 1000, "Fixed sentence ignores amount");
save.useFineBasedSentence = true;
foreach (int rate in new[] { 1, 5, 30, 1000 })
{
    save.goldPerJailHour = rate;
    for (int amount = 0; amount <= 1000; amount++)
        Check(save.SentenceHours(amount) == Math.Max(1, Math.Ceiling((double)amount / rate)), "Wrong rounding");
}

var witness = new NeuralNPC("Skarla", 0, 0);
var darian = new NeuralNPC("Darian", 0, 1);
var ulrike = new NeuralNPC("Ulrike", 41, 50);
var unavailable = new NeuralNPC("Inactive", 41, 51) { activeInHierarchy = false };
Plugin.Instance.Guards.AddRange([darian, unavailable, ulrike]);
bool Report(string reason) => Plugin.TryReportWitnessedCrime(witness, reason, new(41, 51));
Check(!Report("..."), "Empty report");
Check(Report("took a locket...") && ulrike.Executor.currentRoutine.Response != null
    && darian.Executor.currentRoutine.Response == null, "Closest to incident");
Check(Plugin.Instance.pendingGuardIncidents["Ulrike"].reason == "took a locket", "Reason cleanup");
Check(Report("trespassed") && darian.Executor.currentRoutine.Response != null, "Busy fallback");
Check(!Report("duplicate") && AnimationHelper.Instance.Alerts == 2, "No stacked responses");
Check(ulrike.Memories.Count == 1 && darian.Memories.Count == 1, "No duplicate memories");
var zed = new NeuralNPC("Zed", 41, 52);
var ada = new NeuralNPC("Ada", 40, 51);
Plugin.Instance.Guards.AddRange([zed, ada]);
Check(Report("tie") && ada.Memories.Count == 1, "Stable tie-break");
zed.Executor.Reject = true;
Check(!Report("blocked") && !Plugin.Instance.pendingGuardIncidents.ContainsKey("Zed")
    && AnimationHelper.Instance.Alerts == 3, "Rejected routine has no effects");

string root = Path.GetFullPath(args.ElementAtOrDefault(0) ?? "../..");
string config = Path.Combine(root, "BepInEx/config/SilverpineGuardSystem/guards.json");
if (File.Exists(config))
{
    // Read-only. Exercise the actual serializer without writing into the game.
    var existing = JsonConvert.DeserializeObject<GuardDatabase>(File.ReadAllText(config))!;
    int runs = existing.saves.Count;
    existing.Normalize();
    string serialized = JsonConvert.SerializeObject(existing);
    var reread = JsonConvert.DeserializeObject<GuardDatabase>(serialized)!;
    reread.Normalize();
    Check(reread.saves.Count == runs && serialized == JsonConvert.SerializeObject(reread),
        "Save data changed on second normalization");
    Console.WriteLine($"Verified {runs} existing runs in memory.");
}
string pluginPath = args.ElementAtOrDefault(1) ?? "bin/Release/netstandard2.1/SilverpineGuardSystem.dll";
using var game = AssemblyDefinition.ReadAssembly(Path.Combine(root, "Silverpine_Data/Managed/Assembly-CSharp.dll"));
using var plugin = AssemblyDefinition.ReadAssembly(pluginPath);
using var tools = AssemblyDefinition.ReadAssembly(Path.Combine(root, "BepInEx/plugins/ModdingTools/ModdingTools.dll"));
Check(tools.MainModule.Types.Single(t => t.Name == "ModToolSession").Methods.Any(m => m.Name == "set_EscapeHandler"),
    "Installed ModTools lacks picker cancellation support");
var entry = plugin.MainModule.Types.Single(t => t.Name == "Plugin");
Check(!entry.Methods.Any(m => m.Name is "OnDestroy" or "OnDisable" or "Update"), "Bootstrap lifetime regression");
int patches = 0;
foreach (var type in plugin.MainModule.Types)
foreach (var patch in type.CustomAttributes.Where(a => a.AttributeType.Name == "HarmonyPatch"))
{
    var owner = (TypeReference)patch.ConstructorArguments[0].Value;
    string name = (string)patch.ConstructorArguments[1].Value;
    var target = game.MainModule.GetType(owner.FullName).Methods.Single(m => m.Name == name);
    foreach (var method in type.Methods.Where(m => m.CustomAttributes.Any(a =>
        a.AttributeType.Name is "HarmonyPrefix" or "HarmonyPostfix" or "HarmonyFinalizer")))
    foreach (var p in method.Parameters.Where(p => !p.Name.StartsWith("__")))
        Check(target.Parameters.Any(a => a.Name == p.Name && a.ParameterType.FullName == p.ParameterType.FullName.TrimEnd('&')),
            $"Mismatched patch argument {owner.Name}.{name}({p.Name})");
    patches++;
}
Check(patches >= 20, "Missing Harmony patches");
foreach (var (type, field) in new[] { ("SaveUI", "runID"), ("StaticIdentifier", "id"),
    ("DialogBox", "inputField"), ("NeuralNPC", "forbiddenNPCFunctions"), ("DialogBox", "buttonOptionsLayoutGroup") })
    Check(game.MainModule.GetType(type).Fields.Any(f => f.Name == field), $"Missing {type}.{field}");
foreach (string method in new[] { "Open", "Close", "CanBeClosed" })
    Check(game.MainModule.GetType("Door").Methods.Single(m => m.Name == method).Parameters.Count ==
        (method == "CanBeClosed" ? 0 : 2), $"Changed Door.{method}");
Console.WriteLine($"PASS: {checks} checks including {patches} installed-game Harmony targets.");
