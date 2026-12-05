using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.GameInput;

namespace HighFPSLogic
{
    // Two consecutive logic-tick samples for one category of entity.
    //
    // The original patch reconstructed "where was this last tick" as
    // (position - velocity). That is exact only while an entity is in free motion:
    // Terraria applies velocity to position at the end of a tick, so for a falling
    // projectile the two agree. It falls apart as soon as the tick does anything
    // else to the entity -- a collision zeroing velocity, a floor clamping the
    // position, a hook or slope repositioning it -- because then the real previous
    // point and (position - velocity) are different places and the entity snaps.
    //
    // Sampling the true position once per tick and interpolating between the last
    // two samples follows whatever path the game actually took, whatever produced
    // it. Latency is unchanged: both approaches draw between the previous tick and
    // the current one.
    internal sealed class TickTrack
    {
        private readonly Vector2[] _prevPos;
        private readonly Vector2[] _curPos;
        private readonly float[]   _prevRot;
        private readonly float[]   _curRot;
        private readonly float[]   _prevOff;
        private readonly float[]   _curOff;
        private readonly bool[]    _seen;
        private readonly float     _teleportThresholdSq;

        internal TickTrack(int count, float teleportThresholdSq, bool rotation = false, bool gfxOffY = false)
        {
            _prevPos = new Vector2[count];
            _curPos  = new Vector2[count];
            _seen    = new bool[count];
            _teleportThresholdSq = teleportThresholdSq;
            if (rotation)
            {
                _prevRot = new float[count];
                _curRot  = new float[count];
            }
            if (gfxOffY)
            {
                _prevOff = new float[count];
                _curOff  = new float[count];
            }
        }

        internal bool Has(int i) { return _seen[i]; }

        // Forget this slot, so the next Sample starts a fresh pair rather than
        // pairing across a gap. Used when an entity despawns, when a slot gets
        // recycled for a different entity, and when game code moves an entity
        // while we are drawing.
        internal void Drop(int i) { _seen[i] = false; }

        // continuous: exactly one tick elapsed since the last sample, so the stored
        // current sample really is the immediately preceding tick. When more than
        // one tick elapsed (frame rate below 60) the pair would span several ticks
        // and interpolating it would run the entity at the wrong speed, so we snap.
        internal void Sample(int i, Vector2 pos, float rot, float off, bool continuous)
        {
            bool carry = continuous && _seen[i];
            _prevPos[i] = carry ? _curPos[i] : pos;
            _curPos[i]  = pos;
            if (_prevRot != null)
            {
                _prevRot[i] = carry ? _curRot[i] : rot;
                _curRot[i]  = rot;
            }
            if (_prevOff != null)
            {
                _prevOff[i] = carry ? _curOff[i] : off;
                _curOff[i]  = off;
            }
            _seen[i] = true;
        }

        // A teleport-sized step means nothing about this slot should be
        // interpolated this frame. Every channel asks this same question, so
        // position, rotation and gfxOffY always snap together and never desync.
        private bool Jumped(int i)
        {
            return (_curPos[i] - _prevPos[i]).LengthSquared() > _teleportThresholdSq;
        }

        internal Vector2 PosAt(int i, float t)
        {
            if (Jumped(i)) return _curPos[i];
            return _prevPos[i] + (_curPos[i] - _prevPos[i]) * t;
        }

        internal float RotAt(int i, float t)
        {
            if (Jumped(i)) return _curRot[i];
            return _prevRot[i] + WrapAngle(_curRot[i] - _prevRot[i]) * t;
        }

        // Terraria snaps position.Y up instantly when an entity steps onto a block
        // or slope, then sets gfxOffY to cancel that visually and decays it over the
        // following ticks -- so it is (position.Y + gfxOffY) that the game keeps
        // smooth, not position.Y alone. Interpolating position without gfxOffY draws
        // the entity a full step BELOW where it was, then lifts it back: a bounce on
        // every stair. Interpolation is linear, so interpolating both terms is
        // exactly interpolating their sum, and the composite comes out smooth.
        internal float OffAt(int i, float t)
        {
            if (Jumped(i)) return _curOff[i];
            return _prevOff[i] + (_curOff[i] - _prevOff[i]) * t;
        }

        // Shortest angular path, so a spin crossing +/-pi doesn't unwind backwards.
        internal static float WrapAngle(float a)
        {
            const float TwoPi = 2f * (float)Math.PI;
            a %= TwoPi;
            if (a >  Math.PI) a -= TwoPi;
            if (a < -Math.PI) a += TwoPi;
            return a;
        }
    }

    // Terraria's lighting engine is a four-stage pipeline -- minimap export,
    // scene metrics, tile scan, blur -- and each Lighting.LightTiles call runs
    // exactly one stage. DoDraw calls it once per drawn frame, and the stage it
    // lands on (Main.renderCount) also picks which cached world layer
    // RenderToTargets redraws at the start of the next frame: walls and tiles,
    // water, or the background. So at 60 FPS the world is relit and redrawn 15
    // times a second, at 180 FPS 45 times, uncapped hundreds -- and every pass
    // beyond what the 60 Hz tick can change redoes the same work on the same
    // world, on the main thread, inside the frame budget.
    //
    // This hands stages out at a fixed rate instead, at most one per frame. Real
    // time rather than ticks: the tick counter stops while the game is paused,
    // and vanilla keeps lighting then.
    internal sealed class LightingCadence
    {
        // One full relight. Never bank more than that, so a hitch or a pause
        // can't come back and replay a burst of stale stages.
        private const double MaxCredit = 4.0;

        private readonly double _stagesPerSecond;
        private double _credit = MaxCredit;
        private long   _lastStamp;
        private bool   _started;

        internal LightingCadence(double stagesPerSecond) { _stagesPerSecond = stagesPerSecond; }

        // tickFrame: a logic tick already ran in this frame, which makes it the
        // most expensive frame of its tick. With one stage due we leave it for
        // the next frame; with two due we are falling behind and run it now.
        // Above 60 FPS this puts the tick, the lighting stage and the layer
        // redraw it triggers on three different frames instead of one.
        internal bool Step(long now, long frequency, bool tickFrame)
        {
            if (_started) _credit += (now - _lastStamp) * _stagesPerSecond / frequency;
            _started   = true;
            _lastStamp = now;
            if (_credit > MaxCredit) _credit = MaxCredit;
            if (_credit < 1.0 || (tickFrame && _credit < 2.0)) return false;
            _credit -= 1.0;
            return true;
        }
    }

    public static class FPSManager
    {
        // Anything that moves further than this in one tick is a teleport, not motion.
        private const float TeleportThresholdSq = 300f * 300f;

        // ── Settings, read once from env vars set by the launcher ──
        private static int  _frameCap = 500;
        private static bool _motionSmoothing = true;
        private static bool _settingsInit = false;
        private static System.Diagnostics.Stopwatch _frameTimer = System.Diagnostics.Stopwatch.StartNew();

        // Full relights per second. 15 is what vanilla does at 60 FPS; 0 restores
        // one stage per drawn frame.
        private const int DefaultLightingHz = 15;
        private static LightingCadence _lightCadence;
        private static bool _tickRanThisFrame;

        private static void EnsureInit()
        {
            if (_settingsInit) return;
            _settingsInit = true;

            string cap = System.Environment.GetEnvironmentVariable("TERRARIA_MAX_FPS");
            if (int.TryParse(cap, out int parsed) && parsed > 0) _frameCap = parsed;

            // Unset means on; only an explicit "0" falls back to velocity extrapolation.
            string smooth = System.Environment.GetEnvironmentVariable("TERRARIA_MOTION_SMOOTHING");
            if (smooth == "0") _motionSmoothing = false;

            int lightingHz = DefaultLightingHz;
            string hz = System.Environment.GetEnvironmentVariable("TERRARIA_LIGHTING_HZ");
            if (int.TryParse(hz, out int parsedHz) && parsedHz >= 0) lightingHz = parsedHz;
            _lightCadence = lightingHz > 0 ? new LightingCadence(lightingHz * 4.0) : null;
        }

        // Replaces DoDraw's per-frame Lighting.LightTiles call. See LightingCadence.
        //
        // On a frame that runs no stage, renderCount is set to 99, the value
        // vanilla itself uses for "no stage": RenderToTargets reads it at the
        // start of the next frame, so each stage's layer redraw happens exactly
        // once instead of on every frame until the next stage. The redraws
        // RenderToTargets does when the camera outruns a cached layer don't
        // depend on renderCount and still run every frame.
        //
        // Only the Color engine is gated. White, Retro and Trippy run on
        // LegacyLighting, which counts renderCount up itself and is left alone.
        public static void LightTilesGated(Rectangle area)
        {
            EnsureInit();
            if (_lightCadence == null || (int)Main.FrameSkipMode != 0 || !Lighting.UsingNewLighting)
            {
                Lighting.LightTiles(area);
                return;
            }
            if (_lightCadence.Step(System.Diagnostics.Stopwatch.GetTimestamp(),
                                   System.Diagnostics.Stopwatch.Frequency, _tickRanThisFrame))
                Lighting.LightTiles(area);
            else
                Main.renderCount = 99;
        }

        // ── Per-tick motion samples ──
        private static readonly TickTrack _playerTrack = new TickTrack(Main.maxPlayers + 1, TeleportThresholdSq, gfxOffY: true);
        private static readonly TickTrack _swingTrack  = new TickTrack(Main.maxPlayers + 1, TeleportThresholdSq, rotation: true);
        private static readonly TickTrack _npcTrack    = new TickTrack(Main.maxNPCs + 1, TeleportThresholdSq, rotation: true, gfxOffY: true);
        private static readonly TickTrack _projTrack   = new TickTrack(Main.maxProjectiles + 1, TeleportThresholdSq, rotation: true, gfxOffY: true);
        private static readonly TickTrack _itemTrack   = new TickTrack(Main.maxItems + 1, TeleportThresholdSq);
        private static readonly TickTrack _goreTrack   = new TickTrack(Main.maxGore + 1, TeleportThresholdSq, rotation: true);
        private static readonly TickTrack _dustTrack   = new TickTrack(Main.maxDust + 1, TeleportThresholdSq, rotation: true);

        // ── What PreDraw wrote, so PostDraw can put it back ──
        // PostDraw only restores a slot when it still holds exactly the value we
        // wrote. If game code changed it during DoDraw the game wins -- several
        // teleports are triggered from inside the draw call (pylon map, return
        // gate, respawn button) and blindly restoring reverted them.
        private static Vector2[] _origPlayerPos      = new Vector2[Main.maxPlayers + 1];
        private static Vector2[] _drawnPlayerPos     = new Vector2[Main.maxPlayers + 1];
        private static float[]   _origPlayerItemRot  = new float[Main.maxPlayers + 1];
        private static float[]   _drawnPlayerItemRot = new float[Main.maxPlayers + 1];
        private static Vector2[] _origPlayerItemLoc  = new Vector2[Main.maxPlayers + 1];
        private static Vector2[] _drawnPlayerItemLoc = new Vector2[Main.maxPlayers + 1];
        private static float[]   _origPlayerOffY     = new float[Main.maxPlayers + 1];
        private static float[]   _drawnPlayerOffY    = new float[Main.maxPlayers + 1];
        private static bool[]    _touchedPlayer      = new bool[Main.maxPlayers + 1];
        private static int[]     _lastPlayerItemAnim = new int[Main.maxPlayers + 1];
        private static Vector2[] _prevFramePlayerPos = new Vector2[Main.maxPlayers + 1];

        private static Vector2[] _origNpcPos      = new Vector2[Main.maxNPCs + 1];
        private static Vector2[] _drawnNpcPos     = new Vector2[Main.maxNPCs + 1];
        private static float[]   _origNpcRot      = new float[Main.maxNPCs + 1];
        private static float[]   _drawnNpcRot     = new float[Main.maxNPCs + 1];
        private static float[]   _origNpcOffY     = new float[Main.maxNPCs + 1];
        private static float[]   _drawnNpcOffY    = new float[Main.maxNPCs + 1];
        private static bool[]    _touchedNpc      = new bool[Main.maxNPCs + 1];
        private static Vector2[] _prevFrameNpcPos = new Vector2[Main.maxNPCs + 1];

        private static Vector2[] _origProjPos      = new Vector2[Main.maxProjectiles + 1];
        private static Vector2[] _drawnProjPos     = new Vector2[Main.maxProjectiles + 1];
        private static float[]   _origProjRot      = new float[Main.maxProjectiles + 1];
        private static float[]   _drawnProjRot     = new float[Main.maxProjectiles + 1];
        private static float[]   _origProjOffY     = new float[Main.maxProjectiles + 1];
        private static float[]   _drawnProjOffY    = new float[Main.maxProjectiles + 1];
        private static bool[]    _touchedProj      = new bool[Main.maxProjectiles + 1];
        private static Vector2[] _prevFrameProjPos = new Vector2[Main.maxProjectiles + 1];

        private static Vector2[] _origItemPos  = new Vector2[Main.maxItems + 1];
        private static Vector2[] _drawnItemPos = new Vector2[Main.maxItems + 1];
        private static bool[]    _touchedItem  = new bool[Main.maxItems + 1];

        private static Vector2[] _origGorePos  = new Vector2[Main.maxGore + 1];
        private static Vector2[] _drawnGorePos = new Vector2[Main.maxGore + 1];
        private static float[]   _origGoreRot  = new float[Main.maxGore + 1];
        private static float[]   _drawnGoreRot = new float[Main.maxGore + 1];
        private static bool[]    _touchedGore  = new bool[Main.maxGore + 1];

        private static Vector2[] _origDustPos  = new Vector2[Main.maxDust + 1];
        private static Vector2[] _drawnDustPos = new Vector2[Main.maxDust + 1];
        private static float[]   _origDustRot  = new float[Main.maxDust + 1];
        private static float[]   _drawnDustRot = new float[Main.maxDust + 1];
        private static bool[]    _touchedDust  = new bool[Main.maxDust + 1];

        private static int  _prevSkipMode = -1;
        private static bool _skipNextFrame = false;
        private static bool _didSave = false;
        private static uint _lastUpdateCount = 0;
        private static bool _haveUpdateCount = false;

        public static void Initialize() {}
        public static bool ShouldUpdate(ref GameTime gameTime) { return true; }
        public static Vector2 GetInterpolatedPosition(Vector2 pos) { return pos; }

        // Called at the start of Main.Update(), before DoUpdate fires.
        // On partial ticks DoUpdate won't run, so we push fresh hardware mouse
        // coords through the same pipeline DoUpdate would use, letting SetZoom_UI
        // (called later in DoDraw) transform them correctly into cursor position.
        // On full ticks DoUpdate overwrites these with the same hardware values,
        // so running unconditionally is harmless.
        public static void UpdateMouse()
        {
            if ((int)Main.FrameSkipMode != 0) return;

            MouseState state = Mouse.GetState();
            MouseState old = PlayerInput.MouseInfo;
            // Mirror exactly what DoUpdate's MouseInput() does: apply RawMouseScale
            PlayerInput.MouseX = (int)(state.X * PlayerInput.RawMouseScale.X);
            PlayerInput.MouseY = (int)(state.Y * PlayerInput.RawMouseScale.Y);
            // Preserve button state from the last real update
            PlayerInput.MouseInfo = new MouseState(
                state.X, state.Y,
                old.ScrollWheelValue,
                old.LeftButton, old.MiddleButton, old.RightButton,
                old.XButton1, old.XButton2);
            PlayerInput.UpdateMainMouse();
            PlayerInput.CacheMousePositionForZoom();
        }

        // Where to draw an entity this frame.
        //
        // Smoothing on:  interpolate between the last two real tick positions.
        // Smoothing off: the original behaviour, reconstructing the previous
        //                position from velocity.
        // Both cover the same span, so the toggle changes accuracy, not latency.
        private static Vector2 Blend(TickTrack track, int i, Vector2 cur, Vector2 vel, float t, bool teleported)
        {
            if (_motionSmoothing)
                return track.Has(i) ? track.PosAt(i, t) : cur;
            return teleported ? cur : cur + vel * (t - 1f);
        }

        private static float BlendRot(TickTrack track, int i, float cur, float t)
        {
            if (_motionSmoothing && track.Has(i)) return track.RotAt(i, t);
            return cur;
        }

        // Only in smoothing mode. Velocity extrapolation leaves position.Y alone
        // when velocity.Y is zero, which is the case during a step-up, so it never
        // desynced from gfxOffY in the first place.
        private static float BlendOffY(TickTrack track, int i, float cur, float t)
        {
            if (_motionSmoothing && track.Has(i)) return track.OffAt(i, t);
            return cur;
        }

        public static void PreDraw()
        {
            EnsureInit();

            // Software frame cap: sleep+spin to target frame time, prevents GPU queue flooding
            if (_frameCap > 0)
            {
                long target = System.Diagnostics.Stopwatch.Frequency / _frameCap;
                long remaining = target - _frameTimer.ElapsedTicks;
                if (remaining > 0)
                {
                    if (remaining > System.Diagnostics.Stopwatch.Frequency / 1000)
                        System.Threading.Thread.Sleep((int)(remaining * 1000 / System.Diagnostics.Stopwatch.Frequency));
                    while (_frameTimer.ElapsedTicks < target) {}
                }
                _frameTimer.Restart();
            }

            _didSave = false;

            // A logic tick ran since the last frame iff the game's own update counter
            // moved. The accumulator can't tell us this from here: DoDraw runs after
            // DoUpdate has already subtracted a full tick's worth of time.
            uint updateCount = Main.GameUpdateCount;
            uint tickDelta   = _haveUpdateCount ? updateCount - _lastUpdateCount : 0u;
            bool tickRan     = !_haveUpdateCount || tickDelta != 0u;
            bool continuous  = _haveUpdateCount && tickDelta == 1u;
            _lastUpdateCount = updateCount;
            _haveUpdateCount = true;
            _tickRanThisFrame = tickDelta != 0u;

            int curMode = (int)Main.FrameSkipMode;
            if (curMode != _prevSkipMode)
            {
                _prevSkipMode = curMode;
                if (curMode == 0) _skipNextFrame = true;
            }

            if (curMode != 0) return;
            if (Main.gameMenu) return;

            if (_skipNextFrame) { _skipNextFrame = false; return; }

            // Fraction of the way from the previous tick to the next one, in [0,1].
            double target_ = Main.TARGET_FRAME_TIME;
            float t = target_ > 0.0 ? (float)(Main.UpdateTimeAccumulator / target_) : 0f;
            if (t < 0f) t = 0f; else if (t > 1f) t = 1f;

            if (Main.player != null)
            {
                for (int i = 0; i < Main.maxPlayers; i++)
                {
                    _touchedPlayer[i] = false;
                    Player p = Main.player[i];
                    if (p == null || !p.active)
                    {
                        _playerTrack.Drop(i);
                        _swingTrack.Drop(i);
                        continue;
                    }

                    Vector2 curPos = p.position;
                    bool teleported = _prevFramePlayerPos[i] != Vector2.Zero &&
                        (curPos - _prevFramePlayerPos[i]).LengthSquared() > TeleportThresholdSq;
                    _prevFramePlayerPos[i] = curPos;

                    if (tickRan)
                    {
                        _playerTrack.Sample(i, curPos, 0f, p.gfxOffY, continuous && !teleported);

                        // Only interpolate the swing while one is actually running;
                        // otherwise itemRotation/itemLocation are stale or belong to
                        // a different swing and lerping them smears the weapon.
                        int anim = p.itemAnimation;
                        bool swinging = anim > 1 && _lastPlayerItemAnim[i] > 1;
                        _lastPlayerItemAnim[i] = anim;
                        if (swinging) _swingTrack.Sample(i, p.itemLocation, p.itemRotation, 0f, continuous);
                        else          _swingTrack.Drop(i);
                    }

                    _origPlayerPos[i]  = curPos;
                    _origPlayerOffY[i] = p.gfxOffY;
                    p.position = Blend(_playerTrack, i, curPos, p.velocity, t, teleported);
                    p.gfxOffY  = BlendOffY(_playerTrack, i, p.gfxOffY, t);
                    _drawnPlayerPos[i]  = p.position;
                    _drawnPlayerOffY[i] = p.gfxOffY;

                    _origPlayerItemRot[i] = p.itemRotation;
                    _origPlayerItemLoc[i] = p.itemLocation;
                    if (_swingTrack.Has(i))
                    {
                        p.itemRotation = _swingTrack.RotAt(i, t);
                        p.itemLocation = _swingTrack.PosAt(i, t);
                    }
                    _drawnPlayerItemRot[i] = p.itemRotation;
                    _drawnPlayerItemLoc[i] = p.itemLocation;

                    _touchedPlayer[i] = true;
                }
            }

            // Friendly NPCs (town NPCs, critters, friendly bosses) run on the same
            // tick clock as everything else, so they are interpolated too.
            if (Main.npc != null)
            {
                for (int i = 0; i < Main.maxNPCs; i++)
                {
                    _touchedNpc[i] = false;
                    NPC n = Main.npc[i];
                    if (n == null || !n.active) { _npcTrack.Drop(i); continue; }

                    Vector2 curPos = n.position;
                    bool teleported = _prevFrameNpcPos[i] != Vector2.Zero &&
                        (curPos - _prevFrameNpcPos[i]).LengthSquared() > TeleportThresholdSq;
                    _prevFrameNpcPos[i] = curPos;

                    if (tickRan) _npcTrack.Sample(i, curPos, n.rotation, n.gfxOffY, continuous && !teleported);

                    _origNpcPos[i]  = curPos;
                    _origNpcRot[i]  = n.rotation;
                    _origNpcOffY[i] = n.gfxOffY;
                    n.position = Blend(_npcTrack, i, curPos, n.velocity, t, teleported);
                    n.rotation = BlendRot(_npcTrack, i, n.rotation, t);
                    n.gfxOffY  = BlendOffY(_npcTrack, i, n.gfxOffY, t);
                    _drawnNpcPos[i]  = n.position;
                    _drawnNpcRot[i]  = n.rotation;
                    _drawnNpcOffY[i] = n.gfxOffY;
                    _touchedNpc[i] = true;
                }
            }

            if (Main.projectile != null)
            {
                for (int i = 0; i < Main.maxProjectiles; i++)
                {
                    _touchedProj[i] = false;
                    Projectile pr = Main.projectile[i];
                    if (pr == null || !pr.active) { _projTrack.Drop(i); continue; }

                    Vector2 curPos = pr.position;
                    bool teleported = _prevFrameProjPos[i] != Vector2.Zero &&
                        (curPos - _prevFrameProjPos[i]).LengthSquared() > TeleportThresholdSq;
                    _prevFrameProjPos[i] = curPos;

                    if (tickRan) _projTrack.Sample(i, curPos, pr.rotation, pr.gfxOffY, continuous && !teleported);

                    _origProjPos[i]  = curPos;
                    _origProjRot[i]  = pr.rotation;
                    _origProjOffY[i] = pr.gfxOffY;
                    pr.position = Blend(_projTrack, i, curPos, pr.velocity, t, teleported);
                    pr.rotation = BlendRot(_projTrack, i, pr.rotation, t);
                    pr.gfxOffY  = BlendOffY(_projTrack, i, pr.gfxOffY, t);
                    _drawnProjPos[i]  = pr.position;
                    _drawnProjRot[i]  = pr.rotation;
                    _drawnProjOffY[i] = pr.gfxOffY;
                    _touchedProj[i] = true;
                }
            }

            if (Main.item != null)
            {
                for (int i = 0; i < Main.maxItems; i++)
                {
                    _touchedItem[i] = false;
                    WorldItem it = Main.item[i];
                    if (it == null || !it.active) { _itemTrack.Drop(i); continue; }

                    Vector2 curPos = it.position;
                    if (tickRan) _itemTrack.Sample(i, curPos, 0f, 0f, continuous);

                    _origItemPos[i] = curPos;
                    it.position = Blend(_itemTrack, i, curPos, it.velocity, t, false);
                    _drawnItemPos[i] = it.position;
                    _touchedItem[i] = true;
                }
            }

            if (Main.gore != null)
            {
                for (int i = 0; i < Main.maxGore; i++)
                {
                    _touchedGore[i] = false;
                    Gore g = Main.gore[i];
                    if (g == null || !g.active) { _goreTrack.Drop(i); continue; }

                    Vector2 curPos = g.position;
                    if (tickRan) _goreTrack.Sample(i, curPos, g.rotation, 0f, continuous);

                    _origGorePos[i] = curPos;
                    _origGoreRot[i] = g.rotation;
                    g.position = Blend(_goreTrack, i, curPos, g.velocity, t, false);
                    g.rotation = BlendRot(_goreTrack, i, g.rotation, t);
                    _drawnGorePos[i] = g.position;
                    _drawnGoreRot[i] = g.rotation;
                    _touchedGore[i] = true;
                }
            }

            if (Main.dust != null)
            {
                for (int i = 0; i < Main.maxDust; i++)
                {
                    _touchedDust[i] = false;
                    Dust d = Main.dust[i];
                    if (d == null || !d.active) { _dustTrack.Drop(i); continue; }

                    Vector2 curPos = d.position;
                    if (tickRan) _dustTrack.Sample(i, curPos, d.rotation, 0f, continuous);

                    _origDustPos[i] = curPos;
                    _origDustRot[i] = d.rotation;
                    d.position = Blend(_dustTrack, i, curPos, d.velocity, t, false);
                    d.rotation = BlendRot(_dustTrack, i, d.rotation, t);
                    _drawnDustPos[i] = d.position;
                    _drawnDustRot[i] = d.rotation;
                    _touchedDust[i] = true;
                }
            }

            _didSave = true;
        }

        // Undo everything PreDraw did, but never clobber a write the game itself made
        // while drawing. That matters because several teleports are triggered from
        // inside DoDraw, not from the update loop:
        //   pylons            TeleportPylonsMapLayer.Draw -> RequestTeleportation
        //   potion of return  ReturnGatePlayerRenderer.DrawReturnGateInWorld
        //   respawn button    Main.DrawInventory -> DrawPVPIcons -> Player.Spawn
        // Blindly restoring the pre-draw position silently reverted all of them.
        //
        // A slot the game moved mid-draw also gets dropped from its track, so the
        // next tick starts a fresh sample pair instead of interpolating across the
        // jump.
        //
        // Deliberately no FrameSkipMode / gameMenu check here: either can flip during
        // DoDraw (both are toggled from draw-side UI) and skipping the restore would
        // leave entities permanently offset.
        public static void PostDraw()
        {
            if (!_didSave) return;
            _didSave = false;

            if (Main.player != null)
            {
                for (int i = 0; i < Main.maxPlayers; i++)
                {
                    if (!_touchedPlayer[i]) continue;
                    _touchedPlayer[i] = false;
                    Player p = Main.player[i];
                    if (p == null) continue;
                    if (p.position == _drawnPlayerPos[i])
                    {
                        p.position = _origPlayerPos[i];
                        _prevFramePlayerPos[i] = _origPlayerPos[i];
                    }
                    else
                    {
                        // Moved mid-draw: keep the new position and forget the pair.
                        _prevFramePlayerPos[i] = p.position;
                        _playerTrack.Drop(i);
                        _swingTrack.Drop(i);
                    }
                    if (p.gfxOffY == _drawnPlayerOffY[i]) p.gfxOffY = _origPlayerOffY[i];
                    if (p.itemRotation == _drawnPlayerItemRot[i]) p.itemRotation = _origPlayerItemRot[i];
                    if (p.itemLocation == _drawnPlayerItemLoc[i]) p.itemLocation = _origPlayerItemLoc[i];
                }
            }

            if (Main.npc != null)
            {
                for (int i = 0; i < Main.maxNPCs; i++)
                {
                    if (!_touchedNpc[i]) continue;
                    _touchedNpc[i] = false;
                    NPC n = Main.npc[i];
                    if (n == null) continue;
                    if (n.position == _drawnNpcPos[i]) n.position = _origNpcPos[i];
                    else _npcTrack.Drop(i);
                    if (n.rotation == _drawnNpcRot[i]) n.rotation = _origNpcRot[i];
                    if (n.gfxOffY  == _drawnNpcOffY[i]) n.gfxOffY  = _origNpcOffY[i];
                    _prevFrameNpcPos[i] = n.position;
                }
            }

            if (Main.projectile != null)
            {
                for (int i = 0; i < Main.maxProjectiles; i++)
                {
                    if (!_touchedProj[i]) continue;
                    _touchedProj[i] = false;
                    Projectile pr = Main.projectile[i];
                    if (pr == null) continue;
                    if (pr.position == _drawnProjPos[i]) pr.position = _origProjPos[i];
                    else _projTrack.Drop(i);
                    if (pr.rotation == _drawnProjRot[i]) pr.rotation = _origProjRot[i];
                    if (pr.gfxOffY  == _drawnProjOffY[i]) pr.gfxOffY  = _origProjOffY[i];
                    _prevFrameProjPos[i] = pr.position;
                }
            }

            if (Main.item != null)
            {
                for (int i = 0; i < Main.maxItems; i++)
                {
                    if (!_touchedItem[i]) continue;
                    _touchedItem[i] = false;
                    WorldItem it = Main.item[i];
                    if (it == null) continue;
                    if (it.position == _drawnItemPos[i]) it.position = _origItemPos[i];
                    else _itemTrack.Drop(i);
                }
            }

            if (Main.gore != null)
            {
                for (int i = 0; i < Main.maxGore; i++)
                {
                    if (!_touchedGore[i]) continue;
                    _touchedGore[i] = false;
                    Gore g = Main.gore[i];
                    if (g == null) continue;
                    if (g.position == _drawnGorePos[i]) g.position = _origGorePos[i];
                    else _goreTrack.Drop(i);
                    if (g.rotation == _drawnGoreRot[i]) g.rotation = _origGoreRot[i];
                }
            }

            if (Main.dust != null)
            {
                for (int i = 0; i < Main.maxDust; i++)
                {
                    if (!_touchedDust[i]) continue;
                    _touchedDust[i] = false;
                    Dust d = Main.dust[i];
                    if (d == null) continue;
                    if (d.position == _drawnDustPos[i]) d.position = _origDustPos[i];
                    else _dustTrack.Drop(i);
                    if (d.rotation == _drawnDustRot[i]) d.rotation = _origDustRot[i];
                }
            }
        }
    }
}
