using System;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Corazones de Seda que este personaje se perdió. Cada uno coge el suyo tras vencer al jefe, pero solo sale esa vez: en
/// cuanto alguien lo recoge, el jefe cuenta como vencido en el mundo y la escena no se repite. Quien estaba caído, fuera de
/// la sala o desconectado se quedaba sin él para siempre. Al sentarse en un banco recibe los que le falten.
/// <para>El juego solo suma corazones (<c>silkRegenMax</c>) y da uno por cada uno de estos tres jefes, así que basta con
/// comparar cuántos hay vencidos con los que tiene. Vale también para mundos en los que ya pasó.</para>
/// </summary>
internal sealed class MissedSilkHeart {
    /// <summary>Lo que lleva sentada antes de darlo: el juego guarda y rellena al sentarse, y el progreso del compañero llega.</summary>
    private const float SeatedSeconds = 2f;

    private GameSession _session;
    private float _seatedSince = -1f;

    public void Attach(GameSession session) {
        _session = session;
        _seatedSince = -1f;
    }

    public void Detach() {
        _session = null;
    }

    /// <summary>
    /// Los que dan los jefes ya vencidos en este mundo. El de Lace se pone al caer ella y los otros dos al recoger el corazón,
    /// pero en los tres casos el corazón está en la arena cerrada: no se llega a un banco sin haberlo cogido o perdido.
    /// </summary>
    private static int Earned(PlayerData pd) =>
        (pd.defeatedBellBeast ? 1 : 0) + (pd.defeatedLaceTower ? 1 : 0) + (pd.wardBossDefeated ? 1 : 0);

    public void Update() {
        var pd = PlayerData.instance;
        var hero = HeroController.instance;
        if (_session == null || pd == null || hero == null || pd.silkRegenMax >= Earned(pd) || !World.BenchSeat.LocalSitting()) {
            _seatedSince = -1f;
            return;
        }

        var now = Time.unscaledTime;
        if (_seatedSince < 0f) {
            _seatedSince = now;
        }

        if (now - _seatedSince < SeatedSeconds) {
            return;
        }

        _seatedSince = -1f;
        var missing = Earned(pd) - pd.silkRegenMax;
        try {
            // Como al recogerlo (cuenta también para su logro)
            hero.AddToMaxSilkRegen(missing);
        } catch (Exception e) {
            Log.Error("Al dar un Corazón de Seda perdido", e);
            return;
        }

        Log.Info($"Corazones de Seda: le faltaban {missing} de los jefes vencidos en este mundo; ahora tiene {pd.silkRegenMax}");
        Notice.Show(missing == 1
            ? Lang.T("Recibiste el Corazón de Seda que te faltaba", "You received the Silk Heart you were missing")
            : Lang.F("Recibiste los {0} Corazones de Seda que te faltaban", "You received the {0} Silk Hearts you were missing", missing));
    }
}
