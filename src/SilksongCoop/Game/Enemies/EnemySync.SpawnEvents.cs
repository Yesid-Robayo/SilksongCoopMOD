using System;
using System.Collections.Generic;
using System.Text;
using HutongGames.PlayMaker;
using SilksongCoop.Net;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// El aviso que un enemigo le manda a lo que acaba de crear, en el mismo estado en que lo crea: es lo que le dice qué hacer.
/// Moorwing saca su hoja del pool y le manda «FLAP SHOT», «FLAP SHOT CURVE» o «DOWN SHOT NEW», y con él empieza a volar
/// en curva hasta que se clava o se deshace; Karmelita, los tiradores de coral y otros hacen lo mismo. La copia de los
/// demás PC no lo recibía: se quedaba esperándolo, salía recta con la velocidad del primer instante y acababa quieta en el
/// aire. Ahora el aviso viaja con lo creado y la copia lo recibe al nacer.
/// </summary>
internal sealed partial class EnemySync {
    private const int MaxSpawnEvents = 3;
    private const int MaxSpawnEventBytes = 32;

    /// <summary>Avisos recibidos en este frame por lo creado en él (se vacía al mandarlo).</summary>
    private static readonly Dictionary<GameObject, List<string>> SpawnEvents = new();

    /// <summary>Una FSM manda un evento a un objeto: si lo acaba de crear el enemigo en cuyo contexto corre, se apunta.</summary>
    private static void NoteSpawnEvent(Fsm sender, FsmEventTarget eventTarget, FsmEvent fsmEvent) {
        if (PendingSpawns.Count == 0 || sender == null || eventTarget == null || string.IsNullOrEmpty(fsmEvent?.Name)) {
            return;
        }

        var target = eventTarget.target switch {
            FsmEventTarget.EventTarget.GameObject or FsmEventTarget.EventTarget.GameObjectFSM =>
                sender.GetOwnerDefaultTarget(eventTarget.gameObject),
            FsmEventTarget.EventTarget.FSMComponent => eventTarget.fsmComponent != null ? eventTarget.fsmComponent.gameObject : null,
            _ => null
        };
        // Lo que se manda él mismo ya lo hará su copia
        if (target == null || sender.GameObject == target || !IsPendingSpawn(target)) {
            return;
        }

        AddSpawnEvent(target, fsmEvent.Name);
    }

    private static void AddSpawnEvent(GameObject target, string name) {
        if (!SpawnEvents.TryGetValue(target, out var events)) {
            SpawnEvents[target] = events = new List<string>(1);
        }

        // El mismo aviso puede pasar por los dos caminos (la FSM que lo manda y el componente que lo recibe)
        if (events.Count < MaxSpawnEvents && !events.Contains(name) && Encoding.UTF8.GetByteCount(name) <= MaxSpawnEventBytes) {
            events.Add(name);
        }
    }

    private static bool IsPendingSpawn(GameObject target) {
        foreach (var created in PendingSpawns) {
            if (created.Copy == target) {
                return true;
            }
        }

        return false;
    }

    private static void WriteSpawnEvents(PacketWriter writer, GameObject copy) {
        if (!SpawnEvents.TryGetValue(copy, out var events)) {
            writer.WriteByte(0);
            return;
        }

        writer.WriteByte((byte) events.Count);
        foreach (var name in events) {
            writer.WriteString(name);
        }
    }

    private static readonly List<string> ReceivedSpawnEvents = new(MaxSpawnEvents);
    private readonly HashSet<string> _loggedSpawnEvents = new();

    /// <summary>Lee los avisos de lo creado en <see cref="ReceivedSpawnEvents"/>; false si el mensaje no es válido.</summary>
    private static bool ReadSpawnEvents(PacketReader reader) {
        ReceivedSpawnEvents.Clear();
        var count = reader.ReadByte();
        if (count > MaxSpawnEvents) {
            return false;
        }

        for (var i = 0; i < count; i++) {
            ReceivedSpawnEvents.Add(reader.ReadName(MaxSpawnEventBytes));
        }

        return true;
    }

    /// <summary>La copia ya está en su sitio, con su tamaño y su velocidad: recibe lo que su creador le mandó a la original.</summary>
    private void SendSpawnEvents(GameObject copy, string prefab) {
        if (copy == null || ReceivedSpawnEvents.Count == 0) {
            return;
        }

        var fsms = copy.GetComponents<PlayMakerFSM>();
        foreach (var name in ReceivedSpawnEvents) {
            if (_loggedSpawnEvents.Add(prefab + name)) {
                Log.Info($"Copia de «{prefab}»: recibe «{name}» de su creador, como en el PC que lo mueve");
            }

            foreach (var fsm in fsms) {
                try {
                    fsm.SendEvent(name);
                } catch (Exception e) {
                    Log.Warn($"«{name}» a la copia de «{prefab}» ({fsm.FsmName}): {e.GetType().Name}: {e.Message}");
                }
            }
        }
    }
}
