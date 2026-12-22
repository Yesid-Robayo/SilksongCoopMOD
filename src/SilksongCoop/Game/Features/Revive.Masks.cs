using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Las tapas negras de la sala con Hornet caída. El juego tapa las zonas en las que no está la Hornet local
/// (<c>Remasker</c>: habitaciones ocultas, plantas de una torre) y, desde dentro de algunas, todo lo demás
/// (<c>MaskerBlackout</c>). Al tenderse cambia de capa y el juego la daba por salida de todas: la pantalla se quedaba negra
/// sobre su cuerpo y también al mirar al compañero, con solo su nombre a la vista. Mientras dura la caída valen las del
/// sitio que se mira: el cuerpo y, después, el compañero.
/// </summary>
internal sealed partial class Revive {
    /// <summary>Cada cuánto se mira en qué zonas está lo que se ve.</summary>
    private const float MaskCheckSeconds = 0.1f;

    /// <summary>El cuerpo de Hornet para saber qué zonas toca, como lo haría su caja.</summary>
    private static readonly Vector2 MaskBodySize = new(0.5f, 1.1f);

    private static readonly FieldInfo MaskInsideField = AccessTools.Field(typeof(Remasker), "isInside");
    private static readonly FieldInfo MaskCoveredField = AccessTools.Field(typeof(Remasker), "isCovered");
    private static readonly FieldInfo MaskUncoveredField = AccessTools.Field(typeof(Remasker), "hasBeenUncovered");
    private static readonly FieldInfo MaskBlackoutField = AccessTools.Field(typeof(Remasker), "blackoutMask");
    private static readonly FieldInfo MaskFadeField = AccessTools.Field(typeof(Remasker), "fadeTime");

    private static readonly List<Collider2D> MaskHits = new(32);
    private static readonly HashSet<Remasker> MasksTouched = new();
    private static ContactFilter2D _maskFilter = new() { useTriggers = true };
    private static float _masksCheckedAt = float.NegativeInfinity;

    /// <summary>Si las tapas las pone la caída: al terminar vuelven a ser las de donde está Hornet.</summary>
    private static bool _masksMoved;

    /// <summary>Las tapas de la sala, según el sitio que se mira.</summary>
    private static void FollowMasks(Vector3 position) {
        if (Time.unscaledTime - _masksCheckedAt < MaskCheckSeconds || !RoomIndex.IsReady<Remasker>()) {
            return;
        }

        _masksCheckedAt = Time.unscaledTime;
        _masksMoved = true;
        ApplyMasks(position);
    }

    /// <summary>Las tapas vuelven a ser las de donde está Hornet.</summary>
    private static void RestoreMasks() {
        if (!_masksMoved) {
            return;
        }

        _masksMoved = false;
        _masksCheckedAt = float.NegativeInfinity;
        var hero = HeroController.instance;
        if (hero != null) {
            ApplyMasks(hero.transform.position);
        }
    }

    private static void ApplyMasks(Vector3 position) {
        if (MaskInsideField == null || MaskCoveredField == null || MaskUncoveredField == null || MaskBlackoutField == null ||
            MaskFadeField == null) {
            return;
        }

        try {
            var masks = RoomIndex.All<Remasker>();
            if (masks.Count == 0) {
                return;
            }

            MasksTouched.Clear();
            Physics2D.OverlapBox(position, MaskBodySize, 0f, _maskFilter, MaskHits);
            foreach (var hit in MaskHits) {
                if (hit != null && hit.TryGetComponent<Remasker>(out var touched)) {
                    MasksTouched.Add(touched);
                }
            }

            MaskHits.Clear();

            // Primero en las que entra: si la que deja también lo apaga todo fuera, no se ve un instante la sala entera
            var changed = 0;
            foreach (var mask in masks) {
                changed += mask != null && MasksTouched.Contains(mask) && SetInsideMask(mask, true) ? 1 : 0;
            }

            foreach (var mask in masks) {
                changed += mask != null && !MasksTouched.Contains(mask) && SetInsideMask(mask, false) ? 1 : 0;
            }

            MasksTouched.Clear();
            if (changed > 0) {
                Log.Info($"Cámara de la caída: {changed} tapas de la sala cambian, según " +
                         (_spectating != 0 ? $"dónde está {_spectating}" : "dónde está Hornet"));
            }
        } catch (Exception e) {
            Log.Warn($"Cámara de la caída: no se pudieron cambiar las tapas de la sala: {e.Message}");
            _masksCheckedAt = float.PositiveInfinity;
        }
    }

    /// <summary>
    /// Lo que hacen <c>Remasker.Entered</c> y <c>Exited</c>, sin mirar si Hornet cayó por un peligro (con ella tendida, el
    /// juego no las cambiaba) y sin el sonido de secreto, que ya sonó en el PC de quien entró.
    /// </summary>
    private static bool SetInsideMask(Remasker mask, bool inside) {
        if (!mask.isActiveAndEnabled || (bool) MaskInsideField.GetValue(mask) == inside) {
            return false;
        }

        MaskInsideField.SetValue(mask, inside);
        if ((bool) MaskBlackoutField.GetValue(mask)) {
            var fade = (float) MaskFadeField.GetValue(mask);
            if (inside) {
                MaskerBlackout.AddInside(mask, fade);
            } else {
                MaskerBlackout.RemoveInside(mask, fade);
            }
        }

        if (inside) {
            MaskUncoveredField.SetValue(mask, true);
        }

        MaskCoveredField.SetValue(mask, !inside);
        return true;
    }
}
