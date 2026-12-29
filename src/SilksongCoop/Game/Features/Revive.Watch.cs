using System.Collections.Generic;
using SilksongCoop.Session;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Features;

/// <summary>
/// Elegir a quién se mira estando caída: izquierda y derecha pasan al compañero en pie anterior o siguiente, también a los
/// de otras salas si el anfitrión deja verlas. Tendida, Hornet no usa esos botones.
/// </summary>
internal sealed partial class Revive {
    /// <summary>A quién eligió mirar (0: a nadie en concreto, el primero que se pueda).</summary>
    private static ushort _chosen;

    private static readonly List<ushort> WatchList = new();

    /// <summary>Los compañeros a los que se puede mirar ahora, por orden de llegada a la partida.</summary>
    private List<ushort> Watchables(string scene) {
        WatchList.Clear();
        foreach (var player in _session.Players) {
            if (IsUp(player) && (player.Scene == scene || CanWatchRooms())) {
                WatchList.Add(player.Id);
            }
        }

        WatchList.Sort();
        return WatchList;
    }

    private bool CanWatchRooms() => HostSettings.SpectateRooms && _travel != null;

    /// <summary>El compañero elegido, si sigue en pie en otra sala a la que se puede ir a mirar.</summary>
    private bool ChosenElsewhere(string scene, out SessionPlayer player) {
        player = null;
        return _chosen != 0 && CanWatchRooms() && _session.TryGetPlayer(_chosen, out player) && IsUp(player) &&
               player.Scene != scene;
    }

    /// <summary>Lee izquierda y derecha y cambia de compañero.</summary>
    private void ReadWatchInput(string scene) {
        if (_chosen != 0 && (!_session.TryGetPlayer(_chosen, out var chosen) || !IsUp(chosen))) {
            _chosen = 0;
        }

        var actions = InputHandler.Instance != null ? InputHandler.Instance.inputActions : null;
        if (actions == null || _spectating == 0) {
            return;
        }

        var step = actions.Right.WasPressed ? 1 : actions.Left.WasPressed ? -1 : 0;
        if (step != 0) {
            Watch(step, scene);
        }
    }

    /// <summary>Pasa al compañero siguiente (1) o al anterior (-1) del que se mira o del que ya se eligió.</summary>
    private void Watch(int step, string scene) {
        var list = Watchables(scene);
        if (list.Count < 2) {
            return;
        }

        var index = list.IndexOf(_chosen != 0 ? _chosen : _spectating);
        var next = index < 0 ? 0 : (index + step + list.Count) % list.Count;
        _chosen = list[next];
        _nextAwayTry = 0f;
        Log.Info($"Cámara de la caída: elige mirar a {_chosen}");
    }
}
