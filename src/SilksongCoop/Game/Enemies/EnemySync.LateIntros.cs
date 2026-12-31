using System;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using SilksongCoop.Session;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Intros de jefe que se repiten al volver a entrar por la puerta, cuando la pelea ya va en otro PC. En Abyss_Cocoon, quien
/// entra después de morir cae por <c>door_entry</c> y el «Intro Control» de su sala hace la reaparición de Lace: la saca
/// de nuevo, le quita el mando a Hornet y mueve al jefe. Con la pelea en marcha en el PC del otro, eso salía mal:
/// <list type="bullet">
/// <item>en su pantalla salía la intro mientras el otro ya peleaba;</item>
/// <item>la intro reclamaba a Lace para su escena y se la quitaba al que peleaba;</item>
/// <item>y si se le saltaba la intro al cargar, la caída por la puerta le dejaba sin HUD ni mando, porque en la
/// reaparición es la intro quien se los devuelve.</item>
/// </list>
/// Ahora quien mueve la pelea le dice el estado de esa intro, y aquí se espera a que Hornet termine de caer (el evento de
/// la puerta, «HORNET ENTERED»). En vez de la reaparición se va al tramo corto del propio juego para volver a la pelea:
/// quita la oscuridad, título, la pose de Hornet y el mando de vuelta. No toca al jefe, así que no se lo quita a nadie.
/// <para>
/// La Primera Pecadora (Slab_10b) no tiene intro de puerta: la pelea la empieza el santuario. Quien llegaba con ella en marcha
/// veía la sala de antes, con la estatua, y podía usar el santuario: se arrodillaba sin HUD, y como el rugido que se los
/// devuelve ya había pasado, se quedaba sin HUD y sin mando; además reclamaba a la jefa y la lanzaba por los aires. Ahora su
/// santuario pasa, en cuanto está listo, por el tramo de la revancha del propio juego: quita la estatua, pone el recuerdo y la
/// cámara de la pelea, y al morir se vuelve a la sala de al lado. La reja se cierra detrás de ella cuando ya entró.
/// </para>
/// </summary>
internal sealed partial class EnemySync {
    private sealed class KnownLateIntro {
        public string Scene;
        public string Object;
        public string FsmName;

        /// <summary>Estados en que la intro de quien llega aún no empezó (al cargar, hasta que acaba de caer).</summary>
        public string[] BeforeStates;

        /// <summary>Estado en que espera el evento de la puerta.</summary>
        public string WaitState;

        /// <summary>El evento que la empezaría, o null si se cambia en cuanto llega a <see cref="WaitState"/>.</summary>
        public string Event;

        /// <summary>Estado por el que se pasa antes de <see cref="ToState"/> (lo que quita de la sala), o null.</summary>
        public string ViaState;

        /// <summary>El jefe: si aquí se le manda un evento en esos estados, no se hace (ya pelea en otro PC).</summary>
        public string Boss;

        /// <summary>La escena de antes de la pelea y la de la pelea (la presentación cambia una por otra), o null.</summary>
        public string RoomBefore;

        public string RoomFight;

        /// <summary>Lo que encienden la escena y <see cref="ToState"/> y la pelea ya apagó (las cámaras de la presentación).</summary>
        public string[] HideAfter = Array.Empty<string>();

        /// <summary>Los que suenan mientras la escena espera (principio del nombre), que se paran.</summary>
        public string QuietLoops;

        /// <summary>Si aquí se estaba leyendo su diálogo: esos estados, y el que lo cierra.</summary>
        public string[] DialogueStates = Array.Empty<string>();

        public string DialogueEnd;

        /// <summary>La reja que cierra la pelea: se enciende cuando Hornet ya está dentro.</summary>
        public string Gate;

        /// <summary>A dónde va en vez de la intro.</summary>
        public string ToState;

        /// <summary>Estados de la pelea ya empezada en el PC de quien la mueve.</summary>
        public string[] FightStates;

        public string Label;
    }

    private static readonly KnownLateIntro[] KnownLateIntros = {
        new() {
            Scene = "Abyss_Cocoon", Object = "Intro Control", FsmName = "Control",
            BeforeStates = new[] { "Init", "Check Encountered", "Encountered" },
            WaitState = "Encountered", Event = "HORNET ENTERED", ToState = "Darkness Out",
            FightStates = new[] { "Begin Battle", "Begin Battle 2" },
            Label = "Lace perdida"
        },
        new() {
            Scene = "Slab_10b", Object = "Shrine First Weaver", FsmName = "Inspection",
            BeforeStates = new[] { "Pause", "Init", "Idle" },
            WaitState = "Idle", ViaState = "Encountered", ToState = "Refight",
            FightStates = new[] { "Set Respawn" },
            RoomBefore = "Cage_Scene", RoomFight = "Memory_Scene",
            Boss = "First Weaver", Gate = "First Weaver Gate",
            HideAfter = new[] { "CamLock Battle Intro", "CamLock SpireCentre", "CamLock LookUp" },
            QuietLoops = "Audio Loop Whisper",
            DialogueStates = new[] { "Weaver BG Up", "Dialogue" }, DialogueEnd = "Weaver BG Down",
            Label = "la Primera Pecadora"
        }
    };

    /// <summary>Intros de esta sala que se saltan cuando Hornet acabe de entrar (la pelea ya va en otro PC).</summary>
    private readonly Dictionary<Fsm, KnownLateIntro> _lateIntros = new();

    /// <summary>Intro que se cambia en el próximo frame (no dentro del evento que la iba a empezar).</summary>
    private readonly List<KeyValuePair<Fsm, KnownLateIntro>> _lateIntrosDue = new();

    /// <summary>Alguien de la sala dijo que la pelea ya va en su PC (no se le reclaman jefes para una escena de aquí).</summary>
    private bool _fightElsewhere;

    /// <summary>Reja que se cierra cuando Hornet ya está dentro de la pelea a la que llegó tarde.</summary>
    private Transform _lateGate;

    /// <summary>Lo que Hornet tiene que alejarse de la reja para que se cierre sin pillarla.</summary>
    private const float LateGateClearance = 2.5f;

    /// <summary>Si en esta sala hay una intro conocida (para preguntar cómo va la pelea aunque no haya control ni arena).</summary>
    private bool HasLateIntro() {
        foreach (var fsm in _roomFsms.Values) {
            if (FindLateIntro(fsm) != null) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Si el jefe de esa intro sigue vivo aquí (vencido, la sala ya no está en pelea aunque la intro acabara).</summary>
    private bool LateBossAlive(KnownLateIntro known) {
        if (known.Boss == null) {
            return true;
        }

        foreach (var enemy in _enemies.Values) {
            if (!enemy.Dead && enemy.Root != null && enemy.Root.name == known.Boss) {
                return true;
            }
        }

        return false;
    }

    private KnownLateIntro FindLateIntro(PlayMakerFSM fsm) {
        if (fsm == null) {
            return null;
        }

        foreach (var known in KnownLateIntros) {
            if (known.Scene == _scene && known.Object == fsm.name && known.FsmName == fsm.FsmName) {
                return known;
            }
        }

        return null;
    }

    /// <summary>En quien mueve la pelea: las intros conocidas que ya llegaron a la pelea, para quien entra tarde.</summary>
    private void AddLateIntroStates(List<KeyValuePair<uint, string>> fsms) {
        foreach (var pair in _roomFsms) {
            var fsm = pair.Value;
            var known = FindLateIntro(fsm);
            if (known == null || fsms.Count >= MaxFightEntries || Array.IndexOf(known.FightStates, fsm.ActiveStateName) < 0 ||
                !LateBossAlive(known)) {
                continue;
            }

            var already = false;
            foreach (var entry in fsms) {
                already |= entry.Key == pair.Key;
            }

            if (!already) {
                fsms.Add(new KeyValuePair<uint, string>(pair.Key, fsm.ActiveStateName));
            }
        }
    }

    /// <summary>
    /// En quien entra tarde, antes de poner una FSM de la sala en el estado de otro PC: si es una intro conocida, no se
    /// salta al cargar (la caída por la puerta le quitaría el HUD y el mando), sino cuando Hornet acaba de entrar. Devuelve
    /// si la FSM era una intro conocida (ya resuelta aquí).
    /// </summary>
    private bool HandleLateIntro(SessionPlayer from, PlayMakerFSM fsm, string state) {
        var known = FindLateIntro(fsm);
        if (known == null) {
            return false;
        }

        var current = fsm.ActiveStateName;
        if (Array.IndexOf(known.FightStates, state) < 0) {
            // Allí aún va la intro: esa escena la siguen los demás PC como cualquier otra
            return true;
        }

        if (Array.IndexOf(known.BeforeStates, current) >= 0) {
            _lateIntros[fsm.Fsm] = known;
            Log.Info($"Entra tarde: la pelea de {known.Label} ya va en el PC de {from.Id}; aquí no se repite su intro " +
                     $"({fsm.name}/{fsm.FsmName} en {current}): al acabar de entrar va a {known.ToState}");
            return true;
        }

        if (Array.IndexOf(known.FightStates, current) >= 0 || current == known.ToState) {
            return true;
        }

        if (known.Event == null) {
            // La escena ya la empezó la Hornet de aquí (está arrodillada en el santuario): cortarla la dejaría sin mando
            return true;
        }

        // La intro ya empezó aquí: se corta y se va al tramo corto
        _lateIntrosDue.Add(new KeyValuePair<Fsm, KnownLateIntro>(fsm.Fsm, known));
        Log.Info($"Entra tarde: la intro de {known.Label} iba por {current} aquí y la pelea ya va en el PC de {from.Id}: " +
                 $"se corta y va a {known.ToState}");
        return true;
    }

    /// <summary>En el gancho de eventos: el evento que empezaría la intro de quien entra tarde se cambia por el tramo corto.</summary>
    private bool RedirectLateIntro(Fsm fsm, object[] args) {
        if (fsm == null || !_lateIntros.TryGetValue(fsm, out var known) || args.Length == 0 || args[0] is not FsmEvent fsmEvent ||
            fsmEvent.Name != known.Event || fsm.ActiveStateName != known.WaitState) {
            return false;
        }

        _lateIntros.Remove(fsm);
        _lateIntrosDue.Add(new KeyValuePair<Fsm, KnownLateIntro>(fsm, known));
        return true;
    }

    /// <summary>Llamar cada frame: las intros que tocaba cambiar.</summary>
    private void ApplyLateIntros() {
        UpdateSceneRelease();
        CloseLateGate();
        QueueReadyLateIntros();
        if (_lateIntrosDue.Count == 0) {
            return;
        }

        var due = _lateIntrosDue.ToArray();
        _lateIntrosDue.Clear();
        foreach (var pair in due) {
            var fsm = pair.Key;
            var known = pair.Value;
            if (fsm == null || fsm.GetState(known.ToState) == null) {
                continue;
            }

            _applyingRoomEvent = true;
            try {
                var from = fsm.ActiveStateName;
                if (known.Boss != null) {
                    MuteEventsTo(fsm, known.ViaState, known.Boss);
                    MuteEventsTo(fsm, known.ToState, known.Boss);
                }

                LeaveSceneForFight(fsm, known, from);
                SwapLateRoom(known);
                if (known.ViaState != null) {
                    fsm.SetState(known.ViaState);
                }

                // (el de paso puede llevar solo al siguiente, si Hornet ya está en su zona)
                if (known.ViaState == null || fsm.ActiveStateName == known.ViaState) {
                    fsm.SetState(known.ToState);
                }

                ArrangeLateRoom(known);
                MarkFightMoved(fsm);
                _lateJoins++;
                Log.Info($"Entra tarde: {known.Label} sin su intro ({from} → {known.ToState}); Hornet se une a la pelea en marcha");
            } catch (Exception e) {
                Log.Error($"Saltar la intro de {known.Label}", e);
            } finally {
                _applyingRoomEvent = false;
            }
        }
    }

    /// <summary>
    /// Las que no esperan ningún evento: en cuanto la FSM acaba de prepararse y Hornet terminó de entrar (la puerta por la que
    /// entra puede estar en la escena que se quita).
    /// </summary>
    private void QueueReadyLateIntros() {
        if (_lateIntros.Count == 0) {
            return;
        }

        var hero = HeroController.instance;
        var gm = GameManager.instance;
        if (hero == null || gm == null || hero.cState.transitioning || gm.IsInSceneTransition ||
            gm.GameState != GlobalEnums.GameState.PLAYING) {
            return;
        }

        List<Fsm> ready = null;
        foreach (var pair in _lateIntros) {
            if (pair.Value.Event == null && pair.Key.ActiveStateName == pair.Value.WaitState) {
                (ready ??= new List<Fsm>()).Add(pair.Key);
            }
        }

        if (ready == null) {
            return;
        }

        foreach (var fsm in ready) {
            _lateIntrosDue.Add(new KeyValuePair<Fsm, KnownLateIntro>(fsm, _lateIntros[fsm]));
            _lateIntros.Remove(fsm);
        }
    }

    /// <summary>Los eventos que ese estado manda al jefe no se mandan: aquí es marioneta y ya está peleando.</summary>
    private static void MuteEventsTo(Fsm fsm, string stateName, string boss) {
        var state = stateName != null ? fsm.GetState(stateName) : null;
        foreach (var action in state?.Actions ?? Array.Empty<FsmStateAction>()) {
            if (action is HutongGames.PlayMaker.Actions.SendEventByName send && send.eventTarget != null &&
                fsm.GetOwnerDefaultTarget(send.eventTarget.gameObject) is { } target && target.name == boss) {
                action.Enabled = false;
            }
        }
    }

    /// <summary>
    /// La escena de la presentación ya la seguía la Hornet de aquí (leyendo, o arrodillada sin enlazar) y la pelea empezó en el
    /// PC del otro: se cierra lo que tuviera abierto. El mando se lo devuelve el rugido, como a los demás; si ya pasó, <see
    /// cref="UpdateSceneRelease"/>.
    /// </summary>
    private void LeaveSceneForFight(Fsm fsm, KnownLateIntro known, string from) {
        if (known.Event != null || Array.IndexOf(known.BeforeStates, from) >= 0) {
            return;
        }

        if (Array.IndexOf(known.DialogueStates, from) >= 0) {
            fsm.SetState(known.DialogueEnd);
        }

        // El cartel de «mantén para enlazar» se va con este aviso
        EventRegister.SendEvent("DID BIND");
        // La escena la hace invulnerable hasta que cae la jefa
        PlayerData.instance.isInvincible = false;
        _releaseSince = Time.unscaledTime;
        _releaseControl = true;
        _releaseFsm = fsm.Owner as PlayMakerFSM;
    }

    /// <summary>La escena de la pelea en vez de la de antes (la de la pelea primero: sus objetos oyen el aviso del estado siguiente).</summary>
    private static void SwapLateRoom(KnownLateIntro known) {
        if (known.RoomBefore == null) {
            return;
        }

        var roots = UnityEngine.SceneManagement.SceneManager.GetSceneByName(known.Scene).GetRootGameObjects();
        Array.Find(roots, r => r.name == known.RoomFight)?.SetActive(true);
        Array.Find(roots, r => r.name == known.RoomBefore)?.SetActive(false);
    }

    /// <summary>Lo que la presentación dejó puesto y quitado en los demás PC.</summary>
    private void ArrangeLateRoom(KnownLateIntro known) {
        if (known.HideAfter.Length == 0 && known.Gate == null) {
            return;
        }

        foreach (var root in UnityEngine.SceneManagement.SceneManager.GetSceneByName(known.Scene).GetRootGameObjects()) {
            foreach (var child in root.GetComponentsInChildren<Transform>(true)) {
                if (Array.IndexOf(known.HideAfter, child.name) >= 0) {
                    child.gameObject.SetActive(false);
                } else if (known.QuietLoops != null && child.name.StartsWith(known.QuietLoops, StringComparison.Ordinal)) {
                    child.GetComponent<AudioSource>()?.Stop();
                } else if (child.name == known.Gate) {
                    _lateGate = child;
                }
            }
        }
    }

    private void CloseLateGate() {
        if (ReferenceEquals(_lateGate, null)) {
            return;
        }

        var hero = HeroController.instance;
        if (_lateGate == null || hero == null || Mathf.Abs(hero.transform.position.x - _lateGate.position.x) < LateGateClearance) {
            if (_lateGate == null) {
                _lateGate = null;
            }

            return;
        }

        // La carpeta que enciende el rugido («Gates») y la reja misma
        if (_lateGate.parent != null) {
            _lateGate.parent.gameObject.SetActive(true);
        }

        _lateGate.gameObject.SetActive(true);
        Log.Info($"Entra tarde: Hornet ya está dentro; se cierra {_lateGate.name}");
        _lateGate = null;
    }

    /// <summary>Cuándo empezó aquí una escena de otro PC que puede dejar a Hornet sin HUD (hora sin escala), o -1.</summary>
    private float _releaseSince = -1f;

    /// <summary>La FSM de esa escena.</summary>
    private PlayMakerFSM _releaseFsm;

    /// <summary>Si además hay que devolverle el mando cuando nadie lo haga.</summary>
    private bool _releaseControl;

    private float _freeSince = -1f;

    /// <summary>Lo que se espera a que el juego le devuelva el mando (el rugido llega unos 3 s después de caer la jefa).</summary>
    private const float ReleaseControlSeconds = 8f;

    private const float ReleaseHudSeconds = 0.6f;

    /// <summary>Lo mismo en una escena de la que no se sabe en qué estado empieza la pelea.</summary>
    private const float ReleaseUnknownSeconds = 3f;

    private const float ReleaseForgetSeconds = 180f;

    /// <summary>
    /// Quien sigue una escena que empezó otro (el santuario de la Primera Pecadora) no habló con el objeto: en su PC no hay
    /// conversación que cerrar, y en el juego el HUD vuelve justo al cerrarla (la cierra el rugido). Se quedaba toda la pelea sin
    /// ver su vida, su seda ni la del jefe. Ahora, en cuanto tiene el mando y el HUD sigue fuera, vuelve.
    /// </summary>
    private void UpdateSceneRelease() {
        if (_releaseSince < 0f) {
            return;
        }

        var now = Time.unscaledTime;
        var hero = HeroController.instance;
        var gm = GameManager.instance;
        var cameras = GameCameras.instance;
        if (hero == null || gm == null || cameras == null || now - _releaseSince > ReleaseForgetSeconds) {
            _releaseSince = -1f;
            return;
        }

        if (gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition || hero.cState.dead || Features.Revive.LocalDowned) {
            _freeSince = -1f;
            return;
        }

        if (hero.controlReqlinquished || !hero.acceptingInput) {
            _freeSince = -1f;
            if (_releaseControl && now - _releaseSince > ReleaseControlSeconds) {
                _releaseControl = false;
                hero.RegainControl();
                hero.StartAnimationControl();
                Log.Warn("La escena que seguía dejó a Hornet sin mando con la pelea en marcha: se le devuelve");
            }

            return;
        }

        // Con la escena aún en marcha, el HUD se queda fuera como en el PC de quien la lleva
        var known = FindLateIntro(_releaseFsm);
        if (known != null && Array.IndexOf(known.FightStates, _releaseFsm.ActiveStateName) < 0) {
            _freeSince = -1f;
            return;
        }

        _releaseControl = false;
        _freeSince = _freeSince < 0f ? now : _freeSince;
        if (cameras.IsHudVisible) {
            // Puede volver a irse: la escena sigue hasta que empieza la pelea
            return;
        }

        if (now - _freeSince < (known != null ? ReleaseHudSeconds : ReleaseUnknownSeconds)) {
            return;
        }

        cameras.HUDIn();
        _freeSince = -1f;
        Log.Info("El HUD seguía fuera tras la escena de otro PC: vuelve");
    }

    private void ClearLateIntros() {
        _releaseSince = -1f;
        _releaseControl = false;
        _releaseFsm = null;
        _freeSince = -1f;
        _lateGate = null;
        _lateIntros.Clear();
        _lateIntrosDue.Clear();
        _fightElsewhere = false;
    }
}

internal sealed partial class EnemySync {
    /// <summary>
    /// Hay una pelea en marcha en esta sala: una arena empezada y sin terminar, o un jefe vivo con la pelea ya movida
    /// (un evento de sala de la pelea pasó aquí). El guardado automático espera a que acabe, como el juego, que nunca
    /// guarda a mitad de una pelea: si no, el mundo podía quedar guardado con la arena a medias.
    /// </summary>
    internal static bool FightInProgress {
        get {
            var sync = _current;
            if (sync == null) {
                return false;
            }

            foreach (var battle in sync._battles.Values) {
                if (battle != null && BattleStarted(battle) && !BattleCompleted(battle)) {
                    return true;
                }
            }

            // En quien mueve al jefe la pelea suele empezar sola (la intro llega al final sin eventos de sala): cuenta también
            // un jefe vivo que ya recibió daño. No se mira solo su estado: muchos esperan en «Idle» antes de la pelea, y la
            // sala no se guardaría nunca
            var moved = sync._fightMoved.Count > 0 || sync._fightElsewhere;
            foreach (var enemy in sync._enemies.Values) {
                if (enemy.CalmStates == null || enemy.Dead) {
                    continue;
                }

                if (moved || (enemy.Health != null && enemy.Health.hp < enemy.InitialHp)) {
                    return true;
                }
            }

            return false;
        }
    }
}
