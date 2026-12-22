using System;
using System.Collections.Generic;
using System.Text;
using HutongGames.PlayMaker;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Las variables de un director que guía a un jefe (Bailarines de Engranaje). Quien lo sigue solo veía el estado en que
/// acababa cada cuadro: los que pasan en un instante («Set Phase 2») se los saltaba, y su copia seguía en la fase 1. Si
/// luego le tocaba la pelea (el otro caía, abría la pausa o se iba), los bailarines llegaban a 0 de vida sin que nada los
/// diera por vencidos, con la música parada y sin poder pegarles: el jefe no se podía ganar.
/// <para>
/// Quien lo corre las manda detrás de cada cambio de estado (una vez por compás) si algo cambió, y también con el
/// traspaso. Van por índice, porque el juego de cada PC tiene las mismas FSM. De los objetos, solo los que cambiaron desde
/// que cargó la sala y están dentro del director (qué bailarín queda en pie, el patrón elegido), por su ruta.
/// </para>
/// </summary>
internal sealed partial class EnemySync {
    /// <summary>Variables de un director (quien lo corre → los de la sala).</summary>
    public const MessageType DirectorVarsMessage = (MessageType) 146;

    private const int DirectorVarsBudget = 900;
    private const int MaxDirectorFsms = 8;
    private const int MaxDirectorText = 48;
    private const int MaxDirectorPath = 96;

    /// <summary>Los objetos de las variables de cada FSM al revisar la sala (los mismos en todos los PC).</summary>
    private static GameObject[][] ReadObjectVariables(PlayMakerFSM[] fsms) {
        var all = new GameObject[fsms.Length][];
        for (var f = 0; f < fsms.Length; f++) {
            var variables = fsms[f].FsmVariables.GameObjectVariables;
            all[f] = new GameObject[variables.Length];
            for (var i = 0; i < variables.Length; i++) {
                all[f][i] = variables[i].Value;
            }
        }

        return all;
    }

    /// <summary>Manda las variables del director si algo cambió desde la última vez (o siempre, con <paramref name="force"/>).</summary>
    private void SendDirectorVars(Director director, bool force) {
        if (director.Lead == null || director.InitialObjects == null || !_session.CanSend) {
            return;
        }

        var signature = DirectorVarsSignature(director);
        if (!force && signature == director.VarsSent) {
            return;
        }

        director.VarsSent = signature;
        var writer = _session.Begin(DirectorVarsMessage);
        writer.WriteUShort(_sceneHash);
        writer.WriteUInt(director.Id);
        var count = Math.Min(director.Fsms.Length, MaxDirectorFsms);
        writer.WriteByte((byte) count);
        var start = writer.Length;
        for (var f = 0; f < count; f++) {
            var variables = director.Fsms[f] != null ? director.Fsms[f].FsmVariables : null;
            // Cada FSM que queda necesita sitio para sus cinco cuentas
            int Left() => DirectorVarsBudget - (writer.Length - start) - (count - f) * 5;
            var ints = Math.Min(Math.Min(variables?.IntVariables.Length ?? 0, 255), Math.Max(0, Left() / 4));
            writer.WriteByte((byte) ints);
            for (var i = 0; i < ints; i++) {
                writer.WriteInt(variables.IntVariables[i].Value);
            }

            var bools = Math.Min(Math.Min(variables?.BoolVariables.Length ?? 0, 255), Math.Max(0, Left()));
            writer.WriteByte((byte) bools);
            for (var i = 0; i < bools; i++) {
                writer.WriteBool(variables.BoolVariables[i].Value);
            }

            var floats = Math.Min(Math.Min(variables?.FloatVariables.Length ?? 0, 255), Math.Max(0, Left() / 4));
            writer.WriteByte((byte) floats);
            for (var i = 0; i < floats; i++) {
                var value = variables.FloatVariables[i].Value;
                writer.WriteFloat(float.IsNaN(value) || float.IsInfinity(value) ? 0f : value);
            }

            _directorPairs.Clear();
            var left = Left();
            for (var i = 0; variables != null && i < variables.StringVariables.Length && i < 255; i++) {
                AddDirectorPair(i, variables.StringVariables[i].Value ?? string.Empty, MaxDirectorText, ref left);
            }

            WriteDirectorPairs(writer);
            _directorPairs.Clear();
            left = Left();
            var objects = variables?.GameObjectVariables;
            for (var i = 0; objects != null && i < objects.Length && i < 255; i++) {
                var value = objects[i].Value;
                if (value == director.InitialObjects[f][i] && !director.ChangedObjects.Contains((f, i))) {
                    continue;
                }

                if (value == null) {
                    AddDirectorPair(i, string.Empty, MaxDirectorPath, ref left);
                } else if (value.transform.IsChildOf(director.Go.transform) && value != director.Go) {
                    AddDirectorPair(i, PathUnder(value.transform, director.Go.transform), MaxDirectorPath, ref left);
                } else {
                    continue;
                }

                director.ChangedObjects.Add((f, i));
            }

            WriteDirectorPairs(writer);
        }

        _session.End();
        var phase = PhaseOf(director);
        if (phase == director.PhaseSent) {
            return;
        }

        // Al cambiar de fase el director también cambia variables de los jefes («Will Die»: el próximo aturdimiento los
        // mata). Si quien los mueve se desconecta no hay traspaso que las lleve
        director.PhaseSent = phase;
        foreach (var enemy in _enemies.Values) {
            if (enemy == director.Lead || enemy.Leader == director.Lead) {
                SendHandoverVars(enemy, quiet: true);
            }
        }
    }

    /// <summary>La fase de la pelea que lleva el director (0 si no la tiene).</summary>
    private static int PhaseOf(Director director) {
        foreach (var fsm in director.Fsms) {
            var phase = fsm != null ? fsm.FsmVariables.FindFsmInt("Phase") : null;
            if (phase != null) {
                return phase.Value;
            }
        }

        return 0;
    }

    private readonly List<KeyValuePair<byte, string>> _directorPairs = new();

    private void AddDirectorPair(int index, string text, int max, ref int left) {
        var bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > max || bytes + 2 > left) {
            return;
        }

        left -= bytes + 2;
        _directorPairs.Add(new KeyValuePair<byte, string>((byte) index, text));
    }

    private void WriteDirectorPairs(PacketWriter writer) {
        writer.WriteByte((byte) _directorPairs.Count);
        foreach (var pair in _directorPairs) {
            writer.WriteByte(pair.Key);
            writer.WriteString(pair.Value);
        }
    }

    private static string PathUnder(Transform child, Transform root) {
        var path = child.name;
        for (var t = child.parent; t != null && t != root; t = t.parent) {
            path = t.name + "/" + path;
        }

        return path;
    }

    /// <summary>Una huella de lo que se manda, para no repetirlo si no cambió nada.</summary>
    private static int DirectorVarsSignature(Director director) {
        unchecked {
            var hash = 17;
            foreach (var fsm in director.Fsms) {
                var variables = fsm != null ? fsm.FsmVariables : null;
                if (variables == null) {
                    continue;
                }

                foreach (var variable in variables.IntVariables) {
                    hash = hash * 31 + variable.Value;
                }

                foreach (var variable in variables.BoolVariables) {
                    hash = hash * 31 + (variable.Value ? 1 : 2);
                }

                foreach (var variable in variables.FloatVariables) {
                    hash = hash * 31 + variable.Value.GetHashCode();
                }

                foreach (var variable in variables.StringVariables) {
                    hash = hash * 31 + (variable.Value?.GetHashCode() ?? 0);
                }

                foreach (var variable in variables.GameObjectVariables) {
                    hash = hash * 31 + (variable.Value != null ? variable.Value.GetInstanceID() : 0);
                }
            }

            return hash;
        }
    }

    private void OnDirectorVars(SessionPlayer from, PacketReader reader) {
        var sceneHash = reader.ReadUShort();
        var id = reader.ReadUInt();
        int count = reader.ReadByte();
        if (count > MaxDirectorFsms || !InMyScene(from, sceneHash)) {
            return;
        }

        Director director = null;
        foreach (var candidate in _directors) {
            if (candidate.Id == id && candidate.Lead != null && candidate.Go != null) {
                director = candidate;
                break;
            }
        }

        // Quien ya lo corre sigue con las suyas
        if (director == null || Leads(director)) {
            return;
        }

        for (var f = 0; f < count; f++) {
            var variables = f < director.Fsms.Length && director.Fsms[f] != null ? director.Fsms[f].FsmVariables : null;
            int n = reader.ReadByte();
            for (var i = 0; i < n; i++) {
                var value = reader.ReadInt();
                if (i < (variables?.IntVariables.Length ?? 0)) {
                    variables.IntVariables[i].Value = value;
                }
            }

            n = reader.ReadByte();
            for (var i = 0; i < n; i++) {
                var value = reader.ReadBool();
                if (i < (variables?.BoolVariables.Length ?? 0)) {
                    variables.BoolVariables[i].Value = value;
                }
            }

            n = reader.ReadByte();
            for (var i = 0; i < n; i++) {
                var value = reader.ReadFloat();
                if (i < (variables?.FloatVariables.Length ?? 0) && !float.IsNaN(value) && !float.IsInfinity(value)) {
                    variables.FloatVariables[i].Value = value;
                }
            }

            n = reader.ReadByte();
            for (var i = 0; i < n; i++) {
                int index = reader.ReadByte();
                var text = reader.ReadString(MaxDirectorText);
                if (index < (variables?.StringVariables.Length ?? 0)) {
                    variables.StringVariables[index].Value = text;
                }
            }

            n = reader.ReadByte();
            for (var i = 0; i < n; i++) {
                int index = reader.ReadByte();
                var path = reader.ReadString(MaxDirectorPath);
                if (index >= (variables?.GameObjectVariables.Length ?? 0)) {
                    continue;
                }

                var target = path.Length > 0 ? director.Go.transform.Find(path) : null;
                if (path.Length == 0 || target != null) {
                    variables.GameObjectVariables[index].Value = target != null ? target.gameObject : null;
                }
            }
        }
    }

    /// <summary>El director que guía a este jefe (no a su seguidor); null si ninguno.</summary>
    private Director LedDirectorOf(Enemy enemy) {
        foreach (var director in _directors) {
            if (director.Lead != null && director.Lead == enemy && director.Go != null) {
                return director;
            }
        }

        return null;
    }
}
