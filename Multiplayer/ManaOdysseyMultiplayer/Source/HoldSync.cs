using System.Reflection;
using HarmonyLib;
using ManaOdyssey;
using RimworldMultiplayer.Api;
using RimWorld;
using Verse;

namespace ManaOdysseyMultiplayer;

/// <summary>
/// A HELD spell (a channel) is a SpellRun kept in CompManaCast.current, which is never saved: on a player's game it
/// does not exist, so the player had no button to stop it and the spell's button could not steer it. The host now
/// tells the players which pawns are holding which spell; players get the Stop button and steering, and both go back
/// to the host as orders.
/// </summary>
static class HoldSync
{
    const string Channel = "manaodyssey.hold";
    const int Every = 15;           // ticks between the host's looks
    const int Resend = 240;         // ticks between full re-sends while anything is held (a player who just joined)

    static readonly MethodInfo PickMethod = AccessTools.Method(typeof(ManaAim), "Pick");

    // Host: what was last sent.
    static string last = "";
    static int lastSentTick = -99999;
    // Player: pawn ThingID -> the spell they hold.
    static readonly Dictionary<string, SpellDef> held = new Dictionary<string, SpellDef>();

    public static void Install()
    {
        if (!Multiplayer.Supports("RegisterPlayerHandler") || !Multiplayer.Supports("SendToPlayer"))
        {
            Log.Warning("[ManaOdysseyMultiplayer] Rimworld Multiplayer is too old to send held spells; players cannot stop or steer them.");
            return;
        }
        Log.Message("[ManaOdysseyMultiplayer] hold channel: " + Multiplayer.RegisterPlayerHandler(Channel, Receive));
        var h = Startup.Harmony;
        h.Patch(AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick)), postfix: new HarmonyMethod(typeof(HoldSync), nameof(AfterTick)));
        h.Patch(AccessTools.Method(typeof(CompManaCast), nameof(CompManaCast.CompGetGizmosExtra)), postfix: new HarmonyMethod(typeof(HoldSync), nameof(Gizmos)));
        h.Patch(AccessTools.Method(typeof(ManaAim), nameof(ManaAim.Begin)), prefix: new HarmonyMethod(typeof(HoldSync), nameof(BeforeBegin)));
    }

    // -- Host ----------------------------------------------------------------------------------------------

    static void AfterTick()
    {
        if (!Startup.OnHostInSession) return;
        int now = Find.TickManager.TicksGame;
        if (now % Every != 0) return;
        var parts = new List<string>();
        foreach (Map map in Find.Maps)
            foreach (Pawn p in map.mapPawns.AllPawnsSpawned)
            {
                SpellRun run = p.TryGetComp<CompManaCast>()?.current;
                if (run != null && run.holding && run.spell != null) parts.Add(p.ThingID + "=" + run.spell.defName);
            }
        parts.Sort(StringComparer.Ordinal);
        string state = string.Join(";", parts);
        if (state == last && (state.Length == 0 || now - lastSentTick < Resend)) return;
        last = state;
        lastSentTick = now;
        Multiplayer.SendToAll(Channel, state);
    }

    // -- Player --------------------------------------------------------------------------------------------

    static void Receive(string payload)
    {
        if (Multiplayer.IsHost) return;
        held.Clear();
        if (string.IsNullOrEmpty(payload)) return;
        foreach (string part in payload.Split(';'))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            SpellDef spell = DefDatabase<SpellDef>.GetNamedSilentFail(part.Substring(eq + 1));
            if (spell != null) held[part.Substring(0, eq)] = spell;
        }
    }

    static SpellDef HeldBy(Pawn p) => p != null && held.TryGetValue(p.ThingID, out SpellDef s) ? s : null;

    static IEnumerable<Gizmo> Gizmos(IEnumerable<Gizmo> __result, CompManaCast __instance)
    {
        foreach (Gizmo g in __result) yield return g;
        if (!Startup.OnPlayer || !(__instance.parent is Pawn pawn) || pawn.Faction != Faction.OfPlayer) yield break;
        SpellDef spell = HeldBy(pawn);
        if (spell == null) yield break;
        yield return new Command_Action
        {
            defaultLabel = "MO_Cast_Stop".Translate(spell.LabelCap.Named("SPELL")),
            defaultDesc = "MO_Cast_StopDesc".Translate(),
            icon = TexCommand.ClearPrioritizedWork,
            action = () => { Orders.StopHold(pawn); held.Remove(pawn.ThingID); },
        };
    }

    /// <summary>On a player's game, the button of a held spell that can be steered steers it, as on the host.</summary>
    static bool BeforeBegin(Pawn pawn, SpellDef spell)
    {
        if (!Startup.OnPlayer || spell?.cast == null || !spell.cast.steer || HeldBy(pawn) != spell) return true;
        SpellContext ctx = ManaCastUtility.ContextFor(pawn, spell);
        Action<LocalTargetInfo> chosen = t =>
        {
            Orders.Split(t, out Thing thing, out int x, out int z);
            Orders.Steer(pawn, thing, x, z);
        };
        PickMethod.Invoke(null, new object[] { ctx, chosen, false });
        return false;
    }
}
