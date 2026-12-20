using System;
using System.Runtime.InteropServices;
using Brutal.GlfwApi;
using Brutal.ImGuiApi;
using Brutal.Numerics;
using HarmonyLib;
using KSA;
using KSA.Rendering.Sun;

namespace KsaMetal.Hooks.Features;

// Trackpad Gestures, trackpad_gestures (port-settings.toml; the Mac Port tab changes it while the game runs). The game's
// cameras take a scroll event as one mouse-wheel notch, whatever its size: the orbit camera zooms 10 % (Shift: 2.2
// times) and the Vehicle Editor's moves its camera up or down 1 m (OrbitController.OnScroll, EditorOnScroll), and every
// such move restarts the camera's jump to a new focus (the Interface tab's camera jump time), with its ease in and out.
// A trackpad sends dozens of small events a swipe, more after the fingers lift (momentum), and a sideways one counts
// as "down": the editor's camera stutters and overshoots, the orbit camera zooms far too far. Turning the view takes a
// right-drag, the map's pan a middle-drag, and the game never reads a pinch (GlfwWindow.OnTrackpadZoom, which
// RocketWerkz's GLFW sends from NSEvent.magnification + 1).
//
// With trackpad_gestures, a scroll event of a gesture (NSApplication.currentEvent while GLFW hands it over: precise
// deltas and a phase, a trackpad's or a Magic Mouse's; a smooth-scrolling mouse's have no phase) works the cameras as a Mac's 3D views do, with the fingers' travel in points
// (scrollingDelta, turned to follow the fingers when natural scrolling is off):
//
//   two-finger swipe     turns the view as a right-drag of the same travel (the orbit camera, the editor's, the map)
//   Shift + swipe        the editor: moves the camera up or down, the vessel following the fingers (a sideways
//                        travel when that is all there is: macOS can turn Shift + scroll sideways); the map: pans it
//                        as a middle-drag; the orbit camera in flight turns, as without Shift
//   Control + swipe      zooms: up closer, down farther (the Magic Mouse has no pinch). The editor's own Control +
//                        scroll on a grabbed part (VehicleEditor.OnScroll, ahead of the camera) stays the game's
//   pinch                zooms
//
// Momentum events are dropped. The editor's height change moves the orbit camera's record of the offset
// (_lastOffsetEditorFinal) by as much, so the camera follows the fingers instead of restarting its jump, and a focus
// change of the game's not drawn yet still animates. The map turns and pans only after its jump to a new focus, as its
// drags do. A mouse wheel, the free
// camera and the scroll over the game's windows (ImGui) stay the game's. Off, the game's own controls.
[Hook(Phase.Default)]
internal static class TrackpadGestures
{
    // Radians of turn per point, as a right-drag (OrbitController.PAN_SENSITIVITY)
    private const double TurnRate = 0.003;
    // Control + swipe: the distance times e^(points * ZoomRate); 100 points about 1.6 times
    private const double ZoomRate = 0.005;
    // Shift + swipe in the editor: the camera's height in metres per point, as a share of its distance from the vessel
    // (the vessel moves about as far as the fingers with the game's field of view)
    private const double Height = 0.0015;
    // The editor's limits, the game's (OrbitController)
    private const double EditorMinZoom = 5.0, EditorMaxZoom = 100.0, EditorMaxOffset = 50.0;

    private static AccessTools.FieldRef<OrbitController, double3>? _offsetFinal;
    // The game's controls from then on, as with the row off (Hooks.Fail)
    private static bool _failed;
    // The last event handled (NSEvent.timestamp): the game can hand one event to its cameras twice
    private static double _handled = -1;

    public static string Apply(Harmony harmony)
    {
        var orbit = Find.Method(typeof(OrbitController), nameof(OrbitController.OnScroll), typeof(GlfwWindow), typeof(double2));
        var map = Find.Method(typeof(MapController), nameof(MapController.OnScroll), typeof(GlfwWindow), typeof(double2));
        var window = Find.Constructor(typeof(GlfwWindow), typeof(GlfwWindow.CreateInfo));
        var offsetFinal = Find.Field(typeof(OrbitController), "_lastOffsetEditorFinal", typeof(double3));
        Find.Field(typeof(GlfwWindow), nameof(GlfwWindow.OnTrackpadZoom));
        harmony.Patch(orbit, prefix: new HarmonyMethod(typeof(TrackpadGestures), nameof(OrbitScroll)));
        harmony.Patch(map, prefix: new HarmonyMethod(typeof(TrackpadGestures), nameof(MapScroll)));
        harmony.Patch(window, postfix: new HarmonyMethod(typeof(TrackpadGestures), nameof(WindowCreated)));
        _offsetFinal = AccessTools.FieldRefAccess<OrbitController, double3>(offsetFinal);
        return Settings.TrackpadGestures ? "on" : "game's controls";
    }

    // A swipe: the fingers' travel in points (y down) and the modifier keys held
    private readonly record struct Swipe(double X, double Y, bool Shift, bool Control);

    private enum Kind { Wheel, Swipe, Ignored }

    private static bool OrbitScroll(OrbitController __instance, ref bool __result)
    {
        if (_failed || !Settings.TrackpadGestures)
            return true;
        try
        {
            var kind = Read(out var swipe);
            if (kind == Kind.Wheel)
                return true;
            if (kind == Kind.Swipe)
                Orbit(__instance, swipe);
        }
        catch (Exception e)
        {
            Fail(e);
            return true;
        }
        __result = true;
        return false;
    }

    private static bool MapScroll(MapController __instance, ref bool __result)
    {
        if (_failed || !Settings.TrackpadGestures)
            return true;
        try
        {
            var kind = Read(out var swipe);
            if (kind == Kind.Wheel)
                return true;
            if (kind == Kind.Swipe)
                Map(__instance, swipe);
        }
        catch (Exception e)
        {
            Fail(e);
            return true;
        }
        __result = true;
        return false;
    }

    private static void Fail(Exception e)
    {
        _failed = true;
        Hooks.Fail(nameof(TrackpadGestures), e);
    }

    private static void Orbit(OrbitController controller, Swipe swipe)
    {
        if (controller.View is not { } view)
            return;
        var editor = Program.Editor;
        // The game's: an empty editor's camera doesn't move, nor one zooming with the middle button
        if (editor != null && (editor.IsEmpty || controller.IsZoomDragging))
            return;
        if (swipe.Control)
            Zoom(controller, view, Math.Exp(swipe.Y * ZoomRate));
        else if (swipe.Shift && editor != null)
            Raise(controller, editor, view, swipe.Y != 0.0 ? swipe.Y : swipe.X);
        else
            Turn(view, swipe);
    }

    private static void Turn(OrbitView view, Swipe swipe)
    {
        view.Azimuth -= swipe.X * TurnRate;
        view.Elevation = Math.Clamp(view.Elevation - swipe.Y * TurnRate, -Math.PI / 2.0, Math.PI / 2.0);
    }

    // The orbit camera's distance times factor, in the game's limits (OnScroll, EditorOnScroll)
    private static void Zoom(OrbitController controller, OrbitView view, double factor)
    {
        view.DistancePower *= factor;
        if (Program.Editor != null)
            view.DistancePower = Math.Clamp(view.DistancePower, EditorMinZoom, EditorMaxZoom);
        else
            view.DistancePower = Math.Max(view.DistancePower,
                controller.Camera.Following is StellarBody star ? SunRenderer.OrbitCamDistPowOf(star) : 0.5);
    }

    // The editor's camera up (the fingers down: the vessel follows them) or down, within the game's 50 m
    private static void Raise(OrbitController controller, VehicleEditor editor, OrbitView view, double points)
    {
        if (controller.Camera.Following is not { } following)
            return;
        var up = double3.UnitX.Transform(editor.EditingSpace.Asmb2Ecl);
        double along = double3.Dot(editor.CameraOffset, up);
        double distance = view.DistancePower * following.MeanRadius;
        double to = Math.Clamp(along + points * distance * Height, -EditorMaxOffset, EditorMaxOffset);
        editor.CameraOffset += up * (to - along);
        // The camera takes this move as it is, without the jump to a new focus
        _offsetFinal!(controller) += up * (to - along);
    }

    private static void Map(MapController map, Swipe swipe)
    {
        // The scope's floor, the followed body's radius, is the game's (OnFrame)
        if (swipe.Control)
            map.Scope *= Math.Exp(swipe.Y * ZoomRate);
        // The map's drags wait for its jump to a new focus
        else if (map.AnimationProgress < 1.0)
            return;
        else if (swipe.Shift)
            Pan(map, swipe);
        else
        {
            var view = map.OrbitView;
            Turn(view, swipe);
            if (Math.Abs(view.Azimuth) > Math.PI * 2.0)
                view.Azimuth %= Math.PI * 2.0;
        }
    }

    // As the map's middle-drag (MapController.OnFrame) from where the pointer was the fingers' travel ago to where it is
    private static void Pan(MapController map, Swipe swipe)
    {
        var camera = map.Camera;
        double2 to = map.CursorPositionScreen, from = to - new double2(swipe.X, swipe.Y);
        double3 moved = camera.ScreenToNdc(to, 1.0) - camera.ScreenToNdc(from, 1.0);
        if (moved.LengthSquared() == 0.0)
            return;
        double3 ahead = camera.GetForwardEcl() * map.Scope;
        double3 position = camera.NdcToEgo(camera.EgoToNdcDouble(ahead) + moved);
        map.PositionOffsetFollowing -= Double3Ex.Project(position, camera.GetUpEcl());
        map.PositionOffsetFollowing -= Double3Ex.Project(position, camera.GetRightEcl());
    }

    private static void WindowCreated(GlfwWindow __instance) => __instance.OnTrackpadZoom += Pinch;

    // A pinch (scale: 1 + the magnification, more than 1 spreading the fingers) goes where the game's scroll would: not
    // over its windows, to the camera the pointer's view uses
    private static void Pinch(GlfwWindow window, double scale)
    {
        if (_failed || !Settings.TrackpadGestures || !(scale > 0.0))
            return;
        try
        {
            if (!Program.IsLoaded || window != Program.GetWindow() || Program.InputViewport is not { } viewport ||
                ImGui.GetIO().WantCaptureMouse && viewport.IsMain())
                return;
            switch (viewport.GetActiveController())
            {
                case OrbitController controller when controller.View is { } view &&
                    !(Program.Editor is { } editor && (editor.IsEmpty || controller.IsZoomDragging)):
                    Zoom(controller, view, 1.0 / scale);
                    break;
                case MapController map:
                    map.Scope /= scale;
                    break;
            }
        }
        catch (Exception e)
        {
            Fail(e);
        }
    }

    // The NSEvent GLFW is handing over: a gesture's when its deltas are precise and it has a phase (a momentum phase
    // after the fingers lift)
    private static Kind Read(out Swipe swipe)
    {
        swipe = default;
        nint app = objc_msgSend(NSApplication, SharedApplication);
        nint e = app == 0 ? 0 : objc_msgSend(app, CurrentEvent);
        if (e == 0 || objc_msgSend_ulong(e, Type) != NSEventTypeScrollWheel || !objc_msgSend_bool(e, HasPreciseScrollingDeltas))
            return Kind.Wheel;
        bool momentum = objc_msgSend_ulong(e, MomentumPhase) != 0;
        if (!momentum && objc_msgSend_ulong(e, GesturePhase) == 0)
            return Kind.Wheel;
        double timestamp = objc_msgSend_double(e, Timestamp);
        if (timestamp == _handled || momentum)
            return Kind.Ignored;
        _handled = timestamp;
        double x = objc_msgSend_double(e, ScrollingDeltaX), y = objc_msgSend_double(e, ScrollingDeltaY);
        // With natural scrolling the deltas follow the fingers; without it, they go the other way
        if (!objc_msgSend_bool(e, IsDirectionInvertedFromDevice))
        {
            x = -x;
            y = -y;
        }
        ulong flags = objc_msgSend_ulong(e, ModifierFlags);
        swipe = new Swipe(x, y, (flags & NSEventModifierFlagShift) != 0, (flags & NSEventModifierFlagControl) != 0);
        return Kind.Swipe;
    }

    private const ulong NSEventTypeScrollWheel = 22, NSEventModifierFlagShift = 1 << 17, NSEventModifierFlagControl = 1 << 18;

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint objc_getClass(string name);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern nint objc_msgSend(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern ulong objc_msgSend_ulong(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    [return: MarshalAs(UnmanagedType.I1)]
    private static extern bool objc_msgSend_bool(nint receiver, nint selector);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern double objc_msgSend_double(nint receiver, nint selector);

    private static readonly nint NSApplication = objc_getClass("NSApplication"),
        SharedApplication = sel_registerName("sharedApplication"),
        CurrentEvent = sel_registerName("currentEvent"), Type = sel_registerName("type"),
        HasPreciseScrollingDeltas = sel_registerName("hasPreciseScrollingDeltas"), Timestamp = sel_registerName("timestamp"),
        GesturePhase = sel_registerName("phase"), MomentumPhase = sel_registerName("momentumPhase"), ScrollingDeltaX = sel_registerName("scrollingDeltaX"),
        ScrollingDeltaY = sel_registerName("scrollingDeltaY"),
        IsDirectionInvertedFromDevice = sel_registerName("isDirectionInvertedFromDevice"),
        ModifierFlags = sel_registerName("modifierFlags");
}
