using System;
using System.Collections.Generic;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Peleas por oleadas en las que el control de la sala cuenta a los enemigos de un grupo (los Desentrañados y su Conductor,
/// Ward_02). Cada cascarón sale del grupo al aparecer y vuelve al morir, y el control pasa de fase cuando están los cuatro.
/// <para>
/// El control corría en cada PC por su cuenta y cada cascarón lo mueve un PC distinto: en los demás, la marioneta no salía
/// del grupo ni volvía. Quien no los movía daba la oleada por terminada con los enemigos vivos (el jefe salía antes de
/// tiempo) y quien los había soltado a medias no la daba nunca por terminada (el jefe no salía, o no volvía a salir en la
/// segunda fase, y había que recargar la sala). Ahora:
/// </para>
/// <list type="bullet">
/// <item><b>Un solo control</b> (<see cref="LedControls"/>): lo corre el PC que mueve al jefe y los demás siguen sus
/// estados, como con los directores (<see cref="Director"/>). A diferencia de una coreografía, el jefe sí cambia de PC por
/// turnos: el nuevo sigue desde el mismo estado. Lo que el control manda a un enemigo de otro PC se le pasa a su dueño, y la
/// muerte de un cascarón de otro PC se le avisa a quien lo corre.</item>
/// <item><b>El grupo, igual en todos</b> (<see cref="UpdateFolders"/>): la marioneta está dentro o fuera según dónde la tiene
/// su dueño (aparcada lejos de la sala o en la pelea).</item>
/// <item><b>La oscuridad de la pelea</b> (<see cref="FightDarkness"/>): se recuerda la que puso el control o el jefe, para que
/// quien entra tarde, o deja de mirar a un compañero, vea la misma que los demás.</item>
/// </list>
/// </summary>
internal sealed partial class EnemySync {
    /// <summary>Un control de sala que corre un solo PC hasta que la pelea llega a su último tramo.</summary>
    private sealed class LedControl {
        public string Scene;
        public string Object;
        public string Fsm;

        /// <summary>El jefe: lo corre el PC que lo mueve.</summary>
        public string Lead;

        /// <summary>Antes de empezar cada PC lleva el suyo: el disparador vale en cualquiera.</summary>
        public string[] Waiting;

        /// <summary>Desde aquí cada PC vuelve a llevar el suyo: la muerte del jefe y lo que deja son de cada jugador.</summary>
        public string[] Ending;

        /// <summary>Lo que un enemigo de otro PC le manda y hay que pasarle a quien lo corre.</summary>
        public string[] Relayed;

        /// <summary>
        /// Dónde tiene que estar el jefe según el estado del control, para quien se lo queda sin traspaso (quien lo movía se
        /// fue o se desconectó): su copia seguía en la primera fase, y al llegar a la segunda esperaba un aviso que ya pasó.
        /// </summary>
        /// <para>«Stun» es el estado de su control de aturdimiento, que espera a que el jefe salga del suelo para pasar de fase.</para>
        public (string[] States, string BossState, int Phase, string Stun)[] Resume;

        /// <summary>Estados en los que el jefe espera a que el control le mande seguir (<see cref="Continue"/>).</summary>
        public string[] BossWaits;

        /// <summary>Estados del control en los que ya se lo mandó.</summary>
        public string[] Answered;

        public string Continue;

        /// <summary>Lo de la sala que la pelea se lleva a la mitad, y en qué estados ya no está.</summary>
        public string Taken;

        public string[] TakenIn;
    }

    private static readonly LedControl[] LedControls = {
        new() {
            Scene = "Ward_02", Object = "Boss Scene", Fsm = "Control", Lead = "Conductor Boss",
            Waiting = new[] { "Init", "Idle" },
            Ending = new[] { "Boss Phase 3", "Death Steam", "Death Explode", "Silk Heart", "Battle End", "Open Gate" },
            Relayed = new[] { "HUSK KILLED" },
            Resume = new[] {
                (new[] { "Boss Phase 1" }, "Under", 1, "P1"),
                (new[] { "Twin Slammers", "Slammer Battle", "Remaining Count 2", "Spear Suck Pause", "P3 Shake 2", "Suck Spears",
                    "Pos Suck Spears Pause" }, "Notify Scene", 1, "P1 Stun"),
                (new[] { "Boss Phase 2" }, "Set P2", 2, "P1 Stun"),
                (new[] { "Auto Spear Pause", "Slammer, Slasher", "Enemy Phase", "Remaining Count 3", "Add Slammer", "Enemy Phase 2",
                    "Remaining Count 4", "Enemy Phase End Pause" }, "Notify Scene 2", 2, "P2 Stun"),
                (new[] { "Boss Phase 3" }, "Set P3", 3, "P2 Stun")
            },
            BossWaits = new[] { "Notify Scene", "Notify Scene 2" },
            Answered = new[] { "Boss Phase 2", "Boss Phase 3" },
            Continue = "CONTINUE",
            Taken = "Suck Spears",
            TakenIn = new[] { "Pos Suck Spears Pause", "Boss Phase 2", "Auto Spear Pause", "Slammer, Slasher", "Enemy Phase",
                "Remaining Count 3", "Add Slammer", "Enemy Phase 2", "Remaining Count 4", "Enemy Phase End Pause", "Boss Phase 3",
                "Death Steam", "Death Explode", "Silk Heart", "Battle End", "Open Gate" }
        }
    };

    /// <summary>Variable de la FSM de un enemigo con el grupo al que vuelve al morir, y su FSM.</summary>
    private const string FolderVariable = "Husk Folder";

    private const string FolderFsm = "Control";

    /// <summary>Por encima de esto está aparcado, a la espera de su oleada (el juego lo deja en y=300).</summary>
    private const float ParkedY = 200f;

    /// <summary>Estados en los que está en su grupo (los demás, en la pelea).</summary>
    private static readonly string[] FolderStates = { "Init", "Set Spawner", "Dormant", "Reset" };

    private sealed class FolderMember {
        public Enemy Enemy;
        public Transform Folder;
        public PlayMakerFSM Fsm;
    }

    private readonly List<FolderMember> _folderMembers = new();

    /// <summary>La FSM que cuenta un grupo fuera de la pelea del jefe: los cascarones que vuelven a la sala tras vencerlo.</summary>
    private const string RespawnObject = "Respawn Scene";

    /// <summary>
    /// La oscuridad que puso en esta sala el control de la pelea o el jefe (<c>SetDarknessLevel</c>); -1 si ninguno.
    /// </summary>
    internal static int FightDarkness { get; private set; } = -1;

    private static void InstallFightDarkness(Harmony harmony) {
        var enter = AccessTools.Method(typeof(HutongGames.PlayMaker.Actions.SetDarknessLevel), "OnEnter");
        if (enter == null) {
            Log.Warn("No se encontró SetDarknessLevel.OnEnter: la oscuridad de una pelea puede ser otra tras una caída");
            return;
        }

        harmony.Patch(enter, postfix: new HarmonyMethod(typeof(EnemySync), nameof(FightDarknessPostfix)));

        // Al cruzar una zona oscura el juego pone la suya: la de la pelea ya no vale
        var crossed = AccessTools.DeclaredMethod(typeof(DarknessRegion), "OnInsideStateChanged");
        if (crossed != null) {
            harmony.Patch(crossed, postfix: new HarmonyMethod(typeof(EnemySync), nameof(DarknessCrossedPostfix)));
        }
    }

    private static void DarknessCrossedPostfix() {
        if (FightDarkness >= 0 && HeroController.SilentInstance != null && DarknessRegion.GetDarknessLevel() != FightDarkness) {
            FightDarkness = -1;
        }
    }

    private static void FightDarknessPostfix(HutongGames.PlayMaker.Actions.SetDarknessLevel __instance) {
        var sync = _current;
        var fsm = __instance.Fsm;
        if (sync == null || fsm == null || __instance.SetLevel == null || __instance.SetLevel.IsNone) {
            return;
        }

        if (sync._bossControls.Contains(fsm) || sync.EnemyOfFsm(fsm) != null) {
            FightDarkness = __instance.SetLevel.Value;
        }
    }

    private void ClearFightControl() {
        _folderMembers.Clear();
        _controlBoss = null;
        _controlFsm = null;
        _continueWaitingSince = -1f;
        FightDarkness = -1;
    }

    /// <summary>Al escanear la sala: los controles que corre un solo PC y los enemigos de un grupo que se cuenta.</summary>
    private void ScanFightControls() {
        _folderMembers.Clear();
        foreach (var enemy in _enemies.Values) {
            if (enemy.Root == null) {
                continue;
            }

            foreach (var fsm in enemy.Root.GetComponents<PlayMakerFSM>()) {
                var parent = enemy.Root.transform.parent;
                if (fsm.FsmName == FolderFsm && parent != null && fsm.FsmVariables.FindFsmGameObject(FolderVariable) != null) {
                    _folderMembers.Add(new FolderMember { Enemy = enemy, Folder = parent, Fsm = fsm });
                    break;
                }
            }
        }

        foreach (var control in LedControls) {
            if (_scene == null || !_scene.StartsWith(control.Scene, StringComparison.Ordinal)) {
                continue;
            }

            Enemy lead = null;
            foreach (var enemy in _enemies.Values) {
                if (enemy.Root != null && !enemy.Dead && enemy.Root.name == control.Lead) {
                    lead = enemy;
                    break;
                }
            }

            foreach (var fsm in _roomFsms.Values) {
                if (lead == null || fsm == null || fsm.name != control.Object || fsm.FsmName != control.Fsm ||
                    HasDirector(fsm.gameObject) || Array.IndexOf(control.Ending, fsm.ActiveStateName) >= 0) {
                    continue;
                }

                _controlBoss = lead;
                _controlFsm = fsm;
                _directors.Add(new Director {
                    Go = fsm.gameObject, Fsms = new[] { fsm }, Lead = lead, Id = lead.Id, Control = control,
                    Sent = new[] { fsm.ActiveStateName }, WasLeading = lead.Controller == _session?.LocalId
                });
                Log.Info($"{fsm.name}/{fsm.FsmName}: la pelea la lleva solo el PC que mueve a {lead.Root.name} ({_folderMembers.Count} en su grupo)");
            }
        }
    }

    /// <summary>
    /// Cada frame, antes de mirar los directores: quien no lo corre lo sigue desde que la pelea empezó (aunque el aviso no
    /// haya llegado), y al llegar a su último tramo cada PC vuelve a llevar el suyo.
    /// </summary>
    private void UpdateLedControls() {
        for (var i = _directors.Count - 1; i >= 0; i--) {
            var director = _directors[i];
            if (director.Control == null) {
                continue;
            }

            var fsm = director.Go != null ? director.Fsms[0] : null;
            var state = fsm != null ? fsm.ActiveStateName : null;
            var over = state != null && Array.IndexOf(director.Control.Ending, state) >= 0;
            if (fsm == null || over || director.Lead?.Root == null || director.Lead.Dead) {
                if (over && Leads(director) && state != director.Sent[0]) {
                    // Los demás tienen que llegar también a este estado
                    SendDirectorState(director, fsm, state, false);
                }

                if (fsm != null) {
                    MarkFightMoved(fsm.Fsm);
                }

                _directors.RemoveAt(i);
                Log.Info($"{director.Control.Object}: en {state ?? "nada"}, cada PC lleva ya el suyo");
                continue;
            }

            if (Leads(director)) {
                if (!director.WasLeading) {
                    // Lo mandado cuando lo corría antes ya no vale: los demás tienen que oír dónde está ahora
                    director.Sent[0] = null;
                }

                if (Array.IndexOf(director.Control.Waiting, state) >= 0) {
                    // Aún sin empezar no se avisa: los demás se pondrían a seguirlo y su disparador ya no la empezaría
                    director.Sent[0] = state;
                }
            } else if (Array.IndexOf(director.Control.Waiting, state) < 0) {
                director.Following = true;
            }
        }
    }

    /// <summary>Si es el control de una pelea y lo corre este PC (lo que mande a una marioneta se le pasa a su dueño).</summary>
    private bool LeadsControl(Fsm fsm) => DirectorOf(fsm) is { Control: not null } director && Leads(director);

    /// <summary>En quien sigue a un control: lo que un enemigo suyo le manda va a quien lo corre.</summary>
    private void RelayToControl(Director director, Fsm fsm, string name) {
        if (director.Control == null || _applyingRoomEvent || Array.IndexOf(director.Control.Relayed, name) < 0 ||
            !_roomFsmIds.TryGetValue(fsm, out var id) || Flooding(id, name)) {
            return;
        }

        SendRoomEvent(EnemyFrame.RoomEventKind.Fsm, id, fsm.ActiveStateName ?? string.Empty, name);
    }

    /// <summary>
    /// Un aviso de otro PC para un control que corre este: vale aunque quien lo manda vaya un instante por detrás.
    /// </summary>
    private bool IsRelayed(Fsm fsm, string name) =>
        DirectorOf(fsm) is { Control: not null } director && Leads(director) &&
        Array.IndexOf(director.Control.Relayed, name) >= 0;

    /// <summary>
    /// Cada enemigo de un grupo, dentro o fuera como en el PC que lo mueve. También en los de este PC que llegaron con un
    /// traspaso: el juego solo los saca o los devuelve al pasar por el estado que lo hace, y eso ya ocurrió en el otro.
    /// </summary>
    private void UpdateFolders() {
        NudgeWaitingBoss();
        foreach (var member in _folderMembers) {
            var enemy = member.Enemy;
            if (member.Folder == null || enemy.Root == null || enemy.Dead) {
                continue;
            }

            bool inside;
            if (enemy.Puppet) {
                if (!enemy.HasState) {
                    continue;
                }

                inside = enemy.Transform.position.y > ParkedY;
            } else {
                var state = member.Fsm != null ? member.Fsm.ActiveStateName : null;
                if (string.IsNullOrEmpty(state)) {
                    continue;
                }

                inside = Array.IndexOf(FolderStates, state) >= 0;
            }

            var root = enemy.Root.transform;
            if (inside != (root.parent == member.Folder)) {
                root.SetParent(inside ? member.Folder : null, true);
            }
        }
    }

    /// <summary>
    /// Este PC se queda con un enemigo de un grupo sin traspaso (quien lo movía se fue o se desconectó). Su FSM sigue donde se
    /// apagó, casi siempre aparcada: se contaba como vencido estando en la sala, y se quedaba allí quieto, haciendo daño y sin
    /// que nadie pudiera herirlo. Se decide por dónde lo tenía el otro.
    /// </summary>
    private void ResumeFolderMember(Enemy enemy) {
        foreach (var member in _folderMembers) {
            if (member.Enemy != enemy || member.Fsm == null || enemy.Root == null || enemy.Health == null) {
                continue;
            }

            var from = member.Fsm.ActiveStateName ?? string.Empty;
            var waiting = Array.IndexOf(FolderStates, from) >= 0;
            var parked = enemy.Transform.position.y > ParkedY;
            if (from is "" or "Init" || !enemy.Root.activeInHierarchy || waiting == parked && !enemy.Health.isDead) {
                // (los de «Respawn Scene» están apagados hasta vencer al jefe)
                return;
            }

            // Caía ya vencido: vuelve a su grupo, como al acabar su muerte
            var to = parked ? "Dormant" : enemy.Health.isDead || enemy.Health.hp <= 0 ? "Reset" : "Activate";
            if (member.Fsm.Fsm.GetState(to) == null) {
                return;
            }

            if (to == "Activate") {
                enemy.Health.IsInvincible = false;
                enemy.Health.InvincibleFromDirection = 0;
            }

            member.Fsm.SetState(to);
            Log.Info($"{enemy.Root.name}: sin traspaso, su FSM seguía en {from}; sigue desde {to}");
            return;
        }
    }

    /// <summary>Con traspaso: aparcado en el otro PC, aquí también, aunque la marioneta aún estuviera cayendo en la sala.</summary>
    private void ParkFolderMember(Enemy enemy, EnemyFrame.Handover handover) {
        if (float.IsNaN(handover.PositionX) || handover.PositionY <= ParkedY || enemy.Transform.position.y > ParkedY ||
            !_folderMembers.Exists(m => m.Enemy == enemy)) {
            return;
        }

        enemy.Transform.position = new Vector3(handover.PositionX, handover.PositionY, enemy.Transform.position.z);
        if (enemy.Body != null) {
            enemy.Body.position = new Vector2(handover.PositionX, handover.PositionY);
        }
    }

    /// <summary>
    /// El jefe de un control, tomado sin traspaso: al estado y la fase que tocan por cómo va la pelea. Falso si no es de uno;
    /// en <paramref name="resumed"/>, si cambió de estado.
    /// </summary>
    private bool ResumeFromControl(Enemy enemy, out bool resumed) {
        resumed = false;
        foreach (var control in LedControls) {
            if (enemy.Root == null || enemy.Root.name != control.Lead || enemy.MainFsm == null || _scene == null ||
                !_scene.StartsWith(control.Scene, StringComparison.Ordinal)) {
                continue;
            }

            foreach (var fsm in _roomFsms.Values) {
                if (fsm == null || fsm.name != control.Object || fsm.FsmName != control.Fsm) {
                    continue;
                }

                var at = fsm.ActiveStateName;
                foreach (var (states, bossState, phase, stun) in control.Resume) {
                    if (Array.IndexOf(states, at) < 0) {
                        continue;
                    }

                    var variables = enemy.MainFsm.FsmVariables;
                    if (variables.FindFsmInt("Phase") is { } phaseVariable) {
                        phaseVariable.Value = phase;
                    }

                    if (variables.FindFsmBool("Did Intro Roar") is { } roared) {
                        roared.Value = true;
                    }

                    if (variables.FindFsmBool("Has Spears") is { } spears) {
                        spears.Value = phase > 1;
                    }

                    foreach (var other in enemy.Root.GetComponents<PlayMakerFSM>()) {
                        // Mira la vida tras cada golpe para aturdirlo y pasar de fase: también en la que toca. Antes que el jefe:
                        // al entrar en uno de aturdido se lo manda, y el estado que cuenta es el de abajo
                        if (other.FsmName.EndsWith("Stun Control", StringComparison.Ordinal) && other.Fsm.GetState(stun) != null) {
                            other.SetState(stun);
                        }
                    }

                    var from = enemy.MainFsm.ActiveStateName;
                    enemy.MainFsm.SetState(bossState);
                    resumed = true;
                    Log.Info($"{enemy.Root.name}: sin traspaso, seguía en {from}; con la pelea en {at} sigue desde {bossState} (fase {phase})");
                    return true;
                }

                return true;
            }
        }

        return false;
    }

    /// <summary>Lo que el jefe espera como mucho una señal que el control ya dio.</summary>
    private const float ContinueWait = 3f;

    private float _continueWaitingSince = -1f;

    /// <summary>
    /// Un jefe que espera a que acabe la oleada con la oleada ya acabada (la señal llegó mientras cambiaba de PC): se le
    /// manda otra vez. Sin esto no volvía a salir y había que recargar la sala.
    /// </summary>
    private void NudgeWaitingBoss() {
        if (_folderMembers.Count == 0) {
            return;
        }

        foreach (var control in LedControls) {
            var boss = _controlBoss;
            var fsm = _controlFsm;
            if (boss?.Root == null || fsm == null || boss.Puppet || boss.Dead || boss.MainFsm == null || fsm.name != control.Object ||
                Array.IndexOf(control.BossWaits, boss.MainFsm.ActiveStateName) < 0 ||
                Array.IndexOf(control.Answered, fsm.ActiveStateName) < 0) {
                _continueWaitingSince = -1f;
                continue;
            }

            if (_continueWaitingSince < 0f) {
                _continueWaitingSince = Time.unscaledTime;
            } else if (Time.unscaledTime - _continueWaitingSince > ContinueWait) {
                _continueWaitingSince = -1f;
                Log.Info($"{boss.Root.name}: esperaba en {boss.MainFsm.ActiveStateName} con la pelea ya en {fsm.ActiveStateName}; sigue");
                boss.MainFsm.SendEvent(control.Continue);
            }
        }
    }

    /// <summary>El jefe y el control de la pelea por oleadas de esta sala (también cuando cada PC ya lleva el suyo).</summary>
    private Enemy _controlBoss;

    private PlayMakerFSM _controlFsm;

    /// <summary>
    /// Los cascarones que vuelven a la sala tras vencer al jefe: cada PC elige al azar qué pareja sale. Si el otro ya sacó la
    /// suya, este espera a que caiga en vez de sacar otra.
    /// </summary>
    private bool WaitsForOtherWave(Fsm fsm, string name) {
        if (name != "FINISHED" || _folderMembers.Count == 0 || fsm.ActiveStateName != "Spawn Pause" ||
            fsm.GameObject == null || fsm.GameObject.name != RespawnObject) {
            return false;
        }

        foreach (var member in _folderMembers) {
            if (member.Folder != null && member.Folder.IsChildOf(fsm.GameObject.transform) && member.Enemy.Root != null &&
                member.Enemy.Root.transform.parent != member.Folder) {
                Log.Info($"{RespawnObject}: {member.Enemy.Root.name} ya está en la sala; no sale otra pareja");
                fsm.SetState("Battle");
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// La oscuridad con la que se llega a un estado: la del propio estado o la del más cercano de los que llevan a él. Para
    /// quien entra tarde y se salta los de en medio.
    /// </summary>
    private static int? DarknessBefore(Fsm fsm, string state) {
        var seen = new HashSet<string>(StringComparer.Ordinal) { state };
        var queue = new Queue<string>();
        queue.Enqueue(state);
        while (queue.Count > 0) {
            var name = queue.Dequeue();
            foreach (var action in fsm.GetState(name)?.Actions ?? Array.Empty<FsmStateAction>()) {
                if (action is HutongGames.PlayMaker.Actions.SetDarknessLevel { Enabled: true } dark && dark.SetLevel is { IsNone: false }) {
                    return dark.SetLevel.Value;
                }
            }

            foreach (var other in fsm.States) {
                if (!seen.Contains(other.Name) && Array.Exists(other.Transitions, t => t.ToState == name)) {
                    seen.Add(other.Name);
                    queue.Enqueue(other.Name);
                }
            }
        }

        return null;
    }

    /// <summary>Si a ese estado se llega directamente desde el otro.</summary>
    private static bool HasStateBefore(Fsm fsm, string state, string before) {
        var from = string.IsNullOrEmpty(before) ? null : fsm.GetState(before);
        return from != null && Array.Exists(from.Transitions, t => t.ToState == state);
    }

    /// <summary>
    /// Al saltar un control a mitad de la pelea: la oscuridad que tendría de haber pasado por los estados saltados, y sin lo que
    /// la pelea ya se llevó (las lanzas de la sala que absorbe el jefe se quedaban delante a quien entraba después).
    /// </summary>
    private void ApplySkippedStates(Fsm fsm, string state) {
        foreach (var control in LedControls) {
            if (control.Taken == null || fsm.GameObject == null || fsm.GameObject.name != control.Object ||
                fsm.Name != control.Fsm || Array.IndexOf(control.TakenIn, state) < 0) {
                continue;
            }

            var taken = fsm.GameObject.transform.Find(control.Taken);
            if (taken != null && taken.gameObject.activeSelf) {
                taken.gameObject.SetActive(false);
                Log.Info($"Entra tarde: sin {control.Taken}, que en {state} ya no está");
            }
        }

        if (!_bossControls.Contains(fsm) || DarknessBefore(fsm, state) is not { } level) {
            return;
        }

        FightDarkness = level;
        if (DarknessRegion.GetDarknessLevel() != level) {
            Log.Info($"Entra tarde: oscuridad {level}, la de {state}");
            DarknessRegion.SetDarknessLevel(level);
        }
    }
}
