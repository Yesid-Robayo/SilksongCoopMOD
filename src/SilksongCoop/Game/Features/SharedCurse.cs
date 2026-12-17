using System;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Game.World;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Los avisos de la maldición de la Bruja del Bosque y de su cura. Desde la 0.72.0 son de cada jugador, como la capa
/// (<see cref="IndividualQuests"/>): cada uno acepta la maldición de la bruja, vive su recuerdo y se cura en el doctor de
/// Belltown con sus propios alfileres, y recibe su blasón de la Bruja al curarse. Antes eran del grupo: quien estaba en la
/// misma sala iba también a la maldición y la cura de uno curaba a todos, y así solo uno vivía la experiencia.
/// <list type="bullet">
/// <item>cuando la bruja se lleva a un jugador (FSM «Dialogue» de «Wood Witch», estado «Change Scene»), los demás ven
/// «La bruja maldijo a …»;</item>
/// <item>cuando el doctor cura a un jugador (FSM «Dialogue» de «Doctor Fly», estado «Crest Change»), los demás ven
/// «… se curó de la maldición».</item>
/// </list>
/// </summary>
internal sealed class SharedCurse {
    /// <summary>La maldición o la cura de un jugador (jugador → todos; un byte de tipo y la sala).</summary>
    public const MessageType Message = (MessageType) 109;

    private const byte KindCursed = 0;
    private const byte KindCured = 1;

    private const string WitchObject = "Wood Witch";
    private const string WitchState = "Change Scene";
    private const string DoctorObject = "Doctor Fly";
    private const string DoctorState = "Crest Change";
    private const string DialogueFsm = "Dialogue";

    private static SharedCurse _current;

    private GameSession _session;
    private int _sent;
    private int _received;

    static SharedCurse() {
        MessageRoutes.Register(Message, Route.Everyone, reliable: true);
    }

    public static void Install(Harmony harmony) {
        var enter = AccessTools.Method(typeof(Fsm), "EnterState", new[] { typeof(FsmState) });
        if (enter == null) {
            Log.Warn("Avisos de la maldición: no se encontró Fsm.EnterState; no se avisará de la maldición ni de la cura");
            return;
        }

        harmony.Patch(enter, prefix: new HarmonyMethod(typeof(SharedCurse), nameof(EnterStatePrefix)));
    }

    public void Attach(GameSession session, SharedProgress progress) {
        Detach();
        _session = session;
        _current = this;
        session.On(Message, OnMessage);
    }

    public void Detach() {
        _session?.On(Message, null);
        if (_current == this) {
            _current = null;
        }

        _session = null;
    }

    private static void EnterStatePrefix(Fsm __instance, FsmState state) {
        var current = _current;
        if (current == null || state == null || __instance == null || __instance.Name != DialogueFsm) {
            return;
        }

        try {
            var owner = __instance.GameObject;
            if (owner == null) {
                return;
            }

            if (state.Name == WitchState && owner.name == WitchObject) {
                current.Send(KindCursed);
            } else if (state.Name == DoctorState && owner.name == DoctorObject) {
                current.Send(KindCured);
            }
        } catch (Exception e) {
            Log.Warn($"Avisos de la maldición: {e.Message}");
        }
    }

    private void Send(byte kind) {
        var scene = CoopRunner.CurrentScene();
        _sent++;
        Log.Info(kind == KindCursed
            ? $"La bruja maldice a Hornet en {scene}: es de cada jugador, a los demás solo se les avisa"
            : $"El doctor cura la maldición de Hornet en {scene}: es de cada jugador, a los demás solo se les avisa");
        if (_session == null || !_session.CanSend || scene.Length == 0) {
            return;
        }

        var writer = _session.Begin(Message);
        writer.WriteByte(kind);
        ReviveFrame.WriteScene(writer, scene);
        _session.End();
    }

    private void OnMessage(SessionPlayer from, PacketReader reader) {
        var kind = reader.ReadByte();
        if (from == null || !ReviveFrame.TryReadScene(reader, out var scene) || kind > KindCured) {
            return;
        }

        _received++;
        var name = from.Name.Length > 0 ? from.Name : Lang.F("jugador {0}", "player {0}", from.Id);
        if (kind == KindCursed) {
            Log.Info($"La bruja maldijo al jugador {from.Id} en {scene}: aquí solo el aviso");
            Notice.Info(Lang.F("La bruja maldijo a {0}", "The witch cursed {0}", name), 6f);
        } else {
            Log.Info($"El jugador {from.Id} se curó de la maldición en {scene}: aquí solo el aviso");
            Notice.Info(Lang.F("{0} se curó de la maldición", "{0} was cured of the curse", name), 6f);
        }
    }

    public string Describe() => $"maldición[avisos enviados={_sent} recibidos={_received}]";
}
