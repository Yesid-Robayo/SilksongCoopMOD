using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SilksongCoop.Util;

namespace SilksongCoop.Game.World;

/// <summary>
/// Copias de un mundo entre PC (ver <see cref="WorldCopyPacket"/>): armar la que se envía y guardar la que llegó. Se llaman
/// desde otro hilo: solo archivos y datos.
/// </summary>
internal static partial class WorldStore {
    /// <summary>La partida de la que salió la rama de este PC. No es <c>.json</c>: no entra en las copias de seguridad.</summary>
    private const string BaseFile = "base.snapshot";

    /// <summary>Resumen de la clave de este PC (la clave se crea una vez y no cambia mientras se juega).</summary>
    public static string OwnKeyHash() {
        var key = Settings.Current.PlayerKey;
        if (_ownHash.Key != key) {
            _ownHash = (key, WorldCopyPacket.KeyHash(key ?? string.Empty));
        }

        return _ownHash.Hash;
    }

    private static (string Key, string Hash) _ownHash;

    /// <summary>Si es el nombre de un personaje de <c>players/</c>: una clave, o <c>h-</c> y su resumen.</summary>
    internal static bool IsCharacterName(string name) => CharacterKey.IsValid(name) || WorldCopyPacket.IsHashedName(name);

    /// <summary>El resumen de la clave de quien tiene su personaje dentro de la partida; null si no se sabe.</summary>
    internal static string OwnerHashOf(CoopWorldInfo info) =>
        CharacterKey.IsValid(info.OwnerKey) ? WorldCopyPacket.KeyHash(info.OwnerKey)
        : WorldCopyPacket.IsHash(info.OwnerKeyHash) ? info.OwnerKeyHash
        : null;

    // =====================================================================================================
    // Personajes por el resumen de su clave
    // =====================================================================================================

    /// <summary>Los archivos del mismo jugador guardados de la otra forma (con su clave o con su resumen).</summary>
    private static List<string> TwinsOf(string players, string name) {
        if (CharacterKey.IsValid(name)) {
            var hashed = Path.Combine(players, WorldCopyPacket.HashedName(WorldCopyPacket.KeyHash(name)) + ".json");
            return File.Exists(hashed) ? new List<string> { hashed } : new List<string>();
        }

        if (!WorldCopyPacket.IsHashedName(name) || !Directory.Exists(players)) {
            return new List<string>();
        }

        return Directory.GetFiles(players, "*.json")
            .Where(f => Path.GetFileNameWithoutExtension(f) is var key && CharacterKey.IsValid(key) &&
                        WorldCopyPacket.HashedName(WorldCopyPacket.KeyHash(key)) == name)
            .ToList();
    }

    private static void DeleteWithCopies(string path) {
        foreach (var file in new[] { path, path + ".bak", path + ".tmp" }) {
            if (File.Exists(file)) {
                File.Delete(file);
            }
        }
    }

    /// <summary>Con qué nombre está (o debe estar) el personaje de un jugador del que solo se sabe el resumen de su clave.</summary>
    internal static string CharacterNameOf(string worldId, string hash) {
        var name = WorldCopyPacket.HashedName(hash);
        var dir = WorldDir(worldId);
        var raw = dir == null ? null : TwinsOf(Path.Combine(dir, PlayersFolder), name).FirstOrDefault();
        return raw == null ? name : Path.GetFileNameWithoutExtension(raw);
    }

    /// <summary>
    /// Escribe un personaje sin pasar por lo que <see cref="SaveCharacter"/> recuerda de la sesión: solo en el menú, para lo
    /// que llegó de otro PC, desde otro hilo.
    /// </summary>
    private static void WriteCharacter(string worldId, string name, JObject character) {
        var path = CharacterPath(worldId, name) ?? throw new InvalidOperationException("Id o clave no válidos");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var text = new JObject(character) { [FormatProperty] = CurrentFormat };
        SafeFile.Write(path, text.ToString(Formatting.None));
    }

    /// <summary>
    /// Un personaje que llega de otro PC: solo los campos válidos, y el nombre (que <see cref="CharacterData.Sanitize"/> quita)
    /// recortado.
    /// </summary>
    internal static JObject CleanCopied(JObject character) {
        if (IsNewer(character)) {
            throw new InvalidDataException("un personaje es de una versión más nueva del mod");
        }

        return Named(CharacterData.Sanitize(character), SavedName(character));
    }

    internal static JObject Named(JObject character, string name) {
        character.Remove(NameProperty);
        var clean = CleanName(name);
        if (clean.Length > 0) {
            character[NameProperty] = clean;
        }

        return character;
    }

    /// <summary>El personaje que va dentro de una partida, ya limpio y con su nombre; null si no lo lleva.</summary>
    internal static JObject CharacterInside(JObject worldJson, string name) {
        var inside = CharacterData.ExtractFromSave(worldJson);
        return inside == null ? null : Named(CharacterData.Sanitize(inside), name);
    }

    // =====================================================================================================
    // Armar una copia
    // =====================================================================================================

    /// <summary>
    /// La copia de un mundo tal como está en el disco, con el resumen de cada clave en lugar de la clave. Null si la partida no
    /// se puede leer o su último guardado no llegó al disco (diría traer lo que no trae).
    /// </summary>
    /// <param name="info">Una <see cref="CoopWorldInfo.Snapshot"/> de su ficha.</param>
    /// <param name="withBase">También la partida de la que salió la rama de este PC, para juntarla en otro.</param>
    internal static WorldCopyPacket BuildCopy(CoopWorldInfo info, bool withBase = false) {
        var world = ReadWorldText(info.Id);
        if (world == null) {
            return null;
        }

        var packet = new WorldCopyPacket {
            Uid = info.Uid,
            Name = WorldCopyPacket.CleanText(info.Name, WorldCopyPacket.MaxNameLength),
            Mode = (int) info.Mode,
            PlayTime = info.PlayTime,
            Area = info.Area ?? string.Empty,
            LastSaved = info.LastSaved,
            Clock = WorldClock.Copy(info.Clock),
            OwnerKeyHash = OwnerHashOf(info),
            OwnerName = CharacterKey.IsValid(info.OwnerKey) && info.OwnerKey == Settings.Current.PlayerKey
                ? Settings.Current.PlayerName
                : info.OwnerName ?? string.Empty,
            HostOptions = info.HostOptions,
            Locks = WorldCopyPacket.CleanLocks(LoadExtra(info.Id, KeyDoors.LedgerName)?["opened"]),
            WorldJson = world
        };
        if (withBase && ReadBase(info) is { } origin) {
            packet.BaseJson = origin;
            packet.BaseClock = WorldClock.Copy(info.BaseClock);
        }

        var players = Path.Combine(WorldDir(info.Id), PlayersFolder);
        if (!Directory.Exists(players)) {
            return packet;
        }

        // Los más recientes, si hubiera más de los que caben
        foreach (var file in new DirectoryInfo(players).GetFiles("*.json").OrderByDescending(f => f.LastWriteTimeUtc)) {
            var key = Path.GetFileNameWithoutExtension(file.Name);
            if (packet.Players.Count >= WorldCopyPacket.MaxPlayers) {
                break;
            }

            if (!IsCharacterName(key) || file.Length > WorldCopyPacket.MaxCharacterChars) {
                continue;
            }

            var name = CharacterKey.IsValid(key) ? WorldCopyPacket.HashedName(WorldCopyPacket.KeyHash(key)) : key;
            if (ReadCharacterFile(info.Id, key, out var newer) is { } character && !newer &&
                (!packet.Players.ContainsKey(name) || CharacterKey.IsValid(key))) {
                packet.Players[name] = character;
            }
        }

        return packet;
    }

    /// <summary>
    /// La partida del mundo en texto, sin la versión de formato: el último guardado o, si no es legible, su copia anterior. Null
    /// si no hay, si es de una versión más nueva o si el último guardado falló.
    /// </summary>
    internal static string ReadWorldText(string id) {
        var dir = WorldDir(id);
        if (dir == null) {
            return null;
        }

        var path = Path.Combine(dir, WorldFile);
        foreach (var candidate in SafeFile.Candidates(path)) {
            try {
                if (SafeFile.LastWriteFailed(path)) {
                    Log.Warn($"Copia del mundo {id}: su último guardado no llegó al disco; no se usa");
                    return null;
                }

                if (!File.Exists(candidate)) {
                    continue;
                }

                var text = File.ReadAllText(candidate).Trim();
                if (PrefixVersion(text) > CurrentFormat) {
                    return null;
                }

                // Un guardado cortado a medias no acaba en llave: se pasa al anterior
                if (text.Length > 1 && text[0] == '{' && text[text.Length - 1] == '}') {
                    return WithoutFormat(text);
                }
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Log.Warn($"Copia del mundo {id}: no se pudo leer {Path.GetFileName(candidate)}: {e.Message}");
            }
        }

        return null;
    }

    // =====================================================================================================
    // La base de la rama
    // =====================================================================================================

    /// <summary>
    /// Antes de que este PC juegue como anfitrión un mundo que llegó como copia: se aparta la partida tal como llegó. Al juntar
    /// después las dos ramas, con ella se sabe qué cambió cada uno (<see cref="WorldMerge"/>).
    /// </summary>
    internal static void KeepBase(CoopWorldInfo info) {
        if (info.BaseClock == null || !WorldClock.Same(info.BaseClock, info.Clock) || ReadWorldText(info.Id) is not { } text) {
            return;
        }

        SafeFile.Write(Path.Combine(WorldDir(info.Id), BaseFile), text);
        Log.Info($"Mundo {info.Name}: apartada la partida de la que sale la rama de este PC");
    }

    /// <summary>La base de la rama de este PC, en texto; null si no la tiene (no llegó como copia o aún no la jugó).</summary>
    internal static string ReadBase(CoopWorldInfo info) {
        if (info.BaseClock == null || WorldClock.Same(info.BaseClock, info.Clock)) {
            return null;
        }

        var path = Path.Combine(WorldDir(info.Id), BaseFile);
        try {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warn($"Mundo {info.Name}: no se pudo leer la base de su rama: {e.Message}");
            return null;
        }
    }

    // =====================================================================================================
    // Guardar una copia que llegó
    // =====================================================================================================

    /// <summary>
    /// Guarda en este PC una copia recibida: cambia el mundo <paramref name="existing"/> (el mismo identificador, y lo que llega
    /// ya contiene todo lo suyo) o crea uno nuevo. Se conservan su nombre, su código y sus ajustes, y el personaje de este PC es
    /// el más jugado de los que haya. Devuelve la ficha, o null si no hay sitio o no se pudo hacer la copia de seguridad previa.
    /// Los archivos van en un orden que permite repetirla entera si el juego se cierra a mitad.
    /// </summary>
    /// <param name="worldText">La partida ya leída y vuelta a escribir por el juego.</param>
    internal static CoopWorldInfo ApplyCopy(WorldCopyPacket packet, string worldText, CoopWorldInfo existing, string fallbackName) {
        var info = existing;
        if (info == null) {
            info = Create(packet.Name.Length == 0 ? fallbackName : packet.Name, (CoopWorldMode) packet.Mode);
            if (info == null) {
                return null;
            }

            info.HostOptions = packet.HostOptions;
        } else if (HasSave(WorldDir(info.Id)) && Backup(info.Id, BackupKind.BeforeMerge) == null) {
            Log.Warn($"Copia del mundo: no se pudo hacer la copia de seguridad de {info.Name}; no se cambia");
            return null;
        }

        var mine = OwnKeyHash();
        if (existing != null) {
            // El de este PC se escribe el primero: si era el de la partida, después de cambiarla ya no estaría
            var best = LoadCharacter(info.Id, CharacterNameOf(info.Id, mine));
            if (OwnerHashOf(info) == mine && ReadWorldText(info.Id) is { } before) {
                best = WorldMerge.MostPlayed(best, CharacterInside(JObject.Parse(before), Settings.Current.PlayerName));
            }

            packet.Players.TryGetValue(WorldCopyPacket.HashedName(mine), out var theirs);
            best = WorldMerge.MostPlayed(best, theirs);
            if (best != null) {
                packet.Players.Remove(WorldCopyPacket.HashedName(mine));
                WriteCharacter(info.Id, CharacterNameOf(info.Id, mine), best);
            }
        }

        foreach (var pair in packet.Players) {
            WriteCharacter(info.Id, CharacterNameOf(info.Id, pair.Key.Substring(WorldCopyPacket.HashedPrefix.Length)), pair.Value);
        }

        if (packet.Locks.Count > 0) {
            var ledger = LoadExtra(info.Id, KeyDoors.LedgerName) ?? new JObject();
            var opened = ledger["opened"] as JObject ?? new JObject();
            foreach (var entry in packet.Locks) {
                opened[entry] = true;
            }

            ledger["opened"] = opened;
            SaveExtra(info.Id, KeyDoors.LedgerName, ledger);
        }

        // Primero de quién es la partida que va a entrar, luego la partida y al final qué guardados contiene
        info.OwnerKey = packet.OwnerKeyHash == mine ? Settings.Current.PlayerKey : string.Empty;
        info.OwnerKeyHash = packet.OwnerKeyHash ?? string.Empty;
        info.OwnerName = packet.OwnerName;
        info.AdoptOwnCharacter = false;
        // Un mundo que ya era de este PC no pasa a llamarse copia de otro
        if (existing == null || info.CopyFrom.Length > 0) {
            info.CopyFrom = packet.OwnerKeyHash == mine ? string.Empty : packet.OwnerName.Length > 0 ? packet.OwnerName : "?";
        }

        info.Uid = packet.Uid;
        WriteInfo(info);
        SafeFile.Write(Path.Combine(WorldDir(info.Id), WorldFile), WithFormat(worldText));
        info.PlayTime = packet.PlayTime;
        info.Area = packet.Area;
        info.LastSaved = packet.LastSaved;
        info.Mode = (CoopWorldMode) packet.Mode;
        info.Clock = WorldClock.Copy(packet.Clock);
        info.BaseClock = WorldClock.Copy(packet.Clock);
        info.Lost = false;
        info.IsNew = false;
        WriteInfo(info);
        return info;
    }

    /// <summary>
    /// El personaje de este PC, guardado al jugar en casa de otro, en su copia del mundo: se queda el más jugado. Si la partida
    /// de la copia ya lleva dentro el de este PC, queda apuntado para compararlos al abrirla.
    /// </summary>
    internal static void KeepOwnCharacter(CoopWorldInfo info, JObject character) {
        var mine = OwnKeyHash();
        var name = CharacterNameOf(info.Id, mine);
        var known = LoadCharacter(info.Id, name);
        if (WorldMerge.MostPlayed(known, character) == known) {
            return;
        }

        WriteCharacter(info.Id, name, Named(character, Settings.Current.PlayerName));
        if (OwnerHashOf(info) == mine && !info.AdoptOwnCharacter) {
            info.AdoptOwnCharacter = true;
            WriteInfo(info);
        }
    }
}
