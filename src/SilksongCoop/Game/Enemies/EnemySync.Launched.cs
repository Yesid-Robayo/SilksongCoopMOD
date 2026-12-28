using System;
using System.Collections.Generic;
using HarmonyLib;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Lo lanzado por los enemigos después de salir: cada PC tiene su copia, que vuela con su propia física, y cada una
/// podría explotar en otro momento (choca con la Hornet de ese PC, se queda quieta antes, el tiempo corre con los fps de
/// cada uno). Para que sea lo mismo en todas las pantallas:
/// <list type="bullet">
/// <item>la copia que explota primero, en cualquier PC, avisa con su posición, y en los demás PC su copia va a ese punto y
/// explota (<c>Break</c>);</item>
/// <item>si una Hornet la devuelve de un golpe, los demás PC reciben la nueva posición y velocidad.</item>
/// <item>lo que se mueve solo con su FSM (sin ser proyectil) acaba en los demás PC cuando se apaga en el que lo creó:
/// la ola extra del rugido de los Bailarines de Engranaje («Roar Wave Emitter Extra») da vueltas hasta que su creador le
/// manda que acabe, y en la copia, sin creador que se lo diga, no acababa nunca.</item>
/// </list>
/// Cada lanzamiento se reconoce por quién lo lanzó y un número suyo, no por el objeto: el pool reutiliza los objetos.
/// </summary>
internal sealed partial class EnemySync {
    /// <summary>Algo lanzado explotó o cambió de rumbo en un PC.</summary>
    public const MessageType LaunchedEvent = (MessageType) 70;

    private const int MaxLaunched = 256;

    /// <summary>Cuánto se sigue algo lanzado que ya no está activo (por si se enciende tarde) antes de olvidarlo.</summary>
    private const float LaunchedGrace = 2f;

    private enum LaunchedKind : byte {
        End = 0,
        Redirect = 1,

        /// <summary>Lo golpeó una Hornet (o le dio a ella): detrás va el aviso que recibió su FSM.</summary>
        Contact = 2
    }

    private sealed class Launched {
        public uint Key;
        public GameObject Go;
        public Rigidbody2D Body;
        public FireballProjectile Fireball;
        public SimpleProjectile Simple;
        public bool Ended;
        public float SeenActiveAt;

        /// <summary>Creado aquí y manejado por su FSM: cuando se apaga, se avisa a los demás.</summary>
        public bool LocalLifetime;

        public bool WasActive;

        /// <summary>El enemigo de este PC que lo creó (solo en lo creado aquí).</summary>
        public Enemy Creator;

        // El vuelo (EnemySync.Flight.cs)
        public PlayMakerFSM[] Fsms;
        public PlayMakerFSM MainFsm;

        /// <summary>Agarra a Hornet: va por su cuenta en cada PC.</summary>
        public bool HoldsHero;

        /// <summary>La copia se separó y va donde va la original.</summary>
        public bool Driven;
        public int Strikes;
        public uint AppliedState;
        public Vector2 TargetPosition;
        public Vector2 TargetVelocity;
        public Vector2 Offset;

        /// <summary>Dónde se vio en el último cuadro.</summary>
        public Vector2 Shown;
        public float TargetRotation;
        public float SampledAt;

        /// <summary>Hasta cuándo manda lo de aquí (acaba de recibir un golpe).</summary>
        public float LocalUntil;

        public Vector2 SentPosition;
        public uint SentState;

        /// <summary>Veces seguidas que se mandó quieto.</summary>
        public int SentStill;
        public float SentAt;
    }

    /// <summary>
    /// Eventos con los que el creador da por acabado lo que se maneja con su FSM. Si deja de moverlo este PC antes de
    /// mandarlo, se manda aquí: ver <see cref="EndOrphanedCreations"/>.
    /// </summary>
    private static readonly string[] OrphanEndEvents = { "ROAR WAVE END" };

    /// <summary>Lo creado aquí que se maneja con su FSM, para avisar cuando se apague (cada frame: son pocos).</summary>
    private readonly List<Launched> _lifetimes = new();

    private readonly Dictionary<uint, Launched> _launched = new();
    private readonly Dictionary<int, Launched> _launchedByObject = new();
    private readonly List<uint> _launchedGone = new();
    private ushort _launchSeq;
    private float _nextLaunchedSweep;
    private int _launchedEnds;
    private int _launchedForced;

    /// <summary>Se está aplicando lo que mandó otro PC: no se vuelve a avisar.</summary>
    private static bool _applyingLaunched;

    private static uint LaunchedKey(ushort launcher, ushort seq) => ((uint) launcher << 16) | seq;

    private static void InstallLaunched(Harmony harmony) {
        foreach (var type in new[] { typeof(FireballProjectile), typeof(SimpleProjectile) }) {
            var method = AccessTools.Method(type, "Break", Type.EmptyTypes);
            if (method != null) {
                harmony.Patch(method, postfix: new HarmonyMethod(typeof(EnemySync), nameof(BreakPostfix)));
            } else {
                Log.Warn($"No se encontró {type.Name}.Break: lo que lancen los enemigos podría explotar a destiempo");
            }
        }

        var hit = AccessTools.Method(typeof(FireballProjectile), nameof(FireballProjectile.Hit));
        if (hit != null) {
            harmony.Patch(hit, prefix: new HarmonyMethod(typeof(EnemySync), nameof(LaunchedHitPrefix)),
                postfix: new HarmonyMethod(typeof(EnemySync), nameof(LaunchedHitPostfix)));
        } else {
            Log.Warn("No se encontró FireballProjectile.Hit: una bomba devuelta de un golpe no se verá igual en los otros PC");
        }
    }

    /// <summary>Lo que este PC acaba de mandar crear en los demás: se sigue con el número que viaja.</summary>
    private ushort TrackLaunchedLocal(GameObject go, Enemy creator) {
        var seq = ++_launchSeq;
        TrackLaunched(LaunchedKey(_session.LocalId, seq), go, true, creator);
        return seq;
    }

    private void TrackLaunched(uint key, GameObject go, bool local = false, Enemy creator = null) {
        if (go == null || _launched.Count >= MaxLaunched) {
            return;
        }

        // Lo que explota con un método que se pueda forzar, o lo que se maneja con su FSM (acaba cuando se apaga)
        var fireball = go.GetComponent<FireballProjectile>();
        var simple = go.GetComponent<SimpleProjectile>();
        var fsmDriven = fireball == null && simple == null && go.GetComponent<PlayMakerFSM>() != null;
        if (fireball == null && simple == null && !fsmDriven) {
            return;
        }

        // El pool reutiliza objetos: el lanzamiento anterior de este objeto ya terminó
        var objectId = go.GetInstanceID();
        if (_launchedByObject.TryGetValue(objectId, out var previous)) {
            ForgetFlight(previous);
            _launched.Remove(previous.Key);
        }

        var launched = new Launched {
            Key = key,
            Go = go,
            Body = go.GetComponent<Rigidbody2D>(),
            Fireball = fireball,
            Simple = simple,
            SeenActiveAt = Time.unscaledTime,
            LocalLifetime = local && fsmDriven,
            WasActive = go.activeInHierarchy,
            Creator = creator
        };
        _launched[key] = launched;
        _launchedByObject[objectId] = launched;
        if (fsmDriven) {
            PrepareFlight(launched, go.GetComponents<PlayMakerFSM>());
        }

        if (launched.LocalLifetime) {
            _lifetimes.Add(launched);
        }
    }

    /// <summary>Cada frame: lo creado aquí con FSM que se apagó acaba también en los demás PC.</summary>
    private void UpdateLifetimes() {
        for (var i = _lifetimes.Count - 1; i >= 0; i--) {
            var launched = _lifetimes[i];
            var go = launched.Go;
            if (go != null && go.activeInHierarchy) {
                launched.WasActive = true;
                continue;
            }

            if (launched.Ended || !launched.WasActive || go == null) {
                // Nunca se encendió (o ya se avisó): si lleva un rato así, se deja
                if (launched.Ended || go == null || Time.unscaledTime - launched.SeenActiveAt > LaunchedGrace) {
                    _lifetimes.RemoveAt(i);
                }

                continue;
            }

            launched.Ended = true;
            _lifetimes.RemoveAt(i);
            try {
                SendLaunched(launched, LaunchedKind.End);
            } catch (Exception e) {
                Log.Warn($"Avisar de que acabó «{go.name}»: {e.Message}");
            }
        }
    }

    /// <summary>
    /// El enemigo deja de moverse aquí (pasa a otro PC): lo que creó y se maneja con su FSM se quedaría sin el aviso de
    /// acabar, porque su FSM ya no corre aquí. Las Great Conchflies (Coral_11): en «Roar R» el Driller crea la ola extra
    /// del rugido («Roar Wave Emitter Extra») y dos segundos después le manda ROAR WAVE END. Si el Driller pasaba al otro
    /// PC entre medias, la ola no acababa nunca, ni aquí ni su copia en los demás: anillos del rugido toda la pelea. El
    /// nuevo PC vuelve a entrar en el estado y crea la suya, que sí acaba. Aquí se le manda el fin a la vieja; al apagarse,
    /// acaba también su copia (<see cref="UpdateLifetimes"/>).
    /// </summary>
    private void EndOrphanedCreations(Enemy creator) {
        foreach (var launched in _lifetimes) {
            if (launched.Creator != creator || launched.Ended || launched.Go == null || !launched.Go.activeInHierarchy) {
                continue;
            }

            foreach (var fsm in launched.Go.GetComponents<PlayMakerFSM>()) {
                var globals = fsm != null ? fsm.FsmGlobalTransitions : null;
                if (globals == null) {
                    continue;
                }

                foreach (var transition in globals) {
                    if (transition != null && Array.IndexOf(OrphanEndEvents, transition.EventName) >= 0) {
                        Log.Info($"«{launched.Go.name}» de {creator.Root.name} acaba aquí con {transition.EventName}: su creador pasa a otro PC antes de mandarlo");
                        fsm.SendEvent(transition.EventName);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Olvida lo lanzado que ya no existe o lleva un rato apagado.</summary>
    private void SweepLaunched(float now) {
        if (now < _nextLaunchedSweep || _launched.Count == 0) {
            return;
        }

        _nextLaunchedSweep = now + 1f;
        _launchedGone.Clear();
        foreach (var entry in _launched) {
            var go = entry.Value.Go;
            if (go != null && go.activeInHierarchy) {
                entry.Value.SeenActiveAt = now;
            } else if (go == null || now - entry.Value.SeenActiveAt > LaunchedGrace) {
                _launchedGone.Add(entry.Key);
            }
        }

        foreach (var key in _launchedGone) {
            if (_launched.TryGetValue(key, out var launched)) {
                _launched.Remove(key);
                ForgetFlight(launched);
                if (launched.Go != null && _launchedByObject.TryGetValue(launched.Go.GetInstanceID(), out var same) &&
                    same == launched) {
                    _launchedByObject.Remove(launched.Go.GetInstanceID());
                }
            }
        }
    }

    private void ClearLaunched() {
        _launched.Clear();
        _launchedFsms.Clear();
        _strayFlights.Clear();
        _spareSpawns.Clear();
        _launchedByObject.Clear();
        _lifetimes.Clear();
    }

    private Launched LaunchedOf(Component component) {
        if (component == null || _launched.Count == 0) {
            return null;
        }

        return _launchedByObject.TryGetValue(component.gameObject.GetInstanceID(), out var launched) && launched.Go != null
            ? launched
            : null;
    }

    // =====================================================================================================
    // Ganchos
    // =====================================================================================================

    private static void BreakPostfix(Component __instance) {
        var sync = _current;
        if (sync == null || _applyingLaunched) {
            return;
        }

        try {
            var launched = sync.LaunchedOf(__instance);
            if (launched == null || launched.Ended) {
                return;
            }

            launched.Ended = true;
            sync.SendLaunched(launched, LaunchedKind.End);
        } catch (Exception e) {
            Log.Warn($"Avisar de que explotó {__instance.name}: {e.Message}");
        }
    }

    private static void LaunchedHitPrefix(FireballProjectile __instance, out Vector2 __state) {
        var body = _current?.LaunchedOf(__instance)?.Body;
        __state = body != null ? body.linearVelocity : Vector2.zero;
    }

    private static void LaunchedHitPostfix(FireballProjectile __instance, Vector2 __state) {
        var sync = _current;
        if (sync == null || _applyingLaunched) {
            return;
        }

        try {
            var launched = sync.LaunchedOf(__instance);
            if (launched == null || launched.Ended || launched.Body == null ||
                (launched.Body.linearVelocity - __state).sqrMagnitude < 0.01f) {
                return;
            }

            StopDriving(launched);
            launched.LocalUntil = Time.unscaledTime + FlightContactGrace;
            sync.SendLaunched(launched, LaunchedKind.Redirect);
        } catch (Exception e) {
            Log.Warn($"Avisar de que se devolvió {__instance.name}: {e.Message}");
        }
    }

    // =====================================================================================================
    // Red
    // =====================================================================================================

    private void SendLaunched(Launched launched, LaunchedKind kind, string contact = null) {
        if (_session == null || !_session.CanSend) {
            return;
        }

        var t = launched.Go.transform;
        var velocity = launched.Body != null ? launched.Body.linearVelocity : Vector2.zero;
        var writer = _session.Begin(LaunchedEvent);
        writer.WriteUShort(_sceneHash);
        writer.WriteUInt(launched.Key);
        writer.WriteByte((byte) kind);
        writer.WriteFloat(t.position.x);
        writer.WriteFloat(t.position.y);
        writer.WriteFloat(velocity.x);
        writer.WriteFloat(velocity.y);
        if (kind == LaunchedKind.Contact) {
            writer.WriteString(contact);
        }

        _session.End();
        if (kind == LaunchedKind.End) {
            _launchedEnds++;
        }
    }

    /// <summary>Lo lejos de la Hornet de aquí que está lo lanzado que la tiene agarrada (la baba la sigue cada frame).</summary>
    private const float HoldingCopyRange = 2f;

    private int _launchedKeptHolding;

    /// <summary>Lo lanzado tiene a la Hornet de aquí: ella sin mando y eso pegado a ella.</summary>
    private static bool HoldsLocalHeroHere(GameObject go) {
        var hero = HeroController.instance;
        return hero != null && hero.controlReqlinquished &&
               Vector2.Distance(go.transform.position, hero.transform.position) < HoldingCopyRange;
    }

    private void OnLaunched(SessionPlayer from, PacketReader reader) {
        var sceneHash = reader.ReadUShort();
        var key = reader.ReadUInt();
        var kind = (LaunchedKind) reader.ReadByte();
        var x = reader.ReadFloat();
        var y = reader.ReadFloat();
        var vx = reader.ReadFloat();
        var vy = reader.ReadFloat();
        var contact = kind == LaunchedKind.Contact ? reader.ReadName(MaxContactBytes) : null;
        if (!InMyScene(from, sceneHash) || kind is not (LaunchedKind.End or LaunchedKind.Redirect or LaunchedKind.Contact) || !Sane(x) || !Sane(y) ||
            !Sane(vx) || !Sane(vy) || !_launched.TryGetValue(key, out var launched) || launched.Ended ||
            launched.Go == null || !launched.Go.activeInHierarchy) {
            return;
        }

        if (HoldsLocalHeroHere(launched.Go)) {
            // Tiene a la Hornet de aquí (la baba de la mosca mediana de la Losa: le apaga el dibujo y el mando hasta que se
            // sacude). Si se apagara porque en el otro PC acabó sin pillar a nadie, Hornet se quedaba invisible y sin mando
            // para siempre: termina aquí por su cuenta
            if (kind == LaunchedKind.End && !launched.Ended) {
                launched.Ended = true;
                _launchedKeptHolding++;
                Log.Info($"«{launched.Go.name}» acabó en el PC de {from.Id}, pero aquí tiene a Hornet: termina por su cuenta");
            }

            return;
        }

        var t = launched.Go.transform;
        var position = new Vector3(x, y, t.position.z);
        _applyingLaunched = true;
        try {
            t.position = position;
            if (launched.Body != null) {
                launched.Body.position = position;
                launched.Body.linearVelocity = new Vector2(vx, vy);
            }

            if (kind == LaunchedKind.Contact) {
                ApplyContact(launched, contact);
            } else if (kind == LaunchedKind.Redirect) {
                StopDriving(launched);
                launched.LocalUntil = Time.unscaledTime + FlightContactGrace;
            }

            if (kind == LaunchedKind.End) {
                launched.Ended = true;
                StopDriving(launched);
                if (launched.Fireball != null) {
                    launched.Fireball.Break();
                } else if (launched.Simple != null) {
                    launched.Simple.Break();
                } else {
                    // Lo de FSM: se apagó en el que lo creó
                    launched.Go.SetActive(false);
                }

                _launchedForced++;
            }
        } catch (Exception e) {
            Log.Warn($"Aplicar lo que pasó con «{launched.Go.name}» en el PC de {from.Id}: {e.Message}");
        } finally {
            _applyingLaunched = false;
        }
    }
}
