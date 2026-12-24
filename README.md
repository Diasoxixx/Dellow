<div align="center">
  <img src="icon.png" alt="Dellow logo" width="150" />

  <h1>Dellow</h1>
</div>

## What it does

Dellow is a Dalamud plugin for saving and loading a character's appearance, including the mod files used by that appearance. Each snapshot is stored as a single-character mod collection and can be exported for sharing without requiring Mare.

## Supported Mare forks

- [Lightless Sync](https://git.lightless-sync.org/Lightless-Sync/LightlessClient)
- [Snowcloak](https://github.com/Eauldane/SnowcloakClient)
- [Player Sync](https://github.com/universalconquistador/MareSynchronosClient)
- [Laci Synchroni](https://github.com/LaciSynchroni/client) [Experimental]

For other Mare forks, enable `Use Penumbra/Customize+/Glamourer (fallback)` in Settings to capture live Penumbra, Glamourer, and Customize+ data.

## Installation

Add this custom repo to Dalamud, then install Dellow from the plugin installer and open it with `/dellow` or `/dell`:

```text
https://github.com/Diasoxixx/Dellow/raw/refs/heads/master/repo.json
```

## Usage

1. Set a working directory in the bottom-left corner of the main window.
2. To save, select an actor and press the save button. If a snapshot is selected, saving appends a new state to it.
3. To load, enter GPose, select an actor, and choose a snapshot with the Load button. The arrow next to it loads only the outfit, only the character or only the mods. Everything else stays as it is, so you can combine parts of several snapshots on one actor. Modded gear fits best when both looks have the same race and gender.
4. To add a look to GPose without selecting an actor, select its snapshot and press **Spawn in GPose**. Brio spawns a new actor next to the others, and Dellow loads the newest state of the snapshot onto it. The button is only there in GPose.
5. To copy an outfit without saving it first, enter GPose, select the actor that wears it and press **Copy Outfit To...**. Choose your own character or any other actor. This works with your own character, looks you loaded with Dellow, players you could save a snapshot of, and actors that no other plugin has changed. Modded gear that has no version for the race and gender of the new wearer shows the normal game model.
6. To add a preview picture, select a snapshot and press the camera button. You can take a picture of the game or choose an image file. Snapshots without a picture get one automatically when you save them, which you can turn off in Settings > Capture.
7. To mix and match, press the shuffle button above the snapshot actions. It creates a new snapshot with the outfit of one snapshot and the character of another. Untick the pieces that the character should keep, for example to take only the shoes. If the characters have a different race or gender, **Fit the outfit to the race of the character** reshapes the modded gear. Tick **Load it on the selected actor** to see the result right away.
8. To show a look on another race, select its snapshot and press the button with the two people next to the shuffle button. Choose a race, or a snapshot of the character that should wear it. Select what to convert: hair, tail, gear or accessories. You can also choose which hairstyle and tail of the new race the converted ones replace. Dellow creates a new snapshot in which these are reshaped for that race, using the game's own race data. Every material of the hair, tail and gear keeps its own textures. Hair and skin colors are matched to the closest ones the new race has. **Refine the fit** compares the game's own models to fit hair to the new head, and gear between male and female characters. Tick **Load it on the selected actor** to see the result right away. Tick **Open it in the 3D viewer** to look at it without loading it. If the hair or tail does not sit right, convert the same snapshot again: Dellow remembers your choices, **Adjust by hand** changes the size, width and position, and **Replace the last result** moves the old one to the recycle bin. Tails only work between Miqo'te, Au Ra and Hrothgar. Ears are only converted if they are part of a tail mod, as many are. Faces and horns are not converted, and small gaps or clipping are possible.
9. To load a whole group at once, press the group button above the snapshot actions. Load the looks of your group in GPose and press **Save Current Looks**, or choose the characters and snapshots yourself. Next time, **Load** gives the looks to the actors that are there and spawns the missing ones with Brio. Actors with the same name as in the scene keep their own look. Actors that stand inside each other are moved apart, which needs Brio and can be turned off.
10. To export a snapshot as a Penumbra mod, select it and use the PMP export. The checkboxes above the list select or deselect everything of one kind at once, such as all actions, emotes or monsters. **Recreate toggles** adds options that show and hide the parts of each piece of gear and each weapon, including parts that were hidden when the snapshot was saved. Turn on **Start with everything visible** to begin with all parts showing. A snapshot does not have the original option names, so parts are named after where they are, such as Left hand. If the creator of the mod gave the materials clear names, those are used too, such as Strap on chest. Where nothing is known, for example on weapons, they are only called Part A, Part B and so on. Many mods have separate pieces without a toggle. Turn on **Toggles for every piece** to add options for those too. This changes the exported copies of the models, but not your snapshot, and does not work for weapons. Options that swap whole models or textures are not in a snapshot, but there are two ways to get them. **Options of installed mods** adds all options of the mods in the look that you have installed yourself, with their real names. **Versions from other saves** looks through all your snapshots for the same gear with other options. Save a character again after they change an option to collect more versions.
11. To see which mods a look uses, select its snapshot and open the **Mods** tab. It lists each piece with its mod and the creator. The magnifying glass shows the mod in Penumbra, and the button next to it opens the page of the mod, if the creator added a link. Type in the box above the list to find a piece, a mod or a creator. Dellow finds the names by comparing the saved files with your installed mods, and also recognizes models that were saved again and textures that were made smaller. **Probably** means that the files are different, but only that installed mod uses the same paths, so it may be another version of it. **Also uses** marks mods that only have the skin or a few other files of a piece. When you save your own character, the names are also stored in the snapshot, so they stay when you remove a mod later or convert the snapshot to another race. Mods that you do not have, and files that were changed in another way, show as **Not found**.
12. To look at a snapshot without loading it, press the cube button above the snapshot actions. The 3D viewer shows the whole character with its outfit, or one piece at a time. If the character has several saved looks, the list below its name picks which one to show. **Parts** turns gear, hair and more on and off, including the weapons. Drag to turn it, right-drag to move it and scroll to zoom in on what is under the mouse. The row with the animations changes the pose: pick one of the usual standing animations, one from the snapshot's mods or an emote, or open a pose file (`.pose`) with the folder button. Next to it you can pause, move to a point in time and, behind the gear button, change the speed, the body shape and where the weapons are. The height, the bust size and the Customize+ profile of the snapshot are used too. The button with the picture changes the background: colors, portrait backgrounds and loading screens of the game, a picture of your own, or a place of the game that the character stands in, which you can turn. It can be blurred, and stays the same the next time. If something looks wrong, the button with the bug copies a report that says what the viewer read. The light is simpler than in the game, so shiny, see-through and glowing parts look different.
13. To build a new look, open the 3D viewer and press **Outfit lab**. The shown character stays, and you choose each piece of gear, the accessories, weapons, hair and tail from any of your snapshots, or wear nothing in a place. The arrows go through all snapshots that have something for it, and **Whole outfit** takes all gear of one snapshot at once. The viewer shows the result right away. Pieces of another race or gender are reshaped to fit, as in mix and match. **Save as new snapshot** keeps the look, and **Spawn in GPose** puts it on a new actor without saving it, which needs Brio. Your other snapshots are not changed. Small gaps or clipping are possible, and all accessories come from the same snapshot.
14. To fix clothes that the body pokes through, open the look in the 3D viewer, press **Fix clipping** and then **Start**. Dellow puts the character in standing, sitting and lying poses, and also in the pose that is shown, finds the skin that comes through the gear and moves the gear out of the way. Under **Gear to fix**, untick the pieces that should keep their shape. This also works after the fix, and shows how much skin comes through each piece. **Show the fixed gear** switches between before and after. **Save as new snapshot** keeps the result, and your snapshot stays as it is. It also works on an outfit from the outfit lab, which is where it helps the most. The slider sets how far the gear may move. It only fixes skin that comes through clothes, gloves and shoes: not hair, tails, accessories, or two pieces of gear that go through each other. Skirts and other parts that swing in the game can still clip when they move.
15. Deleted snapshots stay in the recycle bin for 30 days. Restore them in Settings > Storage, where you can also back up all snapshots to one file or turn on weekly backups.

While Dellow is busy, a loading circle at the bottom of the main window shows what it is doing and for how long. The circle fills up when the progress is known, for example while saving, exporting or importing, and spins otherwise.

Loading is tested primarily with actors spawned by [Brio](https://github.com/AsgardXIV/Brio). Other actor types may behave differently.

## Known issues

### Glamourer automation and associated mods

There is an issue with Penumbra 1.7.2.1 where Glamourer automation can enable your installed mods in Dellow's temporary collections. This can cause wrong textures or missing models when switching snapshots outside GPose.

If this happens, turn off **Always Apply Associated Mods** in Glamourer's settings, then disable and reenable Penumbra. You can leave automation enabled, but Glamourer will no longer apply associated mods to any collection.

## Responsible use

Dellow can capture the appearance of other players, including the mods they use. Always ask for permission first. Do not use it to pirate paid mods or to copy characters that are not yours, and support the creators whose mods you use.

## Credits

Dellow includes code by [BeSlightly](https://github.com/BeSlightly), [astrodoobs](https://github.com/astrodoobs), [ViviAshe](https://github.com/ViviAshe) and [eqbot](https://github.com/eqbot).
