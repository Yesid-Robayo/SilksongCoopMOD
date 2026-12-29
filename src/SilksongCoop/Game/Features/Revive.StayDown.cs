using System;
using HutongGames.PlayMaker;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Que la caída siga caída. Un rugido que aturde (la Viuda al pasar a su segunda fase), un agarre o un golpe múltiple le
/// llegan a Hornet como un evento a su FSM «Roar and Wound States», que al acabar le devuelve el mando y la animación: se
/// ponía de pie, atacaba y se curaba, pero seguía contando como caída y no podía moverse. Mientras está en el suelo esa FSM
/// no empieza nada nuevo y, si algo la levanta por otro camino, se tiende otra vez.
/// <para>
/// También la última máscara: caída tiene 1 de vida (con 0 el juego la mataría) y el marcador se quedaba con una máscara
/// llena, distinto de lo que ven los demás.
/// </para>
/// </summary>
internal sealed partial class Revive {
    private const string ProneClip = "Prostrate";

    /// <summary>Cada cuánto se mira, como mucho, la última máscara del marcador.</summary>
    private const float MaskFixSeconds = 0.5f;

    private static FsmState _reactionsIdle;
    private static FsmTransition[] _reactionsSaved;
    private static int _proneAgain;

    private static PlayMakerFSM _lastMask;
    private static float _maskFixAt = float.NegativeInfinity;
    private static bool _maskEmptied;

    /// <summary>Con Hornet caída, su FSM de rugidos, agarres y heridas no empieza nada; al dejar de estarlo, vuelve a ser la de siempre.</summary>
    private static void SyncReactions(HeroController hero) {
        if (LocalDowned == (_reactionsIdle != null)) {
            return;
        }

        if (!LocalDowned) {
            _reactionsIdle.Transitions = _reactionsSaved;
            _reactionsIdle = null;
            _reactionsSaved = null;
            return;
        }

        if (hero == null) {
            return;
        }

        try {
            foreach (var fsm in hero.GetComponents<PlayMakerFSM>()) {
                if (fsm.FsmName != "Roar and Wound States") {
                    continue;
                }

                // A mitad de un rugido: se corta, sin que su final le devuelva el mando
                if (fsm.ActiveStateName is "Roar Lock Start" or "Lock Grounded" or "Lock Air" or "Burst Lock" or
                    "Set Push Direction" or "Check Roar Shove" or "Check On Ground") {
                    fsm.SendEvent("ROAR WOUND CANCEL");
                }

                var idle = fsm.Fsm.GetState("Idle");
                if (idle != null) {
                    _reactionsSaved = idle.Transitions;
                    _reactionsIdle = idle;
                    idle.Transitions = Array.Empty<FsmTransition>();
                }

                break;
            }
        } catch (Exception e) {
            Log.Warn($"Caída: no se pudieron apartar los rugidos y agarres: {e.Message}");
        }
    }

    /// <summary>Si algo le devolvió el mando o la animación estando caída, se tiende otra vez.</summary>
    private static void KeepProne(HeroController hero) {
        try {
            var animator = hero.AnimCtrl.animator;
            var clip = animator != null ? animator.CurrentClip?.name : null;
            if (hero.controlReqlinquished && !hero.AnimCtrl.controlEnabled && clip == ProneClip) {
                return;
            }

            if (_proneAgain++ < 10) {
                Log.Info($"Caída: algo la puso de pie (animación {clip}, mando {!hero.controlReqlinquished}); se tiende otra vez");
            }

            hero.RelinquishControl();
            hero.StopAnimationControl();
            hero.AnimCtrl.PlayClipForced(ProneClip);
        } catch (Exception e) {
            Log.Warn($"Caída: no se pudo tender otra vez: {e.Message}");
        }
    }

    /// <summary>Deja vacía la última máscara del marcador mientras dura la caída.</summary>
    private static void EmptyLastMask(PlayerData pd) {
        var now = Time.unscaledTime;
        if (now < _maskFixAt) {
            return;
        }

        _maskFixAt = now + MaskFixSeconds;
        var fsm = LastMask();
        if (fsm == null || !fsm.gameObject.activeInHierarchy || fsm.ActiveStateName is "Empty" or "Break?") {
            return;
        }

        var health = pd.health;
        try {
            // El estado mira la vida al entrar: con 1 la volvería a llenar
            pd.health = 0;
            fsm.enabled = true;
            fsm.SetState(_maskEmptied ? "Empty" : "Break?");
            _maskEmptied = true;
        } catch (Exception e) {
            Log.Warn($"Caída: no se pudo vaciar la última máscara del marcador: {e.Message}");
            _maskFixAt = float.PositiveInfinity;
        } finally {
            pd.health = health;
        }
    }

    /// <summary>Al dejar de estar caída con vida, la primera máscara se llena si la curación no la llenó ya.</summary>
    private static void RefillLastMask() {
        _maskFixAt = float.NegativeInfinity;
        if (!_maskEmptied) {
            return;
        }

        _maskEmptied = false;
        try {
            var fsm = LastMask();
            if (fsm != null && fsm.gameObject.activeInHierarchy && fsm.ActiveStateName is "Empty" or "Break?") {
                fsm.enabled = true;
                fsm.SetState("Heal?");
            }
        } catch (Exception e) {
            Log.Warn($"No se pudo llenar la primera máscara del marcador: {e.Message}");
        }
    }

    /// <summary>La FSM de la primera máscara del marcador (la última que se pierde).</summary>
    private static PlayMakerFSM LastMask() {
        if (_lastMask != null) {
            return _lastMask;
        }

        var hud = GameCameras.instance != null ? GameCameras.instance.hudCanvasSlideOut : null;
        if (hud == null) {
            return null;
        }

        foreach (var fsm in hud.GetComponentsInChildren<PlayMakerFSM>(true)) {
            if (fsm.FsmName == "health_display" && fsm.gameObject.name == "Health 1") {
                _lastMask = fsm;
                break;
            }
        }

        return _lastMask;
    }
}
