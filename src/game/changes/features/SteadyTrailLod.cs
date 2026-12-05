using System;
using System.Collections.Generic;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KSA.Concurrency;

namespace KsaMetal.Hooks.Features;

// The file's experiment steady_trail_lod: smoke trails without the pops of their level of detail. Each frame the game
// builds a binary tree over every trail's chain of segments and cuts it (TrailSegmentLodFrame.Select): a node is drawn
// as one straight segment from its first source's start to its last's end when its error (how far its sources stray
// from that line, in centreline, radius and age) is within its allowance (SegmentLodPixelError pixels at its distance,
// a share of its radius), else its two children are tried. The game pairs the chain's segments in order from the
// chain's start (BuildHierarchy: blocks of 64, a binary counter in each). When it merges or drops an old segment, every
// pair after it shifts by one, and in that frame hundreds of the drawn segments change at once (a launch's ground cloud:
// up to 57 % of them), the camera still or not: the smoke jumps.
//
// Here the tree pairs by time, in BuildHierarchy's place: pass k groups the chain's nodes into runs whose first sources
// were made in the same span of TimeStep x 2^k seconds and merges each run in pairs (two nodes a run from the first
// passes on, as time runs along the chain), with the game's own merge (AddParent: its errors and bounds) where the
// game's rule lets two neighbours merge (CanCombine, but for its equal levels). A node stands for the same segments from
// one frame to the next, and a segment merged away or dropped changes only the nodes over it (the ground cloud: at most
// about 30 drawn segments change in a frame). The game's selection, culls and upload are unchanged, and about as many
// segments are drawn. The sources' ends are evaluated on the game's workers, as its own build does.
[Hook(Phase.Default, Switch = nameof(Settings.SteadyTrailLod))]
internal static class SteadyTrailLod
{
    // The first pass's span of time (seconds): under the time between two segments, so that it pairs single segments
    private const double TimeStep = 1.0 / 256.0;
    // The passes at most (the last spans TimeStep x 2^39 seconds: about 68 years)
    private const int Passes = 40;
    // Sources a job evaluates
    private const int JobSources = 256;

    private struct EvaluateJob : IBatchJob<EvaluateJob, TrailSegmentLodFrame>
    {
        public int From, To;

        public static void Execute(TrailSegmentLodFrame frame, ref EvaluateJob job)
        {
            try
            {
                for (int i = job.From; i < job.To; i++)
                    _evaluate(frame, i);
            }
            catch (Exception e)
            {
                // The pool would log it and go on: the game's tree from the next frame on
                _failed = true;
                Hooks.Fail(nameof(SteadyTrailLod), e);
            }
        }
    }

    // The node lists of the build (one frame's build at a time: the game builds on the main thread)
    private static List<int> _items = [], _next = [], _run = [];
    private static EvaluateJob[] _jobs = [];

    private static AccessTools.FieldRef<TrailSegmentLodFrame, TrailSegmentLodNode[]> _nodes = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, TrailSegmentLodSource[]> _sources = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, int[]> _roots = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, int> _rootCount = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, int[]> _blockStarts = null!, _blockEnds = null!, _blockChains = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, int> _blockCount = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, PlumeTimingProfile> _timingProfile = null!;
    private static AccessTools.FieldRef<TrailSegmentLodFrame, PlumeTrailSettings> _settings = null!;
    private delegate void EvaluateFn(TrailSegmentLodFrame frame, int sourceIndex);
    private delegate int AddLeafFn(TrailSegmentLodFrame frame, int sourceIndex, ref int nodeCursor);
    private delegate int AddParentFn(TrailSegmentLodFrame frame, int left, int right, ref int nodeCursor);
    private static EvaluateFn _evaluate = null!;
    private static AddLeafFn _addLeaf = null!;
    private static AddParentFn _addParent = null!;
    private static volatile bool _failed;  // the game's tree from then on (Hooks.Fail)

    public static string Apply(Harmony harmony)
    {
        var type = typeof(TrailSegmentLodFrame);
        _nodes = AccessTools.FieldRefAccess<TrailSegmentLodFrame, TrailSegmentLodNode[]>(Find.Field(type, "_nodes"));
        _sources = AccessTools.FieldRefAccess<TrailSegmentLodFrame, TrailSegmentLodSource[]>(Find.Field(type, "_sources"));
        _roots = AccessTools.FieldRefAccess<TrailSegmentLodFrame, int[]>(Find.Field(type, "_roots"));
        _rootCount = AccessTools.FieldRefAccess<TrailSegmentLodFrame, int>(Find.Field(type, "_rootCount"));
        _blockStarts = AccessTools.FieldRefAccess<TrailSegmentLodFrame, int[]>(Find.Field(type, "_blockStarts"));
        _blockEnds = AccessTools.FieldRefAccess<TrailSegmentLodFrame, int[]>(Find.Field(type, "_blockEnds"));
        _blockChains = AccessTools.FieldRefAccess<TrailSegmentLodFrame, int[]>(Find.Field(type, "_blockChains"));
        _blockCount = AccessTools.FieldRefAccess<TrailSegmentLodFrame, int>(Find.Field(type, "_blockCount"));
        _timingProfile = AccessTools.FieldRefAccess<TrailSegmentLodFrame, PlumeTimingProfile>(Find.Field(type, "_timingProfile"));
        _settings = AccessTools.FieldRefAccess<TrailSegmentLodFrame, PlumeTrailSettings>(Find.Field(type, "_settings"));
        _evaluate = AccessTools.MethodDelegate<EvaluateFn>(Find.Method(type, "EvaluateSourceEndpoints"));
        _addLeaf = AccessTools.MethodDelegate<AddLeafFn>(Find.Method(type, "AddLeaf"));
        _addParent = AccessTools.MethodDelegate<AddParentFn>(Find.Method(type, "AddParent"));
        harmony.Patch(Find.Method(type, "BuildHierarchy"), prefix: new HarmonyMethod(typeof(SteadyTrailLod), nameof(Prefix)));
        return "trail segments paired by time";
    }

    // The tree, paired by time, in BuildHierarchy's place (the game's own on a failure: it builds it whole)
    private static bool Prefix(TrailSegmentLodFrame __instance, DynamicWorkerPool pool, in PlumeTimingProfile timingProfile,
        PlumeTrailSettings settings)
    {
        if (_failed)
            return true;
        try
        {
            Build(__instance, pool, timingProfile, settings);
            return false;
        }
        catch (Exception e)
        {
            _failed = true;
            Hooks.Fail(nameof(SteadyTrailLod), e);
            return true;
        }
    }

    private static void Build(TrailSegmentLodFrame frame, DynamicWorkerPool pool, in PlumeTimingProfile timingProfile,
        PlumeTrailSettings settings)
    {
        // The sources' ends at this time, as the game's build evaluates them (it reads these two fields)
        _timingProfile(frame) = timingProfile;
        _settings(frame) = settings;
        int count = frame.SourceCount;
        int jobs = (count + JobSources - 1) / JobSources;
        Span<EvaluateJob> payloads = PinnedBuffers.Get(ref _jobs, jobs);
        for (int j = 0; j < jobs; j++)
            payloads[j] = new EvaluateJob { From = j * JobSources, To = Math.Min(count, (j + 1) * JobSources) };
        using (ParallelBatch batch = pool.ParallelBatch())
            batch.Execute(frame, payloads);
        // The leaves: node i is source i
        int cursor = 0;
        for (int i = 0; i < count; i++)
            _addLeaf(frame, i, ref cursor);
        TrailSegmentLodNode[] nodes = _nodes(frame);
        TrailSegmentLodSource[] sources = _sources(frame);
        int[] roots = _roots(frame);
        int rootCount = 0;
        int[] starts = _blockStarts(frame), ends = _blockEnds(frame), chains = _blockChains(frame);
        int blocks = _blockCount(frame);
        for (int b = 0; b < blocks;)
        {
            // A chain: its blocks are consecutive
            int first = starts[b], last = ends[b], chain = chains[b];
            for (b++; b < blocks && chains[b] == chain; b++)
                last = ends[b];
            _items.Clear();
            for (int i = first; i < last; i++)
                _items.Add(i);
            for (int k = 0; k < Passes && _items.Count > 1; k++)
            {
                double span = TimeStep * Math.Pow(2.0, k);
                _next.Clear();
                bool merged = false;
                for (int r = 0; r < _items.Count;)
                {
                    // A run of nodes whose first sources were made in the same span
                    double bin = Math.Floor(sources[nodes[_items[r]].FirstSourceIndex].StartCreatedTime / span);
                    int e = r + 1;
                    while (e < _items.Count && Math.Floor(sources[nodes[_items[e]].FirstSourceIndex].StartCreatedTime / span) == bin)
                        e++;
                    merged |= Merge(frame, nodes, sources, r, e, ref cursor);
                    r = e;
                }
                (_items, _next) = (_next, _items);
                // Nothing merged and no two neighbours can: the nodes stay as they are, and no later pass merges
                if (!merged && !AnyNeighboursMerge(nodes, sources))
                    break;
            }
            for (int i = 0; i < _items.Count; i++)
                roots[rootCount++] = _items[i];
        }
        _rootCount(frame) = rootCount;
    }

    // A run's nodes merged in pairs, pass after pass, while neighbours can merge, onto _next; whether any did
    private static bool Merge(TrailSegmentLodFrame frame, TrailSegmentLodNode[] nodes, TrailSegmentLodSource[] sources,
        int from, int to, ref int cursor)
    {
        _run.Clear();
        for (int i = from; i < to; i++)
            _run.Add(_items[i]);
        bool any = false;
        for (bool merged = true; merged && _run.Count > 1;)
        {
            merged = false;
            int w = 0;
            for (int i = 0; i < _run.Count; i++)
            {
                if (i + 1 < _run.Count && CanMerge(nodes, sources, _run[i], _run[i + 1]))
                {
                    int left = _run[i], right = _run[i + 1];
                    int level = Math.Max(nodes[left].Level, nodes[right].Level) + 1;
                    int parent = _addParent(frame, left, right, ref cursor);
                    nodes[parent].Level = level;
                    _run[w++] = parent;
                    i++;
                    merged = any = true;
                }
                else
                {
                    _run[w++] = _run[i];
                }
            }
            _run.RemoveRange(w, _run.Count - w);
        }
        _next.AddRange(_run);
        return any;
    }

    private static bool AnyNeighboursMerge(TrailSegmentLodNode[] nodes, TrailSegmentLodSource[] sources)
    {
        for (int i = 0; i + 1 < _items.Count; i++)
            if (CanMerge(nodes, sources, _items[i], _items[i + 1]))
                return true;
        return false;
    }

    // TrailSegmentLodFrame.CanCombine but for its equal levels: neighbours of one kind, going the same way, the right
    // one's end beyond the left one's
    private static bool CanMerge(TrailSegmentLodNode[] nodes, TrailSegmentLodSource[] sources, int l, int r)
    {
        ref TrailSegmentLodNode left = ref nodes[l];
        ref TrailSegmentLodNode right = ref nodes[r];
        if (!left.CanMerge || !right.CanMerge || left.LastSourceIndex + 1 != right.FirstSourceIndex)
            return false;
        ref TrailSegmentLodSource a = ref sources[left.FirstSourceIndex];
        ref TrailSegmentLodSource b = ref sources[left.LastSourceIndex];
        ref TrailSegmentLodSource c = ref sources[right.FirstSourceIndex];
        ref TrailSegmentLodSource d = ref sources[right.LastSourceIndex];
        if (a.IsGroupOwned != c.IsGroupOwned || a.IsExpansionOnly != c.IsExpansionOnly)
            return false;
        double3 u = b.EndPositionCcf - a.StartPositionCcf;
        double3 v = d.EndPositionCcf - c.StartPositionCcf;
        if (u.LengthSquared() <= 1e-12 || v.LengthSquared() <= 1e-12 || double3.Dot(u, v) <= 0.0)
            return false;
        double3 whole = d.EndPositionCcf - a.StartPositionCcf;
        double length2 = whole.LengthSquared();
        if (length2 <= 1e-12)
            return false;
        double t = double3.Dot(u, whole) / length2;
        return t > 0.0 && t < 1.0;
    }
}
