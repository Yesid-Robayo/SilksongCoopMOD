using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json.Linq;
using SilksongCoop.Game.World;
using SilksongCoop.Net;
using SilksongCoop.Util;

namespace SilksongCoop.Tests;

/// <summary>La copia del mundo para los invitados: su formato, saber si es vieja u otra rama, y juntar dos ramas.</summary>
public static partial class Program {
    private static void RunWorldCopyTests() {
        Run("Copia del mundo: ida y vuelta, y su ficha sin leer la partida", CopyRoundTrip);
        Run("Copia del mundo: nunca lleva una clave de personaje", CopyHasNoKeys);
        Run("Copia del mundo: lo que no es válido se rechaza con su motivo", CopyRejectsBadData);
        Run("Copia del mundo: una bomba de descompresión se rechaza", CopyRejectsBomb);
        Run("Guardados por PC: se distingue una copia vieja de otra rama", ClockOrder);
        Run("Guardados por PC: lo que llega de otro PC se valida", ClockCodec);
        Run("Juntar: con partida común solo entra lo que cambió el otro, y nada vuelve atrás", MergeWithOrigin);
        Run("Juntar: los contadores suman lo de los dos y no cuentan nada dos veces", MergeCounters);
        Run("Juntar: sin partida común, lo hecho queda hecho y lo que va y viene se queda", MergeWithoutOrigin);
        Run("Juntar: ni el personaje, ni el modo del mundo, ni datos raros", MergeIgnoresWhatIsNotShared);
        Run("Juntar: palancas y números de sala", MergeScenes);
        Run("Juntar: el mapa solo si es compartido", MergeMap);
        Run("Juntar: misiones, una por una y sin tocar las de cada jugador", MergeQuests);
        Run("Juntar: las pulgas de cada grupo, en orden y sin repetir puesto", MergeFleas);
        Run("Juntar: repetir la fusión no cambia nada", MergeIsStable);
    }

    private static Dictionary<string, long> Clock(params (string Owner, long Count)[] entries) =>
        entries.ToDictionary(e => WorldCopyPacket.KeyHash(e.Owner), e => e.Count, StringComparer.Ordinal);

    private static readonly string CopyKey = new('a', 32);

    private static WorldCopyPacket SampleCopy() {
        var packet = new WorldCopyPacket {
            Uid = new string('1', 32), Name = "Mundo ñandú", Mode = 0, PlayTime = 3600.5f, Area = "BONETOWN",
            LastSaved = new DateTime(2026, 12, 30, 20, 0, 0, DateTimeKind.Utc), Clock = Clock(("A", 40), ("B", 3)),
            OwnerKeyHash = WorldCopyPacket.KeyHash(CopyKey), OwnerName = "Ana", HostOptions = { ["sharedMap"] = 1 },
            Locks = { "Bone_01|Puerta/Cerradura" }, WorldJson = "{\"playerData\":{\"date\":\"2026-12-30\"},\"sceneData\":{}}",
            BaseJson = "{\"playerData\":{}}", BaseClock = Clock(("A", 30))
        };
        packet.Players[WorldCopyPacket.HashedName(WorldCopyPacket.KeyHash("C"))] = new JObject { ["playTime"] = 12.5 };
        return packet;
    }

    private static void CopyRoundTrip() {
        var sent = SampleCopy();
        var data = sent.Pack();
        var got = WorldCopyPacket.Unpack(data, c => c);
        Assert(got.Uid == sent.Uid && got.Name == sent.Name && got.Area == sent.Area && got.OwnerName == "Ana" &&
               got.OwnerKeyHash == sent.OwnerKeyHash && got.LastSaved == sent.LastSaved && Math.Abs(got.PlayTime - sent.PlayTime) < 0.01f,
            "la ficha no llegó igual");
        Assert(got.WorldJson == sent.WorldJson && got.BaseJson == sent.BaseJson, "la partida no llegó igual");
        Assert(WorldClock.Same(got.Clock, sent.Clock) && WorldClock.Same(got.BaseClock, sent.BaseClock), "los guardados no llegaron igual");
        Assert(got.HostOptions["sharedMap"] == 1 && got.Locks.Single() == "Bone_01|Puerta/Cerradura", "ajustes o cerraduras");
        Assert(got.Players.Count == 1 && Math.Abs(WorldMerge.PlayTime(got.Players.Values.Single()) - 12.5) < 0.01, "el personaje no llegó");

        var header = WorldCopyPacket.Peek(data);
        Assert(header.Uid == sent.Uid && WorldClock.Same(header.Clock, sent.Clock) && header.OwnerName == "Ana", "la ficha sola no coincide");
        Assert(header.WorldJson == null && header.Players.Count == 0, "la ficha leyó de más");
    }

    private static void CopyHasNoKeys() {
        var text = GzipText.Decompress(SampleCopy().Pack(), 1 << 20);
        Assert(!text.Contains(CopyKey), "la clave del dueño viaja en la copia");
        Assert(text.Contains(WorldCopyPacket.KeyHash(CopyKey)), "falta el resumen de la clave");
        Assert(WorldCopyPacket.KeyHash(CopyKey) != WorldCopyPacket.KeyHash(new string('b', 32)), "dos claves con el mismo resumen");
    }

    private static void CopyRejectsBadData() {
        void Rejects(string why, Action<WorldCopyPacket> change) {
            var packet = SampleCopy();
            change(packet);
            try {
                WorldCopyPacket.Unpack(packet.Pack(), c => c);
            } catch (InvalidDataException) {
                return;
            }

            Assert(false, "se aceptó una copia con " + why);
        }

        Rejects("un identificador que no es hexadecimal", p => p.Uid = "otra\\carpeta");
        Rejects("un dueño que no es un resumen", p => p.OwnerKeyHash = "yo");
        Rejects("un modo desconocido", p => p.Mode = 7);
        Rejects("un tiempo negativo", p => p.PlayTime = -5f);
        Rejects("una partida vacía", p => p.WorldJson = string.Empty);
        Rejects("un guardado que no es de nadie", p => p.Clock["quien sea"] = 3);
        Rejects("un contador negativo", p => p.Clock[WorldCopyPacket.KeyHash("A")] = -1);
        Rejects("un personaje con su clave", p => p.Players[CopyKey] = new JObject());
        Rejects("un personaje con una ruta", p => p.Players["h-otra\\carpeta"] = new JObject());
        Rejects("demasiados personajes", p => {
            for (var i = 0; i < 40; i++) {
                p.Players[WorldCopyPacket.HashedName(WorldCopyPacket.KeyHash("j" + i))] = new JObject();
            }
        });
        foreach (var data in new[] {
                     null, new byte[0], new byte[] { 1, 2, 3 }, GzipText.Compress("[]"), GzipText.Compress("{\"format\":1"),
                     GzipText.Compress("{\"format\":99}"), GzipText.Compress("{}")
                 }) {
            foreach (var read in new Func<byte[], WorldCopyPacket>[] { WorldCopyPacket.Peek, d => WorldCopyPacket.Unpack(d, c => c) }) {
                var accepted = true;
                try {
                    read(data);
                } catch (InvalidDataException) {
                    accepted = false;
                }

                Assert(!accepted, "se aceptó algo que no es una copia");
            }
        }

        // Los textos se limpian y los ajustes raros se quitan, sin rechazar la copia entera
        var odd = SampleCopy();
        odd.Name = "a\nb" + new string('x', 100);
        odd.HostOptions["con/barra"] = 1;
        odd.HostOptions["enorme"] = 100000;
        odd.Locks.Add("sin separador");
        var clean = WorldCopyPacket.Unpack(odd.Pack(), c => c);
        Assert(clean.Name.Length <= WorldCopyPacket.MaxNameLength && !clean.Name.Contains("\n"), "el nombre no se limpió");
        Assert(clean.HostOptions.Count == 1 && clean.Locks.Count == 1, "quedaron ajustes o cerraduras no válidos");
    }

    private static void CopyRejectsBomb() {
        var packet = SampleCopy();
        packet.WorldJson = new string('0', WorldCopyPacket.MaxChars + 10);
        var accepted = true;
        try {
            WorldCopyPacket.Unpack(packet.Pack(), c => c);
        } catch (InvalidDataException) {
            accepted = false;
        }

        Assert(!accepted, "se aceptó una copia que pasa del tope");
    }

    private static void ClockOrder() {
        var host = Clock(("A", 45));
        var stale = Clock(("A", 40));
        var branch = Clock(("A", 40), ("B", 7));
        Assert(WorldClock.Includes(host, stale) && !WorldClock.Includes(stale, host), "una copia vieja");
        Assert(!WorldClock.Includes(host, branch) && !WorldClock.Includes(branch, host), "dos ramas");
        Assert(WorldClock.IsMeet(stale, host, branch), "la partida común exacta");
        Assert(!WorldClock.IsMeet(Clock(("A", 30)), host, branch), "una partida común más vieja no es exacta");
        var joined = WorldClock.Tick(WorldClock.Union(host, branch), WorldCopyPacket.KeyHash("A"));
        Assert(WorldClock.Includes(joined, host) && WorldClock.Includes(joined, branch), "lo juntado contiene las dos");
        Assert(host.Values.Single() == 45, "contar un guardado cambió el contador de antes");
        Assert(WorldClock.Includes(stale, null) && !WorldClock.Includes(null, stale), "sin guardados");
    }

    private static void ClockCodec() {
        var buffer = new byte[1200];
        var writer = new PacketWriter();
        writer.Reset(buffer, 0, buffer.Length);
        var clock = Clock(("A", 45), ("B", 7));
        WorldClock.Write(writer, clock);
        var reader = new PacketReader();
        reader.Reset(buffer, 0, writer.Position);
        Assert(WorldClock.Same(WorldClock.Read(reader), clock), "no llegó igual");
        reader.Reset(buffer, 0, writer.Position - 3);
        Assert(WorldClock.Read(reader) == null, "se aceptó uno cortado");
        writer.Reset(buffer, 0, buffer.Length);
        writer.WriteByte(1);
        writer.WriteString("no es un resumen");
        writer.WriteULong(3);
        reader.Reset(buffer, 0, writer.Position);
        Assert(WorldClock.Read(reader) == null, "se aceptó un dueño no válido");
    }

    // =====================================================================================================
    // Juntar
    // =====================================================================================================

    private static MergeRules TestRules(bool sharedMap = true) => new() {
        Kind = name => name switch {
            "boss" or "boss2" or "garmondIn_A" or "gate" => FieldKind.Bool,
            "level" or "crowd" or "permadeathMode" => FieldKind.Int,
            "sold" => FieldKind.Counter,
            "endings" => FieldKind.Mask,
            "orbs" => FieldKind.LongMask,
            "corpseX" => FieldKind.Float,
            "target" => FieldKind.Text,
            "scenesVisited" or "scenesMapped" => FieldKind.Set,
            "QuestCompletionData" or "FleasCollectedTargetOrder" => FieldKind.Data,
            _ => FieldKind.None
        },
        IsMapList = name => name == "scenesMapped",
        IsIndividualItem = (_, id) => id.StartsWith("Heart Piece", StringComparison.Ordinal),
        SharedMap = sharedMap
    };

    private static JObject Save(string fields, string scene = "") =>
        JObject.Parse("{\"playerData\":{" + fields + "},\"sceneData\":{" + scene + "}}");

    private static string Scene(string bools, string ints = "") =>
        "\"persistentBools\":{\"serializedList\":[" + bools + "]},\"persistentInts\":{\"serializedList\":[" + ints + "]}";

    private static string Item(string scene, string id, string value) => $"{{\"SceneName\":\"{scene}\",\"ID\":\"{id}\",\"Value\":{value},\"Mutator\":0}}";

    private static int? IntAfter(MergePlan plan, string name) => plan.Ints.Where(i => i.Name == name).Select(i => (int?) i.To).SingleOrDefault();

    private static void MergeWithOrigin() {
        var origin = Save("\"boss\":false,\"gate\":true,\"garmondIn_A\":true,\"level\":2,\"crowd\":1,\"target\":\"x\",\"corpseX\":0.0");
        var own = Save("\"boss\":false,\"gate\":false,\"garmondIn_A\":true,\"level\":3,\"crowd\":4,\"target\":\"y\",\"corpseX\":0.0");
        var other = Save("\"boss\":true,\"gate\":true,\"garmondIn_A\":false,\"level\":5,\"crowd\":9,\"target\":\"z\",\"corpseX\":12.5");
        var plan = WorldMerge.Plan(own, other, origin, TestRules());
        var bools = plan.Bools.ToDictionary(b => b.Key, b => b.Value);
        Assert(bools.Count == 2 && bools["boss"] && !bools["garmondIn_A"], "sí/no: entró algo que no cambió el otro, o faltó");
        Assert(IntAfter(plan, "level") == 5, "un avance que hicieron los dos: el mayor");
        Assert(IntAfter(plan, "crowd") == null, "dónde está alguien, cambiado en los dos: el de aquí");
        Assert(plan.Texts.Count == 0, "un texto cambiado en los dos: el de aquí");
        Assert(plan.Floats.Single().Value > 12f, "una posición que solo cambió el otro");
    }

    private static void MergeCounters() {
        var origin = Save("\"sold\":10,\"endings\":1,\"orbs\":1");
        var own = Save("\"sold\":12,\"endings\":3,\"orbs\":3");
        var other = Save("\"sold\":15,\"endings\":5,\"orbs\":9223372036854775809");
        var plan = WorldMerge.Plan(own, other, origin, TestRules());
        Assert(IntAfter(plan, "sold") == 17, "10 + 2 + 5 = 17");
        Assert(IntAfter(plan, "endings") == 7, "los bits se unen");
        Assert(plan.Longs.Single().Value == 0x8000000000000001UL, "el bit más alto de 64 no llegó");
        Assert(IntAfter(WorldMerge.Plan(own, other, origin, TestRules(), exact: false), "sold") == 15, "sin punto exacto, el mayor");
        Assert(IntAfter(WorldMerge.Plan(own, Save("\"sold\":10"), origin, TestRules()), "sold") == null, "el otro no vendió nada");
    }

    private static void MergeWithoutOrigin() {
        var plan = WorldMerge.Plan(Save("\"boss\":true,\"boss2\":false,\"garmondIn_A\":false,\"level\":3,\"crowd\":1,\"target\":\"\""),
            Save("\"boss\":false,\"boss2\":true,\"garmondIn_A\":true,\"level\":5,\"crowd\":8,\"target\":\"z\""), null, TestRules());
        Assert(plan.Bools.Count == 1 && plan.Bools[0].Key == "boss2" && plan.Bools[0].Value, "solo lo hecho por el otro");
        Assert(IntAfter(plan, "level") == 5 && IntAfter(plan, "crowd") == null, "números");
        Assert(plan.Texts.Single().Value == "z", "un texto vacío aquí se rellena");
        Assert(!plan.Exact, "sin partida común no puede ser exacta");
    }

    private static void MergeIgnoresWhatIsNotShared() {
        var plan = WorldMerge.Plan(Save("\"geo\":5,\"permadeathMode\":0,\"level\":1"),
            Save("\"geo\":999,\"permadeathMode\":2,\"desconocido\":true,\"boss\":\"sí\",\"level\":99999999999,\"corpseX\":1e30,\"scenesVisited\":[5,null,\"\"]"),
            null, TestRules());
        Assert(plan.Count == 0, $"entraron {plan.Count} cambios que no debían");
        Assert(WorldMerge.Plan(Save(""), JObject.Parse("{\"playerData\":[],\"sceneData\":7}"), null, TestRules()).Count == 0, "una partida rara");
    }

    private static void MergeScenes() {
        var origin = Save("", Scene(Item("A", "Quitada", "true"), Item("A", "Fase", "1") + "," + Item("A", "Otra", "1")));
        var own = Save("", Scene(Item("A", "Puerta", "true"), Item("A", "Fase", "1") + "," + Item("A", "Otra", "2")));
        var other = Save("", Scene(
            Item("A", "Puerta", "true") + "," + Item("B", "Palanca", "true") + "," + Item("B", "Cerrada", "false") + "," +
            Item("B", "Heart Piece", "true") + "," + Item("B", "Palanca", "true") + "," + Item("A", "Quitada", "true"),
            Item("A", "Fase", "3") + "," + Item("A", "Otra", "5") + "," + Item("C", "Nueva", "4")));
        var plan = WorldMerge.Plan(own, other, origin, TestRules());
        Assert(plan.SceneBools.Count == 1 && plan.SceneBools[0] == ("B", "Palanca"), "palancas");
        Assert(plan.SceneInts.Count == 2 && plan.SceneInts.Contains(("A", "Fase", 3)) && plan.SceneInts.Contains(("C", "Nueva", 4)), "números de sala");
    }

    private static void MergeMap() {
        var origin = Save("\"scenesVisited\":[\"A\",\"Q\"],\"scenesMapped\":[\"A\"]");
        var own = Save("\"scenesVisited\":[\"A\"],\"scenesMapped\":[\"A\"]");
        var other = Save("\"scenesVisited\":[\"A\",\"Q\",\"B\"],\"scenesMapped\":[\"A\",\"B\"]");
        Assert(WorldMerge.Plan(own, other, origin, TestRules()).SetAdds.Count == 2, "con mapa compartido entran las dos");
        Assert(WorldMerge.Plan(own, other, origin, TestRules(sharedMap: false)).SetAdds.Single().Key == "scenesVisited", "con mapa de cada uno, no");
    }

    private static string Quest(string name, bool accepted, bool completed, int count = 0) =>
        $"{{\"Name\":\"{name}\",\"Data\":{{\"HasBeenSeen\":true,\"IsAccepted\":{(accepted ? "true" : "false")},\"CompletedCount\":{count}," +
        $"\"IsCompleted\":{(completed ? "true" : "false")},\"WasEverCompleted\":{(completed ? "true" : "false")}}}}}";

    private static JObject Quests(params string[] quests) => JObject.Parse("{\"savedData\":[" + string.Join(",", quests) + "]}");

    private static void MergeQuests() {
        var origin = Quests(Quest("Uno", true, false), Quest("Dos", true, false), Quest("Repetida", true, true, 1), Quest("Propia", true, false));
        var own = Quests(Quest("Uno", true, true), Quest("Dos", true, false), Quest("Repetida", true, true, 1), Quest("Propia", true, false));
        var other = Quests(Quest("Uno", true, false), Quest("Dos", true, true), Quest("Repetida", true, false, 1), Quest("Propia", true, true),
            Quest("Nueva", true, false));
        var merged = WorldMerge.MergeField("QuestCompletionData", own, other, origin, true, name => name == "Propia");
        JToken Of(string name) => merged["savedData"].Single(q => (string) q["Name"] == name)["Data"];
        Assert((bool) Of("Uno")["IsCompleted"], "la que terminó este grupo");
        Assert((bool) Of("Dos")["IsCompleted"] && (bool) Of("Dos")["WasEverCompleted"], "la que terminó el otro");
        Assert(!(bool) Of("Repetida")["IsCompleted"], "un deseo que el otro volvió a aceptar");
        Assert(!(bool) Of("Propia")["IsCompleted"], "las de cada jugador no se tocan");
        Assert((bool) Of("Nueva")["IsAccepted"], "una que solo tiene el otro");
        Assert(!(bool) own["savedData"][1]["Data"]["IsCompleted"], "se modificó el original");

        // Un dato de otro PC con otro tipo o con campos que el juego no conoce no entra en una misión que ya se tenía
        var odd = JObject.Parse("{\"savedData\":[{\"Name\":\"Uno\",\"Data\":{\"IsCompleted\":\"sí\",\"Raro\":1}}]}");
        Assert(JToken.DeepEquals(WorldMerge.MergeField("QuestCompletionData", own, odd, null, false), own), "entró un dato raro");
    }

    private static void MergeFleas() {
        var merged = (JArray) WorldMerge.MergeField("FleasCollectedTargetOrder", JArray.Parse("[0,-1,-1,1,-1]"), JArray.Parse("[0,2,-1,-1,1]"),
            JArray.Parse("[0,-1,-1,-1,-1]"), true);
        Assert(string.Join(",", merged.Select(t => (int) t)) == "0,3,-1,1,2",
            "orden de las pulgas: " + merged.ToString(Newtonsoft.Json.Formatting.None));
    }

    private static void MergeIsStable() {
        var quests = Quests(Quest("Uno", true, true));
        var own = Save($"\"boss\":true,\"level\":5,\"sold\":17,\"endings\":7,\"scenesVisited\":[\"A\",\"B\"],\"QuestCompletionData\":{quests}",
            Scene(Item("B", "Palanca", "true"), Item("A", "Fase", "3")));
        Assert(WorldMerge.Plan(own, own, null, TestRules()).Count == 0, "juntar un mundo consigo mismo cambia algo");
        Assert(JToken.DeepEquals(WorldMerge.MergeField("QuestCompletionData", quests, quests, null, false), quests), "misiones iguales");
    }
}
