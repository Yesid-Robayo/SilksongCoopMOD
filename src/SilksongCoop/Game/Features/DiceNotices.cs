using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Los dados del peregrino (<c>Coral_33</c>, audit §11), a la vista de la sala: cada uno juega contra su propia banca
/// (<c>CharacterData.MinigameFields</c>) y los dados se lanzan solo en su PC, así que el compañero solo veía a la Hornet
/// arrodillada. Ahora a los demás de la sala les sale cada ronda que gana o pierde y cuándo deja al peregrino sin banca.
/// <para>Los dados del juego no tienen números (son tres dados que se lanzan y se juntan; quién gana la ronda es un
/// sorteo), así que no hay «sacó 5 y 3» que contar. Se mira la banca del peregrino: baja cuando gana Hornet y sube cuando
/// pierde; <c>dicePilgrimDefeated</c> se enciende al dejarlo sin banca.</para>
/// <para>Los dados de la taberna de Sea of Sorrow (<c>Bay_Island_Tavern_Interior</c>, 1.1.33339) son el mismo juego con
/// otra banca (<c>TavernDiceGameBank</c>, también de cada uno): sube 6 cuando pierde Hornet, baja el doble cuando gana y,
/// por debajo de cero, el tabernero se queda sin banca.</para>
/// <para>También la galería de pines (<c>Bone_12</c>): sus desafíos son de cada uno, y a la sala le llega cuándo pasa uno.</para>
/// </summary>
internal sealed class DiceNotices {
    /// <summary>Una ronda de los dados (jugador → su sala): qué pasó y cuántos rosarios.</summary>
    public const MessageType Message = (MessageType) 96;

    private const string PilgrimScene = "Coral_33";
    private const string TavernScene = "Bay_Island_Tavern_Interior";
    private const string PinScene = "Bone_12";
    private const byte Won = 1;
    private const byte Lost = 2;
    private const byte Beat = 3;

    /// <summary>El tabernero de Sea of Sorrow se queda sin banca.</summary>
    private const byte TavernBeat = 4;

    /// <summary>Superó un desafío de la galería de pines (el número, detrás) o jugó el último.</summary>
    private const byte PinWon = 5;
    private const byte PinFinal = 6;

    private GameSession _session;
    private string _tracked;
    private int _bank;
    private bool _defeated;

    static DiceNotices() {
        MessageRoutes.Register(Message, Route.SameScene, reliable: true);
    }

    public void Attach(GameSession session) {
        _session = session;
        _tracked = null;
        session.On(Message, OnRound);
    }

    public void Detach() {
        if (_session != null) {
            _session.On(Message, null);
        }

        _session = null;
        _tracked = null;
    }

    /// <summary>Llamar cada frame con la sala actual.</summary>
    public void Update(string scene) {
        var pd = PlayerData.instance;
        var tavern = scene == TavernScene;
        var pins = scene == PinScene;
        if (_session == null || pd == null || scene != PilgrimScene && !tavern && !pins) {
            _tracked = null;
            return;
        }

        var bank = pins ? pd.pinGalleriesCompleted : tavern ? pd.TavernDiceGameBank : pd.dicePilgrimBank;
        var defeated = pins ? pd.PinGalleryHasPlayedFinalChallenge
            : tavern ? pd.TavernDiceGameBank < 0 : pd.dicePilgrimDefeated;
        if (_tracked != scene) {
            _tracked = scene;
            _bank = bank;
            _defeated = defeated;
            return;
        }

        if (bank != _bank) {
            var change = bank - _bank;
            _bank = bank;
            if (!pins) {
                Send(change < 0 ? Won : Lost, Mathf.Abs(change));
            } else if (change > 0) {
                Send(PinWon, bank);
            }
        }

        if (defeated && !_defeated) {
            Send(pins ? PinFinal : tavern ? TavernBeat : Beat, 0);
        }

        _defeated = defeated;
    }

    private void Send(byte kind, int amount) {
        var what = kind switch {
            Won => "ronda ganada",
            Lost => "ronda perdida",
            Beat => "peregrino sin banca",
            TavernBeat => "tabernero sin banca",
            PinWon => "desafío de la galería de pines superado",
            _ => "desafío final de la galería de pines"
        };
        Log.Info($"Minijuego: {what} ({amount})");
        if (!_session.CanSend) {
            return;
        }

        var writer = _session.Begin(Message);
        writer.WriteByte(kind);
        writer.WriteByte((byte) Mathf.Clamp(amount, 0, 255));
        _session.End();
    }

    private void OnRound(SessionPlayer from, PacketReader reader) {
        var kind = reader.ReadByte();
        var amount = reader.ReadByte();
        if (from == null || from.IsLocal || kind < Won || kind > PinFinal) {
            return;
        }

        var name = from.Name.Length > 0 ? from.Name : Lang.F("jugador {0}", "player {0}", from.Id);
        var text = kind switch {
            Won => Lang.F("{0} ganó una ronda a los dados (+{1})", "{0} won a dice round (+{1})", name, amount),
            Lost => Lang.F("{0} perdió una ronda a los dados (-{1})", "{0} lost a dice round (-{1})", name, amount),
            Beat => Lang.F("{0} dejó sin banca al peregrino de los dados", "{0} broke the dice pilgrim's bank", name),
            TavernBeat => Lang.F("{0} dejó sin banca al tabernero de los dados", "{0} broke the tavern dice player's bank", name),
            PinWon => Lang.F("{0} superó el desafío {1} de la galería de pines", "{0} beat pin gallery challenge {1}", name, amount),
            _ => Lang.F("{0} jugó el desafío final de la galería de pines", "{0} played the pin gallery's final challenge", name)
        };
        Log.Info($"Minijuego: {text}");
        Notice.Info(text, 4f);
    }
}
