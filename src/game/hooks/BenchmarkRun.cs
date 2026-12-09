using System.IO;
using HarmonyLib;
using KSA;
using KsaMetal.Benchmark;
using KsaMetal.Hooks.Fixes;

namespace KsaMetal.Hooks;

// The benchmark's runs in the game (src/game/benchmark/Runs.cs): a postfix on Program.OnFrame gives them every frame, a
// prefix on Universe.GetJobSimStep the moment before each step of the simulation (the director's step limit, or under
// @step the step itself), and a postfix on InputEvents.ApplyInputEvents the moment after the game's events, before the
// frame is drawn (the director's camera back where the events moved it from). They start from benchmark.sh
// (KSA_BENCH_OUT) or the Mac Port tab, and borrow the hooks' log, the summary of what the hooks applied, the game's
// restart (Restart.cs; as the app starts on its own, without the mod loader and arguments this game was started with,
// as the run plays in a documents folder of its own) and Harmony, for the postfixes a run puts in when it asks for them
// (the game's GPU zones' labels).
[Hook(Phase.PortParts, WithHooksOff = true)]
internal static class BenchmarkRun
{
    public static string Apply(Harmony harmony)
    {
        if (!File.Exists(Path.Combine(Hooks.Resources, "Benchmark", "benchmark.txt")))
            return "off (not in the app)";
        harmony.Patch(Find.Method(typeof(Program), "OnFrame", typeof(double), typeof(double)),
            postfix: new HarmonyMethod(typeof(Runs), nameof(Runs.AfterFrame)));
        harmony.Patch(Find.Method(typeof(Universe), "GetJobSimStep", typeof(double)),
            prefix: new HarmonyMethod(typeof(Runs), nameof(Runs.BeforeStep)));
        harmony.Patch(Find.Method(typeof(InputEvents), "ApplyInputEvents"),
            postfix: new HarmonyMethod(typeof(Runs), nameof(Runs.AfterGameEvents)));
        static HarmonyMethod? Of(System.Reflection.MethodInfo? m) => m != null ? new HarmonyMethod(m) : null;
        return Runs.Install(Hooks.Log, () => Hooks.Summary, Restart.Launcher != null ? env => Restart.Run(env, gameOnly: true) : null,
            (target, prefix, postfix, transpiler) => harmony.Patch(target, Of(prefix), Of(postfix), Of(transpiler)),
            (type, name, parameters) => Find.Method(type, name, parameters), Tab.MacPortTab.Pick);
    }
}
