using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using SilksongCoop.UI;
using SilksongCoop.Util;

namespace SilksongCoop.Game.World;

/// <summary>Qué pasó con una copia del mundo del anfitrión que llegó a este PC.</summary>
internal enum CopyOutcome {
    /// <summary>Lo de este PC ya contiene todo lo que llegó.</summary>
    UpToDate,

    /// <summary>Es un mundo que este PC no tenía.</summary>
    New,

    /// <summary>La de este PC es solo más vieja: se cambia por esta.</summary>
    Newer,

    /// <summary>
    /// Este PC jugó el mundo por su lado y aún no está junto: no se toca, para no perderlo. Se junta en el PC del anfitrión la
    /// próxima vez que se entre.
    /// </summary>
    Diverged,

    /// <summary>No hay sitio para un mundo más.</summary>
    NoRoom
}

/// <summary>
/// La bandeja de las copias del mundo del anfitrión. Mientras se juega en casa de otro, lo que llega solo se guarda en el disco
/// (<c>SilksongCoop/Inbox/&lt;mundo&gt;.copy</c>, y el personaje de este PC en <c>&lt;mundo&gt;.me.json</c>): leer una partida
/// entera en mitad del juego gasta memoria. Al volver al título (o al arrancar, si el juego se cerró) se comprueba y pasa a la
/// lista de mundos, en otro hilo. Lo de la bandeja se borra al final: si se corta a mitad, se repite entero.
/// </summary>
internal static class WorldCopies {
    private const string CopySuffix = ".copy";
    private const string OwnSuffix = ".me.json";

    /// <summary>Lo más que se espera a la bandeja antes de abrir un mundo.</summary>
    private const int SettleMilliseconds = 10_000;

    /// <summary>Un trabajo a la vez con la bandeja y los mundos que cambia.</summary>
    private static readonly object Gate = new();

    private static string _dir;
    private static Task _absorbing;

    private static string Dir => _dir ??= Path.Combine(Path.GetDirectoryName(WorldStore.Root)!, "Inbox");

    private static string PathOf(string uid, string suffix) => Path.Combine(Dir, uid + suffix);

    /// <summary>
    /// En otro hilo: mira la ficha de una copia recibida y, si trae algo, la deja en la bandeja. Lanza
    /// <see cref="InvalidDataException"/> si no es válida.
    /// </summary>
    public static (CopyOutcome Outcome, WorldCopyPacket Header) Receive(byte[] data) {
        var header = WorldCopyPacket.Peek(data);
        lock (Gate) {
            var worlds = WorldStore.List();
            var local = worlds.FirstOrDefault(w => w.Uid == header.Uid);
            var outcome = Compare(header, local, worlds.Count);
            if (outcome is not (CopyOutcome.New or CopyOutcome.Newer)) {
                return (outcome, header);
            }

            Directory.CreateDirectory(Dir);
            var path = PathOf(header.Uid, CopySuffix);
            var temporary = path + ".tmp";
            File.WriteAllBytes(temporary, data);
            if (File.Exists(path)) {
                File.Delete(path);
            }

            File.Move(temporary, path);
            return (outcome, header);
        }
    }

    private static CopyOutcome Compare(WorldCopyPacket packet, CoopWorldInfo local, int worlds) {
        if (local == null) {
            return worlds >= WorldStore.MaxWorlds ? CopyOutcome.NoRoom : CopyOutcome.New;
        }

        return local.NewerVersion || WorldClock.Includes(local.Clock, packet.Clock) ? CopyOutcome.UpToDate
            : WorldClock.Includes(packet.Clock, local.Clock) ? CopyOutcome.Newer
            : CopyOutcome.Diverged;
    }

    /// <summary>
    /// El personaje de este PC en el mundo <paramref name="uid"/> del anfitrión, en cada guardado: su copia siempre tiene el más
    /// reciente. Se escribe en el hilo del disco; quien llama ya no cambia <paramref name="character"/>.
    /// </summary>
    public static void StoreOwn(string uid, JObject character) {
        if (!WorldCopyPacket.IsHash(uid) || character == null) {
            return;
        }

        try {
            Directory.CreateDirectory(Dir);
            SafeFile.WriteLater(PathOf(uid, OwnSuffix), () => character.ToString(Formatting.None));
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warn($"Copia del mundo: no se pudo guardar tu personaje: {e.Message}");
        }
    }

    /// <summary>En el título: pasa lo de la bandeja a la lista de mundos, en otro hilo. No hace nada si está vacía.</summary>
    public static void Absorb() {
        if (_absorbing is { IsCompleted: false }) {
            return;
        }

        var fallback = Lang.T("Mundo coop", "Coop world");
        // La carpeta se calcula en el hilo del juego antes de que otro la use
        var dir = Dir;
        _absorbing = Task.Run(() => {
            lock (Gate) {
                try {
                    if (!Directory.Exists(dir)) {
                        return;
                    }

                    foreach (var file in Directory.GetFiles(dir, "*" + CopySuffix)) {
                        AbsorbCopy(file, fallback);
                    }

                    // Con su .bak: la última escritura pudo quedar a medias
                    foreach (var uid in Directory.GetFiles(dir, "*" + OwnSuffix + "*").Select(f => Path.GetFileName(f).Split('.')[0]).Distinct().ToList()) {
                        AbsorbOwn(uid);
                    }
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    Log.Warn($"Copias del mundo: no se pudo leer la bandeja: {e.Message}");
                }
            }
        });
    }

    /// <summary>
    /// Espera a que la lista de mundos esté al día. Llamar antes de abrir, restaurar o borrar un mundo y de leer los propios para
    /// el anfitrión.
    /// </summary>
    public static void Settle() {
        try {
            if (_absorbing != null && !_absorbing.Wait(SettleMilliseconds)) {
                Log.Error($"Copias del mundo: la bandeja lleva más de {SettleMilliseconds / 1000} s; se sigue sin esperar más");
            }
        } catch (AggregateException e) {
            Log.Error("Copias del mundo: error inesperado al pasar la bandeja a la lista de mundos", e.GetBaseException());
            _absorbing = null;
        }
    }

    private static void AbsorbCopy(string file, string fallbackName) {
        try {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var packet = WorldCopyPacket.Unpack(File.ReadAllBytes(file), WorldStore.CleanCopied);
            if (packet.Uid != Path.GetFileName(file).Split('.')[0]) {
                throw new InvalidDataException("es de otro mundo");
            }

            var worlds = WorldStore.List();
            var local = worlds.FirstOrDefault(w => w.Uid == packet.Uid);
            var outcome = Compare(packet, local, worlds.Count);
            if (outcome is CopyOutcome.New or CopyOutcome.Newer) {
                // Se lee con el juego y se vuelve a escribir: en el archivo queda lo que entendió el juego, no el texto de quien lo
                // envió
                var save = SaveDataUtility.DeserializeSaveData<SaveGameData>(packet.WorldJson);
                if (save?.playerData == null || save.sceneData == null) {
                    throw new InvalidDataException("la partida no se puede leer");
                }

                var info = WorldStore.ApplyCopy(packet, WorldStore.SerializeLive(save), local, fallbackName);
                if (info == null) {
                    // Sin copia de seguridad previa no se cambia nada: se vuelve a intentar la próxima vez
                    return;
                }

                Log.Info($"Copia del mundo {info.Name} guardada en la lista ({(local == null ? "mundo nuevo" : "actualizado")}, " +
                         $"{packet.Players.Count} personaje(s), {watch.ElapsedMilliseconds} ms en segundo plano)");
            } else {
                Log.Info($"Copia del mundo {packet.Name}: no se guarda ({outcome})");
            }

            File.Delete(file);
        } catch (Exception e) when (e is not (IOException or UnauthorizedAccessException) || e is InvalidDataException) {
            Log.Warn($"Copia del mundo recibida: se descarta ({e.GetType().Name}: {e.InnerException?.Message ?? e.Message})");
            TryDelete(file);
        } catch (Exception e) {
            Log.Warn($"Copia del mundo recibida: no se pudo guardar ({e.Message}); se vuelve a intentar la próxima vez");
        }
    }

    private static void AbsorbOwn(string uid) {
        if (!WorldCopyPacket.IsHash(uid)) {
            return;
        }

        var path = PathOf(uid, OwnSuffix);
        try {
            var local = WorldStore.List().FirstOrDefault(w => w.Uid == uid);
            if (local is { NewerVersion: false }) {
                foreach (var candidate in SafeFile.Candidates(path)) {
                    if (!File.Exists(candidate)) {
                        continue;
                    }

                    try {
                        WorldStore.KeepOwnCharacter(local, CharacterData.Sanitize(JObject.Parse(File.ReadAllText(candidate))));
                        break;
                    } catch (JsonException) {
                        // Se prueba con el anterior
                    }
                }
            }

            foreach (var file in SafeFile.Candidates(path)) {
                TryDelete(file);
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warn($"Copia del mundo: no se pudo guardar tu personaje en ella ({e.Message}); se vuelve a intentar la próxima vez");
        }
    }

    private static void TryDelete(string file) {
        try {
            if (File.Exists(file)) {
                File.Delete(file);
            }
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log.Warn($"Copias del mundo: no se pudo borrar {Path.GetFileName(file)} de la bandeja: {e.Message}");
        }
    }

    /// <summary>
    /// En otro hilo: la copia de este PC del mundo <paramref name="uid"/> para que el anfitrión la junte, o null si no la tiene o
    /// el suyo (<paramref name="hostClock"/>) ya contiene todo.
    /// </summary>
    public static byte[] BuildForHost(string uid, Dictionary<string, long> hostClock) {
        Settle();
        lock (Gate) {
            var local = WorldStore.List().FirstOrDefault(w => w.Uid == uid);
            if (local == null || local.IsNew || local.Lost || local.NewerVersion) {
                return null;
            }

            if (WorldClock.Includes(hostClock, local.Clock)) {
                Log.Info($"El mundo del anfitrión ya contiene todo lo de la copia de este PC ({local.Name}): no hay nada que juntar");
                return null;
            }

            Log.Info($"Este PC jugó {local.Name} por su lado: se manda su copia al anfitrión para juntarla");
            return WorldStore.BuildCopy(local, withBase: true)?.Pack();
        }
    }
}
