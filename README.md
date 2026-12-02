<p align="center">
  <img src="images/icon.png" alt="Dispeller" width="128">
</p>

<h1 align="center">Dispeller (tooltip fork)</h1>

<p align="center">A fork of Dispeller, the Dalamud plugin for cleaning out your Glamour Dresser. It adds a note to item tooltips that tells you whether you already have that model.</p>

## What this is

This is a fork of [Lovasz-Akos/DispellerPlugin](https://github.com/Lovasz-Akos/DispellerPlugin), which is itself a fork of [pupwife/DispellerPlugin](https://github.com/pupwife/DispellerPlugin). Everything Dispeller already does is still here: scanning the dresser for items that share a model, and flagging items that can go in the Armoire. The one addition is the tooltip note described below.

This is not the official Dispeller listing. The official plugin is maintained upstream and is available through Dalamud's plugin installer. If you want the original, use that.

## What's added

Hover a piece of gear or a weapon, in your inventory, on the market board, in a shop, anywhere the game shows an item tooltip, and a line is added to the tooltip. It says one of these:

- **New model, not in your Dresser or Armoire.** Nothing you have stored uses this model.
- **Model already in your Dresser** (or Armoire, or both). The items that share the model are listed with where they are, up to three.
- **This item is already in your Dresser.** The exact item you are hovering is already stored.
- **Dresser not read yet, open it once.** Shown only if the plugin has never seen your dresser for this character.

Some details worth knowing:

- "Stored" means the Glamour Dresser or the Armoire, since that is what matters when deciding whether to put an item there. Items that are only in your inventory, armoury chest or equipped are never counted as stored. If another item with the same model is sitting there, it is listed on a dim extra line for reference. That line can be turned off in the settings.
- The plugin keeps a small saved copy of your dresser and Armoire contents for each character, and updates it every time you open them. That saved copy is used on login until you open them again, so the note works right away. If you change your dresser or Armoire while the plugin isn't running, the saved copy is out of date until you next open them.
- The game only loads the Armoire after you open it. Until you have opened it once, the note says the Armoire isn't loaded and that its answer may be wrong.
- Retainer inventories and the saddlebag are not checked.
- The recolor setting applies here too. With **Count recolors as duplicates** on, a recolor of a model you own counts as the same model.
- The note is added by hooking the game's own tooltip, which depends on how the game lays tooltips out. A game patch can break it until the fork is updated.

The tooltip, its settings and the saved copy are the only differences. They live in `Services/OwnedModelService.cs` and `Services/OwnedModelTooltip.cs`, plus a few lines in `Plugin.cs`, `Configuration.cs` and `Windows/ConfigWindow.cs`.

## Install

Add this URL in Dalamud under **Settings → Experimental → Custom Plugin Repositories**:

```
https://raw.githubusercontent.com/StrawberryClover/DispellerPlugin/master/repo.json
```

Then install **Dispeller (tooltip fork)** from the plugin installer.

Don't run this and the official Dispeller at the same time. They share an internal name, so Dalamud can't tell them apart. Remove one before installing the other.

## Use

`/dispeller` opens the window, `/dispeller config` opens the settings.

For the dresser window, open your Glamour Dresser at least once, then hit **Scan**. Items are grouped by equipment slot, with matching models next to each other, and anything storeable in the Armoire is flagged. Two items count as duplicates when their mesh matches.

For the tooltip, open your Glamour Dresser and your Armoire once so the plugin has something to compare against. After that, just hover items. The tooltip options are in the settings window under **Item tooltip**.

## How this fork stays up to date

A GitHub Action (`.github/workflows/sync-upstream.yml`) runs once a day. If upstream has new commits, it merges them into this fork. If the merge is clean, it tags a release and `release.yml` builds and publishes it. If the merge conflicts, it stops without pushing anything and the fork stays where it was until the conflict is fixed by hand.

Two files are never taken from upstream: this README, and `repo.json` (which the release workflow rewrites on every release).

Release versions are upstream's version with a fourth number added. If upstream is on 1.5.3, this fork's releases are 1.5.3.1, 1.5.3.2 and so on. The version comes from the git tag when building, not from `Dispeller.csproj`, so the project file stays identical to upstream's.

Because merging is automatic, the fork can pick up upstream changes that the tooltip code doesn't cope with, for example after a Dalamud API change. In that case the build fails and the fork stays on its last good release until the code is fixed.

## Building

You need the .NET 10 SDK and a Dalamud install (XIVLauncher). From the repo root:

```
dotnet build Dispeller.csproj -c Debug
```

To test a debug build, add the output folder (`bin\Debug`) under **Settings → Experimental → Dev Plugin Locations** in Dalamud, then enable it from the Dev Plugins tab. Release builds are made by pushing a tag like `v1.5.3.1`, which runs `release.yml`.

## Disclaimer

Third-party plugins are against the FINAL FANTASY XIV Terms of Service, and
using them may get your account banned. Use at your own risk.

## Credits

Original plugin by [pupwife](https://github.com/pupwife/DispellerPlugin). The version this fork follows is maintained by [Lovasz-Akos](https://github.com/Lovasz-Akos/DispellerPlugin).
The color variant setting was inspired by [Dryness's fork](https://github.com/Dryness/DispellerPlugin).
The tooltip hook uses the same technique that tooltip features in [Simple Tweaks](https://github.com/Caraxi/SimpleTweaksPlugin) and [Allagan Tools](https://github.com/Critical-Impact/InventoryTools) use.
Built on [Dalamud](https://github.com/goatcorp/Dalamud) and
[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs).
