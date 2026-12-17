using System;
using System.Collections.Generic;

namespace SilksongCoop.Game.World;

/// <summary>
/// Objetos de sala que recoge cada jugador por su cuenta desde las reglas 2 de <see cref="CharacterData"/>: los del suelo
/// y los regalos de una FSM que el mundo daba por recogidos para todos en cuanto los cogía uno, y así el otro se quedaba
/// sin ellos. Lo que ya va por el personaje (los objetos únicos, que salen solo si aún no los tiene) no está aquí.
/// </summary>
internal static class IndividualPickups {
    /// <summary>
    /// Principios del id guardado (<c>PersistentBoolItem</c>) de los regalos de FSM, en cualquier sala: las bayas de musgo
    /// de las enredaderas, los retos de recuerdo de la Needolin (dan «Attunement Increase», que ya es del personaje) y el
    /// recogible de las mariquitas de Bone_12 en el acto 3.
    /// </summary>
    private static readonly string[] Prefixes = {
        "moss_berry_fruit", "Needolin Memory", "Ladybug Craft Pickup"
    };

    /// <summary>
    /// Objetos del suelo (<c>CollectableItemPickup</c>) que se recuerdan en la sala, por sala e id («sala|id»). Los ids se
    /// repiten entre salas («Collectable Item Pickup»), y con el mismo id hay corazones que son del mundo: por eso van por
    /// sala. Fuera quedan los únicos del mundo (<see cref="SharedUniqueItems"/>).
    /// </summary>
    private static readonly HashSet<string> SceneItems = new(StringComparer.Ordinal) {
        // <lista>
        "Abandoned_town|Collectable Item Pickup",
        "Abyss_08|Collectable Item Pickup",
        "Ant_04_left|Collectable Item Pickup",
        "Ant_08|Collectable Item Pickup",
        "Ant_20|Collectable Item Pickup",
        "Ant_21|Collectable Item Pickup",
        "Aqueduct_01|Collectable Item Pickup",
        "Aqueduct_04|Collectable Item Pickup Slab Key",
        "Aqueduct_05_festival|Collectable Item Pickup Reward 1",
        "Aqueduct_05_festival|Collectable Item Pickup Reward 2",
        "Aqueduct_05_festival|Collectable Item Pickup Reward 3",
        "Aqueduct_05|Collectable Item Pickup - Tool Metal",
        "Arborium_05|Collectable Item Pickup",
        "Arborium_07|Collectable Item Pickup Battle",
        "Arborium_07|Collectable Item Pickup Materium",
        "Arborium_10|Collectable Item Pickup",
        "Arborium_11|Collectable Item Pickup",
        "Bay_02|Collectable Item Pickup",
        "Bay_02|Collectable Item Pickup Egg",
        "Bay_02|Collectable Item Pickup Egg (1)",
        "Bay_02|Collectable Item Pickup Egg (2)",
        "Bay_02|Collectable Item Pickup Egg (3)",
        "Bay_02|Collectable Item Pickup Egg (4)",
        "Bay_02|Collectable Item Pickup Egg (5)",
        "Bay_06|Collectable Item Pickup",
        "Bay_Cave_05|Collectable Item Pickup",
        "Bay_Cave_07|Collectable Item Pickup Snag",
        "Bay_Cave_10|Pickup",
        "Bay_Cave_10|Pickup Return",
        "Bay_Fort_07|BayFortMemoryLocket",
        "Bay_Fort_10|Collectable Item Pickup",
        "Bay_Fort_Sub|BayFortMemoryLocket",
        "Bay_Island_Clam|Collectable Item Pickup",
        "Bay_Island_Lab|Collectable Item Pickup",
        "Bay_Island_Test|Collectable Item Pickup",
        "Bay_Island_Test|Collectable Item Pickup Fishing Hook",
        "Bay_Island_Twins|Collectable Item Pickup",
        "Bay_Island|Collectable Item Pickup",
        "Bay_Mansion_Interior_top|Collectable Item Pickup (1)",
        "Bay_Mansion|Collectable Item Pickup",
        "Bellshrine_Coral|Collectable Item Pickup",
        "Belltown|Collectable Item Pickup",
        "Bellway_City|Collectable Item Pickup",
        "Bone_07|Collectable Item Pickup - Tool Metal",
        "Bone_10|Collectable Item Pickup",
        "Bone_10|Collectable Item Pickup Locket",
        "Bone_15|Collectable Item Pickup",
        "Bone_15|Collectable Item Pickup Instant",
        "Bone_18|Collectable Item Pickup",
        "Bone_East_01|Collectable Item Pickup",
        "Bone_East_04b|Collectable Item Pickup",
        "Bone_East_08_boss_beastfly|Collectable Item Pickup",
        "Bone_East_14|Collectable Item Pickup",
        "Bone_East_18b|Collectable Item Pickup",
        "Bone_East_24|Collectable Item Pickup",
        "Bone_East_25|Collectable Item Pickup",
        "Clover_20|Collectable Item Pickup",
        "Cog_07|Collectable Item Pickup",
        "Cog_10|Collectable Item Pickup",
        "Coral_02|Collectable Item Pickup (1)",
        "Coral_03|Collectable Item Pickup",
        "Coral_23|Collectable Item Pickup",
        "Coral_29|Collectable Item Pickup",
        "Coral_32|Collectable Item Pickup - Tool Metal",
        "Coral_33|Collectable Item Pickup",
        "Coral_36|Shell Shard Collectable Item Pickup Instant",
        "Coral_39|Collectable Item Pickup",
        "Coral_41|Collectable Item Pickup",
        "Coral_Tower_01|Collectable Item Pickup Fling",
        "Crawl_01|Collectable Item Pickup - Satchel",
        "Crawl_02|Collectable Item Pickup",
        "Crawl_04|Collectable Item Pickup Instant",
        "Crawl_09|Collectable Item Pickup",
        "Dock_02|Collectable Item Pickup",
        "Dock_03|Collectable Item Pickup",
        "Dock_11|Collectable Item Pickup",
        "Dock_13|Collectable Item Pickup",
        "Dust_01|Collectable Item Pickup",
        "Dust_06|Collectable Item Pickup",
        "Dust_06|Collectable Item SimpleKey",
        "Dust_Chef|Pickup",
        "Dust_Chef|Return Pickup",
        "Dust_Shack|Collectable Item Extractor Pins",
        "Greymoor_05_boss|Collectable Item Pickup Instant",
        "Greymoor_05|Collectable Item Pickup",
        "Greymoor_08_boss|Collectable Item Pickup Instant",
        "Greymoor_12|Collectable Item Pickup",
        "Greymoor_15b|Collectable Item Pickup",
        "Greymoor_15|Collectable Item Pickup",
        "Greymoor_16|Collectable Item Pickup",
        "Halfway_01|Collectable Item Pickup",
        "Hang_06_bank|Collectable Item Pickup",
        "Hang_06_bank|Rosary Cannon Pickup",
        "Hang_12|Collectable Item Pickup",
        "Hang_16|Collectable Item Pickup",
        "Hang_17b|Collectable Item Pickup",
        "Library_02|Collectable Item Pickup",
        "Library_03|Collectable Item Pickup",
        "Library_08|Collectable Item Pickup",
        "Library_09|Collectable Item Pickup (1)",
        "Library_12|Collectable Item Pickup",
        "Library_13b|Collectable Item Pickup - Quill Purple",
        "Library_13b|Collectable Item Pickup - Quill Red",
        "Library_13|Collectable Item Pickup",
        "Library_16|Collectable Item Pickup",
        "Mosstown_02|Collectable Item Pickup",
        "Room_CrowCourt_02|Collectable Item Pickup Crawbell",
        "Room_Forge|Collectable Item Pickup",
        "Shadow_02|Collectable Item Pickup",
        "Shadow_20|Collectable Item Pickup",
        "Shadow_20|Collectable Item Pickup (1)",
        "Shadow_27|Sack Corpse Pickup",
        "Shadow_Bilehaven_Room|Collectable Item Pickup (1)",
        "Shadow_Weavehome|Collectable Item Pickup",
        "Shellwood_01b|Collectable Item Pickup",
        "Shellwood_01|Collectable Item Pickup",
        "Shellwood_13|Collectable Item Pickup",
        "Shellwood_25|Collectable Item Pickup (1)",
        "Slab_02|Collectable Item Pickup",
        "Slab_04|Collectable Item Pickup",
        "Slab_06|Collectable Item Pickup",
        "Slab_14|Collectable Item Pickup (1)",
        "Slab_16b|Collectable Item Pickup",
        "Slab_16|Collectable Item Pickup",
        "Slab_16|Collectable Item Pickup Return",
        "Slab_18|Collectable Item Pickup",
        "Slab_22|Collectable Item Pickup",
        "Slab_Cell_Quiet|Collectable Item Pickup",
        "Song_04|Collectable Item Pickup",
        "Song_07|Collectable Item Pickup",
        "Song_09|Collectable Item Pickup",
        "Song_26|Collectable Item Pickup",
        "Tube_Hub|Collectable Item Pickup",
        "Tut_01|Collectable Item Pickup",
        "Under_03|Collectable Item Pickup",
        "Under_07c|Collectable Item Pickup",
        "Under_08|Collectable Item Pickup",
        "Under_12|Collectable Item Pickup",
        "Under_17|Collectable Item Pickup",
        "Under_18|Collectable Item Pickup (1)",
        "Under_19b|Collectable Item Pickup - Tool Metal",
        "Weave_03|Collectable Item Pickup",
        "Weave_03|Collectable Item Pickup Instant",
        "Wisp_02|Collectable Item Pickup",
        "Wisp_03|Collectable Item Pickup",
        "Wisp_05|Collectable Item Pickup - Tool Metal",
        // </lista>
    };

    public static bool Contains(string scene, string id) {
        if (string.IsNullOrEmpty(id)) {
            return false;
        }

        foreach (var prefix in Prefixes) {
            if (id.StartsWith(prefix, StringComparison.Ordinal)) {
                return true;
            }
        }

        return !string.IsNullOrEmpty(scene) && SceneItems.Contains(scene + "|" + id);
    }
}
