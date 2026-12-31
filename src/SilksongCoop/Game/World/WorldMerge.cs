using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace SilksongCoop.Game.World;

/// <summary>Cómo se junta un campo de la partida al fundir dos ramas del mismo mundo (ver <see cref="SharedProgress"/>).</summary>
internal enum FieldKind {
    /// <summary>No se comparte (del personaje o de la sesión).</summary>
    None,
    Bool,
    Int,

    /// <summary>Contador: se suma lo que subió cada uno.</summary>
    Counter,

    /// <summary>Máscara de bits: se unen los de los dos.</summary>
    Mask,

    /// <summary>Máscara de 64 bits.</summary>
    LongMask,
    Float,
    Text,

    /// <summary>Lista de textos que solo crece (salas visitadas...).</summary>
    Set,

    /// <summary>Dato con clase propia (misiones, rumores...): se junta con <see cref="WorldMerge.MergeValue"/>.</summary>
    Data
}

/// <summary>Qué campos y objetos de sala se juntan.</summary>
internal sealed class MergeRules {
    public Func<string, FieldKind> Kind;

    /// <summary>Si es una de las listas del mapa: solo se juntan con el mapa compartido.</summary>
    public Func<string, bool> IsMapList;

    /// <summary>Objeto o número de sala que lleva cada personaje por su cuenta: no se junta.</summary>
    public Func<string, string, bool> IsIndividualItem;

    public bool SharedMap;
}

/// <summary>Un número del mundo que cambia al juntar dos ramas.</summary>
internal readonly struct IntChange {
    public readonly string Name;

    /// <summary>El que tenía este mundo al calcular el plan.</summary>
    public readonly int From;

    public readonly int To;
    public readonly FieldKind Kind;

    public IntChange(string name, int from, int to, FieldKind kind) {
        Name = name;
        From = from;
        To = to;
        Kind = kind;
    }
}

/// <summary>Un dato con clase que cambió en la otra rama: se junta al aplicarlo, contra lo que haya entonces.</summary>
internal readonly struct DataChange {
    public readonly string Name;
    public readonly JToken Other;

    /// <summary>El de la partida de la que salieron las dos ramas (null si no se tiene).</summary>
    public readonly JToken Origin;

    public DataChange(string name, JToken other, JToken origin) {
        Name = name;
        Other = other;
        Origin = origin;
    }
}

/// <summary>Lo que cambia en un mundo al juntarle lo que otro PC jugó aparte. Nunca toca el personaje.</summary>
internal sealed class MergePlan {
    public readonly List<KeyValuePair<string, bool>> Bools = new();
    public readonly List<IntChange> Ints = new();
    public readonly List<KeyValuePair<string, ulong>> Longs = new();
    public readonly List<KeyValuePair<string, float>> Floats = new();
    public readonly List<KeyValuePair<string, string>> Texts = new();
    public readonly List<KeyValuePair<string, string>> SetAdds = new();
    public readonly List<DataChange> Data = new();
    public readonly List<(string Scene, string Id)> SceneBools = new();
    public readonly List<(string Scene, string Id, int Value)> SceneInts = new();

    /// <summary>Si la partida de la que salieron las dos es justo donde se separaron (ver <see cref="WorldMerge.Plan"/>).</summary>
    public bool Exact;

    public int Count => Bools.Count + Ints.Count + Longs.Count + Floats.Count + Texts.Count + SetAdds.Count + Data.Count +
                        SceneBools.Count + SceneInts.Count;
}

/// <summary>
/// Junta dos ramas de un mundo que dos PC jugaron por separado, sin Unity: se calcula en otro hilo sobre los JSON de las dos
/// partidas. Con la partida de la que salieron las dos (la base) se sabe qué cambió cada uno, y solo entra lo que cambió el
/// otro: así lo que va y viene no vuelve a un valor viejo. Sin base común se juntan con cuidado: lo hecho queda hecho y lo que
/// va y viene se queda como está aquí. Lo que llega de otro PC no es fiable: solo se miran campos conocidos, con su tipo.
/// </summary>
internal static class WorldMerge {
    /// <summary>Tope de cambios de un plan: una partida entera tiene unos miles.</summary>
    public const int MaxChanges = 100_000;

    private const int MaxTextLength = 200;

    /// <summary>De este mundo o de su sesión: nunca entra lo del otro.</summary>
    private static readonly HashSet<string> OwnOnly = new(StringComparer.Ordinal) {
        // El modo del mundo (y si se perdió, en Acero)
        "permadeathMode", "bossRushMode",
        // Del momento de quien juega
        "bossStatueTargetLevel", "currentBossStatueCompletionKey", "currentBossSequence", "WasInSceneRace",
        "DidEnterPreviousMazeDoor", "disableSilkAbilities", "SprintMasterCurrentRace"
    };

    /// <summary>Van y vienen durante la partida: sin base común no se sabe cuál es el nuevo, y se queda el de este mundo.</summary>
    private static readonly HashSet<string> Wavering = new(StringComparer.Ordinal) {
        "BallowInSauna", "CaravanLechSpaAttacked", "FleaGamesCanStart", "MapperAppearInBellhart", "MelodyLiftCanReturn",
        "betaEnd", "bayHugeGullAttackingTavern", "crashingIntoGreymoor", "grindleInSong_08", "mapperAway",
        "mapperIsFightingAct3", "mapperSellingTubePins", "muchTimePassed", "nuuIsHome", "pilbyAtPilgrimsRest",
        "pilbyInsidePilgrimsRest", "pinstressInsideSitting", "queuedGodfinderIcon", "shermaAtSteps", "shermaInBellhart",
        "shermaInEnclave", "tormentedTrobbioLurking", "unlockedNewBossStatue", "splinterQueenSproutTimer", "PinGalleryWallet"
    };

    /// <summary>Partes de nombre de lo que va y viene (dónde está cada personaje, esperas, visitas).</summary>
    private static readonly string[] WaveringParts = {
        "ActiveIn", "Visiting", "Cooldown", "Queued", "InSession", "IsActive", "Growing_", "Grown_", "CanVisit", "HornedActive",
        "RoundActive", "garmondIn", "cityMerchantInGrandForum", "cityMerchantInLibrary03", "scholarAcolytesInLibrary"
    };

    /// <summary>Partes de nombre de los números que dicen dónde está alguien, no cuánto se avanzó: el mayor no es el bueno.</summary>
    private static readonly string[] PlaceParts = { "Location", "Pos", "rowd", "Group", "Colour" };

    private static bool IsWavering(string name) =>
        Wavering.Contains(name) || WaveringParts.Any(p => name.IndexOf(p, StringComparison.Ordinal) >= 0);

    private static bool IsPlace(string name) => PlaceParts.Any(p => name.IndexOf(p, StringComparison.Ordinal) >= 0);

    internal static string Key(string scene, string id) => scene + "\u0001" + id;

    /// <summary>
    /// Lo que hay que cambiar en <paramref name="own"/> para sumarle lo que se hizo en <paramref name="other"/> (cada uno es
    /// el JSON de su partida). <paramref name="origin"/> es la partida de la que salieron las dos, o null si no se tiene.
    /// </summary>
    /// <param name="exact">
    /// Si <paramref name="origin"/> es justo donde se separaron. Si una rama ya tenía parte de la otra, sumar los contadores
    /// contaría esa parte dos veces.
    /// </param>
    public static MergePlan Plan(JObject own, JObject other, JObject origin, MergeRules rules, bool exact = true) {
        var plan = new MergePlan { Exact = exact && origin != null };
        if (other["playerData"] is JObject otherPlayer) {
            PlanFields(plan, own["playerData"] as JObject ?? new JObject(), otherPlayer, origin?["playerData"] as JObject, rules);
        }

        if (other["sceneData"] is JObject otherScene) {
            PlanScene(plan, own["sceneData"] as JObject, otherScene, origin?["sceneData"] as JObject, rules);
        }

        return plan;
    }

    private static void PlanFields(MergePlan plan, JObject own, JObject other, JObject origin, MergeRules rules) {
        foreach (var property in other.Properties()) {
            var name = property.Name;
            var kind = rules.Kind(name);
            if (kind == FieldKind.None || OwnOnly.Contains(name) || plan.Count > MaxChanges) {
                continue;
            }

            switch (kind) {
                case FieldKind.Bool:
                    if (BoolOf(other[name]) is { } flag && flag != (BoolOf(own[name]) ?? false) &&
                        (BoolOf(origin?[name]) is { } before ? flag != before : flag && !IsWavering(name))) {
                        plan.Bools.Add(new KeyValuePair<string, bool>(name, flag));
                    }

                    break;
                case FieldKind.Int:
                case FieldKind.Counter:
                case FieldKind.Mask:
                    if (IntOf(other[name]) is { } number) {
                        PlanInt(plan, name, kind, IntOf(own[name]) ?? 0, number, IntOf(origin?[name]));
                    }

                    break;
                case FieldKind.LongMask:
                    if (LongOf(other[name]) is { } bits && (bits & ~(LongOf(own[name]) ?? 0UL)) != 0) {
                        plan.Longs.Add(new KeyValuePair<string, ulong>(name, bits));
                    }

                    break;
                case FieldKind.Float:
                    if (FloatOf(other[name]) is { } value && Changed(own[name], property.Value, origin?[name])) {
                        plan.Floats.Add(new KeyValuePair<string, float>(name, value));
                    }

                    break;
                case FieldKind.Text:
                    if (TextOf(property.Value) is { } text && Changed(own[name], property.Value, origin?[name])) {
                        plan.Texts.Add(new KeyValuePair<string, string>(name, text));
                    }

                    break;
                case FieldKind.Set:
                    if (property.Value is JArray list && (!rules.IsMapList(name) || rules.SharedMap)) {
                        var known = new HashSet<string>(StringComparer.Ordinal);
                        AddTexts(known, own[name]);
                        // Lo que ya estaba en la base y aquí no, se quitó aquí
                        AddTexts(known, origin?[name]);
                        foreach (var entry in list) {
                            if (TextOf(entry) is { Length: > 0 } added && known.Add(added)) {
                                plan.SetAdds.Add(new KeyValuePair<string, string>(name, added));
                            }
                        }
                    }

                    break;
                case FieldKind.Data:
                    if (property.Value.Type != JTokenType.Null && !JToken.DeepEquals(property.Value, origin?[name]) &&
                        !JToken.DeepEquals(property.Value, own[name])) {
                        plan.Data.Add(new DataChange(name, property.Value, origin?[name]));
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Si entra el valor del otro en un dato sin orden (un texto, una posición): solo si aquí no cambió desde la base. Sin
    /// base, solo si aquí está vacío.
    /// </summary>
    private static bool Changed(JToken own, JToken other, JToken origin) {
        if (JToken.DeepEquals(own, other)) {
            return false;
        }

        return origin != null
            ? JToken.DeepEquals(own, origin)
            : own == null || own.Type == JTokenType.Null || own is JValue { Value: "" } || FloatOf(own) is 0f;
    }

    private static void PlanInt(MergePlan plan, string name, FieldKind kind, int own, int other, int? origin) {
        if (own == other || origin == other) {
            return;
        }

        int result;
        if (kind == FieldKind.Mask) {
            result = own | other;
        } else if (kind == FieldKind.Counter) {
            result = plan.Exact && origin is { } start ? Clamp((long) own + Math.Max(0, other - start)) : Math.Max(own, other);
        } else {
            result = MergeInt(own, other, origin, IsWavering(name) || IsPlace(name));
        }

        if (result != own) {
            plan.Ints.Add(new IntChange(name, own, result, kind));
        }
    }

    /// <summary>Un número que cambió en las dos ramas: el que más avanzó. Con <paramref name="place"/> se queda el de aquí.</summary>
    private static int MergeInt(int own, int other, int? origin, bool place) {
        if (origin is not { } before) {
            return place ? own : Math.Max(own, other);
        }

        if (own == before) {
            return other;
        }

        if (other == before || place) {
            return own;
        }

        return own > before && other > before ? Math.Max(own, other)
            : own < before && other < before ? Math.Min(own, other)
            : own;
    }

    private static int Clamp(long value) => (int) Math.Max(0L, Math.Min(int.MaxValue, value));

    private static void PlanScene(MergePlan plan, JObject own, JObject other, JObject origin, MergeRules rules) {
        // Lo activado aquí, y lo que ya lo estaba en la base
        var active = new HashSet<string>(StringComparer.Ordinal);
        foreach (var source in new[] { own, origin }) {
            foreach (var (scene, id, value) in Items(source, "persistentBools")) {
                if (BoolOf(value) == true) {
                    active.Add(Key(scene, id));
                }
            }
        }

        foreach (var (scene, id, value) in Items(other, "persistentBools")) {
            if (plan.Count <= MaxChanges && BoolOf(value) == true && !rules.IsIndividualItem(scene, id) && active.Add(Key(scene, id))) {
                plan.SceneBools.Add((scene, id));
            }
        }

        var ownInts = Numbers(own);
        var originInts = Numbers(origin);
        foreach (var (scene, id, token) in Items(other, "persistentInts")) {
            if (plan.Count > MaxChanges || IntOf(token) is not { } value || rules.IsIndividualItem(scene, id)) {
                continue;
            }

            // No se sabe hacia dónde van (suben o bajan): entra el que este mundo no tiene o no cambió desde la base
            var key = Key(scene, id);
            var inOrigin = originInts.TryGetValue(key, out var before);
            if (!ownInts.TryGetValue(key, out var now) ? !inOrigin || before != value : inOrigin && now == before && value != now) {
                ownInts[key] = value;
                plan.SceneInts.Add((scene, id, value));
            }
        }
    }

    private static Dictionary<string, int> Numbers(JObject scenes) {
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (scene, id, token) in Items(scenes, "persistentInts")) {
            if (IntOf(token) is { } value) {
                numbers[Key(scene, id)] = value;
            }
        }

        return numbers;
    }

    private static IEnumerable<(string Scene, string Id, JToken Value)> Items(JObject scenes, string name) {
        if (scenes?[name]?["serializedList"] is not JArray array) {
            yield break;
        }

        foreach (var token in array) {
            if (token is JObject item && BoolOf(item["IsSemiPersistent"]) != true &&
                TextOf(item["SceneName"]) is { Length: > 0 } scene && TextOf(item["ID"]) is { Length: > 0 } id) {
                yield return (scene, id, item["Value"]);
            }
        }
    }

    // =====================================================================================================
    // Datos con clase
    // =====================================================================================================

    private const int MaxDepth = 12;

    /// <summary>Lista de la caravana: en qué orden llegó cada pulga (-1 si aún no).</summary>
    private const string FleaOrder = "FleasCollectedTargetOrder";

    /// <summary>
    /// Junta un dato con clase (<paramref name="name"/> es su campo): por partes si las dos ramas lo cambiaron. Devuelve uno
    /// nuevo o el mismo <paramref name="own"/> si no entra nada; no modifica ninguno.
    /// </summary>
    /// <param name="skip">Entradas con nombre que no se tocan (las misiones de cada jugador).</param>
    public static JToken MergeField(string name, JToken own, JToken other, JToken origin, bool exact, Func<string, bool> skip = null) {
        if (name == FleaOrder && own is JArray ownOrder && other is JArray otherOrder) {
            return MergeFleas(ownOrder, otherOrder);
        }

        if (name == "CrawbellCurrency" && exact && own is JArray ownSums && other is JArray otherSums && origin is JArray originSums &&
            ownSums.Count == otherSums.Count && ownSums.Count == originSums.Count) {
            // Rosarios y fragmentos de la campana de la casa: lo que sumó o sacó cada grupo
            return new JArray(ownSums.Select((token, i) => (object) (IntOf(token) is { } mine && IntOf(otherSums[i]) is { } theirs &&
                                                                    IntOf(originSums[i]) is { } start
                ? Clamp((long) mine + theirs - start)
                : token)).ToArray());
        }

        return MergeValue(own, other, origin, skip, 0);
    }

    /// <summary>
    /// Las pulgas que cada grupo llevó a la caravana: las que solo llevó el otro van detrás, en el orden en que él las llevó.
    /// </summary>
    private static JToken MergeFleas(JArray own, JArray other) {
        if (own.Count != other.Count) {
            return own;
        }

        var added = Enumerable.Range(0, own.Count)
            .Where(i => IntOf(own[i]) is < 0 && IntOf(other[i]) is >= 0)
            .OrderBy(i => IntOf(other[i])).ToList();
        if (added.Count == 0) {
            return own;
        }

        var result = (JArray) own.DeepClone();
        var next = own.Select(t => IntOf(t) ?? -1).DefaultIfEmpty(-1).Max() + 1;
        foreach (var i in added) {
            result[i] = next++;
        }

        return result;
    }

    private static JToken MergeValue(JToken own, JToken other, JToken origin, Func<string, bool> skip, int depth) {
        if (other == null || other.Type == JTokenType.Null || JToken.DeepEquals(own, other) || JToken.DeepEquals(other, origin) ||
            depth > MaxDepth) {
            return own;
        }

        if (own is JObject ownObject && other is JObject otherObject) {
            var result = new JObject(ownObject);
            foreach (var property in otherObject.Properties()) {
                // Solo lo que este juego conoce: los campos salen del objeto de aquí
                if (ownObject.ContainsKey(property.Name)) {
                    result[property.Name] = MergeValue(ownObject[property.Name], property.Value, origin?[property.Name], skip, depth + 1);
                }
            }

            FixQuest(result);
            return result;
        }

        if (own is JArray ownArray && other is JArray otherArray) {
            return MergeArray(ownArray, otherArray, origin as JArray, skip, depth);
        }

        if (own == null || own.Type == JTokenType.Null) {
            return origin == null || origin.Type == JTokenType.Null ? other : own;
        }

        if (own.Type != other.Type) {
            return own;
        }

        if (BoolOf(own) is { } ownFlag && BoolOf(other) is { } otherFlag) {
            return BoolOf(origin) == null ? new JValue(ownFlag || otherFlag) : new JValue(otherFlag);
        }

        if (IntOf(own) is { } ownNumber && IntOf(other) is { } otherNumber) {
            return new JValue(MergeInt(ownNumber, otherNumber, IntOf(origin), place: false));
        }

        return JToken.DeepEquals(own, origin) ? other : own;
    }

    private static JToken MergeArray(JArray own, JArray other, JArray origin, Func<string, bool> skip, int depth) {
        // Listas de entradas con nombre (misiones, rumores, recuerdos...): entrada por entrada
        if (own.Concat(other).All(t => NameOf(t) != null)) {
            var originByName = ByName(origin);
            var otherByName = ByName(other);
            var result = new JArray();
            var had = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in own) {
                var name = NameOf(entry);
                had.Add(name);
                result.Add(skip?.Invoke(name) != true && otherByName.TryGetValue(name, out var theirs)
                    ? MergeValue(entry, theirs, originByName.TryGetValue(name, out var before) ? before : null, skip, depth + 1)
                    : entry.DeepClone());
            }

            foreach (var entry in other) {
                var name = NameOf(entry);
                // Una que ya estaba en la base y aquí no, se quitó aquí
                if (skip?.Invoke(name) != true && !originByName.ContainsKey(name) && had.Add(name)) {
                    result.Add(entry.DeepClone());
                }
            }

            return result;
        }

        return origin != null && JToken.DeepEquals(own, origin) ? other : own;
    }

    /// <summary>Una misión terminada también se aceptó y se terminó alguna vez, venga cada cosa de la rama que venga.</summary>
    private static void FixQuest(JObject data) {
        if (BoolOf(data["IsCompleted"]) == true && data["IsAccepted"] != null && data["WasEverCompleted"] != null) {
            data["IsAccepted"] = true;
            data["WasEverCompleted"] = true;
        }
    }

    private static Dictionary<string, JToken> ByName(JArray list) {
        var byName = new Dictionary<string, JToken>(StringComparer.Ordinal);
        foreach (var entry in list ?? new JArray()) {
            if (NameOf(entry) is { } name) {
                byName[name] = entry;
            }
        }

        return byName;
    }

    private static string NameOf(JToken entry) =>
        entry is JObject json ? TextOf(json["Name"]) ?? TextOf(json["SceneName"]) : null;

    // =====================================================================================================
    // Lectura con tipo
    // =====================================================================================================

    private static bool? BoolOf(JToken token) => token is JValue { Type: JTokenType.Boolean } value ? (bool) value : null;

    private static int? IntOf(JToken token) =>
        token is JValue { Type: JTokenType.Integer, Value: long number and >= int.MinValue and <= int.MaxValue } ? (int) number
        : token is JValue { Type: JTokenType.Integer, Value: int small } ? small
        : null;

    /// <summary>Una máscara de 64 bits: las que usan el bit más alto llegan como entero grande.</summary>
    private static ulong? LongOf(JToken token) =>
        token is JValue { Type: JTokenType.Integer } value &&
        ulong.TryParse(Convert.ToString(value.Value, CultureInfo.InvariantCulture), NumberStyles.None, CultureInfo.InvariantCulture, out var bits)
            ? bits
            : null;

    private static float? FloatOf(JToken token) {
        if (token is not JValue { Type: JTokenType.Float or JTokenType.Integer } value) {
            return null;
        }

        var number = Convert.ToDouble(value.Value, CultureInfo.InvariantCulture);
        return number is > -1e7 and < 1e7 ? (float) number : null;
    }

    private static string TextOf(JToken token) =>
        token is JValue { Type: JTokenType.String } value && ((string) value).Length <= MaxTextLength ? (string) value : null;

    private static void AddTexts(HashSet<string> known, JToken token) {
        if (token is JArray list) {
            foreach (var entry in list) {
                if (TextOf(entry) is { } text) {
                    known.Add(text);
                }
            }
        }
    }

    /// <summary>Segundos jugados de un personaje guardado (0 si no los lleva).</summary>
    public static double PlayTime(JObject character) => FloatOf(character?["playTime"]) ?? 0f;

    /// <summary>El personaje más jugado; con el mismo tiempo, el primero (el que ya se tenía).</summary>
    public static JObject MostPlayed(JObject kept, JObject other) =>
        kept == null ? other : other != null && PlayTime(other) > PlayTime(kept) ? other : kept;
}
