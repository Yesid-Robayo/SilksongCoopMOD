using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using SilksongCoop.Game.Features;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.World;

/// <summary>
/// Juntar las ramas de un mundo cuando el anfitrión y un invitado se reencuentran. Al entrar alguien, y antes de mandarle el
/// mundo, el anfitrión le dice qué mundo es y qué guardados contiene (<see cref="WorldClock"/>). Casi siempre contesta que no
/// trae nada. Si jugó su copia por su lado, la manda, y se junta lo que hizo cada uno (<see cref="WorldMerge"/>): el progreso pasa
/// a la partida en marcha y de su personaje se queda el más jugado. Si no llega a tiempo o algo falla, se sigue sin ella: el
/// invitado conserva la suya y se junta la próxima vez.
/// </summary>
internal sealed partial class WorldSync {
    /// <summary>Qué mundo es y qué guardados contiene (host → el invitado que entra).</summary>
    public const MessageType WorldRequest = (MessageType) 151;

    /// <summary>Si el invitado trae algo jugado por su lado (invitado → host): 0 no, 1 sí y viene detrás.</summary>
    public const MessageType WorldAnswer = (MessageType) 152;

    /// <summary>La copia de un invitado, para juntarla (invitado → host).</summary>
    private const byte LargeGuestCopy = 7;

    /// <summary>Lo más que espera el anfitrión la respuesta, la copia y un momento para juntarla.</summary>
    private const float AnswerSeconds = 12f;

    private const float CopySeconds = 40f;
    private const float ReadySeconds = 30f;

    /// <summary>Lo que se gasta por cuadro poniendo lo juntado en la partida en marcha.</summary>
    private const double MergeBudgetMs = 2.0;

    /// <summary>Veces que se contesta al anfitrión en una conexión: cada respuesta puede leer y comprimir una partida.</summary>
    private const int MaxRequests = 4;

    private enum MergeStage { Asked, Receiving, Received, Comparing, Applying }

    private sealed class MergeWait {
        public ushort Id;
        public string Name;
        public string Key;
        public float Deadline;
        public MergeStage Stage;
        public byte[] Data;
        public MergeOutcome Outcome;
        public SharedProgress.Merging Merging;
        public int CharactersSaved;
    }

    private sealed class MergeOutcome {
        public MergePlan Plan;
        public Dictionary<string, long> GuestClock;
        public List<string> Locks;

        /// <summary>Personajes que se guardan: nombre de su archivo en <c>players/</c> y el personaje.</summary>
        public readonly List<(string Name, JObject Character)> Characters = new();
    }

    /// <summary>De uno en uno: dos invitados pueden traer la misma rama, y a la vez se sumaría dos veces.</summary>
    private MergeWait _merge;

    /// <summary>Invitados a los que ya se preguntó en esta conexión.</summary>
    private readonly HashSet<ushort> _asked = new();

    private int _requests;

    /// <summary>Con quién se juntó por última vez (diagnóstico).</summary>
    internal static string LastMerge { get; private set; } = "nunca";

    private void ResetMerges() {
        _merge = null;
        _asked.Clear();
        _requests = 0;
    }

    // =====================================================================================================
    // Host
    // =====================================================================================================

    /// <summary>
    /// Antes de mandar el mundo a quien entra: le pregunta si jugó una copia por su lado. True mientras se espera (el mundo se le
    /// manda cuando se resuelva).
    /// </summary>
    private bool WaitForGuestCopy(SessionPlayer target, CoopWorldInfo world, string key) {
        if (_asked.Contains(target.Id)) {
            return false;
        }

        if (_merge != null) {
            return true;
        }

        if (!WorldCopyPacket.IsHash(world.Uid) || world.Clock == null) {
            // Sin guardar todavía, o de antes de las copias: nadie puede tener una
            _asked.Add(target.Id);
            return false;
        }

        var writer = _session.BeginTo(target, WorldRequest);
        writer.WriteString(world.Uid);
        // También lo ya juntado en la partida en marcha que aún no se guardó
        WorldClock.Write(writer, WorldClock.Union(world.Clock, world.MergedClock));
        _session.EndTo();
        _merge = new MergeWait {
            Id = target.Id, Name = target.Name, Key = key, Stage = MergeStage.Asked, Deadline = Time.unscaledTime + AnswerSeconds
        };
        return true;
    }

    private void OnWorldAnswer(SessionPlayer from, PacketReader reader) {
        var brings = reader.ReadByte() != 0;
        if (_session == null || !_session.IsHost || from == null || _merge == null || _merge.Id != from.Id ||
            _merge.Stage != MergeStage.Asked) {
            return;
        }

        if (!brings) {
            FinishMerge();
            return;
        }

        Log.Info($"El jugador {from.Id} jugó una copia de este mundo por su lado: se espera para juntarla");
        _merge.Stage = MergeStage.Receiving;
        _merge.Deadline = Time.unscaledTime + CopySeconds;
    }

    private void ReceiveGuestCopy(SessionPlayer from, byte[] data) {
        if (_merge == null || _merge.Id != from.Id || _merge.Stage != MergeStage.Receiving) {
            Log.Warn($"Llegó una copia del mundo del jugador {from.Id} que no se pidió: se ignora");
            return;
        }

        _merge.Data = data;
        _merge.Stage = MergeStage.Received;
        _merge.Deadline = Time.unscaledTime + ReadySeconds;
    }

    /// <summary>Cierra la espera: en el próximo cuadro se le manda el mundo.</summary>
    private void FinishMerge() {
        if (_keys.ContainsKey(_merge.Id)) {
            _asked.Add(_merge.Id);
        }

        _merge = null;
    }

    private void UpdateMerge() {
        var wait = _merge;
        if (wait == null) {
            return;
        }

        if (!_keys.TryGetValue(wait.Id, out var key) || key != wait.Key) {
            // Se fue: si ya se estaba poniendo lo suyo, se acaba igualmente (la mitad de una rama no sirve)
            if (wait.Stage != MergeStage.Applying) {
                _merge = null;
                return;
            }
        }

        var late = Time.unscaledTime > wait.Deadline;
        switch (wait.Stage) {
            case MergeStage.Received when CanSendWorld() && SharedProgress.ReadyToMerge:
                Compare(wait);
                break;
            case MergeStage.Asked or MergeStage.Receiving or MergeStage.Received when late:
                Log.Warn($"Jugador {wait.Id}: su copia del mundo no se pudo juntar a tiempo ({wait.Stage}); entra sin juntarla y se " +
                         "junta la próxima vez");
                FinishMerge();
                break;
            case MergeStage.Applying when CanSendWorld():
                Apply(wait);
                break;
        }
    }

    /// <summary>Compara la copia con la partida en marcha, en otro hilo, y hace la copia de seguridad si hay algo que juntar.</summary>
    private void Compare(MergeWait wait) {
        var gm = GameManager.instance;
        var world = CoopSaves.ActiveWorld;
        // Lo que hay en la sala actual pasa a los datos de las salas antes de compararlos
        gm.SaveLevelState();
        var live = new SaveGameData(gm.playerData, gm.sceneData);
        var host = world.Snapshot();
        var hostClock = WorldClock.Union(world.Clock, world.MergedClock);
        var rules = SharedProgress.MergeRulesFor(HostSettings.SharedMap);
        var data = wait.Data;
        var key = wait.Key;
        var name = wait.Name;
        wait.Data = null;
        wait.Stage = MergeStage.Comparing;
        _busyFrame = Time.frameCount;
        MainThread.Run("Juntar el mundo", () => {
            try {
                return (Outcome: Compare(data, live, host, hostClock, key, name, rules), Error: (string) null);
            } catch (Exception e) {
                return (Outcome: null, Error: $"{e.GetType().Name}: {e.InnerException?.Message ?? e.Message}");
            }
        }, result => {
            if (_merge != wait) {
                return;
            }

            if (result.Outcome == null) {
                Log.Warn($"Jugador {wait.Id}: su copia del mundo no se pudo juntar ({result.Error}); entra sin juntarla");
                FinishMerge();
                return;
            }

            Log.Info($"Copia del mundo del jugador {wait.Id}: {result.Outcome.Plan.Count} cambios y {result.Outcome.Characters.Count} " +
                     $"personaje(s) que juntar{(result.Outcome.Plan.Exact ? string.Empty : " (sin partida común exacta)")}");
            wait.Outcome = result.Outcome;
            wait.Merging = new SharedProgress.Merging(result.Outcome.Plan, wait.Id);
            wait.Stage = MergeStage.Applying;
        });
    }

    private static MergeOutcome Compare(byte[] data, SaveGameData live, CoopWorldInfo host, Dictionary<string, long> hostClock,
        string key, string guestName, MergeRules rules) {
        var packet = WorldCopyPacket.Unpack(data, WorldStore.CleanCopied);
        if (packet.Uid != host.Uid) {
            throw new InvalidDataException("es de otro mundo");
        }

        var guest = JObject.Parse(packet.WorldJson);
        var plan = WorldMerge.Plan(JObject.Parse(WorldStore.SerializeLive(live)), guest, OriginOf(packet, host, hostClock, out var exact),
            rules, exact);
        var outcome = new MergeOutcome { Plan = plan, GuestClock = packet.Clock, Locks = packet.Locks };

        // El personaje del invitado: dentro de su partida si era el suyo, o guardado con el resumen de su clave. El más jugado
        var guestHash = WorldCopyPacket.KeyHash(key);
        packet.Players.TryGetValue(WorldCopyPacket.HashedName(guestHash), out var theirs);
        var inside = packet.OwnerKeyHash == null ? null : WorldStore.CharacterInside(guest, packet.OwnerName);
        if (packet.OwnerKeyHash == guestHash) {
            theirs = WorldMerge.MostPlayed(inside, theirs);
        }

        var known = WorldStore.LoadCharacter(host.Id, key);
        if (WorldMerge.MostPlayed(known, theirs) != known) {
            outcome.Characters.Add((key, WorldStore.Named(theirs, guestName)));
        }

        // De los demás, solo los que aquí no están: lo manda otro PC, y no puede cambiar el personaje de un tercero. Nada se
        // pierde, porque cada uno trae el suyo cuando entra
        var hostHash = WorldStore.OwnerHashOf(host);
        if (inside != null) {
            packet.Players[WorldCopyPacket.HashedName(packet.OwnerKeyHash)] = inside;
        }

        foreach (var pair in packet.Players) {
            var hash = pair.Key.Substring(WorldCopyPacket.HashedPrefix.Length);
            if (hash != guestHash && hash != hostHash &&
                WorldStore.LoadCharacter(host.Id, WorldStore.CharacterNameOf(host.Id, hash)) == null) {
                outcome.Characters.Add((pair.Key, pair.Value));
            }
        }

        if ((plan.Count > 0 || outcome.Characters.Count > 0) && WorldStore.Backup(host.Id, BackupKind.BeforeMerge) == null) {
            throw new IOException("no se pudo hacer la copia de seguridad previa");
        }

        SharedProgress.WarmMerge(plan);

        return outcome;
    }

    /// <summary>
    /// La partida de la que salieron las dos ramas: la guardada aquí si la copia ya la contiene entera, o la que apartó uno de
    /// los dos al empezar su rama, si el otro también la contiene. La más nueva de ellas, o null.
    /// </summary>
    /// <param name="exact">Si es justo donde se separaron.</param>
    private static JObject OriginOf(WorldCopyPacket packet, CoopWorldInfo host, Dictionary<string, long> hostClock, out bool exact) {
        string text = null;
        Dictionary<string, long> clock = null;
        if (WorldClock.Includes(packet.Clock, hostClock) && WorldStore.ReadWorldText(host.Id) is { } saved) {
            text = saved;
            clock = hostClock;
        }

        if (packet.BaseJson != null && WorldClock.Includes(hostClock, packet.BaseClock) &&
            (clock == null || WorldClock.Includes(packet.BaseClock, clock))) {
            text = packet.BaseJson;
            clock = packet.BaseClock;
        }

        if (host.BaseClock != null && WorldClock.Includes(packet.Clock, host.BaseClock) &&
            (clock == null || WorldClock.Includes(host.BaseClock, clock)) && WorldStore.ReadBase(host) is { } own) {
            text = own;
            clock = host.BaseClock;
        }

        exact = text != null && WorldClock.IsMeet(clock, hostClock, packet.Clock);
        return text == null ? null : JObject.Parse(text);
    }

    /// <summary>Un poco en cada cuadro: primero los personajes (uno por cuadro) y luego el mundo.</summary>
    private void Apply(MergeWait wait) {
        var world = CoopSaves.ActiveWorld;
        var outcome = wait.Outcome;
        if (wait.CharactersSaved < outcome.Characters.Count) {
            var (name, character) = outcome.Characters[wait.CharactersSaved++];
            WorldStore.SaveCharacter(world.Id, name, character, WorldStore.SavedName(character), handOver: true);
            _preloaded.Remove(wait.Id);
            _busyFrame = Time.frameCount;
            return;
        }

        _busyFrame = Time.frameCount;
        if (!wait.Merging.Step(MergeBudgetMs)) {
            return;
        }

        var merging = wait.Merging;
        if (!merging.Lost) {
            // El siguiente guardado ya contiene las dos ramas: la copia que vuelve al invitado sustituye a la suya
            world.MergedClock = WorldClock.Union(world.MergedClock, outcome.GuestClock);
            CoopRunner.Instance?.Keys.MergeOpened(outcome.Locks);
            QuestRewardSync.GiveMissed(merging.QuestsDone);
            foreach (var player in _session.Players) {
                if (!player.IsLocal && player.Id != wait.Id && _copyTargets.ContainsKey(player.Id)) {
                    QuestRewardSync.SendMissed(player, merging.QuestsDone);
                }
            }

            _saveSoon = true;
            LastMerge = $"jugador {wait.Id}: {merging.Applied} cambios, {outcome.Characters.Count} personaje(s)";
            Log.Info($"Mundo juntado con la copia del jugador {wait.Id}: {merging.Applied} cambios en {merging.Frames} cuadros, el peor de " +
                     $"{merging.WorstMs:0.0} ms ({merging.WorstName}); {merging.QuestsDone.Count} misión(es) terminadas por ellos");
            if (merging.Applied > 0 && HostSettings.ShowNotices) {
                Notice.Show(Lang.F("{0} trajo lo que jugó en este mundo sin ti: ya está junto",
                    "{0} brought what they played in this world without you: it is merged now", wait.Name), 8f);
            }
        }

        FinishMerge();
    }

    // =====================================================================================================
    // Invitado
    // =====================================================================================================

    private void OnWorldRequest(SessionPlayer from, PacketReader reader) {
        if (_session == null || _session.IsHost || from == null || from.Id != GameSession.HostPlayerId || ++_requests > MaxRequests) {
            return;
        }

        var uid = reader.ReadString(64);
        var clock = WorldClock.Read(reader);
        var session = _session;
        if (!WorldCopyPacket.IsHash(uid) || clock == null) {
            Log.Warn("El anfitrión preguntó por un mundo con datos no válidos: se contesta que no trae nada");
            Answer(session, null);
            return;
        }

        _hostWorldUid = uid;
        MainThread.Run("Copia para el anfitrión", () => {
            try {
                var data = WorldCopies.BuildForHost(uid, clock);
                return data is { Length: <= WorldCopyPacket.MaxCompressedBytes } ? data : null;
            } catch (Exception e) {
                Log.Warn($"No se pudo armar la copia de este PC para el anfitrión ({e.GetType().Name}: {e.Message})");
                return null;
            }
        }, data => Answer(session, data));
    }

    private void Answer(GameSession session, byte[] data) {
        if (_session != session || session == null || !session.IsActive) {
            return;
        }

        var writer = session.Begin(WorldAnswer);
        writer.WriteByte(data == null ? (byte) 0 : (byte) 1);
        session.End();
        if (data != null) {
            session.SendLargeToHost(LargeGuestCopy, data);
            Log.Info($"Copia de este PC enviada al anfitrión para juntarla ({data.Length / 1024} KB)");
        }
    }
}
