using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Newtonsoft.Json.Linq;
using SilksongCoop.Net;
using SilksongCoop.Session;
using SilksongCoop.UI;
using SilksongCoop.Util;
using UnityEngine;
using UnityEngine.Events;

namespace SilksongCoop.Game.World;

/// <summary>
/// Puertas y cerraduras que gastan un objeto (<c>ItemReceptacle</c>: la casa de Bellhart, la campana de buceo, el
/// santuario del Arquitecto, las máquinas de llave de la Ciudadela...), como <c>KeyDoors</c> en HK.
/// <list type="bullet">
/// <item>Quien la abre la ve abrirse; el dato del mundo llega a todos, pero la puerta de la sala solo se movía en su PC. Ahora
/// la apertura se repite en los PC que tienen la sala cargada: la animación de la cerradura y de la puerta, sin diálogo, sin
/// tocar a la Hornet de ese PC y sin gastar nada allí.</item>
/// <item>El objeto lo gasta solo quien la abre: la llave de los demás sigue siendo suya. Antes se cobraba a todos, y a quien no
/// tenía se le gastaba la siguiente que consiguiera: una llave recién comprada desaparecía con sus rosarios.</item>
/// <item>El anfitrión apunta en el mundo (<c>keys.json</c>) qué cerraduras están abiertas: si dos abren la misma a la vez, al
/// segundo se le devuelve lo que gastó.</item>
/// </list>
/// </summary>
internal sealed class KeyDoors {
    /// <summary>Un jugador abrió una cerradura (jugador → host → todos): sala, ruta del objeto, objeto gastado y cuántos.</summary>
    public const MessageType Opened = (MessageType) 84;

    /// <summary>Lo que gastó un jugador en una cerradura que otro ya había abierto y se le devuelve (host → jugador).</summary>
    public const MessageType Refund = (MessageType) 85;

    /// <summary>Archivo del mundo con las cerraduras abiertas.</summary>
    internal const string LedgerName = "keys";

    private const int MaxCount = 99;

    /// <summary>
    /// Lo máximo que pide una cerradura de un objeto (las de las escenas piden 1 o unos pocos; con margen). Un aviso de
    /// apertura con más es falso: el anfitrión lo ignora.
    /// </summary>
    private const int MaxOpenCount = 20;

    /// <summary>Cerraduras abiertas que se apuntan en el libro como mucho (más de las que tiene el juego).</summary>
    private const int MaxOpenedLocks = 2000;
    private const float WatchDelay = 0.5f;

    private static readonly FieldInfo IsActivatedField = AccessTools.Field(typeof(ItemReceptacle), "isActivated");
    private static readonly FieldInfo YesNoOpenedField = AccessTools.Field(typeof(ItemReceptacle), "yesNoOpened");
    private static readonly FieldInfo RequiredItemField = AccessTools.Field(typeof(ItemReceptacle), "requiredItem");
    private static readonly FieldInfo RequiredCountField = AccessTools.Field(typeof(ItemReceptacle), "requiredItemCount");
    private static readonly FieldInfo UnlockField = AccessTools.Field(typeof(ItemReceptacle), "unlock");
    private static readonly FieldInfo PreUnlockField = AccessTools.Field(typeof(ItemReceptacle), "onPreUnlock");
    private static readonly FieldInfo OnUnlockField = AccessTools.Field(typeof(ItemReceptacle), "onUnlock");
    private static readonly FieldInfo OnUnlockEffectField = AccessTools.Field(typeof(ItemReceptacle), "onUnlockEffect");
    private static readonly FieldInfo AnimatorField = AccessTools.Field(typeof(ItemReceptacle), "animator");
    private static readonly int UnlockAnim = Animator.StringToHash("Unlock");
    private static readonly FieldInfo UnlockedEventField = AccessTools.Field(typeof(ItemReceptacle), "Unlocked");
    private static readonly MethodInfo DeactivateMethod = AccessTools.Method(typeof(ItemReceptacle), "Deactivate", new[] { typeof(bool) });

    private GameSession _session;
    private WorldSync _world;
    private string _scene = string.Empty;
    private readonly List<(ItemReceptacle Receptacle, Action Handler)> _watched = new();
    private bool _replaying;

    /// <summary>Cerraduras que abrió un compañero mientras aquí estaba abierto su «¿usar…?»: se abren al cerrarse el cuadro.</summary>
    private readonly List<(string Path, string Who)> _waitingReplays = new();

    /// <summary>
    /// Cuándo se cerró el cuadro para abrir lo que esperaba. Se deja pasar un segundo: el «No» del juego (que vuelve a
    /// permitir usar la cerradura) llega al acabar la animación de cierre, y abrirla antes dejaba la cerradura usable.
    /// </summary>
    private float _replayAt = float.MaxValue;

    private const float ReplayAfterPromptSeconds = 1f;
    private float _watchAt = float.MaxValue;

    // ---- Host: las cerraduras abiertas ----
    private JObject _ledger;
    private string _ledgerWorld;

    /// <summary>Jugadores de los que ya se registró un aviso de apertura inválido (una vez por jugador y sesión).</summary>
    private readonly HashSet<ushort> _rejectedFrom = new();

    static KeyDoors() {
        MessageRoutes.Register(Opened, Route.Server, reliable: true);
        MessageRoutes.Register(Refund, Route.Server, reliable: true);
        RoomIndex.Track<ItemReceptacle>();
    }

    public void Attach(GameSession session, WorldSync world) {
        _session = session;
        _world = world;
        _scene = string.Empty;
        _ledger = null;
        _ledgerWorld = null;
        _rejectedFrom.Clear();
        session.On(Opened, OnOpened);
        session.On(Refund, OnRefund);
    }

    public void Detach() {
        if (_session != null) {
            _session.On(Opened, null);
            _session.On(Refund, null);
        }

        Unwatch();
        _session = null;
        _world = null;
    }

    /// <summary>Llamar cada frame con la sala actual.</summary>
    public void Update(string scene) {
        if (scene != _scene) {
            Unwatch();
            _waitingReplays.Clear();
            _scene = scene;
            // Medio segundo después de cargar: cada cerradura ya miró en su Start si estaba abierta
            _watchAt = scene.Length > 0 ? Time.unscaledTime + WatchDelay : float.MaxValue;
        }

        if (Time.unscaledTime >= _watchAt && RoomWork.TryClaim()) {
            _watchAt = float.MaxValue;
            Watch();
        }

        if (_waitingReplays.Count > 0 && !YesNoPrompt.IsOpen() && Time.unscaledTime >= _replayAt) {
            _replayAt = float.MaxValue;
            var waiting = _waitingReplays.ToArray();
            _waitingReplays.Clear();
            foreach (var (path, who) in waiting) {
                Replay(path, who);
            }
        }
    }

    // =====================================================================================================
    // Abrir aquí
    // =====================================================================================================

    private void Watch() {
        foreach (var receptacle in RoomIndex.All<ItemReceptacle>()) {
            if (receptacle == null) {
                continue;
            }

            var scene = receptacle.gameObject.scene;
            if (!scene.IsValid() || scene.name == "DontDestroyOnLoad" || Coop.IsMirrorCopy(receptacle.transform)) {
                continue;
            }

            var target = receptacle;
            Action handler = () => OnLocalUnlocked(target);
            receptacle.Unlocked += handler;
            _watched.Add((receptacle, handler));
            var item = RequiredItemField?.GetValue(receptacle) as CollectableItem;
            Log.Info($"Cerradura en {_scene}: {PathOf(receptacle.transform)} " +
                     $"({(IsActivatedField?.GetValue(receptacle) is true ? "abierta" : "cerrada")}, pide " +
                     $"{(item != null ? $"{RequiredCountField?.GetValue(receptacle)} × {item.name}" : "nada")})");
        }
    }

    private void Unwatch() {
        foreach (var (receptacle, handler) in _watched) {
            if (receptacle != null) {
                receptacle.Unlocked -= handler;
            }
        }

        _watched.Clear();
    }

    /// <summary>Hornet abrió esta cerradura en este PC: se avisa a los demás.</summary>
    private void OnLocalUnlocked(ItemReceptacle receptacle) {
        if (_replaying || _session == null || !_session.CanSend) {
            return;
        }

        var item = RequiredItemField?.GetValue(receptacle) as CollectableItem;
        var count = item == null ? 0 : Mathf.Clamp(RequiredCountField?.GetValue(receptacle) is int n ? n : 1, 0, MaxCount);
        var path = PathOf(receptacle.transform);
        var itemName = item != null ? item.name : string.Empty;
        Log.Info($"Cerradura abierta aquí: {_scene}/{path} con {(item != null ? $"{count} × {itemName}" : "nada")}");

        if (_session.IsHost) {
            // Si un jugador ya la había abierto (los dos a la vez), lo que gastó aquí el anfitrión, que llegó segundo, vuelve
            if (EnsureLedger() && !MarkOpened(_scene, path)) {
                Log.Info($"Cerradura {_scene}/{path}: ya la había abierto otro jugador; se devuelve lo gastado aquí");
                if (count > 0) {
                    GiveBack(itemName, count);
                }

                return;
            }

            Relay(_session.LocalId, _scene, path, itemName, count, null);
            return;
        }

        var writer = _session.Begin(Opened);
        Write(writer, _session.LocalId, _scene, path, itemName, count);
        _session.End();
    }

    private static void Write(PacketWriter writer, ushort origin, string scene, string path, string item, int count) {
        writer.WriteUShort(origin);
        writer.WriteString(scene);
        writer.WriteString(path);
        writer.WriteString(item);
        writer.WriteByte((byte) count);
    }

    private void Relay(ushort origin, string scene, string path, string item, int count, SessionPlayer except) {
        foreach (var player in _session.Players) {
            if (player.IsLocal || player == except) {
                continue;
            }

            var writer = _session.BeginTo(player, Opened);
            Write(writer, origin, scene, path, item, count);
            _session.EndTo();
        }
    }

    // =====================================================================================================
    // Abierta en otro PC
    // =====================================================================================================

    private void OnOpened(SessionPlayer from, PacketReader reader) {
        var origin = reader.ReadUShort();
        var scene = reader.ReadString();
        var path = reader.ReadString(512);
        var item = reader.ReadString();
        var count = reader.ReadByte();
        if (from == null || from.IsLocal || count > MaxCount || scene.Length == 0 || path.Length == 0) {
            return;
        }

        if (_session.IsHost) {
            // Lo que llega de un jugador se valida: sala suya, cerradura aún cerrada, cantidad y objeto posibles
            if (!ValidOpened(from, scene, path, item, count, out var duplicate)) {
                if (duplicate && item.Length > 0 && count > 0) {
                    // Dos abrieron la misma cerradura a la vez: el segundo ya gastó su llave en su PC y se le devuelve
                    Log.Info($"Cerradura {scene}/{path}: el jugador {from.Id} llegó segundo; se le devuelven {count} × {item}");
                    SendRefund(from, item, count);
                }

                return;
            }

            // Quién la abrió lo pone el host
            origin = from.Id;
            Relay(origin, scene, path, item, count, from);
        }

        var who = _session.TryGetPlayer(origin, out var opener) ? opener.Name : Lang.T("Un compañero", "A partner");
        if (item.Length > 0 && count > 0) {
            Notice.Info(Lang.F("{0} abrió una cerradura: también está abierta para ti",
                "{0} opened a lock: it's open for you too", who), 5f);
        }

        if (scene == _scene) {
            Replay(path, who);
        }
    }

    /// <summary>Host: si el aviso de apertura de un jugador es creíble. Si no, se ignora (se registra una vez por jugador).</summary>
    private bool ValidOpened(SessionPlayer from, string scene, string path, string item, int count, out bool duplicate) {
        duplicate = false;
        string reason = null;
        if (from.Scene != scene) {
            reason = "la cerradura es de otra sala que la suya";
        } else if (count > MaxOpenCount) {
            reason = $"pide {count} objetos, más de lo posible";
        } else if (item.Length > 0 && CollectableItemManager.GetItemByName(item) == null) {
            reason = "el objeto no existe";
        } else if (!EnsureLedger()) {
            return true;
        } else if (!MarkOpened(scene, path)) {
            reason = "esa cerradura ya estaba abierta";
            duplicate = true;
        }

        if (reason == null) {
            return true;
        }

        if (_rejectedFrom.Add(from.Id)) {
            Log.Warn($"El jugador {from.Id} avisó de una cerradura abierta ({scene}/{path}) que se ignora: {reason}");
        }

        return false;
    }

    /// <summary>Apunta una cerradura como abierta en el libro del mundo; false si ya lo estaba (o el libro está lleno).</summary>
    private bool MarkOpened(string scene, string path) {
        var opened = (JObject) (_ledger["opened"] ??= new JObject());
        var id = scene + "|" + path;
        if (opened.ContainsKey(id) || opened.Count >= MaxOpenedLocks) {
            return false;
        }

        opened[id] = true;
        SaveLedger();
        return true;
    }

    /// <summary>Anfitrión: las cerraduras que otro grupo abrió por su lado quedan apuntadas como abiertas (al juntar dos ramas).</summary>
    public void MergeOpened(IEnumerable<string> locks) {
        if (!EnsureLedger()) {
            return;
        }

        var opened = (JObject) (_ledger["opened"] ??= new JObject());
        var added = 0;
        foreach (var id in locks) {
            if (!opened.ContainsKey(id) && opened.Count < MaxOpenedLocks) {
                opened[id] = true;
                added++;
            }
        }

        if (added > 0) {
            SaveLedger();
            Log.Info($"Cerraduras: {added} más abiertas por el otro grupo");
        }
    }

    /// <summary>La misma cerradura en esta sala se abre como en el otro PC, sin diálogo ni gasto.</summary>
    private void Replay(string path, string who) {
        ItemReceptacle receptacle = null;
        foreach (var (watched, _) in _watched) {
            if (watched != null && PathOf(watched.transform) == path) {
                receptacle = watched;
                break;
            }
        }

        if (receptacle == null) {
            Log.Warn($"Cerradura abierta por {who} en {_scene}/{path}: no está en esta sala");
            return;
        }

        if (IsActivatedField?.GetValue(receptacle) is true) {
            return;
        }

        // El jugador de aquí tiene abierto el «¿usar…?» de esta misma cerradura: con un «Sí» gastaría su objeto en una
        // puerta ya abierta. Se cierra como un «No» y se abre cuando el cuadro termina de cerrarse
        if (YesNoOpenedField?.GetValue(receptacle) is true && YesNoPrompt.IsOpen()) {
            YesNoPrompt.CloseAsNo($"Cerradura {_scene}/{path}");
            _replayAt = Time.unscaledTime + ReplayAfterPromptSeconds;
            if (!_waitingReplays.Contains((path, who))) {
                _waitingReplays.Add((path, who));
            }

            return;
        }

        Log.Info($"Cerradura {_scene}/{path}: la abrió {who}, se abre también aquí");
        _replaying = true;
        try {
            IsActivatedField?.SetValue(receptacle, true);
            Step(receptacle, "apagar", () => DeactivateMethod?.Invoke(receptacle, new object[] { false }));
            Step(receptacle, "efecto", () => (OnUnlockEffectField?.GetValue(receptacle) as UnityEvent)?.Invoke());
            Step(receptacle, "animación", () => {
                // El juego deja su Animator apagado en el primer fotograma de «Unlock» y lo enciende al abrirla
                var animator = AnimatorField?.GetValue(receptacle) as Animator ?? receptacle.GetComponent<Animator>();
                if (animator != null) {
                    animator.enabled = true;
                    animator.Play(UnlockAnim, 0, 0f);
                }
            });
            Step(receptacle, "antes de abrir", () => (PreUnlockField?.GetValue(receptacle) as UnityEvent)?.Invoke());
            Step(receptacle, "al abrir", () => (OnUnlockField?.GetValue(receptacle) as UnityEvent)?.Invoke());
            Step(receptacle, "puerta", () => (UnlockField?.GetValue(receptacle) as UnlockablePropBase)?.Open());
            // Lo que espera a la cerradura (los ascensores con llave se desbloquean con su evento)
            Step(receptacle, "aviso", () => (UnlockedEventField?.GetValue(receptacle) as Action)?.Invoke());
        } finally {
            _replaying = false;
        }
    }

    private static void Step(ItemReceptacle receptacle, string what, Action action) {
        try {
            action();
        } catch (Exception e) {
            Log.Warn($"Cerradura {receptacle.name}: falló «{what}» al abrirla como en otro PC: {e.GetType().Name}: {e.Message}");
        }
    }

    private static string PathOf(Transform transform) {
        var parts = new List<string>();
        for (var t = transform; t != null; t = t.parent) {
            parts.Add(t.name);
        }

        parts.Reverse();
        return string.Join("/", parts);
    }

    // =====================================================================================================
    // Las cerraduras abiertas del mundo (host) y las devoluciones
    // =====================================================================================================

    private bool EnsureLedger() {
        var world = CoopSaves.ActiveWorld;
        if (!CoopSaves.IsHostWorld || world == null || string.IsNullOrEmpty(world.Id)) {
            return false;
        }

        if (_ledger != null && _ledgerWorld == world.Id) {
            return true;
        }

        _ledger = WorldStore.LoadExtra(world.Id, LedgerName) ?? new JObject();
        // Las deudas de antes de la 0.80.0 se perdonan: a nadie se le cobra ya lo que abrió otro
        _ledger.Remove("spent");
        _ledger.Remove("paid");
        _ledgerWorld = world.Id;
        return true;
    }

    private void SaveLedger() {
        try {
            WorldStore.SaveExtra(_ledgerWorld, LedgerName, _ledger);
        } catch (Exception e) {
            Log.Warn($"No se pudieron guardar las cerraduras abiertas: {e.GetType().Name}: {e.Message}");
        }
    }

    private void OnRefund(SessionPlayer from, PacketReader reader) {
        var item = reader.ReadString();
        var count = reader.ReadByte();
        // Saliendo al menú el juego ya no tiene objetos
        if (_session.IsHost || item.Length == 0 || count == 0 || count > MaxCount || HeroController.instance == null ||
            !ManagerSingleton<CollectableItemManager>.UnsafeInstance) {
            return;
        }

        GiveBack(item, count);
    }

    /// <summary>Host: devuelve a un jugador lo que gastó en una cerradura ya abierta.</summary>
    private void SendRefund(SessionPlayer to, string item, int count) {
        var writer = _session.BeginTo(to, Refund);
        writer.WriteString(item);
        writer.WriteByte((byte) Mathf.Clamp(count, 1, MaxCount));
        _session.EndTo();
    }

    /// <summary>Devuelve al personaje de este PC lo que gastó en una cerradura ya abierta.</summary>
    private static void GiveBack(string itemName, int count) {
        var item = CollectableItemManager.GetItemByName(itemName);
        if (item == null || count <= 0) {
            Log.Warn($"Devolución de un objeto desconocido o vacío: {itemName} × {count}");
            return;
        }

        item.Collect(count, false);
        Log.Info($"Devuelto aquí lo gastado en una cerradura ya abierta: {count} × {itemName}");
        Notice.Info(Lang.T("Se te devolvió una llave: un compañero abrió esa cerradura antes",
            "Your key was given back: a partner opened that lock first"), 5f);
    }
}
