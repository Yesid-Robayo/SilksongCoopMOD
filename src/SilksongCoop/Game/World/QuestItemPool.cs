using System;
using System.Collections.Generic;
using System.Text;
using HarmonyLib;
using HutongGames.PlayMaker.Actions;
using QuestPlaymakerActions;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.World;

/// <summary>
/// Los deseos de recoger cuentan lo que llevan todos. Las misiones son del grupo, pero al entregar el juego mira solo el inventario de quien entrega. Si los objetos se repartían
/// (lo comprado a un vendedor que luego se va, lo extraído por uno), nadie llegaba al número aunque entre todos lo
/// tuvieran. Lo que cada uno consigue por su cuenta (botín de enemigos, flores de Pollip, objetos del suelo de cada uno) no
/// se suma: <see cref="OwnSourceItems"/>.
/// <para>Ahora:</para>
/// <list type="bullet">
/// <item>cada jugador avisa a los demás de cuántos lleva de cada objeto que pide un deseo del grupo en curso
/// (<see cref="AmountsMessage"/>, cada 0,5 s si cambia);</item>
/// <item>el progreso del deseo (<c>FullQuestBase.Counters</c>, que usan el panel, <c>CanComplete</c> y las FSM de los NPC)
/// suma lo de los compañeros conectados, y el cuadro de «¿Entregar?» de los NPC (<c>QuestCompleteYesNo</c>) también;</item>
/// <item>al entregar, se gasta primero lo de quien entrega. Lo que falta lo reparte el anfitrión entre los demás, de una vez y
/// con un número por pedido para no gastar dos veces lo mismo (<see cref="TakeRequest"/>, <see cref="TakeOrder"/>), y cada
/// uno ve qué se usó de quién.</item>
/// </list>
/// <para>Si quien entrega tiene suficiente, o no hay compañeros con esos objetos, todo va exactamente como en el juego: los
/// ganchos no cambian nada. Quedan fuera las misiones de cada jugador (<see cref="IndividualQuests"/>) y los objetos con
/// cuenta propia (paquetes del mensajero, objetos con estados o que muestran la misión): solo se suman los contables
/// normales (<c>CollectableItemBasic</c>, <c>CollectableItemStack</c>).</para>
/// </summary>
internal sealed class QuestItemPool {
    /// <summary>Lo que lleva un jugador de cada objeto de los deseos en curso (jugador → todos).</summary>
    public const MessageType AmountsMessage = (MessageType) 142;

    /// <summary>Quien entrega pide al anfitrión lo que le falta de un objeto (jugador → anfitrión).</summary>
    public const MessageType TakeRequest = (MessageType) 143;

    /// <summary>Reparto del anfitrión: cuánto pone cada uno (anfitrión → cada jugador).</summary>
    public const MessageType TakeOrder = (MessageType) 144;

    private const int MaxNameBytes = 128;
    private const int MaxItems = 64;
    private const int MaxContributors = 16;
    private const int MaxAmount = 9999;
    private const float ScanInterval = 0.5f;

    /// <summary>Anfitrión: segundos entre dos pedidos del mismo jugador para el mismo deseo (una entrega es uno).</summary>
    private const float RequestCooldown = 5f;

    private static QuestItemPool _active;

    /// <summary>Deseo que se está entregando ahora (gasto del tablón, de una FSM o del cuadro de «¿Entregar?»).</summary>
    private static FullQuestBase _turnIn;

    /// <summary>Deseo del cuadro de «¿Entregar?» abierto (de su apertura a la salida del estado de la FSM).</summary>
    private static FullQuestBase _yesNoQuest;

    /// <summary>Gasto que manda el anfitrión, aplicándose: no es una entrega propia.</summary>
    private static bool _applyingOrder;

    private GameSession _session;

    /// <summary>Lo que lleva cada compañero según su último aviso: jugador → objeto → cantidad.</summary>
    private readonly Dictionary<ushort, Dictionary<string, int>> _partners = new();

    /// <summary>Último reparto que cada compañero dice haber aplicado (en su aviso de cantidades).</summary>
    private readonly Dictionary<ushort, ushort> _partnerApplied = new();

    /// <summary>Anfitrión: lo repartido a cada invitado que su aviso aún no refleja.</summary>
    private readonly List<Committed> _committed = new();

    /// <summary>Anfitrión: número del próximo reparto de cada jugador.</summary>
    private readonly Dictionary<ushort, ushort> _nextOrder = new();

    /// <summary>Anfitrión: cuándo pidió cada jugador por cada deseo.</summary>
    private readonly Dictionary<string, float> _lastRequest = new(StringComparer.Ordinal);

    /// <summary>Último reparto aplicado aquí (va en el aviso de cantidades).</summary>
    private ushort _applied;

    private readonly Dictionary<string, int> _lastSent = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _scan = new(StringComparer.Ordinal);
    private readonly List<ushort> _stale = new();
    private int _lastPlayers = -1;
    private float _nextScan;
    private bool _dirty;
    private int _pooled;
    private int _ordersApplied;

    private struct Committed {
        public ushort Player;
        public ushort Order;
        public string Item;
        public int Amount;
    }

    static QuestItemPool() {
        MessageRoutes.Register(AmountsMessage, Route.Everyone, reliable: true);
        MessageRoutes.Register(TakeRequest, Route.Server, reliable: true);
        MessageRoutes.Register(TakeOrder, Route.Server, reliable: true);
    }

    public static void Install(Harmony harmony) {
        Patch(harmony, AccessTools.PropertyGetter(typeof(FullQuestBase), "Counters"), "FullQuestBase.Counters",
            postfix: nameof(CountersPostfix));
        Patch(harmony, AccessTools.Method(typeof(FullQuestBase), nameof(FullQuestBase.ConsumeTarget)), "FullQuestBase.ConsumeTarget",
            prefix: nameof(TurnInPrefix), finalizer: nameof(TurnInFinalizer));
        Patch(harmony, AccessTools.Method(typeof(QuestConsumeTargetTake), "DoAction"), "QuestConsumeTargetTake.DoAction",
            prefix: nameof(TurnInPrefix), finalizer: nameof(TurnInFinalizer));
        Patch(harmony, AccessTools.Method(typeof(QuestCompleteYesNo), "DoOpen"), "QuestCompleteYesNo.DoOpen",
            prefix: nameof(YesNoOpenPrefix));
        Patch(harmony, AccessTools.Method(typeof(YesNoAction), nameof(YesNoAction.OnExit)), "YesNoAction.OnExit",
            postfix: nameof(YesNoExitPostfix));
        Patch(harmony, AccessTools.Method(typeof(CollectableItem), nameof(CollectableItem.GetSavedAmount)),
            "CollectableItem.GetSavedAmount", postfix: nameof(SavedAmountPostfix));
        Patch(harmony, AccessTools.Method(typeof(CollectableItem), nameof(CollectableItem.Take)), "CollectableItem.Take",
            prefix: nameof(TakePrefix));
    }

    private static void Patch(Harmony harmony, System.Reflection.MethodBase method, string name, string prefix = null,
        string postfix = null, string finalizer = null) {
        if (method == null) {
            Log.Warn($"Deseos con lo de todos: no se encontró {name}; esa parte cuenta solo lo de quien entrega");
            return;
        }

        harmony.Patch(method,
            prefix: prefix != null ? new HarmonyMethod(typeof(QuestItemPool), prefix) : null,
            postfix: postfix != null ? new HarmonyMethod(typeof(QuestItemPool), postfix) : null,
            finalizer: finalizer != null ? new HarmonyMethod(typeof(QuestItemPool), finalizer) : null);
    }

    public void Attach(GameSession session) {
        Reset();
        _session = session;
        _active = this;
        session.On(AmountsMessage, OnAmounts);
        session.On(TakeRequest, OnRequest);
        session.On(TakeOrder, OnOrder);
    }

    public void Detach() {
        if (_session != null) {
            _session.On(AmountsMessage, null);
            _session.On(TakeRequest, null);
            _session.On(TakeOrder, null);
        }

        if (_active == this) {
            _active = null;
        }

        _session = null;
        Reset();
    }

    private void Reset() {
        _partners.Clear();
        _partnerApplied.Clear();
        _committed.Clear();
        _nextOrder.Clear();
        _lastRequest.Clear();
        _lastSent.Clear();
        _applied = 0;
        _lastPlayers = -1;
        _nextScan = 0f;
        _dirty = true;
        _turnIn = null;
        _yesNoQuest = null;
        _applyingOrder = false;
    }

    // =====================================================================================================
    // Qué se suma
    // =====================================================================================================

    /// <summary>Deseo del grupo en el que cuenta lo de todos (no los de cada jugador).</summary>
    private static bool IsGroupQuest(FullQuestBase quest) => quest != null && !IndividualQuests.Is(quest.name);

    /// <summary>
    /// Objetos de los deseos que cada jugador consigue por su cuenta: el botín de los enemigos (cada PC corre la muerte y
    /// suelta el suyo) y los objetos del suelo o las flores que son de cada uno (<see cref="IndividualPickups"/>,
    /// <c>CharacterData.IndividualItemPrefixes</c>). Cada uno puede llegar solo al número, y sumarlos contaba dos veces lo
    /// mismo: con una flor de Pollip cada uno, la misma, el deseo marcaba 2. Lo que
    /// solo puede tener uno (lo extraído o fabricado, lo comprado, lo que no está aquí) se sigue sumando.
    /// </summary>
    private static readonly HashSet<string> OwnSourceItems = new(StringComparer.Ordinal) {
        "Shell Flower", "Silver Bellclapper", "Rock Roller Item", "Pilgrim Rag", "Song Pilgrim Cloak", "Roach Corpse Item",
        "Crow Feather", "Mossberry", "Bay Gull Egg", "Fishing Hook", "Fine Pin"
    };

    /// <summary>
    /// Objeto contable normal: su cantidad es la del inventario y <c>Take</c> la quita. Los demás tipos llevan su propia
    /// cuenta (paquetes, estados, la misión mostrada) y no se tocan, y los que consigue cada uno (<see cref="OwnSourceItems"/>)
    /// no se suman.
    /// </summary>
    private static bool Poolable(QuestTargetCounter counter, out CollectableItem item) {
        item = counter as CollectableItem;
        if (item == null || OwnSourceItems.Contains(item.name)) {
            return false;
        }

        var type = item.GetType();
        return type == typeof(CollectableItemBasic) || type == typeof(CollectableItemStack) || type == typeof(CollectableItem);
    }

    /// <summary>Si lo que llevan los compañeros de ese objeto también cuenta para el deseo.</summary>
    internal static bool IsPooled(QuestTargetCounter counter) => Poolable(counter, out _);

    /// <summary>Lo que lleva aquí el jugador local (lo que el juego cuenta para el deseo).</summary>
    private static int Own(CollectableItem item) {
        try {
            return Math.Max(0, item.GetCompletionAmount(default));
        } catch (Exception) {
            return 0;
        }
    }

    /// <summary>El objetivo de ese objeto en el deseo, o -1 si el deseo no lo pide.</summary>
    private static int TargetCount(FullQuestBase quest, CollectableItem item) {
        var targets = quest.Targets;
        for (var i = 0; i < targets.Count; i++) {
            if (targets[i].Counter == item) {
                return targets[i].Count;
            }
        }

        return -1;
    }

    /// <summary>Lo que llevan de ese objeto los compañeros conectados (sin lo ya repartido que aún no avisaron).</summary>
    private int PartnerSum(string itemName) {
        if (_session == null) {
            return 0;
        }

        var sum = 0;
        foreach (var pair in _partners) {
            if (pair.Key == _session.LocalId || !_session.TryGetPlayer(pair.Key, out _)) {
                continue;
            }

            sum += Math.Max(0, Available(pair.Key, itemName));
        }

        return sum;
    }

    /// <summary>Lo que tiene un compañero de un objeto según su aviso, menos lo repartido que su aviso aún no refleja.</summary>
    private int Available(ushort player, string itemName) {
        if (!_partners.TryGetValue(player, out var items) || !items.TryGetValue(itemName, out var amount)) {
            return 0;
        }

        _partnerApplied.TryGetValue(player, out var applied);
        foreach (var committed in _committed) {
            if (committed.Player == player && committed.Item == itemName && Newer(committed.Order, applied)) {
                amount -= committed.Amount;
            }
        }

        return amount;
    }

    /// <summary>Número de reparto más nuevo que otro (con vuelta a 0 tras 65 535).</summary>
    private static bool Newer(ushort order, ushort than) => (short) (order - than) > 0;

    // =====================================================================================================
    // Ganchos
    // =====================================================================================================

    /// <summary>El progreso de un deseo del grupo en curso suma lo de los compañeros en los objetos contables.</summary>
    private static void CountersPostfix(FullQuestBase __instance, ref IEnumerable<int> __result) {
        var pool = _active;
        if (pool == null || pool._partners.Count == 0 || __result == null || !IsGroupQuest(__instance)) {
            return;
        }

        try {
            if (!__instance.IsAccepted || __instance.IsCompleted) {
                return;
            }
        } catch (Exception) {
            return;
        }

        __result = pool.WithPartners(__instance, __result);
    }

    private IEnumerable<int> WithPartners(FullQuestBase quest, IEnumerable<int> counts) {
        var targets = quest.Targets;
        var index = 0;
        foreach (var count in counts) {
            var value = count;
            if (index < targets.Count) {
                var target = targets[index];
                var alternative = false;
                try {
                    alternative = target.AltTest.IsDefined && target.AltTest.IsFulfilled;
                } catch (Exception) {
                    // Sin prueba alternativa legible: cuenta como sin ella
                }

                if (!alternative && Poolable(target.Counter, out var item)) {
                    value += PartnerSum(item.name);
                }
            }

            index++;
            yield return value;
        }
    }

    private static void TurnInPrefix(object __instance, out FullQuestBase __state) {
        __state = _turnIn;
        if (__instance is FullQuestBase quest) {
            _turnIn = quest;
        } else if (__instance is QuestConsumeTargetTake action && action.Quest != null && !action.Quest.IsNone) {
            _turnIn = action.Quest.Value as FullQuestBase;
        }
    }

    private static Exception TurnInFinalizer(FullQuestBase __state, Exception __exception) {
        _turnIn = __state;
        return __exception;
    }

    private static void YesNoOpenPrefix(QuestCompleteYesNo __instance) {
        try {
            _yesNoQuest = __instance.Quest != null && !__instance.Quest.IsNone ? __instance.Quest.Value as FullQuestBase : null;
        } catch (Exception) {
            _yesNoQuest = null;
        }
    }

    private static void YesNoExitPostfix(YesNoAction __instance) {
        if (__instance is QuestCompleteYesNo) {
            _yesNoQuest = null;
        }
    }

    /// <summary>En el cuadro de «¿Entregar?» de un deseo del grupo, lo que se tiene incluye lo de los compañeros.</summary>
    private static void SavedAmountPostfix(CollectableItem __instance, ref int __result) {
        var pool = _active;
        var quest = _yesNoQuest;
        if (pool == null || quest == null || pool._partners.Count == 0 || !IsGroupQuest(quest) || !Poolable(__instance, out _)) {
            return;
        }

        try {
            if (!quest.IsAccepted || quest.IsCompleted || TargetCount(quest, __instance) < 0) {
                return;
            }

            __result += pool.PartnerSum(__instance.name);
        } catch (Exception e) {
            Log.Warn($"Deseos con lo de todos: al contar «{__instance.name}» en el cuadro de entregar: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Al gastar los objetos de una entrega: si quien entrega no tiene bastantes, se gasta lo suyo aquí y el resto se pide al
    /// anfitrión, que lo reparte entre los compañeros. Con lo suficiente, el gasto sigue igual que en el juego.
    /// </summary>
    private static bool TakePrefix(CollectableItem __instance, ref int amount) {
        var pool = _active;
        var quest = _turnIn ?? _yesNoQuest;
        if (pool == null || quest == null || _applyingOrder || amount <= 0 || pool._partners.Count == 0 ||
            !IsGroupQuest(quest) || !Poolable(__instance, out _)) {
            return true;
        }

        try {
            var own = Own(__instance);
            if (own >= amount) {
                return true;
            }

            var needed = TargetCount(quest, __instance);
            if (needed < 0) {
                return true;
            }

            // Se pide solo lo que el deseo necesita (QuestConsumeTargetTake gasta lo contado, que ya incluye lo de los demás)
            var missing = Math.Max(0, Math.Min(amount, needed) - own);
            if (missing > 0) {
                pool.Request(quest, __instance, missing);
            }

            Log.Info($"Entrega de «{quest.name}»: «{__instance.name}» × {amount}; aquí hay {own}, se piden {missing} a los compañeros");
            if (own <= 0) {
                return false;
            }

            amount = own;
            return true;
        } catch (Exception e) {
            Log.Warn($"Deseos con lo de todos: al gastar «{__instance.name}»: {e.GetType().Name}: {e.Message}");
            return true;
        }
    }

    private void Request(FullQuestBase quest, CollectableItem item, int missing) {
        if (_session == null || !_session.CanSend) {
            Log.Warn($"Entrega de «{quest.name}»: sin conexión, no se pueden pedir {missing} «{item.name}» a los compañeros");
            return;
        }

        var writer = _session.Begin(TakeRequest);
        writer.WriteString(quest.name);
        writer.WriteString(item.name);
        writer.WriteUShort((ushort) Math.Min(missing, MaxAmount));
        _session.End();
        _pooled++;
    }

    // =====================================================================================================
    // Cantidades de cada uno
    // =====================================================================================================

    /// <summary>Cada 0,5 s: lo que lleva aquí de cada objeto de los deseos del grupo en curso; si cambió, a todos.</summary>
    public void Update() {
        if (_session == null || !_session.CanSend || Time.unscaledTime < _nextScan) {
            return;
        }

        _nextScan = Time.unscaledTime + ScanInterval;
        var players = 0;
        foreach (var _ in _session.Players) {
            players++;
        }

        if (players != _lastPlayers) {
            // Alguien entró o se fue: se vuelve a avisar y se olvida a quien ya no está
            _lastPlayers = players;
            _dirty = true;
            ForgetGone();
        }

        if (players < 2) {
            return;
        }

        _scan.Clear();
        try {
            foreach (var basic in QuestManager.GetAllQuests()) {
                if (basic is not FullQuestBase quest || !IsGroupQuest(quest) || !quest.IsAccepted || quest.IsCompleted) {
                    continue;
                }

                var targets = quest.Targets;
                for (var i = 0; i < targets.Count && _scan.Count < MaxItems; i++) {
                    if (Poolable(targets[i].Counter, out var item) && !_scan.ContainsKey(item.name)) {
                        var own = Own(item);
                        if (own > 0) {
                            _scan[item.name] = Math.Min(own, MaxAmount);
                        }
                    }
                }
            }
        } catch (Exception e) {
            Log.Warn($"Deseos con lo de todos: al revisar los deseos en curso: {e.GetType().Name}: {e.Message}");
            return;
        }

        if (!_dirty && Same(_scan, _lastSent)) {
            return;
        }

        _dirty = false;
        _lastSent.Clear();
        foreach (var pair in _scan) {
            _lastSent[pair.Key] = pair.Value;
        }

        var writer = _session.Begin(AmountsMessage);
        writer.WriteUShort(_applied);
        writer.WriteByte((byte) _lastSent.Count);
        foreach (var pair in _lastSent) {
            writer.WriteString(pair.Key);
            writer.WriteUShort((ushort) pair.Value);
        }

        _session.End();
    }

    private static bool Same(Dictionary<string, int> a, Dictionary<string, int> b) {
        if (a.Count != b.Count) {
            return false;
        }

        foreach (var pair in a) {
            if (!b.TryGetValue(pair.Key, out var value) || value != pair.Value) {
                return false;
            }
        }

        return true;
    }

    private void ForgetGone() {
        _stale.Clear();
        foreach (var id in _partners.Keys) {
            if (!_session.TryGetPlayer(id, out _)) {
                _stale.Add(id);
            }
        }

        foreach (var id in _stale) {
            _partners.Remove(id);
            _partnerApplied.Remove(id);
            _nextOrder.Remove(id);
            _committed.RemoveAll(c => c.Player == id);
        }
    }

    private void OnAmounts(SessionPlayer from, PacketReader reader) {
        if (from == null || from.IsLocal) {
            return;
        }

        var applied = reader.ReadUShort();
        var count = Math.Min((int) reader.ReadByte(), MaxItems);
        if (!_partners.TryGetValue(from.Id, out var items)) {
            items = new Dictionary<string, int>(StringComparer.Ordinal);
            _partners[from.Id] = items;
        }

        items.Clear();
        for (var i = 0; i < count && reader.Remaining > 0; i++) {
            var name = reader.ReadString(MaxNameBytes);
            var amount = Math.Min((int) reader.ReadUShort(), MaxAmount);
            if (!string.IsNullOrEmpty(name) && amount > 0) {
                items[name] = amount;
            }
        }

        _partnerApplied[from.Id] = applied;
        // Lo que su aviso ya refleja deja de restarse
        _committed.RemoveAll(c => c.Player == from.Id && !Newer(c.Order, applied));
    }

    // =====================================================================================================
    // Anfitrión: reparto
    // =====================================================================================================

    private void OnRequest(SessionPlayer from, PacketReader reader) {
        if (_session == null || !_session.IsHost || from == null) {
            return;
        }

        var questName = reader.ReadString(MaxNameBytes);
        var itemName = reader.ReadString(MaxNameBytes);
        var missing = Math.Min((int) reader.ReadUShort(), MaxAmount);
        var quest = string.IsNullOrEmpty(questName) ? null : FindQuest(questName);
        var item = string.IsNullOrEmpty(itemName) ? null : FindItem(itemName);
        if (quest == null || item == null || !IsGroupQuest(quest) || !Poolable(item, out _)) {
            Log.Warn($"Pedido de objetos de {from.Id} rechazado: «{questName}» / «{itemName}» no es un deseo del grupo con ese objeto");
            return;
        }

        var needed = TargetCount(quest, item);
        if (needed <= 0 || missing <= 0 || missing > needed) {
            Log.Warn($"Pedido de objetos de {from.Id} rechazado: {missing} «{itemName}» para «{questName}», que pide {needed}");
            return;
        }

        // Con el objeto: un deseo que pide varios (Soul Snare, tres almas) los pide todos seguidos en la misma entrega
        var key = from.Id + "|" + questName + "|" + itemName;
        if (_lastRequest.TryGetValue(key, out var last) && Time.unscaledTime - last < RequestCooldown) {
            Log.Warn($"Pedido de objetos de {from.Id} para «{questName}» repetido en menos de {RequestCooldown:0} s: se ignora");
            return;
        }

        _lastRequest[key] = Time.unscaledTime;

        // Primero quien más tiene: así se toca al menor número de compañeros
        var givers = new List<(ushort Id, int Has)>();
        foreach (var player in _session.Players) {
            if (player.Id == from.Id) {
                continue;
            }

            var has = player.Id == _session.LocalId ? Own(item) : Available(player.Id, itemName);
            if (has > 0) {
                givers.Add((player.Id, has));
            }
        }

        givers.Sort((a, b) => a.Has != b.Has ? b.Has.CompareTo(a.Has) : a.Id.CompareTo(b.Id));
        var shares = new List<(ushort Id, int Amount, ushort Order)>();
        var left = missing;
        foreach (var giver in givers) {
            if (left <= 0 || shares.Count >= MaxContributors) {
                break;
            }

            var take = Math.Min(left, giver.Has);
            _nextOrder.TryGetValue(giver.Id, out var order);
            order++;
            if (order == 0) {
                order = 1;
            }

            _nextOrder[giver.Id] = order;
            shares.Add((giver.Id, take, order));
            if (giver.Id != _session.LocalId) {
                _committed.Add(new Committed { Player = giver.Id, Order = order, Item = itemName, Amount = take });
            }

            left -= take;
        }

        if (left > 0) {
            Log.Warn($"Entrega de «{questName}» de {from.Id}: faltan {left} «{itemName}» que ningún compañero tiene ya (se pidieron {missing})");
        }

        Log.Info($"Entrega de «{questName}» de {from.Id}: {itemName} × {missing - left} de " +
                 string.Join(", ", shares.ConvertAll(s => $"{s.Id}×{s.Amount}")));
        if (shares.Count == 0) {
            return;
        }

        // A todos, para que cada uno gaste lo suyo y vea el aviso
        foreach (var player in _session.Players) {
            if (player.Id == _session.LocalId) {
                Apply(questName, itemName, from.Id, shares);
                continue;
            }

            var writer = _session.BeginTo(player, TakeOrder);
            writer.WriteString(questName);
            writer.WriteString(itemName);
            writer.WriteUShort(from.Id);
            writer.WriteByte((byte) shares.Count);
            foreach (var share in shares) {
                writer.WriteUShort(share.Id);
                writer.WriteUShort((ushort) share.Amount);
                writer.WriteUShort(share.Order);
            }

            _session.EndTo();
        }
    }

    // =====================================================================================================
    // Cada jugador: aplicar el reparto
    // =====================================================================================================

    private void OnOrder(SessionPlayer from, PacketReader reader) {
        if (_session == null || _session.IsHost || from == null || from.Id != GameSession.HostPlayerId) {
            return;
        }

        var questName = reader.ReadString(MaxNameBytes);
        var itemName = reader.ReadString(MaxNameBytes);
        var deliverer = reader.ReadUShort();
        var count = Math.Min((int) reader.ReadByte(), MaxContributors);
        var shares = new List<(ushort Id, int Amount, ushort Order)>(count);
        for (var i = 0; i < count && reader.Remaining >= 6; i++) {
            shares.Add((reader.ReadUShort(), Math.Min((int) reader.ReadUShort(), MaxAmount), reader.ReadUShort()));
        }

        Apply(questName, itemName, deliverer, shares);
    }

    private void Apply(string questName, string itemName, ushort deliverer, List<(ushort Id, int Amount, ushort Order)> shares) {
        var item = FindItem(itemName);
        var quest = FindQuest(questName);
        var itemTitle = ItemTitle(item, itemName);
        var questTitle = QuestTitle(quest, questName);
        var local = _session.LocalId;
        foreach (var share in shares) {
            if (share.Id != local || share.Amount <= 0) {
                continue;
            }

            var taken = 0;
            if (item != null && Poolable(item, out _)) {
                taken = Math.Min(share.Amount, Own(item));
                if (taken > 0) {
                    _applyingOrder = true;
                    try {
                        item.Take(taken, showCounter: true);
                    } catch (Exception e) {
                        Log.Warn($"Entrega de «{questName}»: al quitar {taken} «{itemName}»: {e.GetType().Name}: {e.Message}");
                    } finally {
                        _applyingOrder = false;
                    }
                }
            }

            _applied = share.Order;
            _dirty = true;
            _nextScan = 0f;
            _ordersApplied++;
            if (taken < share.Amount) {
                Log.Warn($"Entrega de «{questName}» de {deliverer}: se pedían {share.Amount} «{itemName}» de aquí y solo había {taken}");
            }

            Log.Info($"Entrega de «{questName}» de {deliverer}: se usaron {taken} «{itemName}» de aquí");
            if (taken > 0) {
                Notice.Show(Lang.F("{0} entregó «{1}» con {2} de tus «{3}»", "{0} turned in \"{1}\" using {2} of your \"{3}\"",
                    PlayerName(deliverer), questTitle, taken, itemTitle), 5f);
            }
        }

        if (deliverer != local) {
            return;
        }

        // Quien entrega ve qué puso cada uno
        foreach (var share in shares) {
            if (share.Id != local && share.Amount > 0) {
                Notice.Show(Lang.F("Se usaron {0} «{1}» de {2}", "Used {0} \"{1}\" from {2}", share.Amount, itemTitle,
                    PlayerName(share.Id)), 5f);
            }
        }
    }

    private string PlayerName(ushort id) => _session != null && _session.TryGetPlayer(id, out var player) && !string.IsNullOrEmpty(player.Name)
        ? player.Name
        : "?";

    private static FullQuestBase FindQuest(string name) {
        try {
            foreach (var basic in QuestManager.GetAllQuests()) {
                if (basic is FullQuestBase quest && quest.name == name) {
                    return quest;
                }
            }
        } catch (Exception) {
            // Sin gestor de misiones todavía
        }

        return null;
    }

    private static CollectableItem FindItem(string name) {
        try {
            return CollectableItemManager.GetItemByName(name);
        } catch (Exception) {
            return null;
        }
    }

    private static string ItemTitle(CollectableItem item, string fallback) {
        try {
            var text = item != null ? item.GetPopupName() : null;
            return string.IsNullOrEmpty(text) ? fallback : text;
        } catch (Exception) {
            return fallback;
        }
    }

    private static string QuestTitle(FullQuestBase quest, string fallback) {
        try {
            var text = quest != null ? (string) quest.DisplayName : null;
            return string.IsNullOrEmpty(text) ? fallback : text;
        } catch (Exception) {
            return fallback;
        }
    }

    public string Describe() {
        var partners = 0;
        foreach (var items in _partners.Values) {
            partners += items.Count;
        }

        return $"deseos[sumados={_pooled} repartos={_ordersApplied} objetos de compañeros={partners}]";
    }
}
