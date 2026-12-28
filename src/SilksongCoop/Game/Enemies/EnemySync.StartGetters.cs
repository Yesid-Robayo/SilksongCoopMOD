using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// FSM que nunca empezaron en este PC. Las de un enemigo que carga como marioneta se apagan antes de su primer cuadro, y
/// al tomarlo con traspaso saltan al estado del dueño sin pasar por su estado inicial, que es donde muchas guardan con qué
/// objetos trabajan. La intro del capitán pirata (<c>Final Intro NPC</c>, Bay_Treasure_Island) busca allí al capitán, el
/// muro de la intro y las cámaras con <c>GetParent</c> y <c>FindNamedChild</c>: sin eso, en el PC que lo tomó, la charla
/// mandaba «BATTLE START» a nadie (la pelea no empezaba) y no quitaba el muro (la Hornet de ese PC no podía pasar a la
/// derecha), y en la marioneta, al repetir lo que hizo el dueño, tampoco se quitaba. Al apagarla sin que haya empezado
/// (al cargar la sala, con los mismos valores que vio el dueño) se hacen las acciones de su estado inicial que solo leen y
/// guardan (las que empiezan por «Get» o «Find»); las que cambian algo de la sala las hace el dueño.
/// </summary>
internal sealed partial class EnemySync {
    private static readonly MethodInfo SetFsmActiveState = AccessTools.PropertySetter(typeof(Fsm), nameof(Fsm.ActiveState));
    private static readonly FieldInfo FsmStateEntered = AccessTools.Field(typeof(Fsm), "activeStateEntered");

    /// <summary>
    /// Si la FSM empezó un momento y se quedó sin estado: la sala encendió al enemigo al cargar y lo apagó enseguida, hasta que
    /// le toque salir (Gron, en Dock_09). Al encenderla, PlayMaker la reinicia.
    /// </summary>
    private static bool RestartsOnEnable(PlayMakerFSM fsm) =>
        fsm != null && fsm.Fsm is { Started: true } && !fsm.enabled && string.IsNullOrEmpty(fsm.ActiveStateName);

    /// <summary>
    /// Al tomar un enemigo con traspaso, las que se reiniciarían al encenderse quedan ya en el estado que dice el dueño, sin
    /// pasar por el inicial. El de Gron lo esconde, lo hace invulnerable y le quita el daño hasta que cae a la arena: si lo
    /// tomaba otro PC a mitad de pelea, saltaba de ahí al estado del dueño y seguía invisible en todas las pantallas (Discord,
    /// 28/12: «si muere un jugador, se vuelve invisible»). Devuelve las que aún tienen que entrar en ese estado.
    /// </summary>
    private static HashSet<PlayMakerFSM> SkipRestarts(Enemy enemy, EnemyFrame.Handover handover) {
        HashSet<PlayMakerFSM> skipped = null;
        if (handover == null || SetFsmActiveState == null || FsmStateEntered == null) {
            return null;
        }

        foreach (var pair in enemy.Paused) {
            var fsm = pair.Key;
            if (!RestartsOnEnable(fsm)) {
                continue;
            }

            var key = EnemyFrame.Handover.ClipName(HandoverKey(fsm));
            foreach (var state in handover.States) {
                var target = state.Key == key && state.Value.Length > 0 ? FullStateName(fsm, state.Value) : null;
                if (target == null) {
                    continue;
                }

                RunStartGetters(enemy, fsm);
                SetFsmActiveState.Invoke(fsm.Fsm, new object[] { fsm.Fsm.GetState(target) });
                FsmStateEntered.SetValue(fsm.Fsm, false);
                (skipped ??= new HashSet<PlayMakerFSM>()).Add(fsm);
                break;
            }
        }

        return skipped;
    }

    private static void RunStartGetters(Enemy enemy, PlayMakerFSM fsm) {
        var start = fsm.Fsm.GetState(fsm.Fsm.StartState);
        if (start?.Actions == null) {
            return;
        }

        var ran = 0;
        foreach (var action in start.Actions) {
            if (action == null || !action.Enabled) {
                continue;
            }

            var name = action.GetType().Name;
            if (!name.StartsWith("Get", StringComparison.Ordinal) && !name.StartsWith("Find", StringComparison.Ordinal)) {
                continue;
            }

            try {
                action.Init(start);
                action.Active = true;
                action.Finished = false;
                action.Entered = true;
                action.OnEnter();
                ran++;
            } catch (Exception e) {
                Log.Warn($"{enemy.Path}: {fsm.FsmName}/{start.Name}, acción {name}: {e.GetType().Name}: {e.Message}");
            } finally {
                // Solo para guardar sus valores: que no siga cada cuadro ni cuente como parte de un estado activo
                action.Active = false;
                action.Finished = true;
            }
        }

        if (ran > 0) {
            Log.Info($"{enemy.Path}: la FSM {fsm.FsmName} no pasa aquí por su estado inicial; se buscan sus objetos como haría " +
                     $"su estado inicial ({ran} acciones de {start.Name})");
        }
    }
}
