using System;
using System.Collections.Generic;
using System.Text;
using SilksongCoop.Util;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SilksongCoop.Game.Players.Visuals;

/// <summary>
/// Lo que el espejo necesita encontrar por nombre en este PC: rutas de nodos (iguales en todos los PC), sprites,
/// colecciones de tk2d y prefabs cargados. Las tablas se rehacen al fallar una búsqueda, como mucho cada pocos segundos.
/// </summary>
internal static class VisualAssets {
    /// <summary>Mínimo entre dos recorridos de todos los recursos cargados (cuestan unos milisegundos).</summary>

    private static readonly Dictionary<Sprite, uint> SpriteHashes = new();
    private static readonly Dictionary<tk2dSpriteCollectionData, uint> CollectionHashes = new();

    private static readonly Dictionary<uint, Sprite> SpritesByHash = new();
    private static readonly Dictionary<uint, tk2dSpriteCollectionData> CollectionsByHash = new();
    private static readonly Dictionary<GameObject, Dictionary<uint, Transform>> PrefabMaps = new();
    private static readonly Dictionary<Shader, Dictionary<uint, string>> ShaderNames = new();

    private static float _spritesBuilt = -100f;
    private static float _collectionsBuilt = -100f;
    private static float _prefabsBuilt = -100f;
    private static float _materialsBuilt = -100f;
    private static readonly Dictionary<uint, Material> MaterialsByHash = new();

    /// <summary>
    /// Lo que no apareció ni recorriendo todo lo cargado: no se vuelve a buscar hasta que se cargue otra sala (con ella
    /// llegan recursos nuevos). Antes se recorría todo cada 3 s mientras faltara, y eso eran tirones de 10–100 ms.
    /// </summary>
    private static readonly HashSet<uint> MissedSprites = new();
    private static readonly HashSet<uint> MissedCollections = new();
    private static readonly HashSet<uint> MissedMaterials = new();
    private static readonly HashSet<uint> MissedPrefabHashes = new();
    private static readonly HashSet<string> MissedPrefabNames = new();

    static VisualAssets() {
        UnityEngine.SceneManagement.SceneManager.sceneLoaded += (_, _) => {
            ForgetMisses();
            // Las plantillas de copias de nodos que se fueron con la sala anterior (prefabs descargados)
            VisualCopy.ForgetTemplates(onlyGone: true);
        };
    }

    private static void ForgetMisses() {
        MissedSprites.Clear();
        MissedCollections.Clear();
        MissedMaterials.Clear();
        MissedPrefabHashes.Clear();
        MissedPrefabNames.Clear();
    }

    private static readonly StringBuilder PathBuilder = new();
    private static readonly List<string> PathParts = new();

    // =====================================================================================================
    // Huellas (lado del que envía, con caché por objeto)
    // =====================================================================================================

    public static uint HashOf(Sprite sprite) {
        if (sprite == null) {
            return 0;
        }

        if (!SpriteHashes.TryGetValue(sprite, out var hash)) {
            hash = VisualHash.Sprite(sprite.name, sprite.texture != null ? sprite.texture.name : null);
            SpriteHashes[sprite] = hash;
            SpritesByHash[hash] = sprite;
        }

        return hash;
    }

    public static uint HashOf(tk2dSpriteCollectionData collection) {
        if (collection == null) {
            return 0;
        }

        if (!CollectionHashes.TryGetValue(collection, out var hash)) {
            hash = VisualHash.Of(CollectionName(collection));
            CollectionHashes[collection] = hash;
            CollectionsByHash[hash] = collection;
        }

        return hash;
    }

    private static string CollectionName(tk2dSpriteCollectionData collection) =>
        string.IsNullOrEmpty(collection.spriteCollectionName) ? collection.name : collection.spriteCollectionName;

    // =====================================================================================================
    // Búsquedas (lado del que dibuja)
    // =====================================================================================================

    public static Sprite FindSprite(uint hash) {
        if (hash == 0) {
            return null;
        }

        if (SpritesByHash.TryGetValue(hash, out var sprite) && sprite != null) {
            return sprite;
        }

        Want(ScanKind.Sprites, MissedSprites.Contains(hash), PendingSprites, hash);
        return null;
    }

    public static tk2dSpriteCollectionData FindCollection(uint hash) {
        if (hash == 0) {
            return null;
        }

        if (CollectionsByHash.TryGetValue(hash, out var collection) && collection != null) {
            return collection;
        }

        Want(ScanKind.Collections, MissedCollections.Contains(hash), PendingCollections, hash);
        return null;
    }

    /// <summary>Material cargado (un recurso, no una copia) por la huella de su nombre.</summary>
    public static Material FindMaterial(uint hash) {
        if (hash == 0) {
            return null;
        }

        if (MaterialsByHash.TryGetValue(hash, out var material) && material != null) {
            return material;
        }

        Want(ScanKind.Materials, MissedMaterials.Contains(hash), PendingMaterials, hash);
        return null;
    }

    /// <summary>Prefabs cargados (no de una escena) con ese nombre.</summary>
    public static List<GameObject> FindPrefabs(string name) {
        if (string.IsNullOrEmpty(name)) {
            return null;
        }

        if (_prefabsByName.TryGetValue(name, out var list) && list.Count > 0 && list[0] != null) {
            return list;
        }

        if (!MissedPrefabNames.Contains(name) && StartOrJoin(ScanKind.Prefabs, "«" + name + "»")) {
            PendingPrefabNames.Add(name);
        }

        return null;
    }

    /// <summary>Prefabs cargados por la huella de su nombre (sin esperar a que llegue el nombre).</summary>
    public static List<GameObject> FindPrefabs(uint hash) {
        if (hash == 0) {
            return null;
        }

        if (_prefabsByHash.TryGetValue(hash, out var list) && list.Count > 0 && list[0] != null) {
            return list;
        }

        Want(ScanKind.Prefabs, MissedPrefabHashes.Contains(hash), PendingPrefabHashes, hash);
        return null;
    }

    /// <summary>
    /// Lo buscado no está en la caché: si no se dio ya por ausente, espera al recorrido de su tipo (lo empieza si se puede).
    /// Al terminar el recorrido, lo que siga sin aparecer se da por ausente hasta la próxima sala.
    /// </summary>
    private static void Want(ScanKind kind, bool missed, HashSet<uint> pending, uint hash) {
        if (!missed && StartOrJoin(kind, hash.ToString("X8"))) {
            pending.Add(hash);
        }
    }

    // =====================================================================================================
    // Recorrer todo lo cargado: con la pantalla a negro y repartido en varios cuadros
    // =====================================================================================================

    /// <summary>
    /// Con la pantalla a negro (carga, cambio de sala), cada cuánto se vuelve a recorrer cada tipo de recurso: así la caché
    /// tiene lo que trajo la sala nueva, también lo que carga al final.
    /// </summary>
    private const float HiddenRescanInterval = 1f;

    /// <summary>
    /// Tiempo por cuadro para mirar lo que devolvió el juego. La llamada del juego que lo junta todo (2–8 ms) no se puede
    /// partir y va sola en su cuadro; mirar uno por uno (nombre, escena, padre) costaba otros 5–10 ms en el mismo cuadro, y
    /// los dos juntos eran los tirones de 10–16 ms de cada cambio de sala.
    /// </summary>
    private const double ScanSliceMs = 1.0;

    private enum ScanKind {
        None,
        Prefabs,
        Collections,
        Sprites,
        Materials,
    }

    private static int _hiddenFrame = -1;
    private static bool _hidden;
    private static int _scanStep;

    // El recorrido en curso: lo que devolvió el juego y por dónde va
    private static ScanKind _job;
    private static Object[] _jobItems;
    private static int _jobNext;
    private static string _jobWanted;
    private static double _jobCallMs;
    private static double _jobMs;
    private static int _jobFrames;
    private static int _jobStartFrame = -1;
    private static int _jobCollections;

    // El índice de prefabs que se está armando: reemplaza al actual al terminar, y mientras tanto se busca en el anterior
    private static Dictionary<string, List<GameObject>> _prefabsByName = new();
    private static Dictionary<uint, List<GameObject>> _prefabsByHash = new();
    private static Dictionary<string, List<GameObject>> _buildingByName = new();
    private static Dictionary<uint, List<GameObject>> _buildingByHash = new();

    // Lo buscado mientras se recorría: lo que no aparezca al terminar se da por ausente
    private static readonly HashSet<uint> PendingSprites = new();
    private static readonly HashSet<uint> PendingCollections = new();
    private static readonly HashSet<uint> PendingMaterials = new();
    private static readonly HashSet<uint> PendingPrefabHashes = new();
    private static readonly HashSet<string> PendingPrefabNames = new();

    /// <summary>Si hay un recorrido en curso: lo que no se encuentra puede aparecer en unos cuadros (aún no se avisa).</summary>
    public static bool Scanning => _job != ScanKind.None;

    /// <summary>Si en este cuadro empezó un recorrido (la llamada pesada del juego): lo demás que pese, al siguiente.</summary>
    public static bool StartedThisFrame => _jobStartFrame == Time.frameCount;

    /// <summary>
    /// Si la pantalla está a negro en este cuadro. Jugando, las búsquedas salen de la caché que se hizo durante la carga.
    /// </summary>
    private static bool ScreenHidden() {
        var frame = Time.frameCount;
        if (frame != _hiddenFrame) {
            _hiddenFrame = frame;
            var gm = GameManager.instance;
            _hidden = gm != null && (gm.IsInSceneTransition || gm.GameState == GlobalEnums.GameState.LOADING);
        }

        return _hidden;
    }

    /// <summary>
    /// Con la pantalla a negro, cada <see cref="HiddenRescanInterval"/>. Jugando, solo si ese tipo nunca se recorrió en esta
    /// sesión (empezó sin pasar por una carga): repartido, no se nota, y si no, no se vería lo del compañero hasta la
    /// siguiente sala.
    /// </summary>
    private static bool CanScan(float built) =>
        built < 0f || ScreenHidden() && Time.unscaledTime - built >= HiddenRescanInterval;

    private static ref float BuiltOf(ScanKind kind) {
        switch (kind) {
            case ScanKind.Prefabs:
                return ref _prefabsBuilt;
            case ScanKind.Collections:
                return ref _collectionsBuilt;
            case ScanKind.Sprites:
                return ref _spritesBuilt;
            default:
                return ref _materialsBuilt;
        }
    }

    /// <summary>
    /// Si lo buscado puede esperar a un recorrido de su tipo: el que ya está en curso o uno nuevo, si se puede empezar ahora
    /// (uno a la vez, y nunca dos llamadas pesadas del juego en el mismo cuadro).
    /// </summary>
    private static bool StartOrJoin(ScanKind kind, string wanted) {
        if (_job == kind) {
            return true;
        }

        if (_job != ScanKind.None || StartedThisFrame || !CanScan(BuiltOf(kind))) {
            return false;
        }

        Start(kind, wanted);
        return true;
    }

    /// <summary>
    /// Cada cuadro con partida: sigue el recorrido en curso y, con la pantalla a negro, empieza otro (prefabs y colecciones
    /// juntos, sprites, materiales) si el suyo es de hace más de <see cref="HiddenRescanInterval"/>. Las colecciones de tk2d
    /// salen del recorrido de prefabs (cada una es un componente de su prefab): su llamada propia costaba 3–8 ms aunque
    /// devuelva unas 50, y solo se hace si falta una.
    /// </summary>
    public static void Tick() {
        if (_job != ScanKind.None) {
            if (!StartedThisFrame) {
                Continue();
            }

            return;
        }

        if (!ScreenHidden() || StartedThisFrame || HeroOwnership.PreparedThisFrame) {
            return;
        }

        for (var tries = 0; tries < 3; tries++) {
            var kind = _scanStep switch {
                0 => ScanKind.Prefabs,
                1 => ScanKind.Sprites,
                _ => ScanKind.Materials,
            };
            _scanStep = (_scanStep + 1) % 3;
            if (CanScan(BuiltOf(kind))) {
                Start(kind, "(durante la carga)");
                return;
            }
        }
    }

    /// <summary>Pide al juego todo lo cargado de ese tipo (en este cuadro solo eso) y lo mira en los siguientes.</summary>
    private static void Start(ScanKind kind, string wanted) {
        BuiltOf(kind) = Time.unscaledTime;
        var since = FrameCost.Now;
        _jobItems = kind switch {
            ScanKind.Prefabs => Resources.FindObjectsOfTypeAll<GameObject>(),
            ScanKind.Collections => Resources.FindObjectsOfTypeAll<tk2dSpriteCollectionData>(),
            ScanKind.Sprites => Resources.FindObjectsOfTypeAll<Sprite>(),
            _ => Resources.FindObjectsOfTypeAll<Material>(),
        };
        _job = kind;
        _jobNext = 0;
        _jobWanted = wanted;
        _jobMs = 0;
        _jobFrames = 0;
        _jobCollections = 0;
        _jobStartFrame = Time.frameCount;
        if (kind == ScanKind.Prefabs) {
            _buildingByName.Clear();
            _buildingByHash.Clear();
        }

        _jobCallMs = (FrameCost.Now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        FrameCost.Probe(ProbeName(kind), since);
    }

    private static string ProbeName(ScanKind kind) => kind switch {
        ScanKind.Prefabs => "Assets.Prefabs",
        ScanKind.Collections => "Assets.Collections",
        ScanKind.Sprites => "Assets.Sprites",
        _ => "Assets.Materials",
    };

    /// <summary>Mira lo que quede del recorrido en curso durante <see cref="ScanSliceMs"/> y lo cierra al acabar.</summary>
    private static void Continue() {
        var since = FrameCost.Now;
        var limit = since + (long)(ScanSliceMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        var items = _jobItems;
        var kind = _job;
        while (_jobNext < items.Length) {
            var end = Math.Min(items.Length, _jobNext + 32);
            for (; _jobNext < end; _jobNext++) {
                Visit(kind, items[_jobNext]);
            }

            if (FrameCost.Now >= limit) {
                break;
            }
        }

        _jobFrames++;
        _jobMs += (FrameCost.Now - since) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        FrameCost.Probe(ProbeName(kind), since);
        if (_jobNext >= items.Length) {
            Finish(kind);
        }
    }

    private static void Visit(ScanKind kind, Object item) {
        switch (kind) {
            case ScanKind.Prefabs:
                var go = item as GameObject;
                if (go == null || go.scene.IsValid() || go.transform.parent != null) {
                    return;
                }

                var key = HeroOwnership.StripClone(go.name);
                if (!_buildingByName.TryGetValue(key, out var entries)) {
                    entries = new List<GameObject>(1);
                    _buildingByName[key] = entries;
                    _buildingByHash[VisualHash.Of(key)] = entries;
                }

                entries.Add(go);
                if (go.TryGetComponent<tk2dSpriteCollectionData>(out var data)) {
                    HashOf(data);
                    _jobCollections++;
                }

                return;
            case ScanKind.Collections:
                HashOf(item as tk2dSpriteCollectionData);
                return;
            case ScanKind.Sprites:
                HashOf(item as Sprite);
                return;
            default:
                var m = item as Material;
                if (m != null && m.GetInstanceID() > 0) {
                    MaterialsByHash[VisualHash.Of(LocalVisuals.BaseName(m.name))] = m;
                }

                return;
        }
    }

    /// <summary>Cierra el recorrido: estrena el índice de prefabs y da por ausente lo que se buscó y no apareció.</summary>
    private static void Finish(ScanKind kind) {
        var count = _jobItems.Length;
        _jobItems = null;
        _job = ScanKind.None;
        switch (kind) {
            case ScanKind.Prefabs:
                (_prefabsByName, _buildingByName) = (_buildingByName, _prefabsByName);
                (_prefabsByHash, _buildingByHash) = (_buildingByHash, _prefabsByHash);
                _buildingByName.Clear();
                _buildingByHash.Clear();
                PrefabMaps.Clear();
                foreach (var name in PendingPrefabNames) {
                    if (!_prefabsByName.ContainsKey(name)) {
                        MissedPrefabNames.Add(name);
                    }
                }

                foreach (var hash in PendingPrefabHashes) {
                    if (!_prefabsByHash.ContainsKey(hash)) {
                        MissedPrefabHashes.Add(hash);
                    }
                }

                PendingPrefabNames.Clear();
                PendingPrefabHashes.Clear();
                // Las colecciones también salieron de aquí: una que falte se busca con su propia llamada (a negro)
                if (_collectionsBuilt < 0f) {
                    _collectionsBuilt = _prefabsBuilt;
                }

                break;
            case ScanKind.Collections:
                Settle(PendingCollections, MissedCollections, CollectionsByHash, "colección");
                break;
            case ScanKind.Sprites:
                Settle(PendingSprites, MissedSprites, SpritesByHash, "sprite");
                break;
            default:
                Settle(PendingMaterials, MissedMaterials, MaterialsByHash, "material");
                break;
        }

        NoteScan(kind, count);
    }

    private static void Settle<T>(HashSet<uint> pending, HashSet<uint> missed, Dictionary<uint, T> found, string what)
        where T : Object {
        foreach (var hash in pending) {
            if (!found.ContainsKey(hash)) {
                missed.Add(hash);
                Missing<T>(what, hash);
            }
        }

        pending.Clear();
    }

    /// <summary>
    /// Aviso (una vez) de un recurso que no aparece ni recorriendo todo lo cargado: el otro PC dibuja algo que aquí no
    /// existe (otra versión del juego o del mod).
    /// </summary>
    private static T Missing<T>(string kind, uint hash) where T : class {
        WarnOnce(kind + hash, $"Espejo: {kind} {hash:X8} no está cargado en este PC");
        return null;
    }

    private static int _scanNotes;

    /// <summary>
    /// Para el diagnóstico: los primeros recorridos de la sesión y cualquiera empezado con la pantalla a la vista (solo el
    /// primero de la sesión, si empezó sin pasar por una carga).
    /// </summary>
    private static void NoteScan(ScanKind kind, int count) {
        if (_scanNotes >= 12 && ScreenHidden() || _scanNotes >= 60) {
            return;
        }

        _scanNotes++;
        var what = kind switch {
            ScanKind.Prefabs => $"prefabs ({_jobCollections} colecciones de tk2d)",
            ScanKind.Collections => "colecciones",
            ScanKind.Sprites => "sprites",
            _ => "materiales",
        };
        Log.Info($"Espejo: recorrer {count} {what} cargados {_jobWanted}: {_jobCallMs:0.0} ms la llamada del juego y " +
                 $"{_jobMs:0.0} ms en {_jobFrames} cuadros{(ScreenHidden() ? " (a negro)" : string.Empty)}");
    }

    /// <summary>Nodo de un prefab por la huella de su ruta (la raíz misma si es la ruta vacía).</summary>
    public static Transform FindInPrefab(GameObject prefab, uint path) {
        if (prefab == null) {
            return null;
        }

        if (path == VisualFrame.MainPath) {
            return prefab.transform;
        }

        if (!PrefabMaps.TryGetValue(prefab, out var map)) {
            map = new Dictionary<uint, Transform>();
            MapDescendants(prefab.transform, map);
            PrefabMaps[prefab] = map;
        }

        return map.TryGetValue(path, out var found) ? found : null;
    }

    /// <summary>
    /// Nombre de una propiedad o palabra clave de un shader por su huella: se sacan del propio shader, así que no hace
    /// falta esperar a que llegue el nombre desde el otro PC.
    /// </summary>
    public static string ShaderName(Shader shader, uint hash) {
        if (shader == null) {
            return null;
        }

        if (!ShaderNames.TryGetValue(shader, out var names)) {
            names = new Dictionary<uint, string>();
            for (var i = 0; i < shader.GetPropertyCount(); i++) {
                var name = shader.GetPropertyName(i);
                names[VisualHash.Of(name)] = name;
            }

            foreach (var keyword in shader.keywordSpace.keywordNames) {
                names[VisualHash.Of(keyword)] = keyword;
            }

            ShaderNames[shader] = names;
        }

        return names.TryGetValue(hash, out var found) ? found : null;
    }

    // =====================================================================================================
    // Rutas
    // =====================================================================================================

    /// <summary>
    /// Ruta de <paramref name="node"/> desde <paramref name="root"/> (sin incluirla), con «#k» si tiene k hermanos
    /// anteriores con el mismo nombre. Vacía si es la raíz.
    /// </summary>
    public static string PathOf(Transform node, Transform root) {
        PathParts.Clear();
        for (var x = node; x != null && x != root; x = x.parent) {
            PathParts.Add(Segment(x));
        }

        PathBuilder.Clear();
        for (var i = PathParts.Count - 1; i >= 0; i--) {
            if (PathBuilder.Length > 0) {
                PathBuilder.Append('/');
            }

            PathBuilder.Append(PathParts[i]);
        }

        return PathBuilder.ToString();
    }

    private static string Segment(Transform t) {
        var parent = t.parent;
        if (parent == null) {
            return t.name;
        }

        var same = 0;
        var index = t.GetSiblingIndex();
        for (var i = 0; i < index; i++) {
            if (parent.GetChild(i).name == t.name) {
                same++;
            }
        }

        return same == 0 ? t.name : t.name + "#" + same;
    }

    /// <summary>Todos los descendientes de <paramref name="root"/> por la huella de su ruta.</summary>
    public static void MapDescendants(Transform root, Dictionary<uint, Transform> map) {
        map.Clear();
        Walk(root, string.Empty, map);
    }

    private static void Walk(Transform t, string path, Dictionary<uint, Transform> map) {
        var counts = new Dictionary<string, int>();
        for (var i = 0; i < t.childCount; i++) {
            var child = t.GetChild(i);
            counts.TryGetValue(child.name, out var same);
            counts[child.name] = same + 1;
            var segment = same == 0 ? child.name : child.name + "#" + same;
            var childPath = path.Length == 0 ? segment : path + "/" + segment;
            map[VisualHash.Of(childPath)] = child;
            Walk(child, childPath, map);
        }
    }

    /// <summary>Busca un nodo por su ruta con «#k» (la de <see cref="PathOf"/>).</summary>
    public static Transform FindPath(Transform root, string path) {
        if (root == null || path == null) {
            return null;
        }

        var current = root;
        foreach (var segment in path.Split('/')) {
            var name = segment;
            var wanted = 0;
            var hash = segment.LastIndexOf('#');
            if (hash > 0 && int.TryParse(segment.Substring(hash + 1), out var k)) {
                name = segment.Substring(0, hash);
                wanted = k;
            }

            Transform found = null;
            var seen = 0;
            for (var i = 0; i < current.childCount; i++) {
                var child = current.GetChild(i);
                if (child.name != name) {
                    continue;
                }

                if (seen == wanted) {
                    found = child;
                    break;
                }

                seen++;
            }

            if (found == null) {
                return null;
            }

            current = found;
        }

        return current;
    }

    public static void ClearCaches() {
        SpriteHashes.Clear();
        CollectionHashes.Clear();
        SpritesByHash.Clear();
        CollectionsByHash.Clear();
        _prefabsByName.Clear();
        _prefabsByHash.Clear();
        PrefabMaps.Clear();
        PendingSprites.Clear();
        PendingCollections.Clear();
        PendingMaterials.Clear();
        PendingPrefabNames.Clear();
        PendingPrefabHashes.Clear();
        _job = ScanKind.None;
        _jobItems = null;
        ShaderNames.Clear();
        MaterialsByHash.Clear();
        _spritesBuilt = _collectionsBuilt = _prefabsBuilt = _materialsBuilt = -100f;
    }

    /// <summary>Registra una vez por clave (no llena el registro con el mismo aviso).</summary>
    private static readonly HashSet<string> Warned = new();

    public static void WarnOnce(string key, string message) {
        if (Warned.Count < 500 && Warned.Add(key)) {
            Log.Warn(message);
        }
    }
}
