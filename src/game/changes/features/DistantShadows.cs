using System;
using System.Collections.Generic;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KSA.Rendering.Lighting;

namespace KsaMetal.Hooks.Features;

// Fewer Distant Shadow Updates, fewer_distant_shadow_updates (port-settings.toml). The game draws every caster, trees
// and rocks first of all, into each of the sun's shadow cascades every frame (CascadedShadowSystem.UpdateUniforms lists
// them all), and the far ones cost as much as the near ones. The hook draws the last four (with the game's 6, from 8 m
// of the camera on) every other frame, two in one frame and two in the next, so each frame has about the same work.
//
// A cascade not drawn keeps the map of the frame before. The game's positions are relative to the camera, whose frame
// moves over the ground: the map's matrix is moved with it, from this frame's camera to the ground (the nearby body's
// own frame, in doubles) and back to the camera the map was drawn from, so shadows stay where they are on the ground.
// What the map holds that moves over the ground is a frame old, which shows most on vessels, in the shadows on
// themselves: a cascade is drawn every frame while a vessel in its part of the view moves over the ground or turns by
// more than Step of the cascade's distance a frame, about what can be seen, or while the canopy of its parachute moves.
// Its shadow on the ground further off can be a frame late, as can parts that move on a vessel standing still and the
// sun's own movement in time warp. And where the camera has turned or moved so far that the old map no longer covers
// the cascade's part of the view, it is drawn too.
[Hook(Phase.Default, Switch = nameof(Settings.FewerDistantShadowUpdates))]
internal static class DistantShadows
{
    private const int Alternating = 4;
    private const double Step = 0.001;      // of the cascade's nearest distance: about two pixels
    private const float Uncovered = 1.05f;  // the old map's half width a corner of the view may lie at

    private struct Drawn
    {
        public CascadedShadowMap.CascadeData Data;
        public ulong Frame;
        public object? Target;
        public Celestial? Body;
        public doubleQuat BodyToEcl;
        public double3 Camera;  // from the body's centre, ecliptic axes
    }

    // A vessel on the ground's axes: its place and two of its own axes; how far it reaches from there, and
    // whether an open parachute's canopy moves on its own
    private readonly record struct Pose(double3 Place, double3 X, double3 Y, double Reach, bool CanopyMoves);

    private static readonly Drawn[] Maps = new Drawn[6];
    private static Drawn _now;  // this frame's camera and body
    private static Dictionary<Vehicle, Pose> _places = new(), _last = new();
    private static ulong _placesFrame;
    private static double3 _camera, _forward;  // on the ground's axes, as the vessels' places
    private static AccessTools.FieldRef<CascadedShadowSystem, List<int>> _toDraw = null!;
    private static bool _failed;

    public static string Apply(Harmony harmony)
    {
        _toDraw = AccessTools.FieldRefAccess<CascadedShadowSystem, List<int>>(
            Find.Field(typeof(CascadedShadowSystem), "_cascadesToRender", typeof(List<int>)));
        harmony.Patch(Find.Method(typeof(CascadedShadowMap), nameof(CascadedShadowMap.UploadCascades)),
            prefix: new HarmonyMethod(typeof(DistantShadows), nameof(UploadPrefix)));
        harmony.Patch(Find.Method(typeof(CascadedShadowSystem), nameof(CascadedShadowSystem.BeginCascade)),
            postfix: new HarmonyMethod(typeof(DistantShadows), nameof(BeginPostfix)));
        return "the far cascades every other frame";
    }

    // The end of UpdateUniforms: the frame's matrices and its list of cascades are made, and go to the GPU next
    private static void UploadPrefix(CascadedShadowMap __instance)
    {
        if (_failed)
            return;
        var system = Program.GetCSMSystem();
        var list = _toDraw(system);
        int before = list.Count;
        try
        {
            Hold(system, __instance, list);
        }
        catch (Exception e)
        {
            // Every cascade drawn, as in the game: the matrices written so far belong to maps that hold them
            _failed = true;
            if (list.Count != before)
            {
                list.Clear();
                for (int i = 0; i < system.CascadeCount; i++)
                    list.Add(i);
            }
            Hooks.Fail(nameof(DistantShadows), e);
        }
    }

    private static void Hold(CascadedShadowSystem system, CascadedShadowMap map, List<int> list)
    {
        var camera = Program.GetMainCamera();
        var body = camera.NearbyCelestial;
        _now = default;
        if (body == null)
            return;
        ulong frame = Program.FrameNumber;
        _now = new Drawn
        {
            Frame = frame, Target = map.ShadowTarget, Body = body, BodyToEcl = body.GetBodyFixed2Ecl(),
            Camera = camera.PositionEcl - body.GetPositionEcl(),
        };
        TrackVessels(body, camera, frame);
        int count = system.CascadeCount;
        for (int i = Math.Max(count - Alternating, 1); i < count; i++)
        {
            // The last and the fourth from last in one frame, the two between in the next: about the same work
            int fromLast = count - 1 - i;
            bool turn = (frame & 1) == (fromLast is 0 or 3 ? 0UL : 1UL);
            ref var held = ref Maps[i];
            if (turn || held.Frame + 1 != frame || held.Target != _now.Target || held.Body != body
                || VesselMoves(system, i))
                continue;
            var data = held.Data;
            data.ViewProj = Moved(held, _now) * held.Data.ViewProj;
            if (!Covers(system, camera, i, data.ViewProj))
                continue;
            system.CascadeData[i] = data;
            list.Remove(i);
        }
    }

    // From this frame's camera to the ground, and from there to the camera the map was drawn from
    private static float4x4 Moved(in Drawn from, in Drawn to)
    {
        var ground = to.BodyToEcl.Inverse();
        var back = from.BodyToEcl;
        float3 Axis(double3 axis) => float3.Pack(axis.Transform(ground).Transform(back));
        float3 x = Axis(double3.UnitX), y = Axis(double3.UnitY), z = Axis(double3.UnitZ);
        float3 origin = float3.Pack(to.Camera.Transform(ground).Transform(back) - from.Camera);
        return new float4x4(x.X, x.Y, x.Z, 0f, y.X, y.Y, y.Z, 0f, z.X, z.Y, z.Z, 0f, origin.X, origin.Y, origin.Z, 1f);
    }

    private static bool Covers(CascadedShadowSystem system, Camera camera, int i, in float4x4 viewProj)
    {
        Span<float3> corners = stackalloc float3[ShadowUtils.FRUSTUM_CORNER_COUNT];
        ShadowUtils.ComputeFrustumSliceCornersWs(camera, system.DepthSlices[i], system.DepthSlices[i + 1], corners);
        foreach (var corner in corners)
        {
            var at = float3.Transform(corner, viewProj);
            if (!(Math.Abs(at.X) <= Uncovered && Math.Abs(at.Y) <= Uncovered && Math.Abs(at.Z * 2f - 1f) <= Uncovered))
                return false;
        }
        return true;
    }

    // Each vessel's place on the ground, this frame's and the frame before's
    private static void TrackVessels(Celestial body, Camera camera, ulong frame)
    {
        if (_placesFrame + 1 != frame)
            _places.Clear();
        (_places, _last) = (_last, _places);
        _places.Clear();
        _placesFrame = frame;
        var ground = _now.BodyToEcl.Inverse();
        _camera = _now.Camera.Transform(ground);
        _forward = camera.GetForwardEcl().Transform(ground);
        double3 centre = body.GetPositionEcl();
        foreach (var vessel in Program.VehiclesInFrame)
        {
            var axes = vessel.Body2Cce;  // from its body to the ecliptic's axes
            double canopy = Canopy(vessel, out bool moves);
            _places[vessel] = new Pose((vessel.GetPositionEcl() - centre).Transform(ground),
                double3.UnitX.Transform(axes).Transform(ground), double3.UnitY.Transform(axes).Transform(ground),
                vessel.MeanRadius + canopy, moves);
        }
    }

    // How far a vessel's open parachutes reach, their lines and canopy, which its radius leaves out; and whether a
    // canopy moves: it does on its own, also over a vessel standing still, until the game puts its cloth to sleep after
    // the landing. A parachute cut or torn off is drawn, and drifts, for two seconds more
    private static double Canopy(Vehicle vessel, out bool moves)
    {
        double reach = 0.0;
        moves = false;
        foreach (var parachute in vessel.Parts.Modules.Get<Parachute>())
        {
            bool cloth = parachute.ClothPositionsFront != null;
            if (!cloth && !parachute.HasCanopy)
                continue;
            reach = Math.Max(reach, parachute.LineLength + parachute.Tuning.DiameterM);
            moves |= cloth && !ChuteClothSystem.IsAsleep(parachute);
        }
        return reach;
    }

    // A vessel in the cascade's part of the view that moves over the ground or turns: its shadow on itself is in this
    // map. The game blends a cascade in before its part begins, over the end of the one before
    private static bool VesselMoves(CascadedShadowSystem system, int i)
    {
        var slices = system.DepthSlices;
        double blend = CascadedShadowSystem.GetCascadeNearOverlap(slices, i, system.CurrentSettings.FadeFraction);
        foreach (var (vessel, now) in _places)
        {
            double depth = double3.Dot(now.Place - _camera, _forward);
            if (depth < slices[i] - blend - now.Reach || depth > slices[i + 1] + now.Reach)
                continue;
            if (now.CanopyMoves || !_last.TryGetValue(vessel, out var last))
                return true;
            double turned = Math.Max((now.X - last.X).Length(), (now.Y - last.Y).Length());
            if ((now.Place - last.Place).Length() + turned * vessel.MeanRadius > Step * slices[i])
                return true;
        }
        return false;
    }

    // The cascade is drawn this frame, with this matrix
    private static void BeginPostfix(CascadedShadowSystem __instance, int inCascade)
    {
        Maps[inCascade] = _now;
        Maps[inCascade].Data = __instance.CascadeData[inCascade];
    }
}
