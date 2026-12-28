using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Lo que la sala le hace a Hornet mientras está caída y al levantarse: las zonas de música y el frío.
/// </summary>
internal sealed partial class Revive {
    /// <summary>Tras levantarse, lo que se espera a que Hornet vuelva a contar dentro de su zona de música.</summary>
    private const float MusicRegionSettle = 1f;

    private static readonly MethodInfo MusicInsideChanged = AccessTools.Method(typeof(MusicRegion), "OnInsideStateChanged");

    /// <summary>Zonas de música de las que Hornet «salió» solo por apartarla de los enemigos al caer.</summary>
    private static readonly HashSet<MusicRegion> LeftWhileDowned = new();

    private static float _stoodUpAt;

    private static void InstallRegions(Harmony harmony) {
        if (MusicInsideChanged == null) {
            Log.Warn("Zonas de música: no se encontró MusicRegion.OnInsideStateChanged; al levantarse puede callarse la del jefe");
            return;
        }

        harmony.Patch(MusicInsideChanged, prefix: new HarmonyMethod(typeof(Revive), nameof(MusicRegionPrefix)));
    }

    /// <summary>
    /// A la caída se la aparta en otra capa, y para el juego eso es salir de la zona de música; al levantarse, volver a entrar.
    /// Al entrar, la zona pone su mezcla (la de Trobbio, silencio en 8 s) encima de la que puso el jefe, y la pelea seguía sin
    /// música. No se movió de ahí: ni sale ni vuelve a entrar.
    /// </summary>
    private static bool MusicRegionPrefix(MusicRegion __instance, bool isInside) {
        if (isInside) {
            return !LeftWhileDowned.Remove(__instance);
        }

        if (!LocalDowned) {
            return true;
        }

        LeftWhileDowned.Add(__instance);
        return false;
    }

    /// <summary>
    /// Si se levantó en otro sitio (al suelo seguro, con el banco), las zonas a las que no volvió se dan por dejadas de verdad.
    /// </summary>
    private static void UpdateMusicRegions(float now) {
        if (LocalDowned) {
            _stoodUpAt = now;
            return;
        }

        if (LeftWhileDowned.Count == 0 || now - _stoodUpAt < MusicRegionSettle) {
            return;
        }

        var left = new List<MusicRegion>(LeftWhileDowned);
        LeftWhileDowned.Clear();
        foreach (var region in left) {
            // Sin zona: se cambió de sala, y la nueva ya puso su música
            if (region == null || region.IsInside) {
                continue;
            }

            try {
                MusicInsideChanged.Invoke(region, new object[] { false });
            } catch (Exception e) {
                Log.Warn($"Al dejar la zona de música {region.name}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Sin frío acumulado. El juego lo seguía sumando con Hornet tendida: se levantaba helada, el frío hiere aunque esté
    /// invulnerable, y volvía a caer antes de poder moverse, una y otra vez. Al levantarse tiene lo que tarda en helarse.
    /// </summary>
    private static void Thaw(HeroController hero) {
        if (hero != null) {
            hero.SetFrostAmount(0f);
        }
    }
}
