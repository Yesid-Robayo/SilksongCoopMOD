using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Game.World;
using SilksongCoop.UI;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Dice en la descripción de cada deseo, en el inventario y en el tablón, si es del grupo o de cada jugador, y si lo que
/// consigue cada uno cuenta para todos. Sin esto solo se sabía probando: unas misiones suman lo de todos (las pulgas) y en
/// otras lo que piden sale del inventario de quien entrega.
/// </summary>
internal static class QuestScopeLabel {
    private enum Scope {
        /// <summary>Cada jugador hace la suya (<see cref="IndividualQuests"/>).</summary>
        Individual,

        /// <summary>Del grupo, y lo que hace cada uno cuenta para todos.</summary>
        Shared,

        /// <summary>Del grupo, pero lo que pide lo tiene que tener quien entrega.</summary>
        SharedOwnItems
    }

    private static readonly FieldInfo IntField = AccessTools.Field(typeof(QuestTargetPlayerDataInt), "playerDataInt");
    private static readonly FieldInfo BoolsField = AccessTools.Field(typeof(QuestTargetPlayerDataBools), "pdBools");

    private static readonly Dictionary<string, Scope> Known = new(StringComparer.Ordinal);
    private static bool _failed;

    public static void Install(Harmony harmony) {
        var description = AccessTools.PropertyGetter(typeof(InventoryItemQuest), nameof(InventoryItemQuest.Description));
        if (description == null) {
            Log.Warn("No se encontró InventoryItemQuest.Description: los deseos no dirán si son del grupo o de cada jugador");
            return;
        }

        harmony.Patch(description, postfix: new HarmonyMethod(typeof(QuestScopeLabel), nameof(DescriptionPostfix)));
    }

    private static void DescriptionPostfix(InventoryItemQuest __instance, ref string __result) {
        if (_failed || CoopRunner.Instance == null || CoopRunner.Instance.Session == null) {
            return;
        }

        try {
            if (__instance.Quest is not FullQuestBase quest || quest.IsCompleted) {
                return;
            }

            __result += "\n\n<size=85%><i>" + TextOf(ScopeOf(quest)) + "</i></size>";
        } catch (Exception e) {
            _failed = true;
            Log.Warn($"No se pudo decir si un deseo es del grupo: {e.GetType().Name}: {e.Message}");
        }
    }

    private static string TextOf(Scope scope) => scope switch {
        Scope.Individual => Lang.T("Co-op: de cada jugador. Cada uno la hace por su cuenta.",
            "Co-op: each player's own. Everyone does it separately."),
        Scope.SharedOwnItems => Lang.T("Co-op: del grupo. Basta con que uno reúna todo lo que pide y lo entregue.",
            "Co-op: shared. One player gathers all it asks for and hands it in for everyone."),
        _ => Lang.T("Co-op: del grupo. Lo que hace cada uno cuenta para todos.",
            "Co-op: shared. Everyone's progress counts.")
    };

    private static Scope ScopeOf(FullQuestBase quest) {
        if (Known.TryGetValue(quest.name, out var known)) {
            return known;
        }

        var scope = Scope.Shared;
        if (IndividualQuests.Is(quest.name)) {
            scope = Scope.Individual;
        } else {
            // Con que un objetivo sume lo de todos ya se hace entre todos, aunque además haya que llevar un encargo
            foreach (var target in quest.Targets) {
                if (target.Counter is CollectableItem && QuestItemPool.IsPooled(target.Counter)) {
                    scope = Scope.Shared;
                    break;
                }

                if (IsOwn(target.Counter)) {
                    scope = Scope.SharedOwnItems;
                }
            }
        }

        Known[quest.name] = scope;
        return scope;
    }

    /// <summary>Si lo que cuenta ese objetivo es solo de quien entrega: no se suma lo de los compañeros ni es del mundo.</summary>
    private static bool IsOwn(QuestTargetCounter counter) {
        switch (counter) {
            case null:
            // Los enemigos vencidos van en el estado de la misión, que es de todos, y los sitios de Alma de Acero, en el mundo. Una
            // herramienta no se reúne: es la que hay que llevar puesta
            case QuestTargetJournalGroup:
            case ToolItem:
            case QuestTargetSteelQuestSpot:
                return false;
            case QuestTargetPlayerDataInt number:
                return IntField?.GetValue(number) is string name && CharacterData.IsCharacterField(name);
            case QuestTargetPlayerDataBools flags:
                return HasCharacterFlag(flags);
            default:
                return !QuestItemPool.IsPooled(counter);
        }
    }

    private static bool HasCharacterFlag(QuestTargetPlayerDataBools flags) {
        if (BoolsField?.GetValue(flags) is not Array infos) {
            return false;
        }

        foreach (var info in infos) {
            foreach (var field in info.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)) {
                if (field.FieldType == typeof(string) && field.GetValue(info) is string name && CharacterData.IsCharacterField(name)) {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Diagnóstico: cada misión del juego con lo que se dice de ella.</summary>
    public static string Describe() {
        var lines = new List<string>();
        foreach (var any in QuestManager.GetAllQuests()) {
            if (any is FullQuestBase quest) {
                var own = new List<string>();
                foreach (var target in quest.Targets) {
                    if (target.Counter != null) {
                        own.Add($"{target.Counter.name}:{target.Counter.GetType().Name}×{target.Count}{(IsOwn(target.Counter) ? "*" : string.Empty)}");
                    }
                }

                lines.Add($"{quest.name}={ScopeOf(quest)} ({string.Join(", ", own)})");
            }
        }

        return string.Join(" | ", lines);
    }
}
