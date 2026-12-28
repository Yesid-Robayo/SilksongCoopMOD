using System;
using System.Collections.Generic;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Net;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Lo que un enemigo le apunta a lo que acaba de crear, en las variables de su FSM: el Último Juez le pone a cada ola de
/// fuego hacia dónde va y cuánto espera, Trobbio a sus bombas la velocidad y Karmelita a sus hoces la fuerza que las curva.
/// La copia de los demás PC nacía con las del prefab (casi siempre 0): se quedaba quieta o salía recta. Viajan las que son
/// distintas de las del prefab al final del frame, con su valor.
/// </summary>
internal sealed partial class EnemySync {
    private const int MaxSpawnVars = 12;

    private enum SpawnVarKind : byte {
        Float,
        Int,
        Bool,
        Vector3
    }

    private struct SpawnVar {
        public byte Fsm;
        public SpawnVarKind Kind;
        public uint Name;
        public Vector3 Value;
    }

    private static readonly List<SpawnVar> SentSpawnVars = new(MaxSpawnVars);
    private static readonly List<SpawnVar> ReceivedSpawnVars = new(MaxSpawnVars);
    private readonly HashSet<string> _loggedSpawnVars = new();

    private static void InstallSpawnVars(Harmony harmony) {
        // Lo que se lanza en arco (FlingObjectsFromGlobalPool) recibe su aviso por el componente, no por un destino de FSM
        var send = AccessTools.Method(typeof(PlayMakerFSM), nameof(PlayMakerFSM.SendEvent), new[] { typeof(string) });
        if (send != null) {
            harmony.Patch(send, prefix: new HarmonyMethod(typeof(EnemySync), nameof(DirectEventPrefix)));
        } else {
            Log.Warn("No se encontró PlayMakerFSM.SendEvent: algo de lo que lanzan los enemigos no recibirá su aviso en los otros PC");
        }
    }

    private static void DirectEventPrefix(PlayMakerFSM __instance, string __0) {
        if (PendingSpawns.Count == 0 || _context == null || _spawningRemote || string.IsNullOrEmpty(__0) || __instance == null ||
            !IsPendingSpawn(__instance.gameObject)) {
            return;
        }

        AddSpawnEvent(__instance.gameObject, __0);
    }

    private void WriteSpawnVars(PacketWriter writer, in Created created) {
        SentSpawnVars.Clear();
        if (created.Source != null) {
            try {
                CollectSpawnVars(created.Source, created.Copy);
            } catch (Exception e) {
                Log.Warn($"Variables de «{created.Prefab}»: {e.GetType().Name}: {e.Message}");
                SentSpawnVars.Clear();
            }
        }

        writer.WriteByte((byte) SentSpawnVars.Count);
        foreach (var item in SentSpawnVars) {
            writer.WriteByte(item.Fsm);
            writer.WriteByte((byte) item.Kind);
            writer.WriteUInt(item.Name);
            writer.WriteFloat(item.Value.x);
            if (item.Kind == SpawnVarKind.Vector3) {
                writer.WriteFloat(item.Value.y);
                writer.WriteFloat(item.Value.z);
            }
        }
    }

    private static void CollectSpawnVars(GameObject prefab, GameObject copy) {
        var fsms = copy.GetComponents<PlayMakerFSM>();
        var sources = prefab.GetComponents<PlayMakerFSM>();
        for (var i = 0; i < fsms.Length && i < sources.Length && i < byte.MaxValue; i++) {
            var now = fsms[i].FsmVariables;
            var before = sources[i].FsmVariables;
            if (now == null || before == null || fsms[i].FsmName != sources[i].FsmName) {
                continue;
            }

            for (var v = 0; v < now.FloatVariables.Length && v < before.FloatVariables.Length; v++) {
                var value = now.FloatVariables[v].Value;
                if (!Mathf.Approximately(value, before.FloatVariables[v].Value)) {
                    AddSpawnVar(i, SpawnVarKind.Float, now.FloatVariables[v], before.FloatVariables[v], new Vector3(value, 0f, 0f));
                }
            }

            for (var v = 0; v < now.IntVariables.Length && v < before.IntVariables.Length; v++) {
                var value = now.IntVariables[v].Value;
                if (value != before.IntVariables[v].Value) {
                    AddSpawnVar(i, SpawnVarKind.Int, now.IntVariables[v], before.IntVariables[v], new Vector3(value, 0f, 0f));
                }
            }

            for (var v = 0; v < now.BoolVariables.Length && v < before.BoolVariables.Length; v++) {
                var value = now.BoolVariables[v].Value;
                if (value != before.BoolVariables[v].Value) {
                    AddSpawnVar(i, SpawnVarKind.Bool, now.BoolVariables[v], before.BoolVariables[v], new Vector3(value ? 1f : 0f, 0f, 0f));
                }
            }

            for (var v = 0; v < now.Vector3Variables.Length && v < before.Vector3Variables.Length; v++) {
                var value = now.Vector3Variables[v].Value;
                if (value != before.Vector3Variables[v].Value) {
                    AddSpawnVar(i, SpawnVarKind.Vector3, now.Vector3Variables[v], before.Vector3Variables[v], value);
                }
            }
        }
    }

    private static void AddSpawnVar(int fsm, SpawnVarKind kind, NamedVariable now, NamedVariable before, Vector3 value) {
        if (SentSpawnVars.Count >= MaxSpawnVars || string.IsNullOrEmpty(now.Name) || now.Name != before.Name || !Sane(value.x) ||
            !Sane(value.y) || !Sane(value.z)) {
            return;
        }

        SentSpawnVars.Add(new SpawnVar { Fsm = (byte) fsm, Kind = kind, Name = EnemyFrame.Hash(now.Name), Value = value });
    }

    /// <summary>Lee las variables de lo creado en <see cref="ReceivedSpawnVars"/>; false si el mensaje no es válido.</summary>
    private static bool ReadSpawnVars(PacketReader reader) {
        ReceivedSpawnVars.Clear();
        var count = reader.ReadByte();
        if (count > MaxSpawnVars) {
            return false;
        }

        for (var i = 0; i < count; i++) {
            var item = new SpawnVar { Fsm = reader.ReadByte(), Kind = (SpawnVarKind) reader.ReadByte(), Name = reader.ReadUInt() };
            var x = reader.ReadFloat();
            var vector = item.Kind == SpawnVarKind.Vector3;
            item.Value = new Vector3(x, vector ? reader.ReadFloat() : 0f, vector ? reader.ReadFloat() : 0f);
            if (item.Kind > SpawnVarKind.Vector3 || !Sane(item.Value.x) || !Sane(item.Value.y) || !Sane(item.Value.z)) {
                return false;
            }

            ReceivedSpawnVars.Add(item);
        }

        return true;
    }

    private void ApplySpawnVars(GameObject copy, string prefab) {
        if (copy == null || ReceivedSpawnVars.Count == 0) {
            return;
        }

        var fsms = copy.GetComponents<PlayMakerFSM>();
        var applied = 0;
        foreach (var item in ReceivedSpawnVars) {
            var variables = item.Fsm < fsms.Length ? fsms[item.Fsm].FsmVariables : null;
            if (variables == null) {
                continue;
            }

            switch (item.Kind) {
                case SpawnVarKind.Float when FindVar(variables.FloatVariables, item.Name) is { } number:
                    number.Value = item.Value.x;
                    applied++;
                    break;
                case SpawnVarKind.Int when FindVar(variables.IntVariables, item.Name) is { } whole:
                    whole.Value = Mathf.RoundToInt(item.Value.x);
                    applied++;
                    break;
                case SpawnVarKind.Bool when FindVar(variables.BoolVariables, item.Name) is { } flag:
                    flag.Value = item.Value.x > 0.5f;
                    applied++;
                    break;
                case SpawnVarKind.Vector3 when FindVar(variables.Vector3Variables, item.Name) is { } vector:
                    vector.Value = item.Value;
                    applied++;
                    break;
            }
        }

        if (applied > 0 && _loggedSpawnVars.Add(prefab)) {
            Log.Info($"Copia de «{prefab}»: nace con {applied} valores que le puso su creador, como en el PC que lo mueve");
        }
    }

    private static T FindVar<T>(T[] variables, uint name) where T : NamedVariable {
        foreach (var variable in variables) {
            if (variable != null && EnemyFrame.Hash(variable.Name ?? string.Empty) == name) {
                return variable;
            }
        }

        return null;
    }
}
