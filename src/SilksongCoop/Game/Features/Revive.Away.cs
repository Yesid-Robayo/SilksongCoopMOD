using System;
using System.Collections.Generic;
using GlobalEnums;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Ver a un compañero que está en otra sala mientras se está caída. Este PC solo tiene cargada una sala, así que Hornet
/// acompaña escondida a quien sigue en pie: carga su sala, no se la ve, nada la toca y no cuenta para nada de esa sala. Su
/// cuerpo sigue siendo el de donde cayó, y vuelve a él cuando alguien entra en esa sala, cuando la levantan y cuando caen
/// todos (el capullo queda donde cayó).
/// </summary>
internal sealed partial class Revive {
    /// <summary>Lo que se espera desde la caída antes de ir a ver a alguien de otra sala.</summary>
    private const float AwayDelay = 4f;

    /// <summary>Lo que tiene que llevar la sala sin nadie en pie (quien cruza una puerta puede volver enseguida).</summary>
    private const float AloneSeconds = 1.5f;

    /// <summary>
    /// Lo mismo con una pelea en marcha en su sala: al irse, la sala se descarga y el jefe volvería a empezar. Da tiempo a que
    /// llegue un compañero cercano; si nadie viene, no se queda mirando su cuerpo sin fin.
    /// </summary>
    private const float AloneInFightSeconds = 20f;

    /// <summary>Entre intento e intento, si el compañero no se puede ver ahora (cambia de sala, una escena, una memoria).</summary>
    private const float AwayRetrySeconds = 1.5f;

    /// <summary>Al volver a su cuerpo, lo que se queda en él antes de poder irse a mirar a otra sala.</summary>
    private const float BodyShownSeconds = 2.5f;

    /// <summary>Lejos del cuerpo sin nadie a quien mirar, lo que se espera antes de volver a él.</summary>
    private const float NobodySeconds = 8f;

    /// <summary>A partir de esta distancia, el banco de la misma sala también la trae a su lado.</summary>
    private const float BringDistance = 6f;

    /// <summary>Lo más que se intenta llevar a quien levantó el banco.</summary>
    private const float BringSeconds = 12f;

    /// <summary>Si Hornet caída está escondida en la sala de un compañero, lejos de su cuerpo.</summary>
    private static bool _away;

    /// <summary>El viaje en curso de la caída: a qué sala, o null.</summary>
    private static string _tripTo;

    private static bool _tripToBody;

    // El cuerpo: dónde cayó, y cómo se ve desde fuera (zona y punto del mapa)
    private static string _bodyScene;
    private static Vector2 _bodyAt;
    private static ushort _bodyZone;
    private static Vector2 _bodyOnMap;

    private static MeshRenderer _unseenRenderer;

    /// <summary>Lo que falta por hacer al volver al cuerpo (levantarse o morir de verdad).</summary>
    private Action _atBody;

    private PartnerTravel _travel;
    private float _aloneSince = -1f;
    private float _nextAwayTry;
    private float _leaveAfter;
    private ushort _skipOnce;

    private ushort _bringTo;
    private float _bringUntil;

    /// <summary>Lejos de su cuerpo, o de camino a la sala de un compañero.</summary>
    public static bool LocalAway => LocalDowned && (_away || _tripTo != null && !_tripToBody);

    /// <summary>La zona del mapa donde está el cuerpo (con <see cref="LocalAway"/>).</summary>
    public static ushort BodyZone => _bodyZone;

    /// <summary>Si ese compañero caído está escondido viendo a otro: su marioneta no es su cuerpo.</summary>
    public bool IsAway(ushort id) => _vitals?.Get(id) is { Dead: true, Away: true };

    public void UseTravel(PartnerTravel travel) => _travel = travel;

    /// <summary>La sala y el punto del mapa del cuerpo, si Hornet está lejos de él.</summary>
    public static bool TryGetBodyOnMap(out string scene, out Vector2 point) {
        scene = _bodyScene;
        point = _bodyOnMap;
        return LocalAway && !string.IsNullOrEmpty(scene);
    }

    /// <summary>Cada cuadro estando caída, fuera de una transición. True si no hay que hacer nada más con la caída ahora.</summary>
    private bool UpdateAway(HeroController hero, GameManager gm, string scene) {
        if (_tripTo != null) {
            // El viaje no llegó a empezar o el juego no cargó la sala
            if (!SceneTravel.Active && !gm.IsInSceneTransition && scene.Length > 0 && scene != _tripTo) {
                Log.Warn($"Caída: el viaje a {_tripTo} no terminó; sigue en {scene}");
                EndTrip(hero, scene);
            }

            return _tripTo != null;
        }

        if (gm.isPaused || gm.GameState != GameState.PLAYING || SceneTravel.Active) {
            return false;
        }

        if (_atBody != null) {
            if (!_away) {
                RunAtBody();
            } else if (Time.unscaledTime >= _nextAwayTry) {
                ReturnToBody("la esperan allí");
            }

            return true;
        }

        var now = Time.unscaledTime;
        var elsewhere = ChosenElsewhere(scene, out var chosen);
        // Quien entra después no vio el cuerpo tendido: vuelve a él un momento y así lo ve
        var arrived = _away && SomeoneNewIn(_bodyScene);
        if (arrived || _away && AnyoneUpIn(_bodyScene) && (_chosen == 0 || elsewhere && chosen.Scene == _bodyScene)) {
            ReturnToBody("alguien entró en la sala donde cayó");
            return true;
        }

        // Tendida en el suelo de su sala, y con alguien a quien mirar allí, no se va
        var someoneHere = AnyoneUpIn(scene);
        if (!_away && (!_hidden || now - _fellAt < AwayDelay) || someoneHere && !elsewhere) {
            _aloneSince = -1f;
            return false;
        }

        if (_aloneSince < 0f) {
            _aloneSince = now;
        }

        if (now - _aloneSince < AloneSeconds && !elsewhere || now < _nextAwayTry || !_away && now < _leaveAfter || _travel == null || !HostSettings.SpectateRooms ||
            !_session.CanSend || gm.IsMemoryScene() || PartnerTravel.IsMinigameRoom(scene)) {
            return false;
        }

        if (!_away && !someoneHere && now - _aloneSince < AloneInFightSeconds && BenchReturn.InFight()) {
            return false;
        }

        // A quien eligió; si no, a cualquiera que siga en pie en otra sala
        ushort target = 0;
        foreach (var player in _session.Players) {
            if (!IsUp(player) || player.Scene == scene || elsewhere && player != chosen) {
                continue;
            }

            target = player.Id;
            if (player.Id != _skipOnce) {
                break;
            }
        }

        if (target == 0) {
            if (_away && now - _aloneSince > NobodySeconds) {
                ReturnToBody("no queda nadie a quien mirar");
            }

            return false;
        }

        _nextAwayTry = now + AwayRetrySeconds;
        _travel.AskWhere(target, (ok, where, at) => {
            if (!LocalDowned || _tripTo != null || _atBody != null) {
                return;
            }

            if (!ok) {
                _skipOnce = target;
                if (_chosen == target) {
                    Log.Info($"Cámara de la caída: a {target} no se le puede mirar ahora");
                    _chosen = 0;
                }

                return;
            }

            _skipOnce = 0;
            if (where != CoopRunner.CurrentScene()) {
                Travel(where, at, false, $"a ver a {target}");
            }
        });
        return false;
    }

    /// <summary>Si ese compañero está jugando de pie en alguna sala.</summary>
    private bool IsUp(Session.SessionPlayer player) =>
        !player.IsLocal && !string.IsNullOrEmpty(player.Scene) && !LooksDowned(player.Id) && !_downed.ContainsKey(player.Id);

    private bool AnyoneUpIn(string scene) {
        foreach (var player in _session.Players) {
            if (IsUp(player) && player.Scene == scene) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Los que estaban en pie en la sala del cuerpo cuando se fue a mirar a otra (siguen viéndolo).</summary>
    private readonly HashSet<ushort> _sawBody = new();

    private void RememberWitnesses(string scene) {
        _sawBody.Clear();
        foreach (var player in _session.Players) {
            if (!player.IsLocal && player.Scene == scene) {
                _sawBody.Add(player.Id);
            }
        }
    }

    /// <summary>Si en esa sala hay alguien en pie que no estaba cuando se fue (o que salió y volvió).</summary>
    private bool SomeoneNewIn(string scene) {
        var found = false;
        foreach (var player in _session.Players) {
            if (player.IsLocal) {
                continue;
            }

            if (player.Scene != scene) {
                _sawBody.Remove(player.Id);
            } else if (IsUp(player) && !_sawBody.Contains(player.Id)) {
                found = true;
            }
        }

        return found;
    }

    private void ReturnToBody(string reason) {
        _nextAwayTry = Time.unscaledTime + AwayRetrySeconds;
        Travel(_bodyScene, _bodyAt, true, $"vuelve a su cuerpo, {reason}");
    }

    private void Travel(string scene, Vector2 at, bool toBody, string why) {
        var hero = HeroController.instance;
        var gm = GameManager.instance;
        if (hero == null || gm == null) {
            return;
        }

        if (!_away && !toBody) {
            _bodyScene = CoopRunner.CurrentScene();
            _bodyAt = hero.transform.position;
            _bodyZone = (ushort) gm.GetCurrentMapZoneEnum();
            var map = gm.tilemap;
            _bodyOnMap = map != null && map.width > 0 && map.height > 0
                ? new Vector2(_bodyAt.x / map.width, _bodyAt.y / map.height)
                : Vector2.zero;
        }

        ReleaseCamera();
        if (!SceneTravel.Begin(scene, at)) {
            Log.Info($"Caída: ahora no se puede ir a {scene}");
            return;
        }

        if (!toBody && !_away) {
            RememberWitnesses(_bodyScene);
        }

        Log.Info($"Caída: a {scene} ({why})");
        _tripTo = scene;
        _tripToBody = toBody;
        _aloneSince = -1f;
        SetUnseen(hero, true);
    }

    /// <summary>La caída terminó de entrar en una sala (la de su viaje o cualquier otra).</summary>
    private void EndTrip(HeroController hero, string scene) {
        var expected = scene == _tripTo;
        // A otra sala sin haberlo pedido (el juego se llevó a los que estaban): el cuerpo es el de ahora
        var stays = expected ? !_tripToBody : _tripTo != null && _away && scene != _bodyScene;
        _tripTo = null;
        _away = stays;
        SetUnseen(hero, stays);
        if (expected && _tripToBody) {
            SceneTravel.PlaceHere(hero, _bodyAt);
        }

        if (stays) {
            // Escondida desde el primer momento: nada de esa sala la ve ni la toca. Y la cámara, ya con el compañero
            if (!_hidden) {
                HideFromEnemies(hero);
            }

            _fellAt = Time.unscaledTime - SpectateDelay;
        } else if (expected) {
            // Un momento en el cuerpo antes de irse otra vez: los de esta sala lo ven tendido
            _leaveAfter = Time.unscaledTime + BodyShownSeconds;
            if (!_hidden) {
                HideFromEnemies(hero);
            }
        }
    }

    private void RunAtBody() {
        var action = _atBody;
        _atBody = null;
        action();
    }

    /// <summary>Lo hace ya si está en su cuerpo; si está lejos, vuelve primero.</summary>
    private void AtBody(Action action) {
        if (!LocalAway && _tripTo == null) {
            action();
            return;
        }

        _atBody = action;
        _nextAwayTry = 0f;
    }

    /// <summary>Hornet escondida: no se dibuja aquí ni en los demás PC (su estado sale como no visible).</summary>
    private static void SetUnseen(HeroController hero, bool unseen) {
        if (!unseen) {
            if (_unseenRenderer != null) {
                _unseenRenderer.forceRenderingOff = false;
            }

            _unseenRenderer = null;
            return;
        }

        var renderer = hero != null ? hero.GetComponent<MeshRenderer>() : null;
        if (renderer != null) {
            renderer.forceRenderingOff = true;
            _unseenRenderer = renderer;
        }
    }

    /// <summary>La caída terminó de cualquier forma: Hornet se vuelve a ver y no queda ningún viaje a medias.</summary>
    private static void ClearAway() {
        if (_instance != null) {
            _instance._atBody = null;
            _instance._aloneSince = -1f;
            _instance._skipOnce = 0;
        }

        _away = false;
        _tripTo = null;
        SetUnseen(null, false);
    }

    // =====================================================================================================
    // El banco trae a quien levanta (ajuste del anfitrión)
    // =====================================================================================================

    /// <summary>La levantó el banco de un compañero: en cuanto se ponga de pie, aparece a su lado.</summary>
    private void QueueBring(ushort by) {
        _bringTo = by;
        _bringUntil = Time.unscaledTime + BringSeconds;
    }

    private void UpdateBring() {
        if (_bringTo == 0) {
            return;
        }

        var now = Time.unscaledTime;
        if (now > _bringUntil && !LocalDowned || _session == null || !_session.TryGetPlayer(_bringTo, out _)) {
            Log.Info("El banco no pudo traer a quien levantó: se queda donde estaba");
            _bringTo = 0;
            return;
        }

        if (LocalDowned) {
            // Volviendo a su cuerpo para levantarse, sigue pendiente (antes se olvidaba durante ese viaje y se quedaba donde
            // había caído). Si no va a levantarse, es que cayó otra vez
            if (_atBody == null) {
                _bringTo = 0;
            }

            return;
        }

        if (_wakeUntil > 0f || now < _nextAwayTry || _travel == null || !_session.CanSend || PartnerTravel.LocalBusy() != null) {
            return;
        }

        _nextAwayTry = now + AwayRetrySeconds;
        var to = _bringTo;
        _travel.AskWhere(to, (ok, scene, at) => {
            var hero = HeroController.instance;
            if (!ok || _bringTo != to || hero == null || PartnerTravel.LocalBusy() != null) {
                return;
            }

            if (scene == CoopRunner.CurrentScene()) {
                if (Vector2.Distance(hero.transform.position, at) > BringDistance) {
                    SceneTravel.PlaceHere(hero, PartnerTravel.Beside(at, true));
                }

                _bringTo = 0;
            } else if (SceneTravel.Begin(scene, at, target => PartnerTravel.Beside(target, true))) {
                Log.Info($"El banco de {to} la trae a {scene}");
                _bringTo = 0;
            }
        });
    }
}
