using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using ManaOdyssey;
using ManaOdyssey.Vfx;
using ManaOdyssey.Vfx.Core;
using RimworldMultiplayer.Api;
using UnityEngine;
using Verse;

namespace ManaOdysseyMultiplayer;

/// <summary>
/// Mana Odyssey draws its spells with its own effects (MapComponent_Vfx), started from the world's ticks and never
/// saved. In multiplayer only the host ticks the world, so players never saw a spell.
///
/// The host now tells every player each effect it starts during a tick, and everything later done to it through its
/// handle (moved, turned, made to follow someone, re-aimed, released, stopped...). Effects that only answer the
/// host's own clicks (the circle while aiming) are started outside ticks and stay on the host's screen until the
/// order is given (<see cref="CompManaCast.Commit"/>): from then on they belong to the cast and are mirrored too.
///
/// What happens in one tick is sent as one message; several moves of one effect in that tick are sent as the last.
/// </summary>
static class VfxMirror
{
    const string Channel = "manaodyssey.vfx";
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // -- Reflection on Mana Odyssey's internals ------------------------------------------------------------
    static readonly FieldInfo HandleIdField = AccessTools.Field(typeof(VfxHandle), "id");
    static readonly FieldInfo HandleInstField = AccessTools.Field(typeof(VfxHandle), "instance");
    static readonly FieldInfo InstDef = AccessTools.Field(typeof(VfxInstance), "def");
    static readonly FieldInfo InstPos = AccessTools.Field(typeof(VfxInstance), "pos");
    static readonly FieldInfo InstState = AccessTools.Field(typeof(VfxInstance), "state");
    static readonly FieldInfo InstAttached = AccessTools.Field(typeof(VfxInstance), "attachedTo");
    static readonly FieldInfo InstStanding = AccessTools.Field(typeof(VfxInstance), "standing");
    static readonly FieldInfo InstOffset = AccessTools.Field(typeof(VfxInstance), "offset");
    static readonly FieldInfo InstUnpaused = AccessTools.Field(typeof(VfxInstance), "unpaused");
    static readonly FieldInfo PreparedField = AccessTools.Field(typeof(CompManaCast), "prepared");
    static readonly MethodInfo AddMethod = AccessTools.Method(typeof(MapComponent_Vfx), "Add");
    static readonly MethodInfo AttachMethod = AccessTools.Method(typeof(MapComponent_Vfx), "Attach");

    static int HandleId(VfxHandle h) => (int)HandleIdField.GetValue(h);
    static VfxInstance HandleInst(VfxHandle h) => (VfxInstance)HandleInstField.GetValue(h);

    /// <summary>The handle methods mirrored, and what to coalesce: a later call of the same method on the same effect
    /// within one batch replaces the earlier one.</summary>
    static readonly string[] Mirrored =
    {
        "SetPosition", "SetRotation", "Stand", "Follow", "SetOffset", "Span", "Retarget", "Tint", "Pace",
        "Quiet", "Silence", "RunWhilePaused", "Release", "ReleaseAt", "Stop", "Dismiss",
    };

    // -- Host state ----------------------------------------------------------------------------------------
    [ThreadStatic] static int ticking;
    /// <summary>Effects the players have a copy of, and the map each is on.</summary>
    sealed class MapBox { public int map; }
    static readonly ConditionalWeakTable<VfxInstance, MapBox> sent = new ConditionalWeakTable<VfxInstance, MapBox>();
    static readonly List<string> batch = new List<string>();
    static readonly Dictionary<string, int> batchIndex = new Dictionary<string, int>();

    // -- Player state --------------------------------------------------------------------------------------
    static bool applying;
    struct Copy { public VfxHandle handle; public float since; public bool loop; }
    static readonly Dictionary<long, Copy> copies = new Dictionary<long, Copy>();
    // A copy of a loop the host never says the end of (its thing despawned there) goes after this long.
    const float LoopLimit = 90f;

    public static void Install()
    {
        if (!Multiplayer.Supports("RegisterPlayerHandler") || !Multiplayer.Supports("SendToPlayer"))
        {
            Log.Warning("[ManaOdysseyMultiplayer] Rimworld Multiplayer is too old to send effects to players; spells will not show on players' games.");
            return;
        }
        Log.Message("[ManaOdysseyMultiplayer] effect channel: " + Multiplayer.RegisterPlayerHandler(Channel, Receive));
        var h = Startup.Harmony;
        h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)),
            prefix: new HarmonyMethod(typeof(VfxMirror), nameof(TickEnter)), finalizer: new HarmonyMethod(typeof(VfxMirror), nameof(TickLeave)));
        h.Patch(AddMethod, postfix: new HarmonyMethod(typeof(VfxMirror), nameof(AfterAdd)));
        h.Patch(AttachMethod, postfix: new HarmonyMethod(typeof(VfxMirror), nameof(AfterAttach)));
        h.Patch(AccessTools.Method(typeof(CompManaCast), nameof(CompManaCast.Commit)), prefix: new HarmonyMethod(typeof(VfxMirror), nameof(BeforeCommit)));
        var onHandle = new HarmonyMethod(typeof(VfxMirror), nameof(BeforeHandleCall));
        foreach (string m in Mirrored)
        {
            MethodInfo target = AccessTools.Method(typeof(VfxHandle), m);
            if (target == null) Log.Warning("[ManaOdysseyMultiplayer] VfxHandle." + m + " not found; it is not mirrored.");
            else h.Patch(target, prefix: onHandle);
        }
        h.Patch(AccessTools.Method(typeof(MapComponent_Vfx), nameof(MapComponent_Vfx.MapComponentUpdate)),
            postfix: new HarmonyMethod(typeof(VfxMirror), nameof(AfterUpdate)));
    }

    static void TickEnter() => ticking++;
    static Exception TickLeave(Exception __exception)
    {
        ticking--;
        if (ticking == 0) Flush();
        return __exception;
    }

    static bool Host => !applying && Startup.OnHostInSession;

    // -- Encoding ------------------------------------------------------------------------------------------
    static string F(double f) => f.ToString("R", Inv);
    static float P(string s) => float.Parse(s, Inv);
    static string V(Vector3 v) => F(v.x) + "," + F(v.z);
    static Vector3 PV(string s) { string[] a = s.Split(','); return new Vector3(P(a[0]), 0f, P(a[1])); }
    static string C(Color c) => F(c.r) + "," + F(c.g) + "," + F(c.b) + "," + F(c.a);
    static Color PC(string s) { string[] a = s.Split(','); return new Color(P(a[0]), P(a[1]), P(a[2]), P(a[3])); }

    static string Arg(object o) => o switch
    {
        null => "",
        Vector3 v => V(v),
        Color c => C(c),
        Thing t => t.ThingID,
        float f => F(f),
        double d => F(d),
        bool b => b ? "1" : "0",
        _ => Convert.ToString(o, Inv),
    };

    // -- Host ----------------------------------------------------------------------------------------------

    static void AfterAdd(MapComponent_Vfx __instance, VfxHandle __result)
    {
        if (ticking > 0 && Host && __result.Alive) Announce(__instance.map, __result);
    }

    static void AfterAttach(MapComponent_Vfx __instance, VfxHandle handle, Thing thing)
    {
        if (!Host || thing == null || !handle.Alive) return;
        VfxInstance inst = HandleInst(handle);
        if (inst != null && sent.TryGetValue(inst, out MapBox box))
        {
            string head = $"C|{box.map}|{HandleId(handle)}|Follow";
            Queue(head, head + "|" + thing.ThingID);
        }
    }

    /// <summary>The host gave the order: the circle it was aiming with is the cast's now, so the players get it too.</summary>
    static void BeforeCommit(CompManaCast __instance)
    {
        if (!Host || !(__instance.parent is Pawn pawn) || !pawn.Spawned) return;
        var circle = (VfxHandle)PreparedField.GetValue(__instance);
        if (!circle.Alive || sent.TryGetValue(HandleInst(circle), out _)) return;
        Announce(pawn.Map, circle);
        if (ticking == 0) Flush();
    }

    /// <summary>Sends an effect as it is now: what it is, where, turned how, following whom.</summary>
    static void Announce(Map map, VfxHandle handle)
    {
        try
        {
            VfxInstance inst = HandleInst(handle);
            var def = (VfxDef)InstDef.GetValue(inst);
            if (def == null || map == null) return;
            var st = (VfxInstanceState)InstState.GetValue(inst);
            var pos = (Vector3)InstPos.GetValue(inst);
            int id = HandleId(handle);
            sent.Remove(inst);
            sent.Add(inst, new MapBox { map = map.uniqueID });
            Queue(null, string.Join("|", "A", map.uniqueID.ToString(Inv), id.ToString(Inv), def.defName, V(pos), F(st.rot), F(st.scale),
                F(st.travelX) + "," + F(st.travelY), F(st.travelTime), st.seed.ToString(Inv), st.level.ToString(Inv),
                F(st.bendX) + "," + F(st.bendY)));
            // What may already have been done to it (a circle held out in front of its caster, following them).
            string head = $"{map.uniqueID}|{id}";
            if (InstAttached.GetValue(inst) is Thing on) Queue(null, $"C|{head}|Follow|{on.ThingID}");
            var offset = (Vector3)InstOffset.GetValue(inst);
            if (offset != Vector3.zero) Queue(null, $"C|{head}|SetOffset|{V(offset)}");
            if ((bool)InstStanding.GetValue(inst)) Queue(null, $"C|{head}|Stand|{F(st.rot)}");
            if ((bool)InstUnpaused.GetValue(inst)) Queue(null, $"C|{head}|RunWhilePaused|1");
        }
        catch (Exception e) { Log.ErrorOnce("[ManaOdysseyMultiplayer] effect not sent: " + e, 0x4d4f4101); }
    }

    static void BeforeHandleCall(ref VfxHandle __instance, MethodBase __originalMethod, object[] __args)
    {
        if (!Host || !__instance.Alive) return;
        VfxInstance inst = HandleInst(__instance);
        if (inst == null || !sent.TryGetValue(inst, out MapBox box)) return;
        string head = $"C|{box.map}|{HandleId(__instance)}|{__originalMethod.Name}";
        var line = new StringBuilder(head);
        foreach (object a in __args) line.Append('|').Append(Arg(a));
        Queue(head, line.ToString());
        if (ticking == 0) Flush();      // called from the host's click (Commit), not from a tick
    }

    static void Queue(string coalesceKey, string line)
    {
        if (coalesceKey != null && batchIndex.TryGetValue(coalesceKey, out int at)) { batch[at] = line; return; }
        if (coalesceKey != null) batchIndex[coalesceKey] = batch.Count;
        batch.Add(line);
    }

    static void Flush()
    {
        if (batch.Count == 0) return;
        string payload = string.Join("\n", batch);
        batch.Clear();
        batchIndex.Clear();
        if (Startup.OnHostInSession) Multiplayer.SendToAll(Channel, payload);
    }

    // -- Player --------------------------------------------------------------------------------------------

    static void Receive(string payload)
    {
        if (Multiplayer.IsHost) return;
        applying = true;
        try
        {
            foreach (string line in payload.Split('\n'))
            {
                try { Apply(line.Split('|')); }
                catch (Exception e) { Log.ErrorOnce("[ManaOdysseyMultiplayer] effect not shown: " + e, 0x4d4f4102); }
            }
        }
        finally { applying = false; }
    }

    static void Apply(string[] p)
    {
        int mapId = int.Parse(p[1], Inv), id = int.Parse(p[2], Inv);
        long key = ((long)mapId << 32) | (uint)id;
        Map map = Find.Maps?.FirstOrDefault(m => m.uniqueID == mapId);
        MapComponent_Vfx comp = map?.GetComponent<MapComponent_Vfx>();
        if (comp == null) return;
        if (p[0] == "A")
        {
            VfxDef def = DefDatabase<VfxDef>.GetNamedSilentFail(p[3]);
            if (def == null) return;
            var handle = (VfxHandle)AddMethod.Invoke(comp, new object[] { def, PV(p[4]), P(p[5]), P(p[6]), PV(p[7]), P(p[8]),
                uint.Parse(p[9], Inv), int.Parse(p[10], Inv), PV(p[11]) });
            if (handle.Alive) copies[key] = new Copy { handle = handle, since = Time.realtimeSinceStartup, loop = def.Comp?.hasLoop == true };
            return;
        }
        if (!copies.TryGetValue(key, out Copy c)) return;
        // Called through reflection: Mana Odyssey was built against other Unity reference assemblies, so its
        // Vector3/Color overloads cannot be bound at compile time here; at run time they are the same types.
        MethodInfo m = AccessTools.Method(typeof(VfxHandle), p[3]);
        if (m == null) return;
        ParameterInfo[] ps = m.GetParameters();
        var args = new object[ps.Length];
        for (int i = 0; i < ps.Length; i++)
        {
            string s = p.Length > 4 + i ? p[4 + i] : null;
            Type t = ps[i].ParameterType;
            if (s == null) { args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null; continue; }
            if (t == typeof(Vector3)) args[i] = PV(s);
            else if (t == typeof(Color)) args[i] = PC(s);
            else if (t == typeof(float)) args[i] = P(s);
            else if (t == typeof(double)) args[i] = double.Parse(s, Inv);
            else if (t == typeof(bool)) args[i] = s == "1";
            else if (typeof(Thing).IsAssignableFrom(t)) { args[i] = FindThing(map, s); if (args[i] == null) return; }
            else return;
        }
        object boxed = c.handle;                 // a struct: call on the boxed copy (it only holds a reference)
        m.Invoke(boxed, args);
        if (p[3] == "Stop" || p[3] == "Dismiss") copies.Remove(key);
    }

    static Thing FindThing(Map map, string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        return map.mapPawns.AllPawnsSpawned.FirstOrDefault(t => t.ThingID == id)
               ?? map.listerThings.AllThings.FirstOrDefault(t => t.ThingID == id);
    }

    static float lastPrune;

    static void AfterUpdate()
    {
        // Host: anything done outside a tick and not sent yet.
        if (batch.Count > 0 && ticking == 0) Flush();
        // Player: forget copies that ended, and end loops the host never said the end of.
        if (copies.Count == 0 || Time.realtimeSinceStartup - lastPrune < 2f) return;
        lastPrune = Time.realtimeSinceStartup;
        foreach (long k in copies.Keys.ToList())
        {
            Copy c = copies[k];
            if (c.handle.Over) copies.Remove(k);
            else if (c.loop && lastPrune - c.since > LoopLimit) { c.handle.Dismiss(); copies.Remove(k); }
            else if (!c.loop && lastPrune - c.since > LoopLimit * 2) copies.Remove(k);
        }
    }
}
