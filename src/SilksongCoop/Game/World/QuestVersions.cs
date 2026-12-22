using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using SilksongCoop.Util;

namespace SilksongCoop.Game.World;

/// <summary>
/// Cuántas veces cambió en esta sesión el estado (aceptada, terminada) de cada misión del grupo. Sin esto, la unión de
/// <see cref="QuestMerge"/> no distingue un deseo vuelto a aceptar (aceptado, sin terminar) de la copia vieja del otro PC
/// (terminado): el O lo dejaba terminado y la segunda vuelta no se podía hacer. Cada PC sube el número de las misiones que
/// cambian aquí y lo manda con la lista; al unir gana el estado con el número más alto, y con el mismo número se une como
/// antes (dos que terminan a la vez cosas distintas no se pisan). Al recibir, cada PC se queda con el mayor.
/// <para>Solo vive en la sesión: al empezar todos están en 0. A quien entra después se le mandan con el mundo
/// (<see cref="SharedProgress.SendQuestVersions"/>): si empezaba en 0, su primera entrega de un deseo que el grupo ya había
/// cambiado perdía contra el número del anfitrión y se deshacía.</para>
/// </summary>
internal static class QuestVersions {
    /// <summary>Clave que se añade al JSON de misiones que se envía (el juego no la conoce: se quita antes de ponerlo).</summary>
    public const string Key = "coopVersions";

    /// <summary>Tope de misiones con número (hay unas 200 en el juego) y del número en sí: lo que llega se valida.</summary>
    private const int MaxEntries = 1024;

    private const int MaxVersion = 1_000_000;

    private static readonly Dictionary<string, int> Versions = new(StringComparer.Ordinal);

    public static void Reset() {
        Versions.Clear();
        _last = null;
    }

    /// <summary>Si alguna misión cambió en esta sesión.</summary>
    public static bool Any => Versions.Count > 0;

    public static int Of(string name) => name != null && Versions.TryGetValue(name, out var version) ? version : 0;

    /// <summary>Estado de cada misión la última vez que se miró (lo enviado o lo recibido y puesto); null hasta la primera.</summary>
    private static Dictionary<string, int> _last;

    /// <summary>
    /// Sube el número de cada misión cuyo estado en <paramref name="after"/> (las misiones de este PC ahora) cambió desde la
    /// última vez. La primera vez se compara con <paramref name="before"/> (el JSON que se tenía). Dice si alguna cambió.
    /// </summary>
    public static bool NoteLocal(string before, JToken after) {
        var changed = false;
        if (after == null) {
            return false;
        }

        try {
            var old = _last ?? (string.IsNullOrEmpty(before) ? null : States(JToken.Parse(before)));
            var now = States(after);
            if (old != null) {
                foreach (var pair in now) {
                    old.TryGetValue(pair.Key, out var was);
                    if (was == pair.Value || (Versions.Count >= MaxEntries && !Versions.ContainsKey(pair.Key))) {
                        continue;
                    }

                    var version = Math.Min(MaxVersion, Of(pair.Key) + 1);
                    Versions[pair.Key] = version;
                    changed = true;
                    Log.Info($"Misión «{pair.Key}» cambió aquí ({Describe(was)} → {Describe(pair.Value)}): versión {version}");
                }
            }

            _last = now;
        } catch (Exception e) {
            Log.Warn($"Versiones de misiones: {e.GetType().Name}: {e.Message}");
        }

        return changed;
    }

    /// <summary>Lo que se acaba de poner (recibido y unido): la base para ver qué cambia aquí después, sin subir nada.</summary>
    public static void Remember(JToken token) {
        if (token != null) {
            _last = States(token);
        }
    }

    /// <summary>El JSON de misiones con los números de esta sesión añadidos (igual si no hay ninguno).</summary>
    public static string Attach(string json) {
        if (Versions.Count == 0 || string.IsNullOrEmpty(json)) {
            return json;
        }

        try {
            if (JToken.Parse(json) is not JObject obj) {
                return json;
            }

            var versions = new JObject();
            foreach (var pair in Versions) {
                versions[pair.Key] = pair.Value;
            }

            obj[Key] = versions;
            return obj.ToString(Newtonsoft.Json.Formatting.None);
        } catch (Exception e) {
            Log.Warn($"Versiones de misiones al enviar: {e.GetType().Name}: {e.Message}");
            return json;
        }
    }

    /// <summary>Quita los números de un JSON recibido y los devuelve validados (vacío si no trae).</summary>
    public static Dictionary<string, int> Detach(JToken token) {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (token is not JObject obj || obj[Key] is not { } raw) {
            return result;
        }

        obj.Remove(Key);
        if (raw is not JObject versions) {
            return result;
        }

        foreach (var property in versions.Properties()) {
            if (result.Count >= MaxEntries) {
                break;
            }

            if (property.Name.Length is > 0 and <= 200 && property.Value.Type == JTokenType.Integer) {
                var value = property.Value.Value<long>();
                if (value > 0) {
                    result[property.Name] = (int) Math.Min(MaxVersion, value);
                }
            }
        }

        return result;
    }

    /// <summary>Tras unir, cada misión se queda con el número mayor de los dos.</summary>
    public static void Adopt(Dictionary<string, int> incoming) {
        foreach (var pair in incoming) {
            if (pair.Value > Of(pair.Key) && (Versions.Count < MaxEntries || Versions.ContainsKey(pair.Key))) {
                Versions[pair.Key] = pair.Value;
            }
        }
    }

    /// <summary>Estado de cada misión: bit 0 aceptada, bit 1 terminada.</summary>
    private static Dictionary<string, int> States(JToken token) {
        var states = new Dictionary<string, int>(StringComparer.Ordinal);
        if (token?["savedData"] is not JArray list) {
            return states;
        }

        foreach (var entry in list) {
            if (entry?["Name"]?.Type != JTokenType.String || entry["Data"] is not JObject data) {
                continue;
            }

            var state = (Flag(data, "IsAccepted") ? 1 : 0) | (Flag(data, "IsCompleted") ? 2 : 0);
            states[(string) entry["Name"]] = state;
        }

        return states;
    }

    private static bool Flag(JObject data, string key) => data[key]?.Type == JTokenType.Boolean && (bool) data[key];

    private static string Describe(int state) => (state & 2) != 0 ? "terminada" : (state & 1) != 0 ? "aceptada" : "sin empezar";
}
