using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using HutongGames.PlayMaker.Actions;
using SilksongCoop.Game.Enemies;
using SilksongCoop.Game.Features;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.World;

/// <summary>
/// «Compartir objetos» (ajuste del anfitrión, desactivado por defecto como en HK): lo que un jugador consigue por su cuenta
/// lo consiguen también los demás. Cuenta lo que se recoge del suelo (<c>CollectableItemPickup</c>) y lo que da una FSM de
/// la sala (un NPC que regala algo, Eva con sus blasones, el herrero con la aguja): las acciones <c>SavedItemGet</c>,
/// <c>SavedItemGetV2</c>, <c>CollectableItemCollect</c> y <c>UnlockCrest</c>.
/// <para>
/// No cuenta lo que ya llega a todos por otro camino, para no darlo dos veces: las recompensas de misión
/// (<see cref="QuestRewardSync"/>, también las que da el NPC justo al terminarla), los trueques de herramientas, los
/// objetos únicos del mundo (<see cref="SharedUniqueItems"/>) y lo que el mod repite de otro PC (eventos de sala).
/// </para>
/// Quien lo recibe lo recibe solo si aún puede tener más (<c>CanGetMore</c>), con el aviso pequeño del juego y uno del mod
/// que dice de quién viene. Se da cuando Hornet tiene el mando, como las recompensas.
/// </summary>
internal sealed class SharedItems {
    public const MessageType Message = (MessageType) 145;

    private const int MaxNameBytes = 200;
    private const int MaxAmount = 99;
    private const int MaxPending = 64;

    /// <summary>
    /// Segundos tras terminar aquí una misión en los que lo que da una FSM se toma por su premio (lo da el NPC con su
    /// diálogo, después de <c>TryEndQuest</c>) y no se comparte: ya lo reparte <see cref="QuestRewardSync"/>.
    /// </summary>
    private const float QuestRewardWindow = 20f;

    private const int MaxSceneBytes = 100;
    private const int MaxIdBytes = 200;
    private const int MaxFieldBytes = 100;

    /// <summary>La baya que suelta una enredadera al romperla (la da su FSM al cogerla) y el fruto de la enredadera.</summary>
    private const string BerryPickupName = "Mossberry Pickup";
    private const string BerryFruitName = "moss_berry_fruit";

    /// <summary>Lo más lejos que cae la baya de su enredadera (sale lanzada unos metros).</summary>
    private const float MaxVineDistance = 20f;

    private static readonly FieldInfo PickupItem = AccessTools.Field(typeof(CollectableItemPickup), "item");
    private static readonly FieldInfo PickupPersistent = AccessTools.Field(typeof(CollectableItemPickup), "persistent");
    private static readonly FieldInfo PickupPdBool = AccessTools.Field(typeof(CollectableItemPickup), "playerDataBool");
    private static readonly FieldInfo UniqueBool = AccessTools.Field(typeof(CollectableItemBasic), "uniqueCollectBool");
    private static readonly List<CollectableItemPickup> PickupFound = new();

    private static SharedItems _active;

    /// <summary>Si el mod está dando ahora un objeto compartido (no lo consiguió el jugador).</summary>
    private static bool _applying;

    /// <summary>Lo que ya tenía el objeto del suelo antes de recogerlo (para saber si de verdad se consiguió).</summary>
    private static int _pickupBefore;

    private readonly List<Pending> _pending = new();
    private GameSession _session;
    private int _sent;
    private int _given;

    private sealed class Pending {
        public string Item;
        public int Amount;
        public string From;

        /// <summary>
        /// Sala e id guardado del sitio que lo dio: el objeto del suelo, o el de la FSM si es de los que tiene cada uno
        /// (vacíos si no).
        /// </summary>
        public string Scene;
        public string Id;

        /// <summary>El sí/no de PlayerData que marca ese objeto del suelo como recogido (vacío si no tiene).</summary>
        public string Field;

        /// <summary>Lo dio una FSM de la sala (un recuerdo, una baya), no un objeto del suelo.</summary>
        public bool FromFsm;
    }

    /// <summary>De dónde salió un objeto: para que quien lo recibe no lo vuelva a coger de ese mismo sitio.</summary>
    private readonly struct Origin {
        public readonly string Scene;
        public readonly string Id;
        public readonly string Field;
        public readonly bool FromFsm;

        public Origin(string scene, string id, string field, bool fromFsm = false) {
            Scene = scene;
            Id = id;
            Field = field;
            FromFsm = fromFsm;
        }
    }

    static SharedItems() {
        MessageRoutes.Register(Message, Route.Everyone, reliable: true);
    }

    public static void Install(Harmony harmony) {
        Patch(harmony, AccessTools.DeclaredMethod(typeof(CollectableItemPickup), "DoPickupAction"), nameof(PickupPrefix),
            nameof(PickupPostfix));
        Patch(harmony, AccessTools.DeclaredMethod(typeof(SavedItemGet), nameof(SavedItemGet.OnEnter)), null, nameof(GetPostfix));
        Patch(harmony, AccessTools.DeclaredMethod(typeof(SavedItemGetV2), nameof(SavedItemGetV2.OnEnter)), null, nameof(GetV2Postfix));
        Patch(harmony, AccessTools.DeclaredMethod(typeof(CollectableItemCollect), "DoAction"), null, nameof(CollectPostfix));
        Patch(harmony, AccessTools.DeclaredMethod(typeof(UnlockCrest), nameof(UnlockCrest.OnEnter)), nameof(CrestPrefix),
            nameof(CrestPostfix));
    }

    private static void Patch(Harmony harmony, MethodInfo method, string prefix, string postfix) {
        if (method == null) {
            Log.Warn($"Compartir objetos: no se encontró el método de {postfix}; eso no se compartirá");
            return;
        }

        harmony.Patch(method, prefix: prefix != null ? new HarmonyMethod(typeof(SharedItems), prefix) : null,
            postfix: new HarmonyMethod(typeof(SharedItems), postfix));
    }

    public void Attach(GameSession session) {
        _session = session;
        _active = this;
        _pending.Clear();
        session.On(Message, OnMessage);
        RoomIndex.Track<CollectableItemPickup>();
    }

    public void Detach() {
        _session?.On(Message, null);
        if (_active == this) {
            _active = null;
        }

        _session = null;
        _pending.Clear();
    }

    // =====================================================================================================
    // Lo que se consigue aquí
    // =====================================================================================================

    private static void PickupPrefix(CollectableItemPickup __instance) {
        _pickupBefore = PickupItem?.GetValue(__instance) is SavedItem item ? SafeAmount(item) : -1;
    }

    // Los postfix nunca dejan salir una excepción: llegaría al juego y cortaría la recogida (el objeto no se guardaba)
    private static void PickupPostfix(CollectableItemPickup __instance, bool __result) {
        try {
            if (!__result || PickupItem?.GetValue(__instance) is not SavedItem item) {
                return;
            }

            // Un objeto que no se cuenta (una herramienta, un blasón) no cambia de cantidad: cuenta que se recogió
            var after = SafeAmount(item);
            var amount = _pickupBefore >= 0 && after > _pickupBefore ? after - _pickupBefore : 1;
            Share(item, amount, "suelo", OriginOf(__instance));
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: al recoger del suelo: {e.GetType().Name}: {e.Message}");
        }
    }

    private static PersistentBoolItem PersistentOf(CollectableItemPickup pickup) {
        var saved = PickupPersistent?.GetValue(pickup) as PersistentBoolItem;
        return saved != null ? saved : pickup.GetComponent<PersistentBoolItem>();
    }

    private static Origin OriginOf(CollectableItemPickup pickup) {
        try {
            var saved = PersistentOf(pickup);
            return new Origin(saved != null ? saved.GetSceneName() : null, saved != null ? saved.GetId() : null,
                PickupPdBool?.GetValue(pickup) as string);
        } catch (Exception) {
            return default;
        }
    }

    private static void GetPostfix(SavedItemGet __instance) =>
        ShareFromFsm(__instance, __instance.Item?.Value as SavedItem, 1);

    private static void GetV2Postfix(SavedItemGetV2 __instance) =>
        ShareFromFsm(__instance, __instance.Item?.Value as SavedItem,
            __instance.Amount == null || __instance.Amount.IsNone ? 1 : __instance.Amount.Value);

    private static void CollectPostfix(CollectableItemCollect __instance, CollectableItem item) =>
        ShareFromFsm(__instance, item, __instance.Amount == null || __instance.Amount.IsNone ? 1 : __instance.Amount.Value);

    private static void CrestPrefix(UnlockCrest __instance, out bool __state) {
        try {
            __state = __instance.Crest?.Value is ToolCrest crest && crest.IsUnlocked;
        } catch (Exception) {
            __state = true;
        }
    }

    private static void CrestPostfix(UnlockCrest __instance, bool __state) {
        try {
            if (!__state && __instance.Crest?.Value is ToolCrest crest) {
                ShareFromFsm(__instance, crest, 1);
            }
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: al conseguir un blasón: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Lo que da una FSM de la sala: no si es el premio de una misión que acaba de terminar aquí.</summary>
    private static void ShareFromFsm(FsmStateAction action, SavedItem item, int amount) {
        try {
            if (item == null || _active == null || !HostSettings.ShareItems) {
                return;
            }

            if (Time.unscaledTime - QuestRewardSync.LastLocalQuestEnd < QuestRewardWindow || GivesQuestReward(action)) {
                Log.Info($"Compartir objetos: «{item.name}» es premio de una misión; lo reparten las recompensas");
                return;
            }

            Share(item, amount, action.Fsm?.GameObjectName ?? "FSM", OriginOfFsm(action));
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: al recibir de una FSM: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// El sitio de un regalo de FSM si es de los que tiene cada uno (<see cref="CharacterData.IsIndividualItem"/>): el
    /// sí/no guardado de su objeto, o, para la baya que suelta una enredadera, el de la enredadera rota más cercana. Sin él,
    /// quien lo recibía podía coger también el suyo de ese mismo sitio y la baya o el recuerdo llegaba dos veces.
    /// </summary>
    private static Origin OriginOfFsm(FsmStateAction action) {
        try {
            var owner = action?.Fsm?.GameObject;
            if (owner == null) {
                return default;
            }

            // La que llevaba un bicho: su sitio es el dato del personaje, no un objeto de la sala
            var berry = EnemySync.BerryFieldOf(action.Fsm);
            if (berry != null) {
                return new Origin(GameManager.instance != null ? GameManager.instance.sceneName : null, null, berry, fromFsm: true);
            }

            var saved = owner.GetComponent<PersistentBoolItem>();
            if (saved == null && owner.name.StartsWith(BerryPickupName, StringComparison.Ordinal)) {
                saved = BrokenVineNear(owner.transform.position);
            }

            if (saved == null) {
                return default;
            }

            var scene = saved.GetSceneName();
            var id = saved.GetId();
            return CharacterData.IsIndividualItem(scene, id) ? new Origin(scene, id, null, fromFsm: true) : default;
        } catch (Exception) {
            return default;
        }
    }

    /// <summary>La enredadera rota (su fruto ya sin colisión) más cercana a donde se cogió la baya.</summary>
    private static PersistentBoolItem BrokenVineNear(Vector3 position) {
        PersistentBoolItem best = null;
        var bestDistance = MaxVineDistance * MaxVineDistance;
        foreach (var saved in RoomIndex.All<PersistentBoolItem>()) {
            if (saved == null || !saved.name.StartsWith(BerryFruitName, StringComparison.Ordinal) ||
                saved.GetComponent<Collider2D>() is { enabled: true }) {
                continue;
            }

            var distance = (saved.transform.position - position).sqrMagnitude;
            if (distance < bestDistance) {
                best = saved;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>Si el estado de la acción lee el premio de una misión (<c>GetQuestReward</c>, <c>GetQuestRewardV2</c>).</summary>
    private static bool GivesQuestReward(FsmStateAction action) {
        var actions = action?.State?.Actions;
        if (actions == null) {
            return false;
        }

        foreach (var other in actions) {
            if (other != null && other.GetType().Name.StartsWith("GetQuestReward", StringComparison.Ordinal)) {
                return true;
            }
        }

        return false;
    }

    private static void Share(SavedItem item, int amount, string source, Origin origin) {
        try {
            var sync = _active;
            if (sync == null || _applying || QuestRewardSync.Applying || EnemySync.ApplyingRoomEvent || !HostSettings.ShareItems ||
                sync._session == null || !sync._session.CanSend || item == null) {
                return;
            }

            var name = item.name;
            if (string.IsNullOrEmpty(name) || System.Text.Encoding.UTF8.GetByteCount(name) > MaxNameBytes ||
                QuestRewardSync.IsTradedTool(name) || IsWorldUnique(item) || !IsInventoryItem(item)) {
                return;
            }

            amount = Mathf.Clamp(amount, 1, MaxAmount);
            var writer = sync._session.Begin(Message);
            writer.WriteString(name);
            writer.WriteByte((byte) amount);
            writer.WriteString(Fits(origin.Scene, MaxSceneBytes));
            writer.WriteString(Fits(origin.Id, MaxIdBytes));
            writer.WriteString(Fits(origin.Field, MaxFieldBytes));
            writer.WriteBool(origin.FromFsm);
            sync._session.End();
            sync._sent++;
            var where = string.IsNullOrEmpty(origin.Id) ? string.Empty : $" en {origin.Scene}/{origin.Id}";
            Log.Info($"Compartir objetos: «{name}» × {amount} conseguido aquí ({source}{where}); los demás también lo reciben");
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: al avisar de «{item.name}»: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Si es un objeto que se lleva (del inventario, una reliquia, una herramienta o un blasón). Lo demás que el juego «da»
    /// con las mismas acciones son contadores u objetivos de misión (pulgas liberadas, diario, dinero…) y misiones: no son
    /// del inventario, ya van con el mundo o con el personaje, y repetirlos en otro PC hacía daño. La pulga liberada
    /// («FleasCollected Target», <c>QuestTargetPlayerDataBools</c>) marcaba como liberada la pulga de la sala donde estaba
    /// quien lo recibía, y su aviso, sin nombre, se rompía a medio crear y se quedaba fijo en pantalla («Collected»).
    /// </summary>
    private static bool IsInventoryItem(SavedItem item) =>
        item is CollectableItem or CollectableRelic or ToolBase or FakeCollectable ||
        item is not QuestTargetCounter && item is not QuestGroupBase;

    /// <summary>Un objeto único del mundo (su sí/no no es del personaje): ya lo reparte <see cref="SharedUniqueItems"/>.</summary>
    private static bool IsWorldUnique(SavedItem item) =>
        item is CollectableItemBasic && UniqueBool?.GetValue(item) is string { Length: > 0 } field &&
        !CharacterData.IsCharacterField(field);

    /// <summary>El texto si cabe en el mensaje; si no (o falta), vacío.</summary>
    private static string Fits(string text, int maxBytes) =>
        !string.IsNullOrEmpty(text) && System.Text.Encoding.UTF8.GetByteCount(text) <= maxBytes ? text : string.Empty;

    private static int SafeAmount(SavedItem item) {
        try {
            return item.GetSavedAmount();
        } catch (Exception) {
            return -1;
        }
    }

    // =====================================================================================================
    // Lo que consiguió otro
    // =====================================================================================================

    private void OnMessage(SessionPlayer from, PacketReader reader) {
        var name = reader.ReadString(MaxNameBytes);
        var amount = Mathf.Clamp(reader.ReadByte(), 1, MaxAmount);
        var scene = reader.ReadString(MaxSceneBytes);
        var id = reader.ReadString(MaxIdBytes);
        var field = reader.ReadString(MaxFieldBytes);
        var fromFsm = reader.ReadBool();
        if (from == null || from.IsLocal || string.IsNullOrEmpty(name) || !HostSettings.ShareItems || _pending.Count >= MaxPending) {
            return;
        }

        _pending.Add(new Pending { Item = name, Amount = amount, From = from.Name, Scene = scene, Id = id, Field = field,
            FromFsm = fromFsm });
    }

    /// <summary>Cada frame: da lo pendiente, uno por frame, cuando Hornet juega en el mundo y tiene el mando.</summary>
    public void Update() {
        if (_pending.Count == 0) {
            return;
        }

        var hero = HeroController.instance;
        var gm = GameManager.instance;
        if (hero == null || gm == null || gm.IsInSceneTransition || CoopSaves.ActiveWorld == null ||
            gm.GameState != GlobalEnums.GameState.PLAYING || !hero.acceptingInput) {
            return;
        }

        var pending = _pending[0];
        _pending.RemoveAt(0);
        Give(pending);
    }

    private void Give(Pending pending) {
        var item = FindItem(pending.Item);
        if (item == null) {
            Log.Warn($"Compartir objetos: {pending.From} consiguió «{pending.Item}», que aquí no se encontró");
            return;
        }

        if (!IsInventoryItem(item)) {
            Log.Info($"Compartir objetos: «{item.name}» de {pending.From} no es un objeto del inventario: no se da");
            return;
        }

        _applying = true;
        try {
            if (HasOwnFrom(pending, out var why)) {
                Log.Info($"Compartir objetos: {pending.From} consiguió «{item.name}» en {pending.Scene}/{pending.Id}; aquí no se da: {why}");
                return;
            }

            MarkTaken(pending);
            if (!item.CanGetMore()) {
                Log.Info($"Compartir objetos: {pending.From} consiguió «{item.name}»; aquí ya lo tienes (no se puede tener más)");
                return;
            }

            item.Get(pending.Amount, showPopup: false);
            _given++;
            Log.Info($"Compartir objetos: «{item.name}» × {pending.Amount} de {pending.From}");
            ShowGameMessage(item);
            Notice.Show(item is ToolCrest crest
                ? Lang.F("{0} consiguió el blasón {1}: tú también", "{0} got the {1} crest: so do you", pending.From, CrestName(crest))
                : Lang.F("{0} lo consiguió: tú también", "{0} got it: so do you", pending.From), 3f);
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: al dar «{pending.Item}»: {e.GetType().Name}: {e.Message}");
        } finally {
            _applying = false;
        }
    }

    /// <summary>
    /// El aviso pequeño del juego con el objeto. Un blasón no lo tiene (el juego lo enseña con su escena y no le da nombre
    /// para el aviso: se rompía con <c>NullReferenceException</c> y se perdía el aviso del mod). Si el aviso falla, el
    /// objeto ya se dio.
    /// </summary>
    private static void ShowGameMessage(SavedItem item) {
        if (item is ToolCrest || item is not ICollectableUIMsgItem message) {
            return;
        }

        try {
            CollectableUIMsg.Spawn(message);
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: el aviso del juego de «{item.name}» falló: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>El nombre del blasón en el idioma del juego (o su nombre interno si no lo tiene).</summary>
    private static string CrestName(ToolCrest crest) {
        try {
            var text = (string) crest.DisplayName;
            return string.IsNullOrEmpty(text) ? crest.name : text;
        } catch (Exception) {
            return crest.name;
        }
    }

    /// <summary>
    /// Si el sitio que lo dio es de los que tiene cada uno y aquí ya se cogió el propio (o, si lo dio una FSM, Hornet está
    /// en esa sala: lo tiene delante, y la baya ya se le rompe a la vez con el escenario). Así cada sitio da uno a cada
    /// jugador, no uno propio más el de cada compañero.
    /// </summary>
    private static bool HasOwnFrom(Pending pending, out string why) {
        why = null;
        if (CharacterData.IsAspidBerry(pending.Field)) {
            if (PlayerData.instance != null && PlayerData.instance.GetBool(pending.Field)) {
                why = "ya cogiste la tuya de ese bicho";
                return true;
            }

            if (GameManager.instance != null && GameManager.instance.sceneName == pending.Scene) {
                why = "estás en esa sala y la tuya sigue ahí";
                return true;
            }

            return false;
        }

        if (string.IsNullOrEmpty(pending.Scene) || string.IsNullOrEmpty(pending.Id) ||
            !CharacterData.IsIndividualItem(pending.Scene, pending.Id)) {
            return false;
        }

        if (SceneData.instance != null && SceneData.instance.PersistentBools.GetValueOrDefault(pending.Scene, pending.Id)) {
            why = "ya cogiste el tuyo de ese sitio";
            return true;
        }

        if (pending.FromFsm && GameManager.instance != null && GameManager.instance.sceneName == pending.Scene) {
            why = "estás en esa sala y el tuyo sigue ahí";
            return true;
        }

        return false;
    }

    /// <summary>
    /// El objeto del suelo que recogió el otro queda recogido también aquí: ya se recibió lo que daba. Si es de los que
    /// recoge cada uno (<see cref="CharacterData.IsIndividualItem"/>) o lo marca un sí/no del personaje, eso no llega por
    /// los datos del mundo y se marca aquí; si Hornet está en esa sala, además se quita del suelo (el juego solo lo mira al
    /// cargarla).
    /// </summary>
    private static void MarkTaken(Pending pending) {
        if (string.IsNullOrEmpty(pending.Id) && string.IsNullOrEmpty(pending.Field)) {
            return;
        }

        try {
            if (!string.IsNullOrEmpty(pending.Field) && CharacterData.IsCharacterField(pending.Field)) {
                PlayerData.instance?.SetBool(pending.Field, true);
            }

            if (string.IsNullOrEmpty(pending.Scene) || string.IsNullOrEmpty(pending.Id)) {
                return;
            }

            if (CharacterData.IsIndividualItem(pending.Scene, pending.Id)) {
                SceneData.instance?.PersistentBools.SetValue(new PersistentItemData<bool> {
                    SceneName = pending.Scene, ID = pending.Id, Value = true, IsSemiPersistent = false
                });
            }

            foreach (var pickup in RoomIndex.ActiveNow(PickupFound)) {
                if (pickup == null || !pickup.gameObject.activeInHierarchy) {
                    continue;
                }

                var origin = OriginOf(pickup);
                if (origin.Id == pending.Id && origin.Scene == pending.Scene) {
                    // El objeto vivo guarda su propio valor al salir de la sala (SaveLevelState) y pisaba el de SceneData:
                    // con el valor forzado guarda «recogido» y no vuelve a salir (el invitado lo recibía dos veces)
                    PersistentOf(pickup)?.SetValueOverride(true);
                    pickup.gameObject.SetActive(false);
                    Log.Info($"Compartir objetos: se quita del suelo {pending.Scene}/{pending.Id} (ya lo recibiste)");
                }
            }
        } catch (Exception e) {
            Log.Warn($"Compartir objetos: al marcar {pending.Scene}/{pending.Id} como recogido: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>
    /// Un objeto por su nombre: herramienta, blasón u objeto de las listas del juego (inmediato) o, si no, otro objeto
    /// guardable cargado (recorrer todo lo cargado cuesta varios ms). Lo usan también las recompensas y el botín lejano.
    /// </summary>
    internal static SavedItem FindItem(string itemName) {
        try {
            if (ToolItemManager.GetToolByName(itemName) is { } tool) {
                return tool;
            }

            if (ToolItemManager.GetCrestByName(itemName) is { } crest) {
                return crest;
            }

            if (CollectableItemManager.GetItemByName(itemName) is { } collectable) {
                return collectable;
            }
        } catch (Exception) {
            // Sin los gestores: se busca entre los objetos cargados
        }

        foreach (var found in Resources.FindObjectsOfTypeAll<SavedItem>()) {
            if (found != null && found.name == itemName) {
                return found;
            }
        }

        return null;
    }

    public string Describe() => $"compartir[{(HostSettings.ShareItems ? "sí" : "no")} enviados={_sent} dados={_given} pendientes={_pending.Count}]";
}
