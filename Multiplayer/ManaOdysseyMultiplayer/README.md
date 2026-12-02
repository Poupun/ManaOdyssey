# Mana Odyssey - Multiplayer

Compatibility add-on between Rimworld Multiplayer and two mods by the same author:
[Mana Odyssey](https://steamcommunity.com/sharedfiles/filedetails/?id=3846855664) and Isekai Dungeons.
Each is optional: the add-on checks which of them is active (`ModsConfig.IsActive`) and installs only that part,
so it works with either one, or both.

## Installing

This folder is a mod of its own, kept inside Mana Odyssey's repository. RimWorld does not load it from here: copy
the `ManaOdysseyMultiplayer` folder into RimWorld's `Mods` folder, on the host's game and on every player's game,
and load it after Mana Odyssey, Isekai Dungeons (if used) and Rimworld Multiplayer. Every player needs the same
mods in the same order.

Check the log on loading a game: each `[ManaOdysseyMultiplayer]` line should say `installed`.

## What it fixes

| Problem | Why | Fix |
|---|---|---|
| Players can't cast | The spell order's details live in an unsaved dictionary next to the job, so the host got a job without its spell | The order is sent to the host as a sync method, which rebuilds the spell and orders it there |
| Players see no spells | Effects are started from ticks and never saved; only the host ticks | The host sends every effect it starts in a tick, and every later handle call, batched per tick |
| Players can't stop or steer a held spell | The running spell (`CompManaCast.current`) is not saved | The host sends who holds what; players get the Stop button and steering, sent back as orders |
| Learning, attunement and toggles from a player are lost | They change the pawn on the player's game only | Sent to the host as sync methods |
| Treasure chests (Isekai Dungeons) open on the host's screen only | The reel window is opened from the job's last toil, which runs in the host's tick | The host rolls as before and sends the reel to the players who control the opener; any of them takes it, the host gives the prize and the reel closes everywhere |

Not covered: the Spellforge.

## Building

```
dotnet build Multiplayer/ManaOdysseyMultiplayer/Source -c Release
```

The DLLs land in `Assemblies/`. It compiles against this repository's own `Assemblies/AManaOdyssey.dll`, so rebuild
it after Mana Odyssey changes. `Source/ref/IsekaiDungeons.dll` is a copy of Isekai Dungeons' assembly, used only to
compile against and never shipped (included with its author's permission); replace it when Isekai Dungeons updates.
`Source/ref/RimworldMultiplayer.Api.dll` is Rimworld Multiplayer's API library
([MIT](Source/ref/RimworldMultiplayer.Api.LICENSE), from
[RimworldMP-Compatibility](https://github.com/General1337/RimworldMP-Compatibility)), shipped with the add-on.

## Status

Built, not yet tested in a multiplayer game.
