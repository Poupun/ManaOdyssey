using System.Reflection;
using HarmonyLib;
using ManaOdyssey;
using ManaOdyssey.Core;
using RimworldMultiplayer.Api;
using Verse;
using Verse.AI;

namespace ManaOdysseyMultiplayer;

/// <summary>
/// The world-changing things Mana Odyssey's UI does, as sync methods with arguments Rimworld Multiplayer can
/// send. Called on a player's game they go to the host, which runs them with its own pawns. Mana Odyssey keeps
/// a spell order's details (SpellContext) in an unsaved dictionary next to the job, so a plain job order from a
/// player arrives on the host without its spell and is dropped: that is why players could not cast.
/// </summary>
public static class Orders
{
    /// <summary>True while one of these runs for real. If the multiplayer mod did not take a call (registration
    /// failed), the patches below then let Mana Odyssey's own method run instead of calling back here forever.</summary>
    [ThreadStatic] internal static int running;

    static readonly MethodInfo OrderMethod = AccessTools.Method(typeof(ManaAim), "Order");

    public static void Cast(Pawn caster, SpellDef spell, Thing aThing, int ax, int az, Thing bThing, int bx, int bz)
    {
        running++;
        try { CastNow(caster, spell, aThing, ax, az, bThing, bx, bz); } finally { running--; }
    }

    static void CastNow(Pawn caster, SpellDef spell, Thing aThing, int ax, int az, Thing bThing, int bx, int bz)
    {
        if (caster == null || spell?.cast == null || !caster.Spawned) return;
        SpellContext ctx = ManaCastUtility.ContextFor(caster, spell);
        OrderMethod.Invoke(null, new object[] { ctx, Target(aThing, ax, az), Target(bThing, bx, bz) });
    }

    public static void LearnNode(Pawn pawn, string affinity, int node)
    {
        running++;
        try { LearnNow(pawn, affinity, node); } finally { running--; }
    }

    static void LearnNow(Pawn pawn, string affinity, int node)
    {
        CompManaCore core = pawn?.TryGetComp<CompManaCore>();
        MagicTree tree = MagicTree.For(affinity);
        if (core == null || tree == null || node < 0 || node >= tree.nodes.Count) return;
        core.Learn(tree, tree.nodes[node]);
    }

    public static void Attune(Pawn pawn, string key) { running++; try { pawn?.TryGetComp<CompManaCore>()?.Attune(key); } finally { running--; } }

    public static void AttuneRandom(Pawn pawn) { running++; try { pawn?.TryGetComp<CompManaCore>()?.AttuneRandom(); } finally { running--; } }

    public static void ToggleAuto(Pawn pawn, SpellDef spell)
    {
        running++;
        try { if (spell != null) pawn?.TryGetComp<CompManaCast>()?.ToggleAuto(spell); } finally { running--; }
    }

    public static void ToggleHidden(Pawn pawn, SpellDef spell)
    {
        running++;
        try { if (spell != null) pawn?.TryGetComp<CompManaCast>()?.ToggleHidden(spell); } finally { running--; }
    }

    /// <summary>Moves the aim of the spell the caster holds (a steered channel).</summary>
    public static void Steer(Pawn caster, Thing thing, int x, int z)
    {
        running++;
        try { caster?.TryGetComp<CompManaCast>()?.current?.Steer(Target(thing, x, z)); } finally { running--; }
    }

    /// <summary>Lets go of the spell the caster holds.</summary>
    public static void StopHold(Pawn caster)
    {
        running++;
        try
        {
            SpellRun run = caster?.TryGetComp<CompManaCast>()?.current;
            if (run != null && run.holding) run.EndHold();
        }
        finally { running--; }
    }

    // -- targets as things the multiplayer mod can send ---------------------------------------------------

    internal static void Split(LocalTargetInfo t, out Thing thing, out int x, out int z)
    {
        thing = t.HasThing ? t.Thing : null;
        IntVec3 c = t.IsValid && !t.HasThing ? t.Cell : IntVec3.Invalid;
        x = c.x; z = c.z;
    }

    static LocalTargetInfo Target(Thing thing, int x, int z)
    {
        if (thing != null) return new LocalTargetInfo(thing);
        if (x == IntVec3.Invalid.x && z == IntVec3.Invalid.z) return LocalTargetInfo.Invalid;
        return new LocalTargetInfo(new IntVec3(x, 0, z));
    }
}

// -- On a player's game: send the order instead of running it ----------------------------------------------

[HarmonyPatch(typeof(ManaAim), "Order")]
static class Patch_Order
{
    static bool Prefix(SpellContext ctx, LocalTargetInfo a, LocalTargetInfo b)
    {
        if (Orders.running > 0 || !Startup.OnPlayer || ctx?.caster == null || ctx.spell == null) return true;
        Orders.Split(a, out Thing at, out int ax, out int az);
        Orders.Split(b, out Thing bt, out int bx, out int bz);
        Orders.Cast(ctx.caster, ctx.spell, at, ax, az, bt, bx, bz);
        return false;
    }
}

[HarmonyPatch(typeof(CompManaCore), nameof(CompManaCore.Learn))]
static class Patch_Learn
{
    static bool Prefix(CompManaCore __instance, MagicTree tree, MagicTree.Node node, ref bool __result)
    {
        if (Orders.running > 0 || !Startup.OnPlayer) return true;
        // Only reads, so the window can answer at once; the host decides.
        __result = tree != null && node != null && __instance.IsMage && __instance.IsAttuned(tree.affinity) && tree.CanLearn(__instance, node);
        if (__result && __instance.parent is Pawn pawn) Orders.LearnNode(pawn, tree.affinity, tree.nodes.IndexOf(node));
        return false;
    }
}

[HarmonyPatch(typeof(CompManaCore), nameof(CompManaCore.Attune))]
static class Patch_Attune
{
    static bool Prefix(CompManaCore __instance, string key, ref bool __result)
    {
        if (Orders.running > 0 || !Startup.OnPlayer) return true;
        __result = __instance.CanAttune(key);
        if (__result && __instance.parent is Pawn pawn) Orders.Attune(pawn, key);
        return false;
    }
}

[HarmonyPatch(typeof(CompManaCore), nameof(CompManaCore.AttuneRandom))]
static class Patch_AttuneRandom
{
    static bool Prefix(CompManaCore __instance, ref string __result)
    {
        if (Orders.running > 0 || !Startup.OnPlayer) return true;
        // The roll is the host's: the window shows the new affinity once the host's world arrives.
        __result = null;
        if (__instance.parent is Pawn pawn) Orders.AttuneRandom(pawn);
        return false;
    }
}

[HarmonyPatch(typeof(CompManaCast), nameof(CompManaCast.ToggleAuto))]
static class Patch_ToggleAuto
{
    static bool Prefix(CompManaCast __instance, SpellDef spell, ref bool __result)
    {
        if (Orders.running > 0 || !Startup.OnPlayer) return true;
        __result = !__instance.autoCast.Contains(spell);
        if (__instance.parent is Pawn pawn) Orders.ToggleAuto(pawn, spell);
        return false;
    }
}

[HarmonyPatch(typeof(CompManaCast), nameof(CompManaCast.ToggleHidden))]
static class Patch_ToggleHidden
{
    static bool Prefix(CompManaCast __instance, SpellDef spell, ref bool __result)
    {
        if (Orders.running > 0 || !Startup.OnPlayer) return true;
        __result = !__instance.hidden.Contains(spell);
        if (__instance.parent is Pawn pawn) Orders.ToggleHidden(pawn, spell);
        return false;
    }
}
