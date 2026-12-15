using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace KsaMetal.Hooks.Detours;

// A Harmony patch on a game method, a mod's or a hook's, also runs when a method the hooks patch calls it. Harmony
// compiles a method it patches at once, fully optimised, and the JIT inlines into it the small methods it calls, as they
// are then. A mod patches when it loads, after the hooks, and a patch reaches only code compiled after it: without this,
// a mod's patch on such a method doesn't run from there (Sky Fawkes' postfix on AerodynamicEffectsRenderer.Voxelize, one
// line, which Program.RenderGame calls and Skip Hidden Vessel Parts patches: the re-entry gas isn't built).
//
// So every method the hooks patch is read for the methods the JIT may inline into its copy (MaxInlinedIl bytes of IL or
// less, or marked AggressiveInlining, not NoInlining; its own calls and its patches', the hooks' and the mods'), and
// theirs. The first patch on one of those builds the hooks' methods that call it again (a Harmony patch that adds
// nothing), and the new copy calls the patched method: Harmony keeps a method it patches from being inlined. While the
// hooks apply, the builds wait for the last hook, and a method a later hook patches again needs none. Nothing else
// changes: the game's code stays inlined.
[Hook(Phase.First, Switch = nameof(Settings.KeepModPatchesReachable))]
internal static class ModPatchesReachable
{
    private const int MaxInlinedIl = 128;  // bytes: the JIT's limit for a method without profile data, as these copies are
    private static readonly object Lock = new();
    // Under the lock: each method called that no patch has reached yet, and the hooks' patched methods that call it; the
    // inlinable methods each method calls, read once; each hook's patched method with what of it was read, its own code
    // or a patch method; the methods patched, which the JIT no longer inlines; while the hooks apply, the callers
    // waiting to be built again
    private static readonly Dictionary<MethodBase, HashSet<MethodBase>> Callers = new();
    private static readonly Dictionary<MethodBase, MethodBase[]> Calls = new();
    private static readonly HashSet<(MethodBase Root, MethodBase From)> Read = new();
    private static readonly HashSet<MethodBase> Patched = new();
    // The first patched method each waits for
    private static readonly Dictionary<MethodBase, MethodBase> Waiting = new();
    private static bool _hooksApplying = true;
    private static int _roots;
    private static long _readTicks;
    private static Harmony? _harmony;

    public static string Apply(Harmony harmony)
    {
        var update = AccessTools.TypeByName("HarmonyLib.PatchFunctions") is { } functions
            ? AccessTools.Method(functions, "UpdateWrapper") : null;
        if (update == null || !update.GetParameters().Select(p => p.ParameterType).SequenceEqual([typeof(MethodBase), typeof(PatchInfo)]))
            throw new Skip("PatchFunctions.UpdateWrapper(MethodBase, PatchInfo) not found", SkipCause.Harmony);
        // After the build: Harmony has made the method's new copy and detoured it
        harmony.Patch(update, postfix: new HarmonyMethod(typeof(ModPatchesReachable), nameof(UpdatePostfix)));
        _harmony = harmony;
        return "on";
    }

    // After the last hook: the callers waiting are built again, each once, and later patches build theirs at once.
    // Returns what it did, for the log
    public static string? HooksApplied()
    {
        KeyValuePair<MethodBase, MethodBase>[] waiting;
        lock (Lock)
        {
            _hooksApplying = false;
            waiting = Waiting.ToArray();
            Waiting.Clear();
        }
        if (_harmony == null)
            return null;
        foreach (var (caller, callee) in waiting)
            Build(caller, $"a hook's patch on {Name(callee)}");
        lock (Lock)
            return $"ModPatchesReachable: {_roots} patched methods read in " +
                $"{Stopwatch.GetElapsedTime(0, _readTicks).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)} ms, " +
                $"{Callers.Count} methods they may inline";
    }

    // The patches the method's copy calls: all but the transpilers, which only made it
    private static Patch[] Called(PatchInfo info) => info.prefixes.Concat(info.postfixes).Concat(info.finalizers)
        .Concat(info.innerprefixes).Concat(info.innerpostfixes).ToArray();

    // Each build of a patched method. On its first, the hooks' methods that call it are built again, once, and call it
    // from then on; a method a hook patches is read, and each patch method added to it since
    private static void UpdatePostfix(MethodBase original, PatchInfo patchInfo)
    {
        // Harmony records the patch after this: an error here would fail it
        try
        {
            var callers = new List<MethodBase>();
            lock (Lock)
            {
                bool first = Patched.Add(original);
                // Its own new copy calls the patched methods
                Waiting.Remove(original);
                if (Callers.Remove(original, out var set))
                    callers.AddRange(set);
                // A virtual call names the base method, which the JIT may resolve to this one: its callers are built
                // again on the first patch of each override, and on the base method's own
                if (first && original is MethodInfo info && info.GetBaseDefinition() is var baseMethod && baseMethod != info
                    && Callers.TryGetValue(baseMethod, out set))
                    callers.AddRange(set);
                callers.RemoveAll(c => c == original);
                if (Called(patchInfo).Concat(patchInfo.transpilers).Any(p => p.owner.StartsWith(Hooks.HarmonyId, StringComparison.Ordinal)))
                    ReadFrom(original, Called(patchInfo).Select(p => (MethodBase)p.PatchMethod).Prepend(original));
                if (_hooksApplying)
                {
                    foreach (var caller in callers)
                        Waiting.TryAdd(caller, original);
                    return;
                }
            }
            foreach (var caller in callers.Distinct())
                Build(caller, $"a patch on {Name(original)}");
        }
        catch (Exception e)
        {
            Hooks.Log($"ModPatchesReachable: {Name(original)} not followed ({Hooks.Describe(e)})");
        }
    }

    private static void Build(MethodBase caller, string why)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            // A hook that stopped left a copy without patches, which a patch doesn't reach either
            if (Harmony.GetPatchInfo(caller) == null)
                return;
            _harmony!.CreateProcessor(caller).Patch();
            Hooks.Log($"ModPatchesReachable: {Name(caller)} built again for {why}, " +
                $"{Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture)} ms");
        }
        catch (Exception e)
        {
            Hooks.Log($"ModPatchesReachable: {Name(caller)} not built again for {why} ({Hooks.Describe(e)})");
        }
    }

    // Under the lock: the methods the JIT may inline into root's copy, from its code and from each patch method not read
    // for it yet, as root's
    private static void ReadFrom(MethodBase root, IEnumerable<MethodBase> from)
    {
        long start = Stopwatch.GetTimestamp();
        var next = new Stack<MethodBase>();
        foreach (var method in from.Where(m => Read.Add((root, m))))
        {
            if (method == root)
            {
                _roots++;
                foreach (var callee in CallsOf(root))
                    next.Push(callee);
            }
            else if (Inlinable(method))
                next.Push(method);
        }
        var seen = new HashSet<MethodBase>();
        while (next.TryPop(out var method))
        {
            // A method patched already isn't inlined
            if (Patched.Contains(method) || !seen.Add(method))
                continue;
            if (!Callers.TryGetValue(method, out var set))
                Callers[method] = set = new();
            set.Add(root);
            foreach (var callee in CallsOf(method))
                next.Push(callee);
        }
        _readTicks += Stopwatch.GetTimestamp() - start;
    }

    // Under the lock: the inlinable methods method's code calls, read once
    private static MethodBase[] CallsOf(MethodBase method)
    {
        if (Calls.TryGetValue(method, out var calls))
            return calls;
        try
        {
            calls = PatchProcessor.GetOriginalInstructions(method).Select(c => c.operand).OfType<MethodBase>()
                .Where(Inlinable).Distinct().ToArray();
        }
        catch (Exception e)
        {
            Hooks.Log($"ModPatchesReachable: {Name(method)} not read ({Hooks.Describe(e)})");
            calls = [];
        }
        return Calls[method] = calls;
    }

    // False for a method whose code can't be read, as a DynamicMethod's
    private static bool Inlinable(MethodBase method)
    {
        try
        {
            var flags = method.MethodImplementationFlags;
            return !flags.HasFlag(MethodImplAttributes.NoInlining) && method.GetMethodBody() is { } body
                && (body.GetILAsByteArray()!.Length <= MaxInlinedIl || flags.HasFlag(MethodImplAttributes.AggressiveInlining));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Name(MethodBase method) => $"{method.DeclaringType?.Name}.{method.Name}";
}
