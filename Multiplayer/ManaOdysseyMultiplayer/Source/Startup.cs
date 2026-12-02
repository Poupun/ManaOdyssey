using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace ManaOdysseyMultiplayer;

[StaticConstructorOnStartup]
public static class Startup
{
    internal static Harmony Harmony = new Harmony("rimworldmultiplayer.manaodyssey");

    /// <summary>A player's game in a multiplayer session (not the host, not single player).</summary>
    internal static bool OnPlayer => Multiplayer.InSession && !Multiplayer.IsHost;
    internal static bool OnHostInSession => Multiplayer.InSession && Multiplayer.IsHost;

    // Each supported mod is optional: its part installs only when that mod is active, and lives in its own class
    // so that nothing here touches a missing mod's types.
    const string ManaOdyssey = "JellyCreative.AManaOdyssey";
    const string IsekaiDungeons = "Poupun.IsekaiDungeonsAddon";

    static Startup()
    {
        if (!Multiplayer.Available) return;
        if (ModsConfig.IsActive(ManaOdyssey)) Install("Mana Odyssey", InstallMana);
        else Log.Message("[ManaOdysseyMultiplayer] Mana Odyssey not active; its part is skipped.");
        if (ModsConfig.IsActive(IsekaiDungeons)) Install("Isekai Dungeons", InstallIsekai);
        else Log.Message("[ManaOdysseyMultiplayer] Isekai Dungeons not active; its part is skipped.");
    }

    static void Install(string what, Action install)
    {
        try { install(); Log.Message($"[ManaOdysseyMultiplayer] {what}: installed."); }
        catch (Exception e) { Log.Error($"[ManaOdysseyMultiplayer] {what}: failed to install: {e}"); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void InstallMana()
    {
        foreach (string m in new[] { nameof(Orders.Cast), nameof(Orders.LearnNode), nameof(Orders.Attune),
                                     nameof(Orders.AttuneRandom), nameof(Orders.ToggleAuto), nameof(Orders.ToggleHidden), nameof(Orders.Steer), nameof(Orders.StopHold) })
            Log.Message($"[ManaOdysseyMultiplayer] sync {m}: {Multiplayer.RegisterSyncMethod(typeof(Orders), m)}");

        Harmony.CreateClassProcessor(typeof(Patch_Order)).Patch();
        Harmony.CreateClassProcessor(typeof(Patch_Learn)).Patch();
        Harmony.CreateClassProcessor(typeof(Patch_Attune)).Patch();
        Harmony.CreateClassProcessor(typeof(Patch_AttuneRandom)).Patch();
        Harmony.CreateClassProcessor(typeof(Patch_ToggleAuto)).Patch();
        Harmony.CreateClassProcessor(typeof(Patch_ToggleHidden)).Patch();

        VfxMirror.Install();
        HoldSync.Install();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void InstallIsekai() => TreasureChests.Install();
}
