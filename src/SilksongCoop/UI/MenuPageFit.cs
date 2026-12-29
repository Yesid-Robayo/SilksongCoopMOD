using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace SilksongCoop.UI;

/// <summary>
/// Hace que una página del menú quepa siempre. Si pide más alto del que hay, Unity le quita el alto que falta a las filas, y
/// un botón sin alto no se dibuja: con cuatro jugadores «Compañeros» se quedaba sin ningún botón. Aquí se junta el aire
/// entre filas y se bajan las filas lo justo para caber, y ninguna baja de lo que necesita su texto.
/// </summary>
internal sealed class MenuPageFit : MonoBehaviour {
    /// <summary>Lo menos que puede medir de alto una fila de botones (la letra de los botones, entera).</summary>
    private const float MinRowHeight = 50f;

    /// <summary>El hueco más pequeño entre filas.</summary>
    private const float MinSpacing = 4f;

    private readonly Dictionary<VerticalLayoutGroup, float> _spacings = new();
    private readonly Dictionary<LayoutElement, float> _heights = new();
    private RectTransform _rect;
    private RectTransform _frame;
    private float _fittedHeight = -1f;
    private float _fittedFrame = -1f;

    private void OnEnable() => _fittedHeight = -1f;

    /// <summary>Solo se recalcula al mostrar la página o cuando cambia lo que pide (entra alguien, sale un aviso).</summary>
    private void LateUpdate() {
        _rect ??= (RectTransform) transform;
        _frame ??= transform.parent as RectTransform;
        if (_frame == null) {
            return;
        }

        var frame = _frame.rect.height;
        if (frame <= 0f || _fittedHeight >= 0f && Mathf.Abs(frame - _fittedFrame) < 1f &&
            Mathf.Abs(LayoutUtility.GetPreferredHeight(_rect) - _fittedHeight) < 1f) {
            return;
        }

        Collect();
        var full = Apply(1f);
        if (full > frame) {
            var tight = Apply(0f);
            Apply(full > tight ? Mathf.Clamp01((frame - tight) / (full - tight)) : 0f);
        }

        _fittedFrame = frame;
        _fittedHeight = LayoutUtility.GetPreferredHeight(_rect);
    }

    /// <summary>Apunta las medidas con las que se creó cada pieza (las nuevas; las conocidas ya pueden estar juntadas).</summary>
    private void Collect() {
        foreach (var group in GetComponentsInChildren<VerticalLayoutGroup>(true)) {
            if (!_spacings.ContainsKey(group)) {
                _spacings[group] = group.spacing;
            }
        }

        foreach (var element in GetComponentsInChildren<LayoutElement>(true)) {
            // Filas, botones sueltos y huecos, que cuelgan de una columna; lo de dentro de una fila mide lo que ella
            if (_heights.ContainsKey(element) || element.preferredHeight <= 0f ||
                element.transform.parent.GetComponent<VerticalLayoutGroup>() == null) {
                continue;
            }

            if (element.GetComponent<HorizontalLayoutGroup>() != null || element.GetComponent<MenuButton>() != null) {
                _heights[element] = element.preferredHeight;
                element.minHeight = Mathf.Min(MinRowHeight, element.preferredHeight);
            } else if (element.GetComponent<Graphic>() == null) {
                _heights[element] = element.preferredHeight;
            }
        }
    }

    /// <summary>Pone el aire y el alto de las filas entre lo mínimo (0) y lo de siempre (1). Devuelve el alto que pide la página.</summary>
    private float Apply(float room) {
        foreach (var pair in _spacings) {
            if (pair.Key != null) {
                pair.Key.spacing = Mathf.Lerp(Mathf.Min(MinSpacing, pair.Value), pair.Value, room);
            }
        }

        foreach (var pair in _heights) {
            if (pair.Key != null) {
                pair.Key.preferredHeight = Mathf.Lerp(Mathf.Max(0f, pair.Key.minHeight), pair.Value, room);
            }
        }

        LayoutRebuilder.ForceRebuildLayoutImmediate(_rect);
        return LayoutUtility.GetPreferredHeight(_rect);
    }
}
