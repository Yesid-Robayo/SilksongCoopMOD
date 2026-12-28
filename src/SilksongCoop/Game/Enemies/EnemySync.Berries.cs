using System;
using System.Collections.Generic;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Game.Players;
using SilksongCoop.Game.World;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// El bicho volador que lleva una baya de musgo (Aspid Collector en Bone_05b, Bonegrave, Bonetown y Bone_01b). La baya es de
/// cada jugador (<see cref="CharacterData.IsAspidBerry"/>), y el juego quita al bicho entero de la sala de quien ya la cogió
/// (<c>DeactivateIfPlayerdataTrue</c>). Con los dos en la sala y solo uno con la suya:
/// <list type="bullet">
/// <item>Lo mueve quien todavía no la tiene. Si le tocó a quien ya no tiene al bicho, el otro avisa como en
/// <see cref="NoteAbsent"/> y, mientras cambia de manos, no lo esconde.</item>
/// <item>Quien ya la tiene lo ve igual (sin la baya colgando) y puede pegarle: es el mismo enemigo para los dos.</item>
/// <item>En la sala de quien ya la tiene, el bicho arranca igual, sin dibujarse, y se apaga al registrarlo. El juego lo apagaba
/// antes de arrancar: le faltaba lo que crea entonces (su cadáver), y como las piezas viajan por su orden, el otro PC
/// encendía la que no era (un cadáver en el suelo con el bicho vivo).</item>
/// <item>Al soltarla, solo sale en la pantalla de quien no la tiene.</item>
/// </list>
/// </summary>
internal sealed partial class EnemySync {
    /// <summary>Variable de la FSM de la baya con el nombre de su dato (vacía en las de las enredaderas).</summary>
    private const string BerryVariable = "PD Bool";

    /// <summary>La baya que cuelga del bicho y su resplandor.</summary>
    private static readonly string[] HangingBerryNames = { "Berry Sprite", "Fake Pickup" };

    /// <summary>Los puntos de su ronda: su FSM los suelta en la sala al empezar.</summary>
    private const string RouteName = "Route";

    /// <summary>Lo que se espera como mucho a registrar un bicho que arranca sin dibujarse antes de apagarlo.</summary>
    private const float WakingSeconds = 8f;

    /// <summary>Bichos de una baya ya cogida que están arrancando. No se vacía al cambiar de sala: cargan antes que el aviso.</summary>
    private readonly List<(HealthManager Health, float Since, Renderer[] Hidden)> _wakingCarriers = new();

    private static void InstallBerries(Harmony harmony) =>
        Patch(harmony, AccessTools.DeclaredMethod(typeof(DeactivateIfPlayerdataTrue), "ForceEvaluate"), nameof(BerryCarrierPrefix),
            null, "DeactivateIfPlayerdataTrue.ForceEvaluate (el bicho de la baya no se verá si ya cogiste la tuya)");

    /// <summary>El juego lo apagaría cada vez que se enciende: no, mientras arranca o se ve por el compañero.</summary>
    private static bool BerryCarrierPrefix(DeactivateIfPlayerdataTrue __instance) {
        var sync = _current;
        if (sync == null || sync._session == null || !CharacterData.IsAspidBerry(__instance.boolName) ||
            !BerryTaken(__instance.boolName)) {
            return true;
        }

        var health = __instance.GetComponent<HealthManager>();
        if (health == null) {
            return true;
        }

        if (sync._byHealth.TryGetValue(health, out var enemy)) {
            return !enemy.ShownForPartner;
        }

        if (!sync._wakingCarriers.Exists(w => w.Health == health)) {
            var hidden = Array.FindAll(health.GetComponentsInChildren<Renderer>(), r => r.enabled);
            foreach (var renderer in hidden) {
                renderer.enabled = false;
            }

            sync._wakingCarriers.Add((health, Time.unscaledTime, hidden));
        }

        return false;
    }

    /// <summary>Apaga los que ya arrancaron y están registrados (o todos, al salir de la partida).</summary>
    private void HideWokenCarriers(bool all = false) {
        for (var i = _wakingCarriers.Count - 1; i >= 0; i--) {
            var (health, since, hidden) = _wakingCarriers[i];
            if (health != null) {
                if (!all && !(_scanned && _byHealth.ContainsKey(health)) && Time.unscaledTime - since < WakingSeconds) {
                    continue;
                }

                health.gameObject.SetActive(false);
                foreach (var renderer in hidden) {
                    if (renderer != null) {
                        renderer.enabled = true;
                    }
                }
            }

            _wakingCarriers.RemoveAt(i);
        }
    }

    /// <summary>El estado de un bicho que en la sala de su dueño ya no está: sus piezas no dicen nada del de aquí.</summary>
    private static bool FromMissingCarrier(Enemy enemy, in PlayerSnapshot state) =>
        enemy.BerryField != null && (state.Extra & EnemyFrame.ActiveBit) == 0 && !BerryTaken(enemy.BerryField);

    /// <summary>El dato de la baya que lleva ese enemigo, o null.</summary>
    private static string BerryFieldOf(GameObject root) {
        var carrier = root.GetComponent<DeactivateIfPlayerdataTrue>();
        return carrier != null && CharacterData.IsAspidBerry(carrier.boolName) ? carrier.boolName : null;
    }

    /// <summary>El dato de la baya suelta de un bicho que lleva esa FSM, o null (también con las de las enredaderas).</summary>
    internal static string BerryFieldOf(Fsm fsm) {
        var name = fsm?.Variables?.FindFsmString(BerryVariable)?.Value;
        return CharacterData.IsAspidBerry(name) ? name : null;
    }

    private static bool BerryTaken(string field) => PlayerData.instance != null && PlayerData.instance.GetBool(field);

    /// <summary>
    /// Si la sala de este jugador ya no lo tiene: su FSM está parada en el arranque, y pasarla al otro PC lo dejaba allí sin
    /// estado (no soltaba la baya al morir).
    /// </summary>
    private static bool BerryCarrierGone(Enemy enemy) =>
        enemy.BerryField != null && !enemy.ShownForPartner && !enemy.Root.activeSelf && BerryTaken(enemy.BerryField);

    /// <summary>Marioneta de un bicho con baya, antes de encenderla o apagarla como en su dueño.</summary>
    /// <returns>True si el dueño no lo tiene en su sala y aquí sí: se queda quieto y a la vista hasta que lo mueva este PC.</returns>
    private bool MatchBerryCarrier(Enemy enemy, bool active) {
        if (BerryTaken(enemy.BerryField)) {
            if (active && !enemy.ShownForPartner && !enemy.Root.activeSelf) {
                enemy.ShownForPartner = true;
                foreach (var name in HangingBerryNames) {
                    var hanging = enemy.Transform.Find(name);
                    if (hanging == null) {
                        continue;
                    }

                    foreach (var renderer in hanging.GetComponentsInChildren<Renderer>(true)) {
                        renderer.enabled = false;
                    }
                }

                // Si se apagó antes de que su FSM la soltara, la ruta se iría con él: al moverlo después este PC hacía la ronda
                // en otro sitio, pegado al suelo
                var route = enemy.Transform.Find(RouteName);
                if (route != null) {
                    route.SetParent(null, true);
                }

                Log.Info($"{enemy.Root.name}: ya cogiste su baya, pero el PC de {enemy.Controller} no: se ve también aquí");
            }

            return false;
        }

        if (active || !enemy.Alive || !enemy.Root.activeSelf) {
            return false;
        }

        // El aviso lo manda UpdateAbsence, y TakeControl quita la marca
        enemy.HiddenByOwner = true;
        return true;
    }

    /// <summary>La baya de un bicho recién suelta, si este jugador ya cogió la suya: aquí no sale.</summary>
    private static bool HideTakenBerry(Transform piece) {
        var fsm = piece.GetComponent<PlayMakerFSM>();
        var field = fsm != null ? BerryFieldOf(fsm.Fsm) : null;
        if (field == null || !BerryTaken(field)) {
            return false;
        }

        piece.gameObject.SetActive(false);
        Log.Info($"{piece.name}: ya cogiste la tuya de ese bicho; aquí no sale otra");
        return true;
    }
}
