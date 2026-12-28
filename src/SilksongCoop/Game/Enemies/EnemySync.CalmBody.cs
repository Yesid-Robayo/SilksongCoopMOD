using SilksongCoop.Session;
using SilksongCoop.Util;
using UnityEngine;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// El cuerpo de un jefe en calma, por si quien lo mueve pierde la conexión. Entonces no hay traspaso y el jefe sigue aquí desde
/// su estado de calma (<see cref="ResumeStaleBoss"/>), sin pasar por los que le ponen la gravedad: a Gron (Dock_09) se la pone
/// su caída a la arena, así que saltaba y no volvía a bajar, y la pelea no se podía acabar. El dueño avisa del cuerpo que tiene
/// en calma, al cambiar y de vez en cuando para quien entre después; los demás lo guardan.
/// </summary>
internal sealed partial class EnemySync {
    private const float CalmBodyResendSeconds = 10f;

    private void SendCalmBody(Enemy enemy, float now) {
        if (enemy.CalmStates == null || enemy.Body == null || enemy.MainFsm == null || !_session.CanSend ||
            !enemy.Root.activeInHierarchy || !enemy.CalmStates.Contains(enemy.MainFsm.ActiveStateName)) {
            return;
        }

        var gravity = enemy.Body.gravityScale;
        var type = (byte) enemy.Body.bodyType;
        if (gravity == enemy.CalmGravitySent && type == enemy.CalmTypeSent && now < enemy.NextCalmBody) {
            return;
        }

        enemy.CalmGravitySent = gravity;
        enemy.CalmTypeSent = type;
        enemy.NextCalmBody = now + CalmBodyResendSeconds;
        _writeRoomEvent.SceneHash = _sceneHash;
        _writeRoomEvent.Kind = EnemyFrame.RoomEventKind.CalmBody;
        _writeRoomEvent.FsmId = enemy.Id;
        _writeRoomEvent.FromState = "calm";
        _writeRoomEvent.ActionIndex = 0;
        _writeRoomEvent.Event = EnemyFrame.CalmBodyText(gravity, type);
        _writeRoomEvent.Write(_session.Begin(RoomEventMessage));
        _session.End();
    }

    private void ApplyCalmBody(SessionPlayer from, EnemyFrame.RoomEvent received) {
        if (_enemies.TryGetValue(received.FsmId, out var enemy) && enemy.Controller == from.Id &&
            EnemyFrame.TryParseCalmBody(received.Event, out var gravity, out var type)) {
            enemy.CalmGravity = gravity;
            enemy.CalmType = type;
        }
    }

    /// <summary>El jefe acaba de seguir aquí desde la calma: con el cuerpo que tenía en calma en el PC que lo movía.</summary>
    private static void RestoreCalmBody(Enemy enemy) {
        if (enemy.Body == null || float.IsNaN(enemy.CalmGravity) ||
            enemy.Body.gravityScale == enemy.CalmGravity && enemy.Body.bodyType == (RigidbodyType2D) enemy.CalmType) {
            return;
        }

        Log.Info($"{enemy.Root.name}: gravedad {enemy.Body.gravityScale:0.##} → {enemy.CalmGravity:0.##} y cuerpo " +
                 $"{enemy.Body.bodyType} → {(RigidbodyType2D) enemy.CalmType}, como en calma en el PC que lo movía");
        enemy.Body.gravityScale = enemy.CalmGravity;
        enemy.Body.bodyType = (RigidbodyType2D) enemy.CalmType;
    }
}
