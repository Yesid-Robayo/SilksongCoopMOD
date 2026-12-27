using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json.Linq;

namespace SilksongCoop.Game.World;

/// <summary>
/// El dinero de las salas es de cada jugador (reglas 3 de <see cref="CharacterData"/>): rocas, depósitos y tiras de rosarios,
/// fósiles con fragmentos, montones sueltos y cofres. Estando juntos, un golpe de uno saca el dinero en las dos pantallas y
/// cada uno recoge lo suyo; pero lo que uno vaciaba a solas se daba por vaciado en el mundo, y quien pasaba después no
/// encontraba nada. Ahora cada uno guarda cuánto le queda a él de cada sitio.
/// </summary>
internal static class RoomMoney {
    /// <summary>Principios del id de los sí/no guardados (recogido, roto o abierto).</summary>
    private static readonly string[] BoolPrefixes = {
        "Geo Small Persistent", "Geo Med Persistent", "Geo Large Persistent", "Shell Shard 01 Persistent",
        "Shell Shard 02 Persistent", "Shell Shard 03 Persistent", "grave_marker_break", "nest_rosary_pile", "Ant Chest",
        "Bone Chest", "Bay Chest", "Chest", "City Shard Chest", "Pilgrim Chest", "Craw_home_", "churchkeeper_rosary"
    };

    /// <summary>Principios del id de los números guardados (lo que queda por sacar).</summary>
    private static readonly string[] NumberPrefixes = {
        "rosary_string_", "rosary_cache_", "rosary_shrine_", "rosary_bucket_", "ant_rosary_string", "ant_shell_shard_string",
        "ant_item_string", "Shell Shard Fossil", "barnacle_shell_net_break", "barnacle_barrel_break", "Bay Shard Barrel",
        "Song Shard Barrel", "Song Shard Under Chest", "pearl_clam_break"
    };

    /// <summary>Lo que le queda al personaje de cada sitio: {"numbers": {"sala|id": n}, "rocks": {…}}.</summary>
    private const string Property = "_roomMoney";

    private const string Numbers = "numbers";
    private const string Rocks = "rocks";

    /// <summary>Tope por lista: en todo el juego hay unos 500.</summary>
    private const int MaxEntries = 2000;

    private const int MaxTextLength = 256;
    private const int MaxValue = 10000;

    private static readonly System.Reflection.FieldInfo RocksField = AccessTools.Field(typeof(SceneData), "geoRocks");

    /// <summary>Si ese sí/no guardado de una sala es dinero (de cada jugador).</summary>
    public static bool IsBool(string id) => StartsWithAny(id, BoolPrefixes);

    /// <summary>Si ese número guardado de una sala es dinero (de cada jugador). Las rocas van aparte, y lo son todas.</summary>
    public static bool IsNumber(string id) => StartsWithAny(id, NumberPrefixes);

    private static bool StartsWithAny(string id, string[] prefixes) {
        if (string.IsNullOrEmpty(id)) {
            return false;
        }

        foreach (var prefix in prefixes) {
            if (id.StartsWith(prefix, StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }

    /// <summary>Anota en el personaje lo que le queda en cada sitio, de los datos de sala de la partida en marcha.</summary>
    public static void Extract(JObject character) {
        var numbers = new JObject();
        var rocks = new JObject();
        var scenes = SceneData.instance;
        scenes?.PersistentInts.Mutate(item => {
            if (!item.IsSemiPersistent && IsNumber(item.ID) && numbers.Count < MaxEntries) {
                numbers[item.SceneName + "|" + item.ID] = item.Value;
            }
        });
        if (scenes != null &&
            RocksField?.GetValue(scenes) is SceneData.PersistentItemDataCollection<int, SceneData.SerializableIntData> list) {
            list.Mutate(item => {
                if (rocks.Count < MaxEntries) {
                    rocks[item.SceneName + "|" + item.ID] = item.Value;
                }
            });
        }

        character[Property] = new JObject { [Numbers] = numbers, [Rocks] = rocks };
    }

    /// <summary>Como <see cref="Extract"/>, del JSON de una partida completa.</summary>
    public static void ExtractFromSave(JObject character, JObject worldJson) {
        var numbers = new JObject();
        var rocks = new JObject();
        Collect(worldJson, "persistentInts", numbers, IsNumber);
        Collect(worldJson, "geoRocks", rocks, _ => true);
        character[Property] = new JObject { [Numbers] = numbers, [Rocks] = rocks };
    }

    private static void Collect(JObject worldJson, string collection, JObject into, Func<string, bool> mine) {
        foreach (var token in ListOf(worldJson, collection) ?? new JArray()) {
            if (IsMine(token, mine, out var key) && token["Value"] is JValue { Type: JTokenType.Integer } value && into.Count < MaxEntries) {
                into[key] = value.DeepClone();
            }
        }
    }

    /// <summary>Un personaje nuevo no ha vaciado nada: lo encuentra todo.</summary>
    public static void SetEmpty(JObject character) =>
        character[Property] = new JObject { [Numbers] = new JObject(), [Rocks] = new JObject() };

    /// <summary>Copia solo lo válido de un personaje recibido de otro PC.</summary>
    public static void Sanitize(JObject character, JObject clean) {
        if (character[Property] is JObject own) {
            clean[Property] = new JObject {
                [Numbers] = Clean(own[Numbers], IsNumber), [Rocks] = Clean(own[Rocks], _ => true)
            };
        }
    }

    private static JObject Clean(JToken token, Func<string, bool> mine) {
        var clean = new JObject();
        if (token is not JObject source) {
            return clean;
        }

        foreach (var property in source.Properties().Take(MaxEntries)) {
            var bar = property.Name.IndexOf('|');
            if (property.Name.Length <= MaxTextLength && bar > 0 && bar < property.Name.Length - 1 &&
                mine(property.Name.Substring(bar + 1)) && property.Value is JValue { Type: JTokenType.Integer } value &&
                (long) value is >= -1 and <= MaxValue) {
                clean[property.Name] = (int) value;
            }
        }

        return clean;
    }

    /// <summary>
    /// En el mundo que se manda a un jugador, lo que le queda a él en lugar de lo que le queda a quien guardó la partida. Un
    /// personaje sin la lista (de antes de las reglas 3) se queda con lo del mundo: no se sabe quién vació cada sitio.
    /// </summary>
    public static void ApplyToWorld(JObject worldJson, JObject character) {
        if (character[Property] is not JObject own) {
            return;
        }

        Replace(worldJson, "persistentInts", Clean(own[Numbers], IsNumber), IsNumber);
        Replace(worldJson, "geoRocks", Clean(own[Rocks], _ => true), _ => true);
    }

    private static void Replace(JObject worldJson, string collection, JObject own, Func<string, bool> mine) {
        if (ListOf(worldJson, collection) is not { } list) {
            return;
        }

        for (var i = list.Count - 1; i >= 0; i--) {
            if (IsMine(list[i], mine, out _)) {
                list.RemoveAt(i);
            }
        }

        foreach (var property in own.Properties()) {
            var bar = property.Name.IndexOf('|');
            list.Add(new JObject {
                ["SceneName"] = property.Name.Substring(0, bar), ["ID"] = property.Name.Substring(bar + 1),
                ["Value"] = property.Value.DeepClone(), ["Mutator"] = 0
            });
        }
    }

    private static JArray ListOf(JObject worldJson, string collection) =>
        worldJson["sceneData"]?[collection]?["serializedList"] as JArray;

    /// <summary>Si es una entrada de dinero no semipersistente (las que se reinician al descansar no son de nadie).</summary>
    private static bool IsMine(JToken token, Func<string, bool> mine, out string key) {
        key = null;
        if (token is not JObject entry || entry["ID"]?.Type != JTokenType.String || entry["SceneName"]?.Type != JTokenType.String ||
            entry["IsSemiPersistent"] is JValue { Type: JTokenType.Boolean } semi && (bool) semi || !mine((string) entry["ID"])) {
            return false;
        }

        key = (string) entry["SceneName"] + "|" + (string) entry["ID"];
        return true;
    }
}
