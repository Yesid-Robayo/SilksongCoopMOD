using SilksongCoop.Game.World;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Saca a Hornet del modo escena si se quedó puesto. Los viajes rápidos y algunas escenas lo ponen
/// (<c>ToolItemManager.SetIsInCutscene</c>) y lo quita su último paso; con ese modo el juego no resta vida en los golpes y
/// no deja enlazar. Si ese paso no llega a correr, Hornet se queda invencible, sin poder gastar seda ni levantar a nadie
/// en todas las salas siguientes, hasta reiniciar.
/// <para>
/// Ese modo solo es normal sin mando o dentro de una memoria: con mando, fuera de una memoria y pasado un momento, se quita.
/// </para>
/// </summary>
internal static class CutsceneModeWatch {
    /// <summary>Cuánto tiene que llevar Hornet con mando y el modo puesto (una escena puede devolverle el mando un momento).</summary>
    private const float StuckSeconds = 3f;

    private static float _since = -1f;

    /// <summary>Llamar cada frame, con partida.</summary>
    public static void Update(string scene) {
        if (!ToolItemManager.IsInCutscene) {
            _since = -1f;
            return;
        }

        var hero = HeroController.instance;
        var gm = GameManager.instance;
        if (hero == null || gm == null || gm.GameState != GlobalEnums.GameState.PLAYING || gm.IsInSceneTransition ||
            !gm.IsGameplayScene() || gm.IsMemoryScene() || InGameCutsceneInfo.IsInCutscene || Revive.LocalDowned ||
            hero.controlReqlinquished || !hero.acceptingInput || hero.cState.dead || hero.cState.transitioning ||
            BenchSeat.LocalSitting()) {
            _since = -1f;
            return;
        }

        // La pausa no cuenta ni borra lo contado
        if (gm.isPaused) {
            return;
        }

        _since = _since < 0f ? 0f : _since + Time.unscaledDeltaTime;
        if (_since < StuckSeconds) {
            return;
        }

        _since = -1f;
        ToolItemManager.SetIsInCutscene(false);
        Log.Warn($"Hornet tenía el mando en {scene} con el modo escena puesto (sin perder vida ni poder enlazar): se quita");
    }
}
