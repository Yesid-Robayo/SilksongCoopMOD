using System;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Enemigos que no se dejan pegar con la aguja según dónde esté Hornet: una FSM mira si la Hornet de su PC está por
/// encima o por debajo (<c>CheckTargetDirection</c>) y llama a <c>SetImmuneToNailAttacks</c>. En coop esa FSM solo corre
/// en el dueño y mira solo a su Hornet: si el dueño estaba abajo, los golpes de un compañero que pegaba desde arriba no
/// quitaban nada. Al aplicar un golpe de otro PC, la inmunidad se decide con la posición de quien pegó, como la decidiría
/// la FSM en su partida, y luego vuelve a quedar como la dejó la FSM.
/// </summary>
internal sealed partial class EnemySync {
    private const string ImmuneToNail = "SetImmuneToNailAttacks";

    private static readonly AccessTools.FieldRef<HealthManager, bool> ImmuneToNailField =
        AccessTools.FieldRefAccess<HealthManager, bool>("immuneToNailAttacks");

    /// <summary>Lo que hace falta para repetir la comprobación de la FSM con otra Hornet.</summary>
    internal sealed class NailShieldInfo {
        /// <summary>Objeto desde el que mide la FSM (el dueño de la FSM).</summary>
        public Transform Self;

        /// <summary>Altura que se suma a <see cref="Self"/>: por encima de ella la aguja entra.</summary>
        public float OffsetY;

        public string Name;
    }

    /// <summary>
    /// Busca, una vez por enemigo, un estado que llame a <c>SetImmuneToNailAttacks(true)</c> y mida la altura de Hornet con
    /// <c>CheckTargetDirection</c> en el mismo estado.
    /// </summary>
    private static NailShieldInfo FindNailShield(Enemy enemy) {
        if (enemy.NailShieldScanned) {
            return enemy.NailShield;
        }

        enemy.NailShieldScanned = true;
        if (enemy.Root == null) {
            return null;
        }

        foreach (var fsm in enemy.Root.GetComponentsInChildren<PlayMakerFSM>(true)) {
            if (fsm == null || fsm.Fsm == null || fsm.FsmStates == null) {
                continue;
            }

            foreach (var state in fsm.FsmStates) {
                var immune = false;
                CheckTargetDirection check = null;
                foreach (var action in state.Actions) {
                    if (action is SendMessage send && send.functionCall != null && send.functionCall.FunctionName == ImmuneToNail &&
                        send.functionCall.BoolParameter != null && send.functionCall.BoolParameter.Value) {
                        immune = true;
                    } else if (action is CheckTargetDirection direction) {
                        check = direction;
                    }
                }

                if (!immune || check == null) {
                    continue;
                }

                enemy.NailShield = new NailShieldInfo {
                    Self = fsm.transform,
                    OffsetY = check.selfOffsetY != null ? check.selfOffsetY.Value : 0f,
                    Name = $"{fsm.name}/{fsm.FsmName}/{state.Name}"
                };
                Log.Info($"{enemy.Root.name}: la aguja solo entra desde arriba ({enemy.NailShield.Name}, altura " +
                         $"{enemy.NailShield.OffsetY:0.##}): los golpes de otro PC lo deciden con su Hornet");
                return enemy.NailShield;
            }
        }

        return null;
    }

    /// <summary>
    /// Antes de un golpe de aguja de otro PC: pone la inmunidad que tendría el enemigo con la Hornet de quien pegó.
    /// Devuelve la que había, para dejarla igual después; null si no se tocó.
    /// </summary>
    private bool? ShieldForHitter(Enemy enemy, ushort hitter, AttackTypes attack) {
        if (_players == null || !_players.TryGetAvatarPosition(hitter, out var position)) {
            return null;
        }

        return ShieldFor(enemy, position, attack);
    }

    /// <summary>
    /// Pone la inmunidad a la aguja que tendría el enemigo con una Hornet en esa posición: en el dueño, con la de quien pegó
    /// desde otro PC; en una marioneta (su FSM está apagada y la dejó como estaba al traspasarla), con la de aquí. Devuelve
    /// la que había; null si el enemigo no tiene ese escudo o el golpe no es de aguja.
    /// </summary>
    private static bool? ShieldFor(Enemy enemy, Vector3 position, AttackTypes attack) {
        if (attack != AttackTypes.Nail || enemy.Health == null) {
            return null;
        }

        var shield = FindNailShield(enemy);
        if (shield == null || shield.Self == null) {
            return null;
        }

        var before = ImmuneToNailField(enemy.Health);
        var immune = position.y <= shield.Self.position.y + shield.OffsetY;
        if (immune != before) {
            enemy.Health.SetImmuneToNailAttacks(immune);
            if (_current != null) {
                _current._nailShieldsSwapped++;
            }
        }

        return before;
    }

    private static void RestoreShield(Enemy enemy, bool? before) {
        if (before.HasValue && enemy.Health != null && ImmuneToNailField(enemy.Health) != before.Value) {
            enemy.Health.SetImmuneToNailAttacks(before.Value);
        }
    }
}
