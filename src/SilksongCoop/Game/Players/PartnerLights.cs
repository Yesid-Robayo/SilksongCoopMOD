using System.Collections.Generic;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Players;

/// <summary>
/// La luz de Hornet («HeroLight») se dibuja sumándose a la imagen. Cada marioneta lleva la suya (copiada por el espejo), así
/// que con dos Hornet juntas el brillo alrededor de ellas era el doble que el del juego.
/// Aquí se decide cuánto se ve la luz de cada compañero: la propia siempre entera, y
/// la de un compañero se apaga poco a poco al acercarse a una luz ya puesta (la propia o la de otro compañero). Lejos alumbra
/// como en su PC; encima de otra, no suma; y a media distancia, donde los dos círculos todavía se pisan, solo pone lo que
/// falta para que la zona entre las dos no brille más que con una sola Hornet.
/// </summary>
internal sealed class PartnerLights {
    /// <summary>A esta distancia de otra luz (en radios de la luz de Hornet), la del compañero no se ve.</summary>
    private const float NoneAt = 0.5f;

    /// <summary>
    /// Desde esta distancia (en radios), la del compañero se ve entera: dos, donde los círculos dejan de tocarse. A un radio
    /// cada luz llega todavía hasta la otra Hornet y se suman.
    /// </summary>
    private const float FullAt = 2f;

    /// <summary>Radio si todavía no se pudo medir la luz propia (unidades del mundo).</summary>
    private const float DefaultRadius = 8f;

    /// <summary>Las luces ya puestas en este cuadro y cuánto se ve cada una (la propia, 1).</summary>
    private readonly List<(Vector2 Position, float Factor)> _lit = new();
    private HeroController _litFor;
    private SpriteRenderer _localLight;
    private float _radius = DefaultRadius;
    private bool _loggedRadius;

    /// <summary>Empieza un cuadro: la luz propia es la primera puesta.</summary>
    public void Begin(HeroController hero) {
        _lit.Clear();
        if (hero == null) {
            return;
        }

        if (_litFor != hero || _localLight == null) {
            _litFor = hero;
            var found = hero.transform.Find("HeroLight");
            _localLight = found != null ? found.GetComponent<SpriteRenderer>() : null;
        }

        if (_localLight == null || !_localLight.enabled || !_localLight.gameObject.activeInHierarchy ||
            _localLight.color.a < 0.01f) {
            return;
        }

        // La luz puede no estar en Hornet: la cámara de la caída la lleva al compañero que se mira
        var extent = _localLight.bounds.extents.x;
        if (extent > 0.5f) {
            _radius = extent;
            if (!_loggedRadius) {
                _loggedRadius = true;
                Log.Info($"Luz de Hornet: radio {_radius:0.0}; la de los compañeros baja a menos de {FullAt * _radius:0.0} de otra");
            }
        }

        _lit.Add((_localLight.transform.position, 1f));
    }

    /// <summary>
    /// Cuánto se ve la luz de un compañero en <paramref name="position"/>, y la apunta para los siguientes. Cada luz ya puesta
    /// la baja en proporción a lo que se ve esa: con tres o más jugadores no hay ningún salto al cruzar una distancia.
    /// </summary>
    public float Place(Vector2 position) {
        var factor = 1f;
        var none = NoneAt * _radius;
        var full = FullAt * _radius;
        for (var i = 0; i < _lit.Count; i++) {
            var distance = Vector2.Distance(position, _lit[i].Position);
            var apart = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(none, full, distance));
            factor *= 1f - _lit[i].Factor * (1f - apart);
        }

        if (factor > 0.01f) {
            _lit.Add((position, factor));
        }

        return factor;
    }
}
