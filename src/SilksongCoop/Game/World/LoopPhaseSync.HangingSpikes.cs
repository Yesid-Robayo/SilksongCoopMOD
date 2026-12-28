using System;
using System.Collections.Generic;
using System.Text;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.World;

/// <summary>
/// Pinchos que cuelgan y se balancean sin controlador («Spike Pendulum Hanging»: Dust_02, Dust_04 y el laberinto de Dust). La
/// FSM «Control» de cada uno elige al azar por qué lado empieza y, en cada vaivén, cuánto se abre y cuánto tarda, así que en
/// cada PC iban por su cuenta y cada vez más separados. El dueño de la sala manda cada vaivén al empezarlo y los demás hacen
/// el mismo desde donde están: se juntan en uno o dos, sin saltos. Si alguien los golpea, el empujón pasa en todos los PC.
/// </summary>
internal sealed partial class LoopPhaseSync {
    private const byte KindHanging = 3;

    private const string HangingPrefix = "Spike Pendulum Hanging";

    /// <summary>Estados de la FSM, por su número en el mensaje; los dos últimos son el empujón de un golpe.</summary>
    private static readonly string[] HangingStates = { "Left", "Right", "Tink L", "Tink R" };

    private const int FirstTink = 2;

    /// <summary>Ángulo del pincho quieto; cada vaivén termina un poco a un lado.</summary>
    private const float HangingRest = 270f;

    /// <summary>Lo más que se abre (el juego llega a 3 grados) y lo que puede durar un vaivén (el juego, entre 0,15 y 2,1 s).</summary>
    private const float MaxHangingChange = 5f;
    private const float MinHangingSeconds = 0.05f;
    private const float MaxHangingSeconds = 4f;

    /// <summary>Tras un golpe aquí, lo que se ignora del dueño: son vaivenes de antes de que le llegara el golpe.</summary>
    private const float HangingHitGrace = 0.4f;

    private sealed class HangingSpike {
        public PlayMakerFSM Fsm;
        public string State;
        public float HitAt = -100f;
    }

    private readonly Dictionary<string, HangingSpike> _hanging = new(StringComparer.Ordinal);
    private readonly List<string> _hangingGone = new();
    private int _hangingApplied;

    private void AddHanging(PlayMakerFSM fsm) {
        foreach (var name in HangingStates) {
            if (fsm.Fsm.GetState(name) == null) {
                return;
            }
        }

        var path = LootSeeds.RoomPath(fsm.transform);
        if (!_hanging.TryGetValue(path, out var known) || known.Fsm != fsm) {
            _hanging[path] = new HangingSpike { Fsm = fsm, State = fsm.ActiveStateName };
        }
    }

    /// <summary>Cada frame: el dueño avisa de cada vaivén que empieza y cualquiera avisa de un golpe suyo.</summary>
    private void WatchHanging() {
        var others = _session.CanSend && OthersHere();
        var owner = IsOwner;
        foreach (var pair in _hanging) {
            var spike = pair.Value;
            if (spike.Fsm == null || spike.Fsm.Fsm == null) {
                _hangingGone.Add(pair.Key);
                continue;
            }

            var state = spike.Fsm.ActiveStateName;
            if (state == spike.State) {
                continue;
            }

            spike.State = state;
            var index = Array.IndexOf(HangingStates, state);
            if (index >= FirstTink) {
                spike.HitAt = Time.unscaledTime;
            }

            if (others && index >= 0 && (owner || index >= FirstTink)) {
                SendHanging(pair.Key, spike.Fsm, (byte) index);
            }
        }

        foreach (var key in _hangingGone) {
            _hanging.Remove(key);
        }

        _hangingGone.Clear();
    }

    private void SendHanging(string path, PlayMakerFSM fsm, byte state) {
        var end = fsm.FsmVariables.FindFsmFloat("Angle End");
        var time = fsm.FsmVariables.FindFsmFloat("Time");
        if (end == null || time == null || Encoding.UTF8.GetByteCount(_scene) > MaxSceneBytes ||
            Encoding.UTF8.GetByteCount(path) > MaxPathBytes) {
            return;
        }

        var writer = _session.Begin(Message);
        writer.WriteByte(KindHanging);
        writer.WriteString(_scene);
        writer.WriteString(path);
        writer.WriteByte(state);
        writer.WriteFloat(end.Value - HangingRest);
        writer.WriteFloat(time.Value);
        _session.End();
        _sent++;
    }

    private void OnHanging(SessionPlayer from, string path, byte state, float change, float time) {
        // Los vaivenes, solo del dueño de la sala; un golpe, de cualquiera
        if (state >= HangingStates.Length || state < FirstTink && from.Id != _session.OwnerOf(_scene) ||
            float.IsNaN(change) || Mathf.Abs(change) > MaxHangingChange || !(time >= MinHangingSeconds && time <= MaxHangingSeconds) ||
            !_hanging.TryGetValue(path, out var spike) || spike.Fsm == null || spike.Fsm.Fsm == null ||
            !spike.Fsm.isActiveAndEnabled || state < FirstTink && Time.unscaledTime - spike.HitAt < HangingHitGrace) {
            return;
        }

        var name = HangingStates[state];
        // El estado saca los dos números de un sorteo: se le da ya hecho, y después vuelve a sortear como siempre
        var draws = new List<(RandomFloat Action, float Min, float Max)>(2);
        foreach (var action in spike.Fsm.Fsm.GetState(name).Actions) {
            if (action is not RandomFloat draw || draw.storeResult == null || draw.min == null || draw.max == null) {
                continue;
            }

            var value = draw.storeResult.Name == "Angle Change" ? change : draw.storeResult.Name == "Time" ? time : float.NaN;
            if (float.IsNaN(value)) {
                continue;
            }

            draws.Add((draw, draw.min.Value, draw.max.Value));
            draw.min.Value = value;
            draw.max.Value = value;
        }

        try {
            spike.Fsm.Fsm.SetState(name);
        } finally {
            foreach (var (action, min, max) in draws) {
                action.min.Value = min;
                action.max.Value = max;
            }
        }

        // Puesto aquí por el mod: no se vuelve a avisar
        spike.State = spike.Fsm.ActiveStateName;
        if (state >= FirstTink) {
            spike.HitAt = Time.unscaledTime;
        }

        if (_hangingApplied++ == 0) {
            Log.Info($"Pinchos colgantes de {_scene}: van como en el PC del dueño de la sala");
        }
    }
}
