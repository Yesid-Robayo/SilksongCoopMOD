using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Newtonsoft.Json.Linq;
using SilksongCoop.Util;

namespace SilksongCoop.Game.World;

/// <summary>
/// Pone en la partida en marcha lo que otro grupo jugó por su lado (<see cref="MergePlan"/>), un poco en cada cuadro y por el
/// mismo camino que un cambio que llega en vivo: la sala actual lo ve y los demás conectados lo reciben. Cada dato se mira contra
/// el valor de ese momento, que pudo avanzar desde que se calculó el plan.
/// </summary>
internal sealed partial class SharedProgress {
    /// <summary>Cambios por cuadro como mucho con más gente conectada: cada uno es un mensaje para cada uno.</summary>
    private const int MaxMergedPerFrame = 48;

    private static Dictionary<string, (FieldKind Kind, int Index)> _mergeFields;

    private static Dictionary<string, (FieldKind Kind, int Index)> MergeFields {
        get {
            if (_mergeFields != null) {
                return _mergeFields;
            }

            var fields = new Dictionary<string, (FieldKind, int)>(StringComparer.Ordinal);
            Add(BoolFields, _ => FieldKind.Bool);
            Add(IntFields, name => Counters.Contains(name) ? FieldKind.Counter : BitMasks.Contains(name) ? FieldKind.Mask : FieldKind.Int);
            Add(LongFields, _ => FieldKind.LongMask);
            Add(FloatFields, _ => FieldKind.Float);
            Add(TextFields, _ => FieldKind.Text);
            Add(SetFields, _ => FieldKind.Set);
            Add(JsonFields, _ => FieldKind.Data);
            return _mergeFields = fields;

            void Add(System.Reflection.FieldInfo[] list, Func<string, FieldKind> kind) {
                for (var i = 0; i < list.Length; i++) {
                    fields[list[i].Name] = (kind(list[i].Name), i);
                }
            }
        }
    }

    /// <summary>Qué se junta de dos ramas del mundo: lo mismo que se comparte en vivo. Se puede usar desde otro hilo.</summary>
    internal static MergeRules MergeRulesFor(bool sharedMap) {
        var fields = MergeFields;
        return new MergeRules {
            Kind = name => fields.TryGetValue(name, out var field) ? field.Kind : FieldKind.None,
            IsMapList = name => Array.IndexOf(CharacterData.MapLists, name) >= 0,
            IsIndividualItem = (scene, id) => CharacterData.IsIndividualItem(scene, id) || RoomMoney.IsNumber(id),
            SharedMap = sharedMap
        };
    }

    /// <summary>
    /// En el hilo que calcula el plan: el mismo camino de los datos con clase sobre una copia suelta, para que la primera vez
    /// (compilar y preparar el lector) no cueste en un cuadro del juego. Medido: 9 ms el de las misiones.
    /// </summary>
    internal static void WarmMerge(MergePlan plan) {
        foreach (var change in plan.Data) {
            try {
                var type = JsonFields[MergeFields[change.Name].Index].FieldType;
                var copy = change.Other.ToObject(type, CharacterData.Serializer);
                var json = JToken.FromObject(copy, CharacterData.Serializer);
                var merged = WorldMerge.MergeField(change.Name, json, change.Other, change.Origin, plan.Exact,
                    change.Name == IndividualQuests.Field ? IndividualQuests.Is : null);
                if (merged is JObject) {
                    using var reader = merged.CreateReader();
                    PopulateSerializer.Populate(reader, copy);
                    CharacterData.CompletedQuests(merged);
                }
            } catch (Exception) {
                // Solo prepara: si de verdad falla, se dice al ponerlo en la partida
            }
        }
    }

    /// <summary>Si la partida del mundo está cargada y al día para juntarle algo.</summary>
    internal static bool ReadyToMerge =>
        _hooked is { _active: true } progress && PlayerData.instance != null && PlayerData.instance == progress._snapshotOwner;

    /// <summary>Un plan que se está poniendo en la partida en marcha.</summary>
    internal sealed class Merging {
        private readonly MergePlan _plan;
        private readonly ushort _origin;
        private readonly PlayerData _owner = PlayerData.instance;
        private int _position;
        private double _worstChangeMs;

        /// <summary>Misiones del grupo que quedaron terminadas con lo juntado.</summary>
        public readonly List<string> QuestsDone = new();

        public int Applied { get; private set; }
        public int Frames { get; private set; }
        public double WorstMs { get; private set; }

        /// <summary>El cambio que más costó y sus ms.</summary>
        public string WorstName { get; private set; } = "-";

        /// <summary>La partida cambió a mitad (se volvió al menú): lo demás no se puso.</summary>
        public bool Lost { get; private set; }

        /// <param name="origin">Jugador que trajo la otra rama.</param>
        public Merging(MergePlan plan, ushort origin) {
            _plan = plan;
            _origin = origin;
        }

        /// <summary>Pone cambios hasta gastar <paramref name="budgetMs"/>; true cuando no queda ninguno.</summary>
        public bool Step(double budgetMs) {
            var progress = _hooked;
            if (progress == null || PlayerData.instance == null || PlayerData.instance != _owner) {
                Lost = true;
                return true;
            }

            var watch = Stopwatch.StartNew();
            Frames++;
            var limit = progress._session != null && progress._session.Players.Count > 1 ? MaxMergedPerFrame : int.MaxValue;
            for (var done = 0; _position < _plan.Count && done < limit; done++) {
                // Los datos con clase cuestan más: uno por cuadro
                var before = watch.Elapsed.TotalMilliseconds;
                var heavy = progress.ApplyMerged(_plan, _position++, _origin, QuestsDone, out var name);
                var cost = watch.Elapsed.TotalMilliseconds - before;
                if (cost > _worstChangeMs) {
                    _worstChangeMs = cost;
                    WorstName = $"{name}, {cost:0.0}";
                }

                Applied++;
                if (heavy || watch.Elapsed.TotalMilliseconds > budgetMs) {
                    break;
                }
            }

            WorstMs = Math.Max(WorstMs, watch.Elapsed.TotalMilliseconds);
            return _position >= _plan.Count;
        }
    }

    /// <summary>Pone el cambio número <paramref name="i"/> del plan. True si costó (un dato con clase).</summary>
    private bool ApplyMerged(MergePlan plan, int i, ushort origin, List<string> questsDone, out string name) {
        if (i < plan.Data.Count) {
            name = plan.Data[i].Name;
            MergeData(plan.Data[i], plan.Exact, origin, questsDone);
            return true;
        }

        i -= plan.Data.Count;
        name = "igual";
        if (NextMerged(plan, i, out var change)) {
            name = change.Scene != null ? $"{change.Scene}/{change.Id}" : $"{change.Kind} {change.Index}";
            change.Origin = origin;
            Apply(change);
            if (_session != null) {
                Broadcast(change, null);
            }
        }

        return false;
    }

    private bool NextMerged(MergePlan plan, int i, out Change change) {
        change = default;
        if (i < plan.Bools.Count) {
            var (name, value) = (plan.Bools[i].Key, plan.Bools[i].Value);
            var index = MergeFields[name].Index;
            change = new Change { Kind = Kind.Bool, Index = (ushort) index, Value = value ? 1 : 0 };
            return BoolGetters[index](PlayerData.instance) != value;
        }

        i -= plan.Bools.Count;
        if (i < plan.Ints.Count) {
            var entry = plan.Ints[i];
            var index = MergeFields[entry.Name].Index;
            change = entry.Kind switch {
                FieldKind.Counter => new Change { Kind = Kind.IntAdd, Index = (ushort) index, Value = entry.To - entry.From },
                FieldKind.Mask => new Change { Kind = Kind.IntOr, Index = (ushort) index, Value = entry.To },
                _ => new Change { Kind = Kind.Int, Index = (ushort) index, Value = entry.To }
            };
            // Un número que ya cambió aquí mientras se calculaba el plan se queda con el de aquí
            return entry.Kind != FieldKind.Int || IntGetters[index](PlayerData.instance) == entry.From;
        }

        i -= plan.Ints.Count;
        if (i < plan.Longs.Count) {
            var bits = plan.Longs[i].Value;
            change = new Change {
                Kind = Kind.LongOr, Index = (ushort) MergeFields[plan.Longs[i].Key].Index, Value = unchecked((int) bits),
                High = unchecked((int) (bits >> 32))
            };
            return true;
        }

        i -= plan.Longs.Count;
        if (i < plan.Floats.Count) {
            change = new Change {
                Kind = Kind.Float, Index = (ushort) MergeFields[plan.Floats[i].Key].Index, Value = FloatBits(plan.Floats[i].Value)
            };
            return true;
        }

        i -= plan.Floats.Count;
        if (i < plan.Texts.Count) {
            change = new Change { Kind = Kind.Text, Index = (ushort) MergeFields[plan.Texts[i].Key].Index, Id = plan.Texts[i].Value };
            return true;
        }

        i -= plan.Texts.Count;
        if (i < plan.SetAdds.Count) {
            change = new Change { Kind = Kind.SetAdd, Index = (ushort) MergeFields[plan.SetAdds[i].Key].Index, Id = plan.SetAdds[i].Value };
            return true;
        }

        i -= plan.SetAdds.Count;
        if (i < plan.SceneBools.Count) {
            var (scene, id) = plan.SceneBools[i];
            change = new Change { Kind = Kind.SceneBool, Scene = scene, Id = id, Value = 1 };
            return !_knownActivated.Contains(Key(scene, id));
        }

        i -= plan.SceneBools.Count;
        if (i < plan.SceneInts.Count) {
            var (scene, id, value) = plan.SceneInts[i];
            change = new Change { Kind = Kind.SceneInt, Scene = scene, Id = id, Value = value };
            return true;
        }

        return false;
    }

    /// <summary>
    /// Junta un dato con clase con el de ahora y lo pone en el objeto que ya tiene el juego. La comparación de siempre lo ve como
    /// un cambio de aquí y se lo manda a los demás (las misiones, con su número subido).
    /// </summary>
    private void MergeData(in DataChange change, bool exact, ushort origin, List<string> questsDone) {
        var playerData = PlayerData.instance;
        var field = JsonFields[MergeFields[change.Name].Index];
        try {
            var quests = change.Name == IndividualQuests.Field;
            var current = field.GetValue(playerData);
            var own = current == null ? null : JToken.FromObject(current, CharacterData.Serializer);
            var merged = WorldMerge.MergeField(change.Name, own, change.Other, change.Origin, exact, quests ? IndividualQuests.Is : null);
            if (merged == null || JToken.DeepEquals(merged, own)) {
                return;
            }

            if (current != null && merged is JObject) {
                using var reader = merged.CreateReader();
                PopulateSerializer.Populate(reader, current);
            } else {
                field.SetValue(playerData, merged.ToObject(field.FieldType, CharacterData.Serializer));
            }

            if (quests) {
                questsDone.AddRange(CharacterData.CompletedQuests(merged).Except(CharacterData.CompletedQuests(own)));
            }
        } catch (Exception e) {
            Log.Warn($"Mundo: no se pudo juntar {change.Name} ({e.GetType().Name}: {e.Message})");
            return;
        }

        try {
            RemoteChanged?.Invoke(change.Name, 0, false, origin);
        } catch (Exception e) {
            Log.Warn($"Mundo: al avisar de lo juntado en {change.Name}: {e.GetType().Name}: {e.Message}");
        }
    }
}
