using System;
using HutongGames.PlayMaker;
using SilksongCoop.Util;

namespace SilksongCoop.Game.Enemies;

/// <summary>
/// Un ataque que espera un fotograma de su animación (el «Tornado Evade» de Trobbio sale cuando la animación avisa). La
/// marioneta ya reproducía esa animación, y ponerla otra vez no la reinicia: si el fotograma del aviso ya había pasado, el
/// enemigo que tomaba este PC se quedaba en ese estado para siempre, parado y a veces invulnerable.
/// </summary>
internal sealed partial class EnemySync {
    /// <summary>Con el enemigo ya en manos de este PC: el aviso que se perdió se da ahora.</summary>
    private static void WakeAnimationWaits(Enemy enemy) {
        try {
            foreach (var fsm in FsmsOf(enemy)) {
                if (fsm == null || !fsm.enabled) {
                    continue;
                }

                var animator = fsm.GetComponent<tk2dSpriteAnimator>();
                if (animator == null || animator.CurrentClip == null || !IsWaitedBy(animator, fsm.Fsm)) {
                    continue;
                }

                var frame = MissedTriggerFrame(animator);
                if (frame < 0) {
                    continue;
                }

                var state = fsm.ActiveStateName;
                animator.PlayFromFrame(animator.CurrentClip, frame);
                Log.Info($"{enemy.Path}/{fsm.FsmName}: «{state}» esperaba un aviso de su animación que ya había pasado " +
                         $"(fotograma {frame}); sigue en {fsm.ActiveStateName}");
            }
        } catch (Exception e) {
            Log.Error($"{enemy.Path}: avisos de la animación al tomarlo", e);
        }
    }

    /// <summary>¿Una acción del estado actual de esa FSM espera el aviso de la animación?</summary>
    private static bool IsWaitedBy(tk2dSpriteAnimator animator, Fsm fsm) {
        foreach (var waiter in animator.AnimationEventTriggered?.GetInvocationList() ?? Array.Empty<Delegate>()) {
            if (waiter.Target is FsmStateAction action && action.Fsm == fsm && action.State == fsm.ActiveState) {
                return true;
            }
        }

        return false;
    }

    /// <summary>El último fotograma con aviso, si ya pasó y la animación no vuelve a darlo; -1 si todavía queda uno por llegar.</summary>
    private static int MissedTriggerFrame(tk2dSpriteAnimator animator) {
        var clip = animator.CurrentClip;
        if (clip.frames == null || clip.wrapMode != tk2dSpriteAnimationClip.WrapMode.Once &&
            clip.wrapMode != tk2dSpriteAnimationClip.WrapMode.LoopSection) {
            return -1;
        }

        var current = animator.Playing ? animator.CurrentFrame : clip.frames.Length - 1;
        var missed = -1;
        for (var i = 1; i < clip.frames.Length; i++) {
            if (!clip.frames[i].triggerEvent) {
                continue;
            }

            if (i > current || clip.wrapMode == tk2dSpriteAnimationClip.WrapMode.LoopSection && i >= clip.loopStart) {
                return -1;
            }

            missed = i;
        }

        return missed;
    }
}
