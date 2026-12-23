using System.Collections;
using HarmonyLib;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// El cadáver de un enemigo. El juego lo crea apagado, colgado de él, y lo suelta al morir; en los jefes su FSM termina la
/// pelea en la sala (abre las rejas, saca el corazón de seda). Corre entero en cada PC: ni se repite lo que hace en el del
/// dueño ni se queda con la FSM apagada de la marioneta.
/// </summary>
internal sealed partial class EnemySync {
    private static readonly System.Reflection.FieldInfo CorpseSetsField = AccessTools.Field(typeof(EnemyDeathEffects), "corpseSets");
    private static System.Reflection.FieldInfo _corpseListField;

    /// <summary>Si ese objeto es uno de los cadáveres del enemigo o cuelga de él.</summary>
    private static bool IsCorpsePart(Enemy enemy, GameObject part) {
        if (part == null || enemy.Health == null || !enemy.Health.TryGetComponent<EnemyDeathEffects>(out var effects) ||
            CorpseSetsField?.GetValue(effects) is not IDictionary { Count: > 0 } sets) {
            return false;
        }

        foreach (var set in sets.Values) {
            if (set == null) {
                continue;
            }

            _corpseListField ??= AccessTools.Field(set.GetType(), "instantiatedCorpses");
            if (_corpseListField?.GetValue(set) is not GameObject[] corpses) {
                continue;
            }

            foreach (var corpse in corpses) {
                if (corpse != null && part.transform.IsChildOf(corpse.transform)) {
                    return true;
                }
            }
        }

        return false;
    }
}
