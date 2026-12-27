using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Game.Enemies;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;
using UnitySceneManager = UnityEngine.SceneManagement.SceneManager;

namespace SilksongCoop.Game.Features;

/// <summary>
/// «Volver al último banco» del panel «Multijugador»: al quitar la pausa, Hornet aparece de pie en el banco donde
/// descansó por última vez, sin morir ni perder rosarios. Es el mismo sitio en el que reaparecería al morir, así que no
/// abre ningún camino nuevo. Viaja solo quien lo pulsa; los demás reciben un aviso. Lo pidió un jugador, y como a algunos
/// grupos les quita dificultad, el anfitrión lo decide (ajuste «Volver al último banco», desactivado por defecto).
/// <para>No se puede en una pelea (un jefe despierto, una arena en marcha o rejas cerradas), ni donde tampoco se puede ir con un
/// compañero: caída, en una escena, en una memoria, en la pesca o sentada en un banco.</para>
/// </summary>
internal sealed class BenchReturn {
    /// <summary>Este jugador volvió a su último banco (jugador → todos; sin datos).</summary>
    public const MessageType Returned = (MessageType) 147;

    /// <summary>Lo que se espera tras quitar la pausa: el juego tarda unos frames en devolver el mando.</summary>
    private const float ResumeSettle = 0.4f;

    /// <summary>Punto que usa el juego cuando el banco está apagado (roto o aún sin montar).</summary>
    private const string AlternatePoint = "Alt Respawn Point";

    /// <summary>De dónde saca el juego la sala y el punto al reaparecer (comprueba también que ese punto exista).</summary>
    private static readonly MethodInfo RespawnInfo = AccessTools.Method(typeof(GameManager), "GetRespawnInfo");

    private GameSession _session;
    private bool _pending;
    private float _playingSince = -1f;

    static BenchReturn() => MessageRoutes.Register(Returned, Route.Everyone, reliable: true);

    public void Attach(GameSession session) {
        _session = session;
        _pending = false;
        session.On(Returned, OnReturned);
    }

    public void Detach() {
        _session?.On(Returned, null);
        _session = null;
        _pending = false;
    }

    /// <summary>Volver al banco al quitar la pausa. Devuelve el error para el panel, o null si se aceptó.</summary>
    public string Request() {
        var error = Refusal();
        if (error != null) {
            return error;
        }

        _pending = true;
        _playingSince = -1f;
        return null;
    }

    /// <summary>Lo que impide volver al banco ahora (null si nada).</summary>
    private string Refusal() {
        if (_session == null || !_session.CanSend) {
            return Lang.T("No hay partida", "No game");
        }

        if (!HostSettings.BenchReturn) {
            return Lang.T("El host no permite volver al último banco", "The host doesn't allow returning to the last bench");
        }

        var busy = PartnerTravel.LocalBusy();
        if (busy != null) {
            return busy;
        }

        if (InFight()) {
            return Lang.T("Ahora no se puede: hay una pelea en esta sala", "Not now: there's a fight in this room");
        }

        return TryGetBench(out _, out _) ? null
            : Lang.T("Aún no has descansado en ningún banco", "You haven't rested at any bench yet");
    }

    /// <summary>Si en la sala de este jugador hay una pelea: un jefe despierto, una arena en marcha o rejas cerradas.</summary>
    internal static bool InFight() =>
        EnemySync.ArenaFightHere() || CoopRunner.Instance != null && CoopRunner.Instance.Bosses.Fighting();

    /// <summary>La sala y el punto del último banco, los mismos que usa el juego al reaparecer.</summary>
    private static bool TryGetBench(out string scene, out string marker) {
        var pd = PlayerData.instance;
        scene = pd?.respawnScene;
        marker = pd?.respawnMarkerName;
        var gm = GameManager.instance;
        if (gm != null && RespawnInfo != null && !string.IsNullOrEmpty(scene)) {
            try {
                var args = new object[] { null, null };
                RespawnInfo.Invoke(gm, args);
                scene = args[0] as string ?? scene;
                marker = args[1] as string ?? marker;
            } catch (Exception e) {
                Log.Warn($"Volver al banco: no se pudo leer la reaparición del juego ({e.GetBaseException().Message})");
            }
        }

        return !string.IsNullOrEmpty(scene) && !string.IsNullOrEmpty(marker);
    }

    /// <summary>Llamar cada frame.</summary>
    public void Update() {
        if (!_pending) {
            return;
        }

        var gm = GameManager.instance;
        if (gm == null || gm.isPaused || gm.GameState != GlobalEnums.GameState.PLAYING) {
            _playingSince = -1f;
            return;
        }

        if (_playingSince < 0f) {
            _playingSince = Time.unscaledTime;
        }

        if (Time.unscaledTime - _playingSince < ResumeSettle) {
            return;
        }

        _pending = false;
        // Desde que se pulsó pudo empezar una pelea o caer Hornet
        var error = Refusal();
        if (error != null) {
            Notice.Show(error);
            return;
        }

        if (!Go()) {
            Notice.Show(Lang.T("No se pudo volver al último banco", "Couldn't return to the last bench"));
            return;
        }

        _session.Begin(Returned);
        _session.End();
    }

    private static bool Go() {
        TryGetBench(out var scene, out var marker);
        Log.Info($"Volver al último banco: {scene} ({marker})");
        if (scene != CoopRunner.CurrentScene()) {
            return SceneTravel.Begin(scene, Vector2.zero, _ => Arrival(marker));
        }

        // En la misma sala no se inventa otro sitio: si el banco no está, no se mueve
        var bench = FindMarker(marker);
        if (bench == null) {
            Log.Warn($"Volver al último banco: {marker} no está en {scene}");
            return false;
        }

        SceneTravel.PlaceHere(HeroController.instance, Ground(bench.position));
        return true;
    }

    /// <summary>Con la sala ya cargada: el suelo del banco o, si ya no existe, otro punto seguro de la sala.</summary>
    private static Vector2 Arrival(string marker) {
        var bench = FindMarker(marker);
        if (bench != null) {
            return Ground(bench.position);
        }

        Log.Warn($"Volver al último banco: {marker} no está en la sala; se busca otro punto");
        var other = FindMarker(null);
        if (other != null) {
            return Ground(other.position);
        }

        foreach (var gate in TransitionPoint.TransitionPoints) {
            if (gate != null && gate.respawnMarker != null && InActiveScene(gate.gameObject)) {
                return Ground(gate.respawnMarker.transform.position);
            }
        }

        return HeroController.instance.transform.position;
    }

    /// <summary>
    /// El punto de reaparición con ese nombre (o cualquiera, con null) en la sala activa; los encendidos primero, y de uno
    /// apagado, su punto alternativo, como hace el juego. Casi todos los bancos se llaman igual, así que se mira la sala:
    /// al llegar, los de la sala anterior pueden seguir ahí.
    /// </summary>
    private static Transform FindMarker(string name) {
        Transform off = null;
        foreach (var marker in RespawnMarker.Markers) {
            if (marker == null || name != null && marker.name != name || !InActiveScene(marker.gameObject)) {
                continue;
            }

            if (marker.gameObject.activeInHierarchy) {
                return marker.transform;
            }

            if (off == null) {
                off = marker.transform.Find(AlternatePoint) ?? marker.transform;
            }
        }

        return off;
    }

    /// <summary>De la sala activa o de una de sus partes (el juego carga algunas aparte, con el mismo principio de nombre).</summary>
    private static bool InActiveScene(GameObject item) =>
        item.scene.name != null &&
        item.scene.name.StartsWith(UnitySceneManager.GetActiveScene().name, StringComparison.Ordinal);

    /// <summary>De pie en el suelo bajo ese punto (sin colisiones, el cuerpo no tiene medida: el punto tal cual).</summary>
    private static Vector2 Ground(Vector2 point) {
        var hero = HeroController.instance;
        var body = hero.GetComponent<Collider2D>();
        return body != null && body.enabled ? (Vector2) hero.FindGroundPoint(point) : point;
    }

    private void OnReturned(SessionPlayer from, PacketReader reader) {
        if (from == null || from.IsLocal || !HostSettings.BenchReturn) {
            return;
        }

        Log.Info($"El jugador {from.Id} volvió a su último banco");
        Notice.Info(Lang.F("{0} volvió a su último banco", "{0} returned to their last bench", from.Name));
    }

    /// <summary>Resumen para el registro de pruebas.</summary>
    public string Describe() {
        var known = TryGetBench(out var scene, out var marker);
        return $"banco={(known ? $"{scene}/{marker}" : "-")} permitido={HostSettings.BenchReturn} pelea={InFight()} " +
               $"pendiente={_pending} impide={Refusal() ?? "-"}";
    }
}
