using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using SilksongCoop.Game.Features;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.World;

/// <summary>
/// La copia del mundo para los invitados: mientras juegan, el anfitrión manda a cada uno su mundo (partida y personajes, con el
/// resumen de cada clave en lugar de la clave) por la cola de baja prioridad, y cada invitado lo deja en su bandeja
/// (<see cref="WorldCopies"/>) para hostearlo si el anfitrión no está. Armar, comprimir y escribir van en otro hilo.
/// </summary>
internal sealed partial class WorldSync {
    /// <summary>Tipo de la transferencia grande con la copia (host → invitado).</summary>
    private const byte LargeWorldCopy = 6;

    /// <summary>Como mucho una copia cada tanto a cada invitado, y solo si el mundo se guardó desde la anterior.</summary>
    private const float CopyIntervalSeconds = 120f;

    /// <summary>Tras recibir el mundo, el invitado espera esto antes de la primera copia: ya tiene bastante con entrar.</summary>
    private const float CopyFirstDelaySeconds = 10f;

    /// <summary>Cada cuánto se mira si a algún invitado le toca la copia.</summary>
    private const float CopyCheckSeconds = 5f;

    private sealed class CopyTarget {
        /// <summary>Guardados del mundo que tenía la última que se le mandó (null: ninguna).</summary>
        public Dictionary<string, long> Sent;

        public float LastSent;
    }

    /// <summary>Invitados que ya recibieron el mundo.</summary>
    private readonly Dictionary<ushort, CopyTarget> _copyTargets = new();

    private bool _buildingCopy;
    private float _nextCopyCheck;
    private bool _copyTooBigReported;

    /// <summary>Identificador del mundo del anfitrión (en el invitado); null si aún no se sabe.</summary>
    private string _hostWorldUid;

    /// <summary>Lo que ya se dijo en esta conexión sobre la copia: un aviso de cada, no uno cada dos minutos.</summary>
    private readonly HashSet<CopyOutcome> _copyNoticed = new();

    private void ResetCopies() {
        _copyTargets.Clear();
        _buildingCopy = false;
        _nextCopyCheck = 0f;
        _copyTooBigReported = false;
        _hostWorldUid = null;
        _copyNoticed.Clear();
    }

    // =====================================================================================================
    // Host: enviar
    // =====================================================================================================

    /// <summary>El invitado recibió el mundo: desde ahora le toca la copia.</summary>
    private void AddCopyTarget(ushort id) =>
        _copyTargets[id] = new CopyTarget { LastSent = Time.unscaledTime - CopyIntervalSeconds + CopyFirstDelaySeconds };

    private void UpdateCopies() {
        var now = Time.unscaledTime;
        if (_buildingCopy || _copyTargets.Count == 0 || now < _nextCopyCheck) {
            return;
        }

        _nextCopyCheck = now + CopyCheckSeconds;
        var world = CoopSaves.ActiveWorld;
        // Un mundo de Acero se pierde si cae el anfitrión: una copia lo devolvería
        if (world == null || !CoopSaves.IsHostWorld || world.IsNew || world.Mode == CoopWorldMode.SteelSoul ||
            !WorldCopyPacket.IsHash(world.Uid) || world.Clock == null || !HostSettings.ShareWorldCopy ||
            // Recién juntado y sin guardar: lo del disco aún no lo tiene, y a quien lo trajo no le serviría
            world.MergedClock != null) {
            return;
        }

        List<ushort> due = null;
        foreach (var pair in _copyTargets) {
            if (now - pair.Value.LastSent >= CopyIntervalSeconds &&
                (pair.Value.Sent == null || !WorldClock.Includes(pair.Value.Sent, world.Clock))) {
                (due ??= new List<ushort>()).Add(pair.Key);
            }
        }

        if (due == null) {
            return;
        }

        // La ficha se copia aquí, en el hilo del juego: el otro hilo no toca el objeto del mundo
        _buildingCopy = true;
        var snapshot = world.Snapshot();
        var session = _session;
        MainThread.Run("Copia del mundo", () => {
            try {
                return WorldStore.BuildCopy(snapshot)?.Pack();
            } catch (Exception e) {
                Log.Warn($"Copia del mundo: no se pudo armar ({e.GetType().Name}: {e.Message})");
                return null;
            }
        }, data => {
            if (_session != session || session == null) {
                return;
            }

            _buildingCopy = false;
            SendCopies(due, snapshot.Clock, data);
        });
    }

    private void SendCopies(List<ushort> targets, Dictionary<string, long> clock, byte[] data) {
        if (data is { Length: > WorldCopyPacket.MaxCompressedBytes }) {
            if (!_copyTooBigReported) {
                _copyTooBigReported = true;
                Log.Warn($"Copia del mundo: pesa {data.Length / 1024} KB y el máximo es {WorldCopyPacket.MaxCompressedBytes / 1024} KB; no se envía");
            }

            data = null;
        }

        foreach (var id in targets) {
            if (!_copyTargets.TryGetValue(id, out var target) || !_session.TryGetPlayer(id, out var player)) {
                continue;
            }

            // Falle o no, hasta dentro de 2 minutos no se vuelve a intentar con él
            target.LastSent = Time.unscaledTime;
            if (data == null) {
                continue;
            }

            _session.SendLargeTo(player, LargeWorldCopy, data, lowPriority: true);
            target.Sent = clock;
            Log.Info($"Copia del mundo enviada al jugador {id} ({data.Length / 1024} KB)");
        }
    }

    /// <summary>Diagnóstico: la copia sale ya a todos, sin esperar los 2 minutos (guarda antes el mundo).</summary>
    internal void ForceCopyNow() {
        foreach (var target in _copyTargets.Values) {
            target.Sent = null;
            target.LastSent = float.NegativeInfinity;
        }

        _nextCopyCheck = 0f;
    }

    // =====================================================================================================
    // Invitado: recibir
    // =====================================================================================================

    private void ReceiveCopy(byte[] data) {
        if (CoopSaves.ActiveWorld != null && CoopSaves.IsHostWorld) {
            Log.Warn("Copia del mundo recibida con un mundo propio abierto: se ignora");
            return;
        }

        var session = _session;
        MainThread.Run("Copia del mundo recibida", () => {
            try {
                return WorldCopies.Receive(data);
            } catch (InvalidDataException e) {
                Log.Warn($"Copia del mundo recibida: no es válida ({e.Message}); se ignora");
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Log.Warn($"Copia del mundo recibida: no se pudo guardar ({e.Message})");
            }

            return (Outcome: default, Header: null);
        }, result => {
            if (result.Header != null && _session == session && session != null) {
                ShowCopyResult(result.Outcome, result.Header, data.Length);
            }
        });
    }

    private void ShowCopyResult(CopyOutcome outcome, WorldCopyPacket header, int bytes) {
        _hostWorldUid = header.Uid;
        var first = _copyNoticed.Add(outcome);
        switch (outcome) {
            case CopyOutcome.New:
            case CopyOutcome.Newer:
                Log.Info($"Copia del mundo {header.Name} recibida ({bytes / 1024} KB): pasa a la lista de mundos al volver al título");
                // Un solo aviso, aunque la primera sea un mundo nuevo y las demás lo actualicen
                if (first && _copyNoticed.Add(outcome == CopyOutcome.New ? CopyOutcome.Newer : CopyOutcome.New) && HostSettings.ShowNotices) {
                    Notice.Show(Lang.F("Se guarda una copia de este mundo en tu PC: si {0} no está, puedes hostearlo tú",
                        "A copy of this world is saved on your PC: if {0} is not around, you can host it yourself", header.OwnerName), 8f);
                }

                break;
            case CopyOutcome.Diverged:
                Log.Info($"Copia del mundo {header.Name}: este PC lo jugó por su lado y aún no está junto; no se toca");
                break;
            case CopyOutcome.NoRoom:
                if (first) {
                    Log.Warn($"Copia del mundo {header.Name}: no queda sitio, ya hay {WorldStore.MaxWorlds} mundos");
                    if (HostSettings.ShowNotices) {
                        Notice.Show(Lang.F("No queda sitio para la copia de este mundo: ya hay {0}. Borra uno si quieres poder hostearlo.",
                            "There is no room for a copy of this world: there are already {0}. Delete one if you want to be able to host it.",
                            WorldStore.MaxWorlds), 10f);
                    }
                }

                break;
        }
    }

    /// <summary>El personaje de este PC, en cada guardado, también para su copia del mundo.</summary>
    private void KeepForCopy(JObject character) {
        if (_hostWorldUid != null) {
            WorldCopies.StoreOwn(_hostWorldUid, character);
        }
    }
}
