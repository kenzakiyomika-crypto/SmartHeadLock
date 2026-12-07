using System;
using System.IO;
using GTA;
using GTA.Math;
using GTA.Native;
using LemonUI;
using LemonUI.Menus;

// SmartHeadLock v2 - Story Mode aim assist (ScriptHookVDotNet3, .NET 8 host) with in-game LemonUI menu
public class SmartHeadLock : Script
{
    // ---- settings ----
    private Control aimControl = Control.Aim;
    private Control menuHold = Control.CharacterWheel;
    private Control menuPress = Control.Phone;
    private bool enabled = true, targetSwitching = false;
    private bool visibilityCheck = true, preciseOcclusion = true, humansOnly = true;
    private float maxDistance = 60f, fov = 15f, switchMargin = 8f;
    private float lockSpeed = 360f;                 // deg/sec, 0 = instant
    private bool headOnFoot = true, headInVehicle = false;

    private const int BoneHead = 31086;             // SKEL_Head
    private const int BoneSpine = 24818;            // SKEL_Spine3 (chest)

    // ---- state ----
    private Ped current;
    private int nextScanTime;
    private const int ScanIntervalMs = 100;
    private string iniPath;

    // ---- menu ----
    private readonly ObjectPool pool = new ObjectPool();
    private NativeMenu menu;
    private bool menuBuilt;

    private static readonly float[] DistOpts = { 20f, 40f, 60f, 100f, 150f, 200f, 300f };
    private static readonly float[] FovOpts = { 2f, 5f, 10f, 15f, 25f, 35f, 45f };
    private static readonly float[] SpeedOpts = { 0f, 90f, 180f, 360f, 720f, 1440f };
    private static readonly string[] SpeedLabels = { "Instant", "90 deg/s", "180 deg/s", "360 deg/s", "720 deg/s", "1440 deg/s" };
    private static readonly string[] BoneLabels = { "Head", "Spine" };

    public SmartHeadLock()
    {
        try { iniPath = Path.ChangeExtension(Filename, ".ini"); } catch (Exception) { iniPath = null; }
        if (string.IsNullOrEmpty(iniPath)) iniPath = Path.Combine("scripts", "SmartHeadLock.ini");
        LoadConfig();
        Tick += OnTick;
        Aborted += delegate { current = null; };
    }

    // =============== config ===============
    private static T Parse<T>(string s, T def) where T : struct
    {
        T v;
        return Enum.TryParse<T>(s, true, out v) ? v : def;
    }

    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(iniPath)) return;
            ScriptSettings s = ScriptSettings.Load(iniPath);
            aimControl = Parse(s.GetValue<string>("General", "AimActivationKey", "Aim"), Control.Aim);
            menuHold = Parse(s.GetValue<string>("General", "MenuHoldControl", "CharacterWheel"), Control.CharacterWheel);
            menuPress = Parse(s.GetValue<string>("General", "MenuPressControl", "Phone"), Control.Phone);
            enabled = s.GetValue<bool>("General", "Enabled", true);
            maxDistance = s.GetValue<float>("Targeting", "MaxLockDistance", 60f);
            fov = s.GetValue<float>("Targeting", "FOV", 15f);
            visibilityCheck = s.GetValue<bool>("Targeting", "VisibilityCheck", true);
            preciseOcclusion = s.GetValue<bool>("Targeting", "PreciseOcclusion", true);
            humansOnly = s.GetValue<bool>("Targeting", "HumansOnly", true);
            targetSwitching = s.GetValue<bool>("Targeting", "TargetSwitching", false);
            switchMargin = s.GetValue<float>("Targeting", "SwitchMarginDegrees", 8f);
            headOnFoot = !string.Equals(s.GetValue<string>("Aim", "BoneOnFoot", "Head"), "Spine", StringComparison.OrdinalIgnoreCase);
            headInVehicle = string.Equals(s.GetValue<string>("Aim", "BoneInVehicle", "Spine"), "Head", StringComparison.OrdinalIgnoreCase);
            lockSpeed = Math.Max(0f, s.GetValue<float>("Aim", "LockSpeed", 360f));
        }
        catch (Exception) { /* keep defaults */ }
    }

    private void SaveConfig()
    {
        try
        {
            ScriptSettings s = ScriptSettings.Load(iniPath);
            s.SetValue<string>("General", "AimActivationKey", aimControl.ToString());
            s.SetValue<string>("General", "MenuHoldControl", menuHold.ToString());
            s.SetValue<string>("General", "MenuPressControl", menuPress.ToString());
            s.SetValue<bool>("General", "Enabled", enabled);
            s.SetValue<float>("Targeting", "MaxLockDistance", maxDistance);
            s.SetValue<float>("Targeting", "FOV", fov);
            s.SetValue<bool>("Targeting", "VisibilityCheck", visibilityCheck);
            s.SetValue<bool>("Targeting", "PreciseOcclusion", preciseOcclusion);
            s.SetValue<bool>("Targeting", "HumansOnly", humansOnly);
            s.SetValue<bool>("Targeting", "TargetSwitching", targetSwitching);
            s.SetValue<float>("Targeting", "SwitchMarginDegrees", switchMargin);
            s.SetValue<string>("Aim", "BoneOnFoot", headOnFoot ? "Head" : "Spine");
            s.SetValue<string>("Aim", "BoneInVehicle", headInVehicle ? "Head" : "Spine");
            s.SetValue<float>("Aim", "LockSpeed", lockSpeed);
            s.Save();
        }
        catch (Exception) { /* menu still works for this session */ }
    }

    // =============== menu ===============
    private static int NearestIndex(float[] opts, float v)
    {
        int best = 0; float bd = float.MaxValue;
        for (int i = 0; i < opts.Length; i++)
        {
            float d = Math.Abs(opts[i] - v);
            if (d < bd) { bd = d; best = i; }
        }
        return best;
    }

    private static string[] ToLabels(float[] opts, string suffix)
    {
        string[] r = new string[opts.Length];
        for (int i = 0; i < opts.Length; i++) r[i] = opts[i].ToString("0") + suffix;
        return r;
    }

    private NativeListItem<string> MakeList(string title, string[] labels, int sel)
    {
        NativeListItem<string> it = new NativeListItem<string>(title, labels);
        it.SelectedIndex = sel;
        return it;
    }

    private NativeCheckboxItem MakeCheck(string title, bool value, Action<bool> set)
    {
        NativeCheckboxItem c = new NativeCheckboxItem(title, value);
        c.CheckboxChanged += delegate { set(c.Checked); SaveConfig(); };
        return c;
    }

    private void BuildMenu()
    {
        menuBuilt = true;
        menu = new NativeMenu("Smart Head-Lock", "Aim assist (Story Mode)");
        pool.Add(menu);

        menu.Add(MakeCheck("Mod Enabled", enabled, delegate (bool v) { enabled = v; current = null; }));

        NativeListItem<string> dist = MakeList("Max Lock Distance", ToLabels(DistOpts, " m"), NearestIndex(DistOpts, maxDistance));
        dist.ItemChanged += delegate { maxDistance = DistOpts[dist.SelectedIndex]; SaveConfig(); };
        menu.Add(dist);

        NativeListItem<string> fovItem = MakeList("Lock-on Angle (FOV)", ToLabels(FovOpts, " deg"), NearestIndex(FovOpts, fov));
        fovItem.ItemChanged += delegate { fov = FovOpts[fovItem.SelectedIndex]; SaveConfig(); };
        menu.Add(fovItem);

        NativeListItem<string> speed = MakeList("Lock Speed", SpeedLabels, NearestIndex(SpeedOpts, lockSpeed));
        speed.ItemChanged += delegate { lockSpeed = SpeedOpts[speed.SelectedIndex]; SaveConfig(); };
        menu.Add(speed);

        NativeListItem<string> bFoot = MakeList("Target Bone (On Foot)", BoneLabels, headOnFoot ? 0 : 1);
        bFoot.ItemChanged += delegate { headOnFoot = bFoot.SelectedIndex == 0; SaveConfig(); };
        menu.Add(bFoot);

        NativeListItem<string> bVeh = MakeList("Target Bone (In Vehicle)", BoneLabels, headInVehicle ? 0 : 1);
        bVeh.ItemChanged += delegate { headInVehicle = bVeh.SelectedIndex == 0; SaveConfig(); };
        menu.Add(bVeh);

        menu.Add(MakeCheck("Visibility Check", visibilityCheck, delegate (bool v) { visibilityCheck = v; }));
        menu.Add(MakeCheck("Precise Occlusion", preciseOcclusion, delegate (bool v) { preciseOcclusion = v; }));
        menu.Add(MakeCheck("Humans Only", humansOnly, delegate (bool v) { humansOnly = v; current = null; }));
        menu.Add(MakeCheck("Target Switching", targetSwitching, delegate (bool v) { targetSwitching = v; }));
    }

    private void HandleMenuToggle()
    {
        if (!Function.Call<bool>(Hash.IS_DISABLED_CONTROL_PRESSED, 0, (int)menuHold)) return;
        Function.Call(Hash.DISABLE_CONTROL_ACTION, 0, (int)menuPress, true); // keep phone from opening
        if (Function.Call<bool>(Hash.IS_DISABLED_CONTROL_JUST_PRESSED, 0, (int)menuPress))
        {
            if (!menuBuilt) BuildMenu();
            menu.Visible = !menu.Visible;
        }
    }

    // =============== main loop ===============
    private void OnTick(object sender, EventArgs e)
    {
        try
        {
            HandleMenuToggle();
            pool.Process();
            Update();
        }
        catch (Exception) { current = null; }
    }

    private void Update()
    {
        if (!enabled) return;
        if (menuBuilt && menu.Visible) { current = null; return; }
        if (Function.Call<bool>(Hash.NETWORK_IS_SESSION_STARTED)) { current = null; return; } // Story Mode only

        Ped me = Game.Player.Character;
        if (me == null || !me.Exists() || me.IsDead) { current = null; return; }

        Weapon w = me.Weapons.Current;
        if (!Game.IsControlPressed(aimControl) || w == null || w.Hash == WeaponHash.Unarmed)
        {
            current = null; // release immediately
            return;
        }

        Vector3 camPos = GameplayCamera.Position;
        Vector3 camRot = GameplayCamera.Rotation;

        if (current != null && !IsValid(me, current, camPos, camRot, true)) current = null;

        if (Game.GameTime >= nextScanTime && (current == null || targetSwitching))
        {
            nextScanTime = Game.GameTime + ScanIntervalMs;
            Ped best = FindBest(me, camPos, camRot);
            if (best != null)
            {
                if (current == null) current = best;
                else if (best.Handle != current.Handle &&
                         AngleTo(camPos, camRot, Aimpoint(me, best)) + switchMargin <
                         AngleTo(camPos, camRot, Aimpoint(me, current)))
                    current = best;
            }
        }

        if (current != null) TrackAim(me, camPos, Aimpoint(me, current));
    }

    private Vector3 Aimpoint(Ped me, Ped ped)
    {
        bool head = me.IsInVehicle() ? headInVehicle : headOnFoot;
        Vector3 p = Function.Call<Vector3>(Hash.GET_PED_BONE_COORDS, ped.Handle, head ? BoneHead : BoneSpine, 0f, 0f, 0f);
        if (p == Vector3.Zero) p = ped.Position + new Vector3(0f, 0f, head ? 0.65f : 0.3f);
        return p;
    }

    // Synchronous line probe against world/vehicles/objects/foliage from the player's head to the target point.
    private bool IsBlocked(Ped me, Vector3 target)
    {
        Vector3 from = Function.Call<Vector3>(Hash.GET_PED_BONE_COORDS, me.Handle, BoneHead, 0f, 0f, 0f);
        int ignore = me.IsInVehicle() ? me.CurrentVehicle.Handle : me.Handle;
        int handle = Function.Call<int>(Hash.START_EXPENSIVE_SYNCHRONOUS_SHAPE_TEST_LOS_PROBE,
            from.X, from.Y, from.Z, target.X, target.Y, target.Z, 1 | 2 | 16 | 256, ignore, 7);
        OutputArgument hit = new OutputArgument();
        OutputArgument endCoords = new OutputArgument();
        OutputArgument normal = new OutputArgument();
        OutputArgument entity = new OutputArgument();
        Function.Call<int>(Hash.GET_SHAPE_TEST_RESULT, handle, hit, endCoords, normal, entity);
        return hit.GetResult<bool>();
    }

    private bool IsValid(Ped me, Ped p, Vector3 camPos, Vector3 camRot, bool keepRange)
    {
        if (p == null || !p.Exists()) return false;
        if (p.Handle == me.Handle) return false;
        if (p.IsDead || p.Health <= 0) return false;
        if (Function.Call<bool>(Hash.IS_PED_DEAD_OR_DYING, p.Handle, true)) return false;
        if (humansOnly && !p.IsHuman) return false;
        if (me.Position.DistanceTo(p.Position) > (keepRange ? maxDistance * 1.1f : maxDistance)) return false;
        Vector3 aim = Aimpoint(me, p);
        if (AngleTo(camPos, camRot, aim) > (keepRange ? fov * 1.5f : fov)) return false;
        if (visibilityCheck)
        {
            if (!Function.Call<bool>(Hash.HAS_ENTITY_CLEAR_LOS_TO_ENTITY, me.Handle, p.Handle, 17)) return false;
            if (preciseOcclusion && IsBlocked(me, aim)) return false;
        }
        return true;
    }

    private Ped FindBest(Ped me, Vector3 camPos, Vector3 camRot)
    {
        Ped best = null;
        float bestAngle = float.MaxValue;
        Ped[] peds = World.GetNearbyPeds(me, maxDistance);
        for (int i = 0; i < peds.Length; i++)
        {
            Ped p = peds[i];
            if (!IsValid(me, p, camPos, camRot, false)) continue;
            float a = AngleTo(camPos, camRot, Aimpoint(me, p));
            if (a < bestAngle) { bestAngle = a; best = p; }
        }
        return best;
    }

    private static float AngleTo(Vector3 camPos, Vector3 camRot, Vector3 point)
    {
        Vector3 fwd = RotToDir(camRot);
        Vector3 dir = point - camPos;
        float len = dir.Length();
        if (len < 0.001f) return 0f;
        dir = dir / len;
        float dot = Clamp(fwd.X * dir.X + fwd.Y * dir.Y + fwd.Z * dir.Z, -1f, 1f);
        return (float)(Math.Acos(dot) * 180.0 / Math.PI);
    }

    private static Vector3 RotToDir(Vector3 rot)
    {
        double z = rot.Z * Math.PI / 180.0, x = rot.X * Math.PI / 180.0;
        double cx = Math.Abs(Math.Cos(x));
        return new Vector3((float)(-Math.Sin(z) * cx), (float)(Math.Cos(z) * cx), (float)Math.Sin(x));
    }

    private void TrackAim(Ped me, Vector3 camPos, Vector3 target)
    {
        Vector3 d = target - camPos;
        float horiz = (float)Math.Sqrt(d.X * d.X + d.Y * d.Y);
        float desiredHeading = (float)(Math.Atan2(-d.X, d.Y) * 180.0 / Math.PI);
        float desiredPitch = (float)(Math.Atan2(d.Z, horiz) * 180.0 / Math.PI);

        Entity basis = me.IsInVehicle() ? (Entity)me.CurrentVehicle : me;
        float desiredRelH = Wrap180(desiredHeading - basis.Heading);

        float curH = GameplayCamera.RelativeHeading;
        float curP = GameplayCamera.RelativePitch;
        float dh = Wrap180(desiredRelH - curH);
        float dp = desiredPitch - curP;

        if (Math.Abs(dh) < 0.03f && Math.Abs(dp) < 0.03f) return; // deadzone: no jitter

        float newH, newP;
        if (lockSpeed <= 0f)
        {
            newH = curH + dh; newP = curP + dp;
        }
        else
        {
            float step = lockSpeed * Game.LastFrameTime; // degrees this frame
            newH = curH + Clamp(dh, -step, step);
            newP = curP + Clamp(dp, -step, step);
        }
        Function.Call(Hash.SET_GAMEPLAY_CAM_RELATIVE_HEADING, newH);
        Function.Call(Hash.SET_GAMEPLAY_CAM_RELATIVE_PITCH, newP, 1f);
    }

    private static float Wrap180(float a)
    {
        while (a > 180f) a -= 360f;
        while (a < -180f) a += 360f;
        return a;
    }

    private static float Clamp(float v, float lo, float hi) { return v < lo ? lo : (v > hi ? hi : v); }
}
