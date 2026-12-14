using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection.Emit;
using HarmonyLib;
using osu.Game.Rulesets.UI;

namespace osu_replay_renderer_netcore.Patching;

// An OS scheduling pause during catch-up must not move a judgement to the next video frame
internal sealed class ParallelPlaybackPatcher : PatcherBase
{
    public override string PatcherId() => "osureplayrenderer.ParallelPlayback";

    [HarmonyPatch(typeof(FrameStabilityContainer), nameof(FrameStabilityContainer.UpdateSubTree))]
    private static class CatchUp
    {
        // Lazer normally yields after 10 ms of wall time to keep interactive playback responsive
        // Retain a finite limit for pathological replay input
        private static long OfflineElapsed(Stopwatch timer) => timer.ElapsedMilliseconds / 100;

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var elapsed = AccessTools.PropertyGetter(typeof(Stopwatch), nameof(Stopwatch.ElapsedMilliseconds));
            var replacement = AccessTools.Method(typeof(CatchUp), nameof(OfflineElapsed));
            foreach (var instruction in instructions)
            {
                if (instruction.Calls(elapsed))
                {
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacement;
                }
                yield return instruction;
            }
        }
    }
}
