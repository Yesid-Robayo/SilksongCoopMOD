using GlobalEnums;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Dónde se deja a la caída cuando cae en un peligro (lava, pinchos, agua, vacío), para que siempre se la pueda levantar. El
/// último suelo seguro del juego no siempre tiene suelo: con una plataforma que se hundió, o la lava ya por encima, Hornet
/// volvía a caer dentro y se quedaba allí. En orden:
/// <list type="number">
/// <item>el último suelo seguro, si debajo hay suelo y no hay un peligro;</item>
/// <item>junto a un compañero en pie de la sala que tenga suelo sin peligro debajo;</item>
/// <item>en la puerta por la que entró a la sala, como hace el juego si no encuentra suelo;</item>
/// <item>si tampoco, se queda quieta en el aire en el último suelo seguro y se vuelve a mirar cada segundo.</item>
/// </list>
/// Y mientras está caída ningún golpe le hace nada: los peligros del escenario se saltan la invulnerabilidad, y cada roce con
/// la lava repetía la llamarada y tapaba la pantalla.
/// </summary>
internal sealed partial class Revive {
    /// <summary>Hasta dónde se busca suelo bajo un punto.</summary>
    private const float LandingDrop = 12f;

    private const float SafeRetrySeconds = 1f;

    /// <summary>Lo que el juego cuenta como suelo al devolver a Hornet tras un peligro.</summary>
    private const int GroundLayers = 8448;

    private static readonly RaycastHit2D[] GroundHits = new RaycastHit2D[1];

    private static ContactFilter2D _groundFilter = new ContactFilter2D {
        useTriggers = false, useLayerMask = true, layerMask = GroundLayers
    };

    /// <summary>Un peligro del escenario tocó a Hornet estando ya caída: hay que sacarla de ahí.</summary>
    private static bool _touchedDowned;

    /// <summary>Se quedó en el aire porque no había dónde dejarla.</summary>
    private static bool _noGround;

    private static float _nextSafeTry;

    private static bool IsSceneHazard(HazardType type) =>
        type is not (HazardType.NON_HAZARD or HazardType.ENEMY or HazardType.EXPLOSION);

    /// <summary>Hornet se colocó en otro punto de la sala: si está tendida y apartada, su sitio es ahora ese.</summary>
    internal static void BodyPlaced(Vector2 position) {
        if (LocalDowned && _hidden) {
            _hiddenAt = new Vector3(position.x, position.y, _hiddenAt.z);
        }
    }

    /// <summary>
    /// Deja a la caída donde se la pueda levantar. <paramref name="marker"/> es el último suelo seguro, o null si ya se probó y
    /// el peligro la volvió a tocar.
    /// </summary>
    private void PlaceSafely(HeroController hero, Vector2? marker) {
        _noGround = false;
        if (marker is { } safe && TryLanding(hero, safe, out _)) {
            SceneTravel.PlaceHere(hero, safe);
            return;
        }

        if (TryBesidePartner(hero, out var beside, out var partner)) {
            SceneTravel.PlaceHere(hero, beside);
            Log.Info($"Caída: el último suelo seguro no tiene suelo; va junto al jugador {partner} ({beside.x:0.0}, {beside.y:0.0})");
            return;
        }

        if (TryEntrance(hero, out var entrance)) {
            SceneTravel.PlaceHere(hero, entrance);
            Log.Info($"Caída: el último suelo seguro no tiene suelo; va a la entrada de la sala ({entrance.x:0.0}, {entrance.y:0.0})");
            return;
        }

        if (marker is { } spot) {
            SceneTravel.PlaceHere(hero, spot);
        }

        if (!_hidden) {
            HideFromEnemies(hero);
        }

        _noGround = true;
        _nextSafeTry = Time.unscaledTime + SafeRetrySeconds;
        var at = hero.transform.position;
        Log.Info($"Caída: no hay suelo sin peligro donde dejarla; se queda quieta en ({at.x:0.0}, {at.y:0.0})");
    }

    /// <summary>Cada cuadro con la caída tendida: si se quedó en el aire, a un sitio con suelo en cuanto lo haya.</summary>
    private void RetrySafeSpot(HeroController hero) {
        if (!_noGround || Time.unscaledTime < _nextSafeTry) {
            return;
        }

        _nextSafeTry = Time.unscaledTime + SafeRetrySeconds;
        if (!TryLanding(hero, hero.transform.position, out var spot) && !TryBesidePartner(hero, out spot, out _) &&
            !TryEntrance(hero, out spot)) {
            return;
        }

        _noGround = false;
        SceneTravel.PlaceHere(hero, spot);
        Log.Info($"Caída: ya hay suelo sin peligro; va a ({spot.x:0.0}, {spot.y:0.0})");
    }

    /// <summary>El compañero en pie de esta sala más cercano que tenga suelo sin peligro debajo.</summary>
    private bool TryBesidePartner(HeroController hero, out Vector2 spot, out ushort partner) {
        spot = default;
        partner = 0;
        if (_session == null || _players == null) {
            return false;
        }

        var scene = CoopRunner.CurrentScene();
        var nearest = float.MaxValue;
        foreach (var player in _session.Players) {
            if (!IsUp(player) || player.Scene != scene || !_players.TryGetAvatarPosition(player.Id, out var at)) {
                continue;
            }

            var distance = ((Vector2) (at - hero.transform.position)).sqrMagnitude;
            if (distance < nearest && TryLanding(hero, at, out var landing)) {
                nearest = distance;
                spot = landing;
                partner = player.Id;
            }
        }

        if (partner == 0) {
            return false;
        }

        spot = PartnerTravel.Beside(spot, true);
        return true;
    }

    /// <summary>La puerta por la que Hornet entró a esta sala, si su sitio de reaparecer tiene suelo sin peligro.</summary>
    private static bool TryEntrance(HeroController hero, out Vector2 spot) {
        spot = default;
        var gate = GameManager.instance != null ? GameManager.instance.entryGateName : null;
        if (string.IsNullOrEmpty(gate)) {
            return false;
        }

        foreach (var point in TransitionPoint.TransitionPoints) {
            if (point != null && point.name == gate && point.respawnMarker != null) {
                return TryLanding(hero, point.respawnMarker.transform.position, out spot);
            }
        }

        return false;
    }

    /// <summary>Dónde quedaría Hornet de pie bajo ese punto; false si no hay suelo cerca o hay un peligro encima de él.</summary>
    internal static bool TryLanding(HeroController hero, Vector2 from, out Vector2 spot) {
        spot = from;
        var box = hero.GetComponent<Collider2D>();
        if (box == null || Physics2D.Raycast(from, Vector2.down, _groundFilter, GroundHits, LandingDrop) == 0) {
            return false;
        }

        // La caja de Hornet no está centrada en su posición
        var bounds = box.bounds;
        var offset = (Vector2) bounds.center - (Vector2) hero.transform.position;
        var center = GroundHits[0].point + Vector2.up * (bounds.extents.y + 0.01f);
        spot = new Vector2(from.x, center.y - offset.y);
        return HazardAt(new Vector2(from.x + offset.x, center.y), bounds.size) == null;
    }
}
