using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace SilksongCoop.Game.World;

/// <summary>
/// La copia de un mundo que viaja entre PC (JSON en gzip): su ficha, su partida tal como está guardada y los personajes de
/// los invitados. Las claves de personaje nunca viajan: cada uno va con el resumen de la suya (<c>h-&lt;resumen&gt;</c>, ver
/// <see cref="KeyHash"/>). La ficha va delante, para poder mirarla (<see cref="Peek"/>) sin leer la partida. Sin Unity ni el
/// juego, para probarlo fuera de él; lo que llega de otro PC se comprueba entero en <see cref="Unpack"/>.
/// </summary>
internal sealed class WorldCopyPacket {
    /// <summary>Versión del formato: con otra, el mensaje se rechaza.</summary>
    public const int Format = 1;

    /// <summary>Personajes de invitados que puede llevar una copia.</summary>
    public const int MaxPlayers = 24;

    /// <summary>Tamaño máximo de un personaje, en texto.</summary>
    public const int MaxCharacterChars = 1024 * 1024;

    /// <summary>Tamaño máximo de la copia, comprimida.</summary>
    public const int MaxCompressedBytes = 16 * 1024 * 1024;

    /// <summary>Tope del texto descomprimido.</summary>
    public const int MaxChars = 64 * 1024 * 1024;

    public const int MaxNameLength = 40;
    public const int MaxModes = 2;

    private const int MaxAreaLength = 64;
    private const int MaxLocks = 1024;
    private const int MaxLockLength = 512;
    private const int MaxOptions = 64;
    private const int MaxOptionLength = 64;

    /// <summary>Prefijo de los archivos de personaje cuyo nombre es el resumen de la clave.</summary>
    public const string HashedPrefix = "h-";

    private const string HashSalt = "silksongcoop-player:";

    /// <summary>Identificador del mundo: el mismo en todas sus copias.</summary>
    public string Uid;

    public string Name = string.Empty;
    public int Mode;
    public float PlayTime;
    public string Area = string.Empty;
    public DateTime LastSaved;

    /// <summary>Qué guardados contiene, por PC (ver <see cref="WorldClock"/>).</summary>
    public Dictionary<string, long> Clock = new(StringComparer.Ordinal);

    /// <summary>Resumen de la clave de quien tiene su personaje dentro de la partida (el anfitrión), y su nombre.</summary>
    public string OwnerKeyHash;

    public string OwnerName = string.Empty;

    /// <summary>Ajustes del anfitrión para el mundo, por su clave.</summary>
    public Dictionary<string, int> HostOptions = new(StringComparer.Ordinal);

    /// <summary>Cerraduras ya abiertas del mundo (sala y ruta).</summary>
    public List<string> Locks = new();

    /// <summary>La partida del mundo, en texto.</summary>
    public string WorldJson;

    /// <summary>
    /// Solo en la copia que un invitado manda para juntarla: la partida de la que salió su rama y sus guardados (null si no
    /// la tiene).
    /// </summary>
    public string BaseJson;

    public Dictionary<string, long> BaseClock;

    /// <summary>Personajes de los invitados, con el nombre <c>h-&lt;resumen&gt;</c> (nunca una clave).</summary>
    public readonly Dictionary<string, JObject> Players = new(StringComparer.Ordinal);

    /// <summary>
    /// Resumen de la clave de un jugador: los 32 primeros caracteres hexadecimales del SHA-256. Con él, quien hostea una copia
    /// reconoce a cada invitado sin conocer su clave.
    /// </summary>
    public static string KeyHash(string key) {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(HashSalt + key));
        var text = new StringBuilder(32);
        for (var i = 0; i < 16; i++) {
            text.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
        }

        return text.ToString();
    }

    /// <summary>Solo 32 hexadecimales en minúscula: se usa en nombres de archivo, nada más puede entrar.</summary>
    public static bool IsHash(string text) {
        if (text == null || text.Length != 32) {
            return false;
        }

        foreach (var c in text) {
            if (!(c is >= '0' and <= '9' or >= 'a' and <= 'f')) {
                return false;
            }
        }

        return true;
    }

    /// <summary>Si es <c>h-</c> y un resumen válido (el nombre de un personaje guardado por su resumen).</summary>
    public static bool IsHashedName(string name) =>
        name != null && name.StartsWith(HashedPrefix, StringComparison.Ordinal) && IsHash(name.Substring(HashedPrefix.Length));

    public static string HashedName(string hash) => HashedPrefix + hash;

    /// <summary>Texto sin caracteres de control, recortado y con un máximo (nombres que llegan de otro PC).</summary>
    public static string CleanText(string text, int max) =>
        new string((text ?? string.Empty).Where(c => !char.IsControl(c)).Take(max).ToArray()).Trim();

    /// <summary>El mensaje listo para enviar. Se escribe directo al compresor, sin armar antes el texto entero.</summary>
    public byte[] Pack() {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionMode.Compress))
        using (var text = new StreamWriter(gzip, new UTF8Encoding(false)))
        using (var json = new JsonTextWriter(text) { Formatting = Formatting.None }) {
            json.WriteStartObject();
            Write(json, "format", Format);
            Write(json, "uid", Uid);
            Write(json, "name", Name);
            Write(json, "mode", Mode);
            Write(json, "playTime", PlayTime);
            Write(json, "area", Area);
            Write(json, "lastSaved", LastSaved.ToString("o", CultureInfo.InvariantCulture));
            json.WritePropertyName("clock");
            WorldClock.ToJson(Clock).WriteTo(json);
            Write(json, "ownerKeyHash", OwnerKeyHash);
            Write(json, "ownerName", OwnerName);
            json.WritePropertyName("options");
            json.WriteStartObject();
            foreach (var pair in HostOptions) {
                Write(json, pair.Key, pair.Value);
            }

            json.WriteEndObject();
            json.WritePropertyName("locks");
            json.WriteStartArray();
            foreach (var entry in Locks) {
                json.WriteValue(entry);
            }

            json.WriteEndArray();
            // Desde aquí, lo que Peek no lee
            Write(json, "world", WorldJson);
            if (BaseJson != null) {
                Write(json, "base", BaseJson);
                json.WritePropertyName("baseClock");
                WorldClock.ToJson(BaseClock).WriteTo(json);
            }

            json.WritePropertyName("players");
            json.WriteStartObject();
            foreach (var pair in Players) {
                json.WritePropertyName(pair.Key);
                pair.Value.WriteTo(json);
            }

            json.WriteEndObject();
            json.WriteEndObject();
        }

        return output.ToArray();
    }

    private static void Write(JsonWriter json, string name, object value) {
        json.WritePropertyName(name);
        json.WriteValue(value);
    }

    /// <summary>
    /// Solo la ficha de una copia recibida, sin leer su partida ni sus personajes: para saber de qué mundo es y si trae algo
    /// nuevo. Comprueba lo que lee como <see cref="Unpack"/>.
    /// </summary>
    public static WorldCopyPacket Peek(byte[] data) => Read(data, header: true, null);

    /// <summary>
    /// Descomprime y comprueba una copia recibida de otro PC: tamaños, formato, nombres y que cada personaje se pueda leer
    /// (con <paramref name="sanitize"/>, que deja solo los campos válidos). Lanza <see cref="InvalidDataException"/> con el
    /// motivo si algo no cuadra. La partida solo se comprueba aquí como texto: que se pueda leer lo comprueba quien la usa.
    /// </summary>
    public static WorldCopyPacket Unpack(byte[] data, Func<JObject, JObject> sanitize) => Read(data, header: false, sanitize);

    private static WorldCopyPacket Read(byte[] data, bool header, Func<JObject, JObject> sanitize) {
        if (data == null || data.Length == 0 || data.Length > MaxCompressedBytes) {
            throw new InvalidDataException("tamaño comprimido no válido");
        }

        try {
            using var gzip = new GZipStream(new MemoryStream(data, writable: false), CompressionMode.Decompress);
            using var text = new CappedReader(new StreamReader(gzip, Encoding.UTF8), MaxChars);
            // Sin convertir textos que parezcan fechas (un nombre de mundo no puede volverse otro tipo)
            using var reader = new JsonTextReader(text) { DateParseHandling = DateParseHandling.None, MaxDepth = 64 };
            return Read(reader, header, sanitize);
        } catch (InvalidDataException) {
            throw;
        } catch (Exception e) when (e is JsonException or IOException or ArgumentException or OverflowException or FormatException) {
            throw new InvalidDataException("no se puede leer: " + e.Message);
        }
    }

    private static WorldCopyPacket Read(JsonReader reader, bool header, Func<JObject, JObject> sanitize) {
        if (!reader.Read() || reader.TokenType != JsonToken.StartObject) {
            throw new InvalidDataException("no es una copia de un mundo");
        }

        var packet = new WorldCopyPacket();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (reader.Read() && reader.TokenType == JsonToken.PropertyName) {
            var name = (string) reader.Value;
            if (!seen.Add(name)) {
                throw new InvalidDataException("dato repetido");
            }

            if (header && name == "world") {
                break;
            }

            reader.Read();
            switch (name) {
                case "format":
                    if (Integer(reader, name) != Format) {
                        throw new InvalidDataException("formato desconocido");
                    }

                    break;
                case "uid":
                    packet.Uid = Text(reader, name);
                    break;
                case "name":
                    packet.Name = CleanText(Text(reader, name), MaxNameLength);
                    break;
                case "mode":
                    var mode = Integer(reader, name);
                    packet.Mode = mode is >= 0 and < MaxModes ? (int) mode : throw new InvalidDataException("modo no válido");
                    break;
                case "playTime":
                    packet.PlayTime = Seconds(reader);
                    break;
                case "area":
                    packet.Area = CleanText(Text(reader, name), MaxAreaLength);
                    break;
                case "lastSaved":
                    packet.LastSaved = DateTime.TryParse(Text(reader, name), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
                        ? date
                        : throw new InvalidDataException("fecha no válida");
                    break;
                case "clock":
                    packet.Clock = WorldClock.FromJson(JToken.ReadFrom(reader)) ?? throw new InvalidDataException("guardados no válidos");
                    break;
                case "ownerKeyHash":
                    packet.OwnerKeyHash = reader.TokenType == JsonToken.Null ? null : Text(reader, name);
                    break;
                case "ownerName":
                    packet.OwnerName = reader.TokenType == JsonToken.Null ? string.Empty : CleanText(Text(reader, name), MaxNameLength);
                    break;
                case "options":
                    packet.HostOptions = Options(JToken.ReadFrom(reader));
                    break;
                case "locks":
                    packet.Locks = CleanLocks(JToken.ReadFrom(reader));
                    break;
                case "world":
                    packet.WorldJson = Text(reader, name);
                    break;
                case "base":
                    packet.BaseJson = Text(reader, name);
                    break;
                case "baseClock":
                    packet.BaseClock = WorldClock.FromJson(JToken.ReadFrom(reader)) ??
                                       throw new InvalidDataException("guardados de la base no válidos");
                    break;
                case "players":
                    ReadPlayers(packet, reader, sanitize);
                    break;
                default:
                    // Un dato de una versión posterior con el mismo formato: no se usa
                    reader.Skip();
                    break;
            }
        }

        if (!seen.Contains("format") || !IsHash(packet.Uid)) {
            throw new InvalidDataException("identificador del mundo no válido");
        }

        if (packet.OwnerKeyHash != null && !IsHash(packet.OwnerKeyHash)) {
            throw new InvalidDataException("resumen del dueño no válido");
        }

        if (!header && (string.IsNullOrEmpty(packet.WorldJson) || !seen.Contains("players"))) {
            throw new InvalidDataException("copia incompleta");
        }

        if (packet.BaseJson != null && packet.BaseClock == null) {
            throw new InvalidDataException("base sin sus guardados");
        }

        return packet;
    }

    private static void ReadPlayers(WorldCopyPacket packet, JsonReader reader, Func<JObject, JObject> sanitize) {
        if (reader.TokenType != JsonToken.StartObject) {
            throw new InvalidDataException("sin lista de personajes");
        }

        while (reader.Read() && reader.TokenType == JsonToken.PropertyName) {
            var name = (string) reader.Value;
            // Nunca una clave cruda ni un nombre de archivo raro: solo «h-» y el resumen
            if (!IsHashedName(name)) {
                throw new InvalidDataException("nombre de personaje no válido");
            }

            if (packet.Players.Count >= MaxPlayers) {
                throw new InvalidDataException("demasiados personajes");
            }

            reader.Read();
            if (reader.TokenType != JsonToken.StartObject) {
                throw new InvalidDataException("personaje no válido");
            }

            var character = JObject.Load(reader);
            packet.Players[name] = (sanitize == null ? character : sanitize(character)) ??
                                   throw new InvalidDataException("personaje no válido");
        }
    }

    private static Dictionary<string, int> Options(JToken token) {
        var options = new Dictionary<string, int>(StringComparer.Ordinal);
        if (token is not JObject json || json.Count > MaxOptions) {
            throw new InvalidDataException("ajustes no válidos");
        }

        foreach (var property in json.Properties()) {
            // El valor lo vuelve a comprobar HostSettings al usarlo: aquí solo que sea un número pequeño con nombre normal
            if (property.Name.Length is > 0 and <= MaxOptionLength && property.Name.All(char.IsLetterOrDigit) &&
                property.Value is JValue { Type: JTokenType.Integer, Value: long value and >= 0 and < 256 }) {
                options[property.Name] = (int) value;
            }
        }

        return options;
    }

    /// <summary>Las cerraduras de una lista (o de los nombres de un objeto), sin las que no son un texto normal.</summary>
    public static List<string> CleanLocks(JToken token) {
        var names = token switch {
            JArray array => array.Where(t => t.Type == JTokenType.String).Select(t => (string) t),
            JObject json => json.Properties().Select(p => p.Name),
            _ => Enumerable.Empty<string>()
        };
        return names.Where(n => n.Length is > 0 and <= MaxLockLength && n.IndexOf('|') > 0 && !n.Any(char.IsControl))
            .Distinct(StringComparer.Ordinal).Take(MaxLocks).ToList();
    }

    private static string Text(JsonReader reader, string name) =>
        reader.TokenType == JsonToken.String ? (string) reader.Value : throw new InvalidDataException(name + " no válido");

    private static long Integer(JsonReader reader, string name) =>
        reader.TokenType == JsonToken.Integer && reader.Value is long value ? value : throw new InvalidDataException(name + " no válido");

    private static float Seconds(JsonReader reader) {
        if (reader.TokenType is not (JsonToken.Float or JsonToken.Integer)) {
            throw new InvalidDataException("tiempo de juego no válido");
        }

        var seconds = Convert.ToDouble(reader.Value, CultureInfo.InvariantCulture);
        return seconds is >= 0 and <= 1e9 ? (float) seconds : throw new InvalidDataException("tiempo de juego fuera de rango");
    }

    /// <summary>Lee con tope: unos pocos KB comprimidos no pueden convertirse en gigas.</summary>
    private sealed class CappedReader : TextReader {
        private readonly TextReader _inner;
        private long _left;

        public CappedReader(TextReader inner, long max) {
            _inner = inner;
            _left = max;
        }

        public override int Read(char[] buffer, int index, int count) {
            var read = _inner.Read(buffer, index, count);
            _left -= read;
            return _left >= 0 ? read : throw new InvalidDataException("demasiado grande al descomprimir");
        }

        public override int Read() {
            var c = _inner.Read();
            return c < 0 || --_left >= 0 ? c : throw new InvalidDataException("demasiado grande al descomprimir");
        }

        public override int Peek() => _inner.Peek();

        protected override void Dispose(bool disposing) {
            if (disposing) {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
