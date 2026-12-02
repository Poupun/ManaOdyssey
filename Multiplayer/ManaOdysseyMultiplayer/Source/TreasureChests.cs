using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using IsekaiDungeons;
using RimworldMultiplayer.Api;
using RimWorld;
using Verse;
using Verse.Sound;

namespace ManaOdysseyMultiplayer;

/// <summary>
/// Isekai Dungeons' treasure chests. Opening one is a job, so its last toil (TreasureChest.BeginOpening) runs in the
/// host's tick, and that is where the reel window was opened: on the host's screen only, whoever opened the chest. The
/// prize is rolled when the window is made, and given when it is taken (or closed).
///
/// Now, in multiplayer, the host still makes the window (so the roll stays the host's) and keeps it. It opens it on
/// its own screen only when the host controls the opener, and sends the rolled reel to every player who controls
/// them, whose games show the same reel. The first of them to take it (or close it) sends that to the host, which
/// gives the prize; the reel then closes everywhere.
/// </summary>
static class TreasureChests
{
    const string Channel = "isekaidungeons.chest";

    static readonly FieldInfo StripField = AccessTools.Field(typeof(Window_TreasureReel), "strip");
    static readonly FieldInfo JitterField = AccessTools.Field(typeof(Window_TreasureReel), "jitter");
    static readonly FieldInfo ChestField = AccessTools.Field(typeof(Window_TreasureReel), "chest");
    static readonly FieldInfo OpenedField = AccessTools.Field(typeof(TreasureChest), "opened");
    static readonly MethodInfo DoAwardMethod = AccessTools.Method(typeof(Window_TreasureReel), "DoAward");

    // Host: chest ThingID -> the window holding its roll.
    static readonly Dictionary<string, Window_TreasureReel> pending = new Dictionary<string, Window_TreasureReel>();
    // Host: chest ThingID -> the players allowed to take it.
    static readonly Dictionary<string, List<int>> takers = new Dictionary<string, List<int>>();
    // Player: the reels shown here, which never give anything themselves.
    sealed class Shown { public string chest; public bool closedByHost; }
    static readonly ConditionalWeakTable<Window_TreasureReel, Shown> shown = new ConditionalWeakTable<Window_TreasureReel, Shown>();

    public static void Install()
    {
        if (!Multiplayer.Supports("RegisterPlayerHandler") || !Multiplayer.Supports("SendToPlayer"))
        {
            Log.Warning("[ManaOdysseyMultiplayer] Rimworld Multiplayer is too old to send chests; only the host will see them.");
            return;
        }
        Log.Message("[ManaOdysseyMultiplayer] sync Take: " + Multiplayer.RegisterSyncMethod(typeof(TreasureChests), nameof(Take)));
        Log.Message("[ManaOdysseyMultiplayer] chest channel: " + Multiplayer.RegisterPlayerHandler(Channel, Receive));
        var h = Startup.Harmony;
        h.Patch(AccessTools.Method(typeof(TreasureChest), nameof(TreasureChest.BeginOpening)), prefix: new HarmonyMethod(typeof(TreasureChests), nameof(BeforeOpening)));
        h.Patch(DoAwardMethod, prefix: new HarmonyMethod(typeof(TreasureChests), nameof(BeforeAward)), postfix: new HarmonyMethod(typeof(TreasureChests), nameof(AfterAward)));
        h.Patch(AccessTools.PropertyGetter(typeof(Window_TreasureReel), "Prize"), prefix: new HarmonyMethod(typeof(TreasureChests), nameof(BeforePrize)));
    }

    // -- Host ----------------------------------------------------------------------------------------------

    /// <summary>The same as Isekai Dungeons' own, except who sees the window.</summary>
    static bool BeforeOpening(TreasureChest __instance, Pawn opener)
    {
        if (!Startup.OnHostInSession || __instance.Destroyed) return true;
        OpenedField.SetValue(__instance, true);
        if (__instance.Spawned)
        {
            __instance.Map.mapDrawer.MapMeshDirty(__instance.Position, MapMeshFlagDefOf.Things);
            SoundDefOf.CryptosleepCasket_Eject.PlayOneShot(new TargetInfo(__instance.Position, __instance.Map));
        }

        var window = new Window_TreasureReel(__instance, opener);     // the roll
        pending[__instance.ThingID] = window;

        List<int> who = Controllers(opener);
        takers[__instance.ThingID] = who;
        if (who.Contains(0)) Find.WindowStack.Add(window);
        if (who.Any(slot => slot != 0))
        {
            var strip = (System.Collections.IList)StripField.GetValue(window);
            var entries = new List<string>();
            foreach (TreasurePool.Entry e in strip) entries.Add((e.def?.defName ?? "") + ":" + (int)e.rarity);
            Multiplayer.SendToAll(Channel, string.Join("|", "open", __instance.ThingID,
                string.Join(",", who), ((float)JitterField.GetValue(window)).ToString("R", CultureInfo.InvariantCulture),
                string.Join(";", entries)));
        }
        return false;
    }

    /// <summary>The players who control the opener: they are the ones who see and take the chest.</summary>
    static List<int> Controllers(Pawn opener)
    {
        var all = Multiplayer.Players.Where(p => !p.IsSpectator && p.Connected).Select(p => p.Slot).ToList();
        var allowed = all.Where(slot => opener == null || Multiplayer.CanControl(slot, opener)).ToList();
        // A host that cannot answer refuses everyone: then everyone sees it rather than no one.
        return allowed.Count > 0 ? allowed : all;
    }

    /// <summary>A player took (or closed) the reel: the host gives the prize.</summary>
    public static void Take(Thing chest)
    {
        if (chest == null || !pending.TryGetValue(chest.ThingID, out Window_TreasureReel window)) return;
        // Only a player who was shown this reel may take it.
        int by = Multiplayer.CurrentPlayer;
        if (by != 0 && takers.TryGetValue(chest.ThingID, out List<int> allowed) && !allowed.Contains(by)) return;
        // The host's own window for it, if open, goes too (PostClose awards, which is guarded to once).
        if (Find.WindowStack.IsOpen(window)) window.Close(false);
        else DoAwardMethod.Invoke(window, null);
    }

    static void AfterAward(Window_TreasureReel __instance)
    {
        if (!Startup.OnHostInSession || !(ChestField.GetValue(__instance) is TreasureChest chest)) return;
        if (!pending.Remove(chest.ThingID)) return;
        takers.Remove(chest.ThingID);
        Multiplayer.SendToAll(Channel, "close|" + chest.ThingID);
    }

    // -- Player --------------------------------------------------------------------------------------------

    static void Receive(string payload)
    {
        if (Multiplayer.IsHost) return;
        try
        {
            string[] p = payload.Split('|');
            if (p[0] == "close")
            {
                foreach (Window w in Find.WindowStack.Windows.ToList())
                    if (w is Window_TreasureReel reel && shown.TryGetValue(reel, out Shown s) && s.chest == p[1])
                    {
                        s.closedByHost = true;
                        reel.Close(false);
                    }
                return;
            }
            if (p[0] != "open") return;
            if (!p[2].Split(',').Contains(Multiplayer.LocalPlayer.ToString(CultureInfo.InvariantCulture))) return;
            TreasureChest chest = Find.Maps.SelectMany(m => m.listerThings.AllThings).OfType<TreasureChest>().FirstOrDefault(c => c.ThingID == p[1]);
            if (chest == null) return;

            var window = new Window_TreasureReel(chest, null);
            var strip = (System.Collections.IList)StripField.GetValue(window);
            strip.Clear();
            foreach (string e in p[4].Split(';'))
            {
                string[] kv = e.Split(':');
                strip.Add(new TreasurePool.Entry
                {
                    def = DefDatabase<ThingDef>.GetNamedSilentFail(kv[0]),
                    rarity = (TreasureRarity)byte.Parse(kv[1], CultureInfo.InvariantCulture),
                });
            }
            JitterField.SetValue(window, float.Parse(p[3], CultureInfo.InvariantCulture));
            shown.Add(window, new Shown { chest = p[1] });
            Find.WindowStack.Add(window);
        }
        catch (Exception e) { Log.ErrorOnce("[ManaOdysseyMultiplayer] chest not shown: " + e, 0x4d4f4103); }
    }

    /// <summary>A shown reel gives nothing here: taking (or closing) it asks the host, unless the host closed it.</summary>
    static bool BeforeAward(Window_TreasureReel __instance)
    {
        if (!shown.TryGetValue(__instance, out Shown s)) return true;
        if (s.closedByHost) return false;
        s.closedByHost = true;                                  // once
        if (ChestField.GetValue(__instance) is TreasureChest chest) Take(chest);
        return false;
    }

    /// <summary>A shown reel names the prize by its def: the real one (stuff, quality, runes) is made by the host.</summary>
    static bool BeforePrize(Window_TreasureReel __instance, ref Thing __result)
    {
        if (!shown.TryGetValue(__instance, out _)) return true;
        __result = null;
        return false;
    }
}
