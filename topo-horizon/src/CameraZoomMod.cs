using System;
using Vintagestory.API.Client;
using Vintagestory.API.Common;

namespace TopoHorizon
{
    /// <summary>
    /// Client-side spyglass-style camera zoom.
    ///
    /// The entire effect is driving VS's <c>fieldOfView</c> client setting. The
    /// engine registers a watcher on it
    /// (<c>ClientSettings.Inst.AddWatcher&lt;int&gt;("fieldOfView", OnFowChanged)</c>)
    /// and, on any change, sets <c>MainCamera.Fov</c>, recomputes <c>ZNear</c>, and
    /// calls <c>Reset3DProjection()</c>. <c>capi.Settings</c> IS that same
    /// <c>ClientSettings.Inst</c>, so writing <c>capi.Settings.Int["fieldOfView"]</c>
    /// does the whole job through public API -- no reflection, no per-frame work, no
    /// camera/projection access. And because we only change a projection parameter,
    /// movement and mouse-look are completely unaffected (we never capture input).
    ///
    /// Keys (rebindable in Settings &gt; Controls): <b>L</b> toggles zoom, <b>[</b>
    /// zooms out (wider), <b>]</b> zooms in (narrower). While on, FOV is clamped
    /// between <see cref="HorizonConfig.ZoomMaxFovDegrees"/> (most zoomed, default
    /// 1 deg) and <c>round(baseFov * </c><see cref="HorizonConfig.ZoomMinFovFactor"/>
    /// <c>)</c> (least zoomed, default 95% of your normal FOV).
    ///
    /// We capture the user's FOV when zoom turns on and restore it on toggle-off,
    /// world-leave, and dispose: the setting setter marks settings Dirty and VS may
    /// persist it, so an un-restored zoom would stick the user's saved FOV at a zoom
    /// value. A hard client crash mid-zoom is the one path that could still leave it
    /// persisted -- recoverable by the user in Settings.
    ///
    /// Independent <see cref="ModSystem"/> (not tied to the LOD renderer): the zoom
    /// needs no heightmap and no LOD data, so it loads regardless of DataSource.
    /// </summary>
    public class CameraZoomMod : ModSystem
    {
        private const string FovSetting = "fieldOfView";
        private const string HkToggle = "topohorizonzoomtoggle";
        private const string HkOut = "topohorizonzoomout";
        private const string HkIn = "topohorizonzoomin";

        private ICoreClientAPI capi;
        private HorizonConfig config;

        private bool zoomOn;
        private int baseFov;          // user's FOV captured on enable; the restore target
        private int curFov;           // active zoom FOV while on
        private int lastZoomFov = -1; // remembered level across toggles (-1 = none yet)

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Client;

        public override void StartClientSide(ICoreClientAPI api)
        {
            capi = api;
            config = HorizonConfig.Load(api);

            if (!config.ZoomFeatureEnabled)
            {
                api.Logger.Notification("[TopoHorizon] camera zoom disabled (zoomFeatureEnabled=false)");
                return;
            }

            api.Input.RegisterHotKey(HkToggle, "Topo Horizon: Toggle zoom", GlKeys.L, HotkeyType.CharacterControls);
            api.Input.RegisterHotKey(HkOut, "Topo Horizon: Zoom out (wider)", GlKeys.BracketLeft, HotkeyType.CharacterControls);
            api.Input.RegisterHotKey(HkIn, "Topo Horizon: Zoom in (narrower)", GlKeys.BracketRight, HotkeyType.CharacterControls);
            api.Input.SetHotKeyHandler(HkToggle, OnToggle);
            api.Input.SetHotKeyHandler(HkOut, OnZoomOut);
            api.Input.SetHotKeyHandler(HkIn, OnZoomIn);

            // Restore the user's FOV if they leave the world while still zoomed.
            api.Event.LeaveWorld += RestoreFov;

            api.Logger.Notification("[TopoHorizon] camera zoom ready (L toggle, [ out, ] in)");
        }

        private bool OnToggle(KeyCombination kc)
        {
            if (zoomOn) DisableZoom();
            else EnableZoom();
            return true;
        }

        private bool OnZoomIn(KeyCombination kc) => Step(narrower: true);
        private bool OnZoomOut(KeyCombination kc) => Step(narrower: false);

        private void EnableZoom()
        {
            baseFov = capi.Settings.Int[FovSetting];
            if (baseFov <= 0) baseFov = 70;   // VS default; guards a missing/odd setting
            int floor = FovFloor();
            int ceil = FovCeil(baseFov);
            // Start at the gentle (least-zoomed) end, or the remembered level.
            int start = (config.ZoomRememberLevel && lastZoomFov > 0) ? lastZoomFov : ceil;
            curFov = Clamp(start, floor, ceil);
            ApplyFov(curFov);
            zoomOn = true;
            Announce($"Zoom ON — FOV {curFov}° (base {baseFov}°)");
        }

        private void DisableZoom()
        {
            zoomOn = false;
            ApplyFov(baseFov);
            Announce($"Zoom OFF — FOV restored to {baseFov}°");
        }

        // [ / ] only do anything while zoom is on; otherwise we report "not handled"
        // so the key is free for any other binding.
        private bool Step(bool narrower)
        {
            if (!zoomOn) return false;
            int floor = FovFloor();
            int ceil = FovCeil(baseFov);
            // Proportional step: shrinks as you zoom in, for a roughly-logarithmic
            // feel. Always at least 1 deg so it can reach the floor.
            int step = Math.Max(1, (int)Math.Round(curFov * Math.Max(0.01f, config.ZoomStepFactor)));
            curFov = Clamp(narrower ? curFov - step : curFov + step, floor, ceil);
            ApplyFov(curFov);
            if (config.ZoomRememberLevel) lastZoomFov = curFov;
            // Log only (no chat spam); enable/disable are the chat-announced events.
            capi.Logger.Notification("[TopoHorizon] zoom FOV {0}° (range {1}..{2}°)", curFov, floor, ceil);
            return true;
        }

        // Most-zoomed FOV (the floor), clamped to a sane minimum.
        private int FovFloor() => Math.Max(1, config.ZoomMaxFovDegrees);

        // Least-zoomed FOV: a fraction of the base FOV, never below the floor.
        private int FovCeil(int b) => Math.Max(FovFloor(), (int)Math.Round(b * config.ZoomMinFovFactor));

        private void ApplyFov(int deg) => capi.Settings.Int[FovSetting] = deg;

        private void RestoreFov()
        {
            if (zoomOn) { zoomOn = false; ApplyFov(baseFov); }
        }

        private void Announce(string msg)
        {
            capi.ShowChatMessage("[TopoHorizon] " + msg);
            capi.Logger.Notification("[TopoHorizon] " + msg);
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);

        public override void Dispose()
        {
            // Safety net: never leave the saved FOV stuck at a zoom value.
            if (capi != null) RestoreFov();
        }
    }
}
