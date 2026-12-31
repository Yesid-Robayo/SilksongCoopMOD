using System;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// El jefe que celebra la muerte de Hornet. Muchos (la Primera Pecadora, el Último Juez, Trobbio, el Fantasma, Groal, Seth…)
/// apuntan en una variable («Hornet Dead» o «Hornet Is Dead») que la Hornet de su PC murió y van a un estado sin salida: posan y no hacen nada más,
/// porque en el juego la sala se recarga. En cooperativo, si quien lo movía muere de verdad, el jefe pasa a un compañero que
/// sigue peleando, y con el traspaso llegaban la variable y el estado: se quedaba parado para siempre. Aquí, con la Hornet de
/// este PC viva, se olvida y sigue desde el estado en que elige su próximo ataque.
/// </summary>
internal sealed partial class EnemySync {
    private static readonly string[] HornetDeadVariables = { "Hornet Dead", "Hornet Is Dead" };
    private const string HornetDeadEvent = "HORNET DEAD";

    /// <summary>Llamar antes y después de poner sus FSM en el estado del dueño anterior (al entrar en un estado se mira la variable).</summary>
    private static void ForgetHornetDead(Enemy enemy) {
        var hero = HeroController.instance;
        if (hero == null || hero.cState.dead) {
            return;
        }

        try {
            // Primero el que escucha la muerte: al ponerlo en su estado volvió a marcar la variable
            foreach (var fsm in FsmsOf(enemy)) {
                if (MarksHornetDead(fsm?.Fsm?.ActiveState)) {
                    LeaveState(fsm, from => from != null);
                }
            }

            foreach (var fsm in FsmsOf(enemy)) {
                var known = false;
                foreach (var name in HornetDeadVariables) {
                    if (fsm?.FsmVariables?.FindFsmBool(name) is { } dead) {
                        dead.Value = false;
                        known = true;
                    }
                }

                if (known && IsHornetDeadState(fsm.Fsm, fsm.ActiveStateName, 0)) {
                    LeaveState(fsm, null);
                }
            }
        } catch (Exception e) {
            Log.Error($"{enemy.Path}: olvidar la muerte de la Hornet del otro PC", e);
        }
    }

    /// <summary>El estado que marca la variable en otra FSM del jefe («Check Death»: State 1 → HORNET DEATH → State 2).</summary>
    private static bool MarksHornetDead(FsmState state) {
        foreach (var action in state?.Actions ?? Array.Empty<FsmStateAction>()) {
            if (action is SetFsmBool set && set.setValue is { Value: true } &&
                Array.IndexOf(HornetDeadVariables, set.variableName?.Value) >= 0) {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Un estado al que solo se llega con «HORNET DEAD», o desde otro así (el Último Juez posa en dos: «Hornet Dead 2»; la
    /// Pinstress, en «Hornet Defeated»). Si se llega también por otro camino no es la pose, y no se toca.
    /// </summary>
    private static bool IsHornetDeadState(Fsm fsm, string name, int depth) {
        if (fsm == null || string.IsNullOrEmpty(name) || depth > 3) {
            return false;
        }

        foreach (var transition in fsm.GlobalTransitions) {
            if (transition.ToState == name) {
                return false;
            }
        }

        var reached = false;
        foreach (var state in fsm.States) {
            if (state.Name == name) {
                continue;
            }

            foreach (var transition in state.Transitions) {
                if (transition.ToState != name) {
                    continue;
                }

                if (transition.EventName != HornetDeadEvent && !IsHornetDeadState(fsm, state.Name, depth + 1)) {
                    return false;
                }

                reached = true;
            }
        }

        return reached;
    }

    /// <summary>
    /// Vuelve a un estado de los que llevan al de ahora. Para el jefe (<paramref name="accept"/> null), uno desde el que se va
    /// con «HORNET DEAD», mejor si es de espera («Idle»): los demás pueden ser el medio de un ataque.
    /// </summary>
    private static void LeaveState(PlayMakerFSM fsm, Func<FsmState, bool> accept) {
        var from = fsm.ActiveStateName;
        string back = null;
        foreach (var state in fsm.FsmStates) {
            foreach (var transition in state.Transitions) {
                if (accept != null ? transition.ToState != from || !accept(state) : transition.EventName != HornetDeadEvent) {
                    continue;
                }

                if (back == null || state.Name.IndexOf("Idle", StringComparison.Ordinal) >= 0 &&
                    back.IndexOf("Idle", StringComparison.Ordinal) < 0) {
                    back = state.Name;
                }
            }
        }

        if (back == null) {
            return;
        }

        fsm.SetState(back);
        Log.Info($"{fsm.name}/{fsm.FsmName}: murió la Hornet de su dueño anterior, pero aquí la pelea sigue ({from} → {back})");
    }
}
