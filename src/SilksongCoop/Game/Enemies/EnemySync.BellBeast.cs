using System;
using System.Collections.Generic;
using GlobalEnums;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// La Bestia Campana de las estaciones («Bone Beast NPC», FSM «Interaction»). Cada PC tiene la suya: cuando un jugador
/// la llamaba, solo llegaba en su pantalla, y el compañero seguía viendo «Llamar» con la estación vacía. Al llamarla
/// (la FSM entra en «Appear Delay», sea con el botón, la aguja o una burla) se avisa a la sala, y en los demás PC la suya
/// salta a ese mismo estado si la estaba esperando: tiembla, sale y queda lista para viajar. No se repite el evento del
/// botón, que en el otro PC le quitaría el mando a su Hornet y le pondría la animación de llamar.
/// </summary>
internal sealed partial class EnemySync {
    private const string BellBeastObject = "Bone Beast NPC";
    private const string BellBeastFsm = "Interaction";

    /// <summary>El estado en el que la bestia empieza a llegar tras una llamada (apunta su estación y tiembla).</summary>
    private const string BellBeastArriveState = "Appear Delay";

    /// <summary>Evento propio del aviso: no existe en la FSM, solo nombra el aviso en la red y en el registro.</summary>
    private const string BellBeastCallEvent = "COOP BELLBEAST CALL";

    /// <summary>Estados en los que la bestia todavía espera que la llamen (o comprueba una llamada con la aguja).</summary>
    private static readonly string[] BellBeastWaitStates = { "Wait For Call", "Check Call", "Needolin Wait" };

    /// <summary>Las FSM de la Bestia Campana de esta sala.</summary>
    private readonly HashSet<Fsm> _bellBeasts = new();

    private static void InstallBellBeast(Harmony harmony) {
        var enterState = AccessTools.Method(typeof(Fsm), "EnterState", new[] { typeof(FsmState) });
        if (enterState == null) {
            Log.Warn("No se encontró Fsm.EnterState: la Bestia Campana solo llegará en el PC de quien la llama");
            return;
        }

        harmony.Patch(enterState, prefix: new HarmonyMethod(typeof(EnemySync), nameof(BellBeastArrivalPrefix)),
            postfix: new HarmonyMethod(typeof(EnemySync), nameof(BellBeastEnterPostfix)));
    }

    /// <summary>El estado que mira si la bestia ya está en esta estación (la que dice el mundo).</summary>
    private const string BellBeastPresentState = "Is Already Present?";

    /// <summary>La puerta por la que se entra a una estación al llegar en campana.</summary>
    private const string BellArrivalGate = "door_fastTravelExit";

    /// <summary>
    /// Quien llega en campana trae a la bestia con él, diga lo que diga el mundo. Dónde está la bestia es un dato
    /// compartido: si otro jugador la llamaba o viajaba durante la cinemática, al llegar parecía que no estaba, no corría la
    /// bajada y Hornet se quedaba en modo escena (sin perder vida, sin poder enlazar ni levantar a nadie).
    /// </summary>
    private static void BellBeastArrivalPrefix(Fsm __instance, FsmState state) {
        if (state?.Name != BellBeastPresentState || __instance?.Name != BellBeastFsm) {
            return;
        }

        try {
            var pd = PlayerData.instance;
            var gm = GameManager.instance;
            if (pd == null || gm == null || !pd.travelling || gm.entryGateName != BellArrivalGate ||
                __instance.GameObjectName != BellBeastObject ||
                __instance.Variables.GetFsmEnum("This Location")?.Value is not FastTravelLocations here ||
                here == FastTravelLocations.None || pd.FastTravelNPCLocation == here) {
                return;
            }

            Log.Info($"Bestia Campana: se llega con ella a {here}, aunque el mundo la tenía en {pd.FastTravelNPCLocation} " +
                     "(otro jugador la llamó o viajó mientras tanto)");
            pd.FastTravelNPCLocation = here;
        } catch (Exception e) {
            Log.Warn($"Bestia Campana: no se pudo preparar la llegada ({e.GetType().Name}: {e.Message})");
        }
    }

    private static bool IsBellBeast(PlayMakerFSM fsm) => fsm.name == BellBeastObject && fsm.FsmName == BellBeastFsm;

    /// <summary>Apunta la FSM de la bestia al registrar las FSM de la sala.</summary>
    private void NoteBellBeast(PlayMakerFSM fsm) {
        if (IsBellBeast(fsm)) {
            _bellBeasts.Add(fsm.Fsm);
            Log.Info($"{fsm.name}/{fsm.FsmName}: la llamada a la Bestia Campana llega a todos los PC de la sala");
        }
    }

    private static void BellBeastEnterPostfix(Fsm __instance, FsmState state) {
        var sync = _current;
        if (sync == null || _applyingRoomEvent || state?.Name != BellBeastArriveState || sync._bellBeasts.Count == 0 ||
            !sync._bellBeasts.Contains(__instance) || !sync._roomFsmIds.TryGetValue(__instance, out var id)) {
            return;
        }

        try {
            if (sync.Flooding(id, BellBeastCallEvent)) {
                return;
            }

            sync.SendRoomEvent(EnemyFrame.RoomEventKind.Fsm, id, BellBeastWaitStates[0], BellBeastCallEvent);
        } catch (Exception e) {
            Log.Warn($"Bestia Campana: no se pudo avisar de la llamada ({e.GetType().Name}: {e.Message})");
        }
    }

    /// <summary>
    /// Si el evento recibido es la llamada a la bestia, la hace llegar aquí (y devuelve true: no sigue el camino común,
    /// que exige el mismo estado y una transición con ese nombre).
    /// </summary>
    private bool ApplyBellBeastCall(PlayMakerFSM fsm, string name, ushort from) {
        if (name != BellBeastCallEvent) {
            return false;
        }

        if (!_bellBeasts.Contains(fsm.Fsm)) {
            return true;
        }

        var current = fsm.ActiveStateName;
        if (Array.IndexOf(BellBeastWaitStates, current) < 0) {
            // Ya llegó aquí (la llamaron los dos a la vez) o está dormida, viajando o sin desbloquear
            Log.Info($"Bestia Campana: el jugador {from} la llamó; aquí ya está en {current}, no se mueve");
            return true;
        }

        fsm.SetState(BellBeastArriveState);
        _roomEventsApplied++;
        Log.Info($"Bestia Campana: la llamó el jugador {from}; llega también aquí (desde {current})");
        return true;
    }
}
