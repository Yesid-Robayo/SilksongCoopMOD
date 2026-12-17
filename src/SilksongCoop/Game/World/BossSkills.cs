using System;
using SilksongCoop.Game.Features;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.World;

/// <summary>
/// Las habilidades que da un jefe del mundo son de cada personaje, pero el jefe cae una sola vez para todos. Quien estaba
/// caído o en pausa en el remate (no hace la escena, ver <c>EnemySync.SharedFinal</c>) o no estaba en la partida se quedaba
/// sin ella para siempre: el Fantasma y la Viuda no vuelven. Si el jefe consta vencido en el mundo y este personaje no
/// tiene su habilidad, la aprende en cuanto tenga el mando, como la da la FSM del jefe (el dato del jugador y, si es una
/// habilidad de seda, equiparla).
/// </summary>
internal static class BossSkills {
    private sealed class Grant {
        /// <summary>Dato del mundo que dice que el jefe está vencido.</summary>
        public string Defeated;

        /// <summary>Dato del personaje con la habilidad.</summary>
        public string Has;

        /// <summary>Habilidad de seda (<c>ToolItemSkill</c>) que la FSM equipa, o null si no es una.</summary>
        public string Tool;

        public string NameEs;
        public string NameEn;
        public string BossEs;
        public string BossEn;
    }

    private static readonly Grant[] Grants = {
        // Organ_01, «UI Msg»: hasParry, defeatedPhantom, AutoEquipTool Parry y la pantalla de la habilidad
        new() {
            Defeated = "defeatedPhantom", Has = "hasParry", Tool = "Parry", NameEs = "Puntada Cruzada", NameEn = "Cross Stitch",
            BossEs = "el Fantasma", BossEn = "Phantom"
        },
        // Belltown_Shrine, «Final Bind Burst»: hasNeedolin y spinnerDefeated; luego la pantalla del arte ancestral
        new() {
            Defeated = "spinnerDefeated", Has = "hasNeedolin", Tool = null, NameEs = "Needolin", NameEn = "Needolin",
            BossEs = "la Viuda", BossEn = "Widow"
        }
    };

    /// <summary>Cada cuánto se mira (son dos datos por jefe: no cuesta nada, pero tampoco hace falta cada cuadro).</summary>
    private const float CheckInterval = 1f;

    private static float _nextCheck;

    public static void Update() {
        if (Time.unscaledTime < _nextCheck) {
            return;
        }

        _nextCheck = Time.unscaledTime + CheckInterval;
        var pd = PlayerData.instance;
        var gm = GameManager.instance;
        var hero = HeroController.instance;
        // Solo jugando en el mundo y con el mando: durante la escena del jefe el mando lo tiene su FSM, que da la habilidad
        // ella misma (y el dato del mundo puede llegar del otro PC antes de que aquí acabe)
        if (pd == null || gm == null || hero == null || CoopSaves.ActiveWorld == null || gm.IsInSceneTransition ||
            gm.GameState != GlobalEnums.GameState.PLAYING || gm.isPaused || !hero.acceptingInput || hero.controlReqlinquished ||
            Revive.LocalDowned || BenchSeat.LocalSitting()) {
            return;
        }

        foreach (var grant in Grants) {
            try {
                if (!pd.GetBool(grant.Defeated) || pd.GetBool(grant.Has)) {
                    continue;
                }

                Give(pd, grant);
                return;
            } catch (Exception e) {
                Log.Warn($"Habilidad de jefe {grant.Has}: {e.Message}");
            }
        }
    }

    private static void Give(PlayerData pd, Grant grant) {
        pd.SetBool(grant.Has, true);
        string how = "";
        if (grant.Tool != null) {
            var tool = ToolItemManager.GetToolByName(grant.Tool);
            if (tool != null) {
                ToolItemManager.AutoEquip(tool);
                CollectableUIMsg.Spawn(tool);
                how = ", equipada";
            } else {
                how = $", sin la herramienta {grant.Tool} para equiparla";
            }
        }

        Log.Info($"{grant.BossEs} consta vencido en el mundo y este personaje no tenía {grant.Has}: la aprende ahora{how}");
        Notice.Show(Lang.F("Tu grupo venció a {0}: aprendes {1}", "Your party defeated the {0}: you learn {1}",
            Lang.T(grant.BossEs, grant.BossEn), Lang.T(grant.NameEs, grant.NameEn)), 5f);
    }
}
