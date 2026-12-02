<p align="center">
  <img src="images/icon.png" alt="Dispeller" width="128">
</p>

<h1 align="center">Dispeller</h1>

<p align="center">A Dalamud plugin that finds items in your Glamour Dresser that share the same model, so you can clear out the duplicates, aswell as the items that can be moved to the Armoire! Happy space-saving 🤍 </p>

## About this fork

This is a fork of [Lovasz-Akos/DispellerPlugin](https://github.com/Lovasz-Akos/DispellerPlugin), which is itself a fork of [pupwife/DispellerPlugin](https://github.com/pupwife/DispellerPlugin). It does everything the original does and adds a note to item tooltips (see below).

It is not the version in Dalamud's main plugin list. A GitHub Action merges new upstream commits into this fork every day and publishes a release, and if a merge conflicts it stops until the conflict is fixed by hand. Releases use upstream's version number with a fourth number added (upstream 1.5.2 becomes 1.5.2.1, 1.5.2.2, and so on).

## Install

This fork is not in Dalamud's main plugin list. If you want the original, search for `Dispeller` in the plugin installer.

To install this one, add this URL in Dalamud under **Settings → Experimental → Custom Plugin Repositories**:

```
https://raw.githubusercontent.com/StrawberryClover/DispellerPlugin/master/repo.json
```

Then install **Dispeller** from the plugin installer. Install only one of the two. They both use the `/dispeller` command.

## Use

`/dispeller` opens the window, `/dispeller config` opens the settings.

Open your Glamour Dresser at least once, then hit **Scan**. Items are grouped by
equipment slot, with matching models next to each other, and anything storeable in
the Armoire is flagged.

Two items count as duplicates when their mesh matches. A recolor of an item
is still considered a duplicate glamour, unless you turn off **Count recolors as duplicates** in the
settings.

### Tooltip note

Hover a piece of gear or a weapon anywhere the game shows an item tooltip (inventory, market board, shops) and a line is added to it. It says whether the model is already in your Glamour Dresser or Armoire, and lists the matching items and where they are.

- The dresser and Armoire contents are saved per character each time you open them, so the note works right after login. That saved copy can be out of date if you changed them while the plugin wasn't running.
- The Armoire only counts after you have opened it once.
- Items that are only in your inventory, armoury chest or equipped are not counted as stored. Matching ones are listed on a dim extra line, which can be turned off in the settings.
- Recolors follow the **Count recolors as duplicates** setting.
- Retainers and the saddlebag are not checked.
- The note hooks the game's own tooltip, so a game patch can break it until the fork is updated.


## Disclaimer

Third-party plugins are against the FINAL FANTASY XIV Terms of Service, and
using them may get your account banned. Use at your own risk.

## Credits

Fork of [Lovasz-Akos/DispellerPlugin](https://github.com/Lovasz-Akos/DispellerPlugin), which is a fork of [pupwife/DispellerPlugin](https://github.com/pupwife/DispellerPlugin).
Color variant setting inspired by [Dryness's fork](https://github.com/Dryness/DispellerPlugin).
The tooltip hook uses the same technique as the tooltip features in [Simple Tweaks](https://github.com/Caraxi/SimpleTweaksPlugin) and [Allagan Tools](https://github.com/Critical-Impact/InventoryTools).
Built on [Dalamud](https://github.com/goatcorp/Dalamud) and
[FFXIVClientStructs](https://github.com/aers/FFXIVClientStructs).
