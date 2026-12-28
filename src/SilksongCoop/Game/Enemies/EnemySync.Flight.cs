using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using SilksongCoop.Game.Players.Visuals;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.Util;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// El vuelo de lo que lanzan los enemigos, igual en todas las pantallas. Cada PC mueve su copia con la lógica del juego, y
/// muchas sortean el rumbo en el aire (el polen de los Bloom Shooter), persiguen a la Hornet de su PC o rebotan distinto: se
/// esquivaba una bola que en la otra pantalla estaba en otro sitio.
/// <list type="bullet">
/// <item>El PC que lo lanzó manda dónde va cada cosa. La copia que va igual se deja en paz: vuela con su física, sin tirones.
/// La que se separa pasa a ir donde va la original: sus FSM no avanzan solas, entran en el mismo estado y su sitio se
/// alcanza en un momento, sin saltos.</item>
/// <item>Un golpe de cualquier Hornet (con la aguja, o al darle a ella) vale en todos los PC: la copia golpeada sigue aquí
/// con su lógica y los demás hacen lo mismo con la suya.</item>
/// <item>Lo que agarra a Hornet (la baba de las moscas de la Losa, el tornado de Trobbio, que se para sobre ella) no se toca:
/// es de la Hornet que pilla.</item>
/// </list>
/// </summary>
internal sealed partial class EnemySync {
    /// <summary>Dónde va lo lanzado por los enemigos de este PC.</summary>
    public const MessageType FlightMessage = (MessageType) 150;

    private const float FlightInterval = 1f / 20f;
    private const int MaxFlightsPerMessage = 28;

    /// <summary>Lo que no se mueve se manda solo cada tanto, para que se sepa que sigue ahí.</summary>
    private const float StillFlightSeconds = 0.4f;
    private const float StillFlightDistance = 0.002f;
    private const int StillFlightRepeats = 3;

    /// <summary>
    /// Desde qué distancia se considera que la copia va por otro camino: un mínimo y lo que recorre en ese tiempo (los
    /// mensajes no llegan todos con el mismo retraso, y a algo muy rápido eso lo aparta solo).
    /// </summary>
    private const float FlightTolerance = 0.5f;
    private const float FlightToleranceSeconds = 0.08f;

    /// <summary>Muestras seguidas fuera de sitio para pasar a seguir a la original.</summary>
    private const int FlightStrikes = 2;

    /// <summary>Con esta diferencia no hace falta una segunda muestra.</summary>
    private const float FlightFar = 3f;

    /// <summary>Tras un golpe de este PC, lo que se tarda en volver a mirar si va por otro camino (la vuelta del aviso).</summary>
    private const float FlightContactGrace = 0.6f;

    /// <summary>Lo que se adelanta la copia con su velocidad si no llega nada, y cuánto tarda en deshacer una diferencia.</summary>
    private const float FlightAheadSeconds = 0.1f;
    private const float FlightBlendSeconds = 0.08f;

    /// <summary>Una diferencia mayor es un salto de la original (se recolocó): no se recorre.</summary>
    private const float FlightJump = 8f;

    /// <summary>Sin noticias en este tiempo, el PC que lo lanzó ya no está en la sala: la copia se apaga.</summary>
    private const float FlightStaleSeconds = 1.5f;

    /// <summary>Lo que le llega a algo lanzado por un golpe de Hornet, o por darle a ella.</summary>
    private static readonly HashSet<string> ContactEvents = new(StringComparer.Ordinal) {
        "TINK", "TINKED", "TINK LEFT", "TINK RIGHT", "TINK UP", "TINK DOWN", "TINK L", "TINK R", "PARRIED", "NAIL", "NAIL STRIKE",
        "PROJECTILE BREAK", "DEALT DAMAGE", "HERO DAMAGED", "DAMAGED HERO", "HIT HERO", "ORBIT SHIELD"
    };

    private const int MaxContactBytes = 24;

    private readonly Dictionary<Fsm, Launched> _launchedFsms = new();

    /// <summary>Por prefab, si alguna de sus FSM le quita el mando a Hornet o la mueve.</summary>
    private static readonly Dictionary<string, bool> HeroHolders = new(StringComparer.Ordinal);

    /// <summary>Lo que se separó de la original alguna vez en esta sala, por su nombre.</summary>
    private readonly HashSet<string> _strayFlights = new();
    private readonly HashSet<string> _loggedContacts = new();
    private readonly List<Launched> _flightBatch = new();
    private float _nextFlight;
    private int _flightsTaken;
    private int _contactsSent;
    private int _contactsApplied;

    private static bool HoldsHero(GameObject go, PlayMakerFSM[] fsms) {
        if (HeroHolders.TryGetValue(go.name, out var known)) {
            return known;
        }

        var holds = false;
        foreach (var fsm in fsms) {
            foreach (var state in fsm.FsmStates) {
                foreach (var action in state.Actions) {
                    holds |= action is HeroControllerMethods ||
                             action is CallMethodProper call && call.behaviour?.Value == nameof(HeroController);
                }
            }
        }

        HeroHolders[go.name] = holds;
        return holds;
    }

    /// <summary>Lo que se acaba de lanzar (aquí o la copia de otro PC): sus FSM se siguen y vuelven a ir por su cuenta.</summary>
    private void PrepareFlight(Launched launched, PlayMakerFSM[] fsms) {
        foreach (var fsm in fsms) {
            // El pool lo reutiliza: de un lanzamiento anterior podía seguir parada
            PuppetSpawnFsms.Remove(fsm.Fsm);
            _launchedFsms.Remove(fsm.Fsm);
        }

        launched.Fsms = fsms;
        foreach (var fsm in fsms) {
            if (launched.MainFsm == null || fsm.FsmName == SpawnMainFsm) {
                launched.MainFsm = fsm;
            }
        }

        try {
            launched.HoldsHero = HoldsHero(launched.Go, fsms);
        } catch (Exception e) {
            launched.HoldsHero = true;
            Log.Warn($"Mirar si «{launched.Go.name}» agarra a Hornet: {e.GetType().Name}: {e.Message}");
        }

        if (!launched.HoldsHero) {
            foreach (var fsm in fsms) {
                _launchedFsms[fsm.Fsm] = launched;
            }
        }
    }

    /// <summary>Ya no se sigue: sus FSM vuelven a ser suyas (el pool lo dará a otro).</summary>
    private void ForgetFlight(Launched launched) {
        StopDriving(launched);
        if (launched.Fsms == null) {
            return;
        }

        foreach (var fsm in launched.Fsms) {
            if (fsm != null && fsm.Fsm != null && _launchedFsms.TryGetValue(fsm.Fsm, out var same) && same == launched) {
                _launchedFsms.Remove(fsm.Fsm);
            }
        }
    }

    private static void StopDriving(Launched launched) {
        if (!launched.Driven) {
            return;
        }

        launched.Driven = false;
        launched.Strikes = 0;
        if (launched.Fsms == null) {
            return;
        }

        foreach (var fsm in launched.Fsms) {
            if (fsm != null) {
                PuppetSpawnFsms.Remove(fsm.Fsm);
            }
        }
    }

    // =====================================================================================================
    // En el PC que lo lanzó
    // =====================================================================================================

    private void UpdateFlights(float now) {
        DropSpareSpawns();
        if (_launched.Count == 0) {
            return;
        }

        DriveFlights(now);
        if (now < _nextFlight || _session == null || !_session.CanSend) {
            return;
        }

        _nextFlight = now + FlightInterval;
        var others = false;
        foreach (var player in _session.Players) {
            others |= !player.IsLocal && player.Scene == _scene;
        }

        if (!others) {
            return;
        }

        _flightBatch.Clear();
        foreach (var launched in _launched.Values) {
            // Lo que nace colgado de otra cosa va con ella; si se queda pegado a algo a mitad de vuelo, se sigue diciendo dónde está
            if (launched.Creator == null || launched.HoldsHero || launched.Ended || launched.Go == null ||
                !launched.Go.activeInHierarchy || launched.Go.transform.parent != null && launched.SentAt <= 0f) {
                continue;
            }

            Vector2 at = launched.Go.transform.position;
            var state = StateHashOf(launched);
            var still = (at - launched.SentPosition).sqrMagnitude < StillFlightDistance * StillFlightDistance && state == launched.SentState;
            // La parada se manda seguida unas veces: si no, la copia seguía de largo con la última velocidad hasta el aviso
            // siguiente, y una que iba por su cuenta tardaba en darse cuenta de que la original se quedó clavada
            if (still && launched.SentStill >= StillFlightRepeats && now - launched.SentAt < StillFlightSeconds || !Sane(at.x) || !Sane(at.y)) {
                continue;
            }

            launched.SentStill = still ? launched.SentStill + 1 : 0;
            _flightBatch.Add(launched);
            if (_flightBatch.Count == MaxFlightsPerMessage) {
                SendFlights(now);
            }
        }

        if (_flightBatch.Count > 0) {
            SendFlights(now);
        }
    }

    private static uint StateHashOf(Launched launched) =>
        launched.MainFsm != null ? EnemyFrame.Hash(launched.MainFsm.ActiveStateName ?? string.Empty) : 0u;

    private void SendFlights(float now) {
        var writer = _session.Begin(FlightMessage);
        writer.WriteUShort(_sceneHash);
        writer.WriteByte((byte) _flightBatch.Count);
        foreach (var launched in _flightBatch) {
            var t = launched.Go.transform;
            Vector2 at = t.position;
            // Lo que se mueve sin física (una ola que se desplaza) no tiene velocidad: se mide
            var velocity = launched.Body != null ? launched.Body.linearVelocity : Vector2.zero;
            var elapsed = now - launched.SentAt;
            if (launched.SentStill > 0) {
                velocity = Vector2.zero;
            } else if (velocity.sqrMagnitude < 0.01f && launched.SentAt > 0f && elapsed is > 0.01f and < 0.2f) {
                velocity = (at - launched.SentPosition) / elapsed;
            }

            launched.SentPosition = at;
            launched.SentState = StateHashOf(launched);
            launched.SentAt = now;
            writer.WriteUInt(launched.Key);
            writer.WriteUInt(launched.SentState);
            writer.WriteFloat(at.x);
            writer.WriteFloat(at.y);
            writer.WriteFloat(t.eulerAngles.z);
            writer.WriteFloat(Sane(velocity.x) ? velocity.x : 0f);
            writer.WriteFloat(Sane(velocity.y) ? velocity.y : 0f);
        }

        _session.End();
        _flightBatch.Clear();
    }

    // =====================================================================================================
    // En los demás
    // =====================================================================================================

    private void OnFlights(SessionPlayer from, PacketReader reader) {
        var sceneHash = reader.ReadUShort();
        var count = reader.ReadByte();
        if (!InMyScene(from, sceneHash) || count > MaxFlightsPerMessage) {
            return;
        }

        var now = Time.unscaledTime;
        for (var i = 0; i < count; i++) {
            var key = reader.ReadUInt();
            var state = reader.ReadUInt();
            var at = new Vector2(reader.ReadFloat(), reader.ReadFloat());
            var rotation = reader.ReadFloat();
            var velocity = new Vector2(reader.ReadFloat(), reader.ReadFloat());
            // Solo quien lo lanzó dice por dónde va
            if (key >> 16 != from.Id || !Sane(at.x) || !Sane(at.y) || !Sane(rotation) || !Sane(velocity.x) || !Sane(velocity.y) ||
                !_launched.TryGetValue(key, out var launched) || launched.Creator != null || launched.Ended ||
                launched.HoldsHero || launched.Go == null || !launched.Go.activeInHierarchy ||
                launched.Go.transform.parent != null && !launched.Driven || now < launched.LocalUntil) {
                continue;
            }

            try {
                ApplyFlight(launched, now, state, at, rotation, velocity);
            } catch (Exception e) {
                Log.Warn($"El vuelo de «{launched.Go.name}»: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    private void ApplyFlight(Launched launched, float now, uint state, Vector2 at, float rotation, Vector2 velocity) {
        var t = launched.Go.transform;
        // Siguiendo a la original, desde donde se vio: la animación de su FSM la mueve antes de que llegue aquí cada cuadro
        var gap = (launched.Driven ? launched.Shown : (Vector2) t.position) - at;
        if (!launched.Driven) {
            // Lo que ya se separó una vez en esta sala (sortea su rumbo, o persigue a Hornet) sigue a la original desde que nace
            if (!_strayFlights.Contains(launched.Go.name)) {
                if (gap.magnitude <= FlightTolerance + velocity.magnitude * FlightToleranceSeconds) {
                    launched.Strikes = 0;
                    return;
                }

                if (++launched.Strikes < FlightStrikes && gap.magnitude < FlightFar) {
                    return;
                }
            }

            launched.Driven = true;
            launched.Shown = t.position;
            launched.AppliedState = 0;
            if (launched.Fsms != null) {
                foreach (var fsm in launched.Fsms) {
                    if (fsm != null) {
                        PuppetSpawnFsms.Add(fsm.Fsm);
                    }
                }
            }

            _flightsTaken++;
            if (_strayFlights.Add(launched.Go.name)) {
                Log.Info($"«{launched.Go.name}» iba por otro camino ({gap.magnitude:0.0} u): sigue al del PC que lo lanzó");
            }
        }

        launched.TargetPosition = at;
        launched.TargetVelocity = velocity;
        launched.TargetRotation = rotation;
        launched.SampledAt = now;
        launched.Offset = gap.magnitude < FlightJump ? gap : Vector2.zero;
        ApplyFsmState(launched.MainFsm, ref launched.AppliedState, state, launched.Go.name);
    }

    /// <summary>Cada frame: lo que sigue a la original va donde va ella.</summary>
    private void DriveFlights(float now) {
        foreach (var launched in _launched.Values) {
            if (!launched.Driven) {
                continue;
            }

            if (launched.Go == null || !launched.Go.activeInHierarchy) {
                StopDriving(launched);
                continue;
            }

            var age = now - launched.SampledAt;
            if (age > FlightStaleSeconds) {
                StopDriving(launched);
                launched.Ended = true;
                launched.Go.SetActive(false);
                continue;
            }

            var t = launched.Go.transform;
            var position = launched.TargetPosition + launched.TargetVelocity * Mathf.Min(age, FlightAheadSeconds) +
                           launched.Offset * Mathf.Exp(-age / FlightBlendSeconds);
            launched.Shown = position;
            t.position = new Vector3(position.x, position.y, t.position.z);
            var angles = t.eulerAngles;
            t.rotation = Quaternion.Euler(angles.x, angles.y, launched.TargetRotation);
            if (launched.Body != null && launched.Body.bodyType != RigidbodyType2D.Static) {
                launched.Body.linearVelocity = launched.TargetVelocity;
            }
        }
    }

    // =====================================================================================================
    // Lo que suelta algo lanzado
    // =====================================================================================================

    /// <summary>Lo que soltó aquí la copia de algo de otro PC: sobra, porque llega lo de la original.</summary>
    private readonly List<(GameObject Go, bool Pooled)> _spareSpawns = new();

    /// <summary>
    /// La FSM de algo lanzado suelta algo que hace daño (los abrojos de la bola de los Roachfeeder, al romperse): cada PC
    /// soltaba los suyos, y si la rompía un golpe, hacia su propia Hornet. Los suelta solo la original, y a los demás les llegan
    /// como lo que lanza un enemigo. Lo que no hace daño (chispas, polvo) sigue siendo de cada copia. Devuelve si era eso.
    /// </summary>
    private static bool NoteLaunchedSpawn(GameObject prefab, GameObject created, bool pooled) {
        if (_spawningRemote || prefab == null || created == null || SpawnerOf(created) is not { } launched) {
            return false;
        }

        var sync = _current;
        try {
            if (launched.Creator != null) {
                if (PendingSpawns.Count < MaxPendingSpawns) {
                    AddCreated(new Created {
                        Creator = launched.Creator, Copy = created, Prefab = HeroOwnership.StripClone(prefab.name), Pooled = pooled,
                        Source = prefab, FromLaunched = true
                    });
                }

                return true;
            }

            if (!sync.LauncherIsHere(launched)) {
                return false;
            }

            // Se quita al final del cuadro, antes de que se vea: ahora el juego todavía le va a dar velocidad
            sync._spareSpawns.RemoveAll(s => s.Go == created);
            sync._spareSpawns.Add((created, pooled));
            return true;
        } catch (Exception e) {
            Log.Warn($"Lo que soltó algo lanzado: {e.GetType().Name}: {e.Message}");
            return false;
        }
    }

    /// <summary>Lo lanzado cuya FSM está soltando esto ahora mismo, si hace daño (null si no es eso).</summary>
    private static Launched SpawnerOf(GameObject created) {
        var sync = _current;
        if (sync == null || sync._launchedFsms.Count == 0 || FsmExecutionStack.ExecutingFsm is not { } running ||
            !sync._launchedFsms.TryGetValue(running, out var launched)) {
            return null;
        }

        return created.GetComponentInChildren<DamageHero>(true) != null && created.GetComponentInChildren<HealthManager>(true) == null
            ? launched
            : null;
    }

    /// <summary>
    /// Lo suelta algo lanzado por un enemigo. Si la bola se rompe al darle a Hornet, todo pasa dentro de su golpe y los
    /// abrojos parecían de ella: los demás PC veían una copia suya, sin daño, en lugar de los de verdad.
    /// </summary>
    public static bool IsFromLaunched(GameObject created) => created != null && SpawnerOf(created) != null;

    private bool LauncherIsHere(Launched launched) {
        foreach (var player in _session.Players) {
            if (!player.IsLocal && player.Id == launched.Key >> 16 && player.Scene == _scene) {
                return true;
            }
        }

        return false;
    }

    private void DropSpareSpawns() {
        if (_spareSpawns.Count == 0) {
            return;
        }

        foreach (var (go, pooled) in _spareSpawns) {
            if (go == null) {
                continue;
            }

            if (pooled) {
                go.Recycle();
            } else {
                Object.Destroy(go);
            }
        }

        _spareSpawns.Clear();
    }

    // =====================================================================================================
    // Golpes
    // =====================================================================================================

    /// <summary>
    /// Un evento de una FSM de algo lanzado. Un golpe se avisa a los demás PC y pasa aquí; lo demás de una copia que sigue a
    /// la original no pasa (devuelve true).
    /// </summary>
    private bool BlocksLaunchedEvent(Fsm fsm, string name) {
        if (_applyingLaunched || _applyingSpawnState || !_launchedFsms.TryGetValue(fsm, out var launched)) {
            return false;
        }

        if (name != null && !launched.Ended && ContactEvents.Contains(name) && HandlesEvent(fsm, name)) {
            StopDriving(launched);
            launched.LocalUntil = Time.unscaledTime + FlightContactGrace;
            try {
                SendLaunched(launched, LaunchedKind.Contact, name);
                _contactsSent++;
            } catch (Exception e) {
                Log.Warn($"Avisar del golpe a «{launched.Go.name}»: {e.GetType().Name}: {e.Message}");
            }

            return false;
        }

        return launched.Driven;
    }

    private static bool HandlesEvent(Fsm fsm, string name) {
        var state = fsm.ActiveState;
        if (state?.Transitions != null) {
            foreach (var transition in state.Transitions) {
                if (transition.EventName == name) {
                    return true;
                }
            }
        }

        foreach (var transition in fsm.GlobalTransitions) {
            if (transition.EventName == name) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Lo golpearon en otro PC: aquí le pasa lo mismo (ya está en el sitio y con la velocidad que llegaron).</summary>
    private void ApplyContact(Launched launched, string name) {
        if (launched.HoldsHero || launched.Fsms == null || !ContactEvents.Contains(name)) {
            return;
        }

        StopDriving(launched);
        launched.LocalUntil = Time.unscaledTime + FlightContactGrace;
        _contactsApplied++;
        if (_loggedContacts.Add(launched.Go.name + name)) {
            Log.Info($"«{launched.Go.name}»: un compañero lo golpeó («{name}»); aquí también");
        }

        foreach (var fsm in launched.Fsms) {
            if (fsm != null && fsm.isActiveAndEnabled) {
                fsm.SendEvent(name);
            }
        }
    }
}
