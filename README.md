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

Add this custom repo to Dalamud, then install Dellow from the plugin installer and open it with `/dellow` or `/dell` (`/dellow config` opens the settings):

```text
https://github.com/Diasoxixx/Dellow/raw/refs/heads/master/repo.json
```

## Usage

The window is a photo album of your looks. The list on the left shows the people nearby, and the buttons at the top open the pages **Album**, **Mix**, **Race**, **3D**, **Scenes** and **Export**. The line at the bottom has the folder of your looks and **Take everything off**, which gives everyone their own look back.

1. Your looks are saved in Dellow's settings folder of Dalamud. To keep them somewhere else, for example on another drive, press the folder button in the bottom-left corner. Looks that you already have are not moved there.
2. To save, choose someone in the list on the left and press **Save my look** or **Save their look**. If you already have a look of that character, saving adds a new version to it, no matter which look is selected.
3. To wear a look, enter GPose, choose who wears it on the left, click its photo and press **Wear this look**. **Only outfit** and **Only character** take just that part. Everything else stays as it is, so you can combine parts of several looks on one actor. **Versions** has all older versions of the look. Modded gear fits best when both looks have the same race and gender.
4. To add a look to GPose without choosing someone, select it and press **Spawn in GPose**. Brio spawns a new actor next to the others, and Dellow loads the newest version of the look onto it. The button is only there in GPose.
5. To copy an outfit without saving it first, enter GPose, choose the actor that wears it and press **Copy outfit to...**. Choose your own character or any other actor. This works with your own character, looks you loaded with Dellow, players you could save a look of, and actors that no other plugin has changed. Modded gear that has no version for the race and gender of the new wearer shows the normal game model.
6. To change the photo of a look, click the big picture on the right page. You can take a picture of the game or choose an image file, or use **Take photo** in the 3D viewer. Looks without a photo get one automatically when you save them, which you can turn off in Settings > Capture. The heart adds a look to your favorites.
7. To build a new look from pieces of your other looks, open the **Mix** page. The shown character stays, and you choose each piece of gear, the accessories, weapons, hair and tail from the photos on the left, or wear nothing in a place. You can also take only the eyes, the makeup or the tattoos of another look. The picture on the right shows the result right away, and **Parts** below it takes clothes off in the picture. Pieces of another race or gender are reshaped to fit. Many tail mods bring their own ears, and then the ears of the game are taken off, so that there is only one pair. **Save as new look** keeps it, and **Spawn in GPose** puts it on a new actor without saving it, which needs Brio. Your other looks are not changed. Small gaps or clipping are possible, and all accessories come from the same look.
8. To show a look on another race, open the **Race** page. Choose a race, or a look of the character that should wear it. Select what to convert: hair, tail, gear or accessories. You can also choose which hairstyle and tail of the new race the converted ones replace. Dellow creates a new look in which these are reshaped for that race, using the game's own race data. Every material of the hair, tail and gear keeps its own textures. Extra bones of body mods are carried over to the skeleton of the new race, so what they move keeps working. Tick **Animations** to bring modded poses, dances and emotes along as well. Hair and skin colors are matched to the closest ones the new race has. **Refine the fit** compares the game's own models to fit hair to the new head, and gear between male and female characters. Tick **Load it on the selected actor** to see the result right away. Tick **Open it in the 3D viewer** to look at it without loading it. If the hair or tail does not sit right, convert the same look again: Dellow remembers your choices, **Adjust by hand** changes the size, width and position, and **Replace the last result** moves the old one to the recycle bin. Tails only work between Miqo'te, Au Ra and Hrothgar. Ears are only converted if they are part of a tail mod, as many are. Faces and horns are not converted, and small gaps or clipping are possible.
9. To load a whole group at once, open the **Scenes** page. Load the looks of your group in GPose and press **Save Current Looks**, or choose the characters and looks yourself. Next time, **Load** gives the looks to the actors that are there and spawns the missing ones with Brio. Actors with the same name as in the scene keep their own look. Actors that stand inside each other are moved apart, which needs Brio and can be turned off.
10. To export a look as a Penumbra mod or as a character, open the **Export** page. For a mod, the checkboxes above the list select or deselect everything of one kind at once, such as all actions, emotes or monsters. **Recreate toggles** adds options that show and hide the parts of each piece of gear and each weapon, including parts that were hidden when the look was saved. Turn on **Start with everything visible** to begin with all parts showing. A saved look does not have the original option names, so parts are named after where they are, such as Left hand. If the creator of the mod gave the materials clear names, those are used too, such as Strap on chest. Where nothing is known, for example on weapons, they are only called Part A, Part B and so on. Many mods have separate pieces without a toggle. Turn on **Toggles for every piece** to add options for those too. This changes the exported copies of the models, but not your look, and does not work for weapons. Options that swap whole models or textures are not in a saved look, but there are two ways to get them. **Options of installed mods** adds all options of the mods in the look that you have installed yourself, with their real names. **Versions from other saves** looks through all your looks for the same gear with other options. Save a character again after they change an option to collect more versions.
11. To see which mods a look uses, select it and press **Mods used**. It lists each piece with its mod and the creator. The magnifying glass shows the mod in Penumbra, and the button next to it opens the page of the mod, if the creator added a link. Type in the box above the list to find a piece, a mod or a creator. Dellow finds the names by comparing the saved files with your installed mods, and also recognizes models that were saved again and textures that were made smaller. **Probably** means that the files are different, but only that installed mod uses the same paths, so it may be another version of it. **Also uses** marks mods that only have the skin or a few other files of a piece. When you save your own character, the names are also stored with the look, so they stay when you remove a mod later or convert the look to another race. Mods that you do not have, and files that were changed in another way, show as **Not found**.
12. To see a look from all sides without wearing it, press **See in 3D** or open the **3D** page. **Open in its own window** keeps the viewer next to the game. If a character has several saved versions, you can pick which one to show. **See in 3D** under **People nearby** shows how the selected person looks right now, without saving anything to your album. It works for everyone whose look you could save, but not in GPose. To change such a look or to keep it, save it first.
    - **Graphics**: with **Game graphics**, the game itself draws the character, so skin, hair, dyes and shiny parts look the same as in the game. **Dellow graphics** draws it without the game. It is used where the game cannot help: for single pieces, for gear with fixed clipping, and for some animations. By default, Dellow turns off anti-aliasing and depth of field of the game while the game draws a character here, because they make the picture blurry, and turns them back on after that.
    - **View**: drag to turn it, right-drag to move it and scroll to zoom in.
    - **Show** picks the whole character or one piece, and turns gear, hair and more on and off. Where gear is hidden, you see the modded body that belongs to the look. Dellow takes it from this look, your other looks or your installed mods. If none of them has the same body, it uses the skin in the gear and fills the rest with the game's own body. Hair and tails can only be hidden with Dellow graphics.
    - **Pose**: pick a standing, sitting or lying animation, a dance or another emote, one from the mods of the look, or open a pose file (`.pose`) with the folder button. You can pause and move to a point in time. The button with the eye makes the character look at the camera, like Track Camera in group pose. Behind the gear button are the speed, looking with only the head or only the eyes, the body shape and where the weapons are. The height, the bust size and the Customize+ profile of the look are used too. With Game graphics, you can also choose an expression.
    - **Background and light**: colors, portrait backgrounds and loading screens of the game, a picture of your own, or a place of the game that the character stands in, which you can turn.
    - **Take photo** saves what you see, up to 4K, or uses it as the photo of the look. **Photo tools** has light, colors, filters, blur, dark corners and the shape of the photo, and you can save your own mix. With Game graphics, only the background is blurred, and the character is only as sharp as the picture that the game makes.
    - **Missing materials** is there when parts of a look have no material, neither in the look nor in the game. The game does not show such parts. Pick a material from the same item, the game, your other looks, your installed mods or a file, and Dellow uses it here, when you load the look and when you export it. You can take it back.
    - If something looks wrong, the button with the bug copies a report that says what the viewer read.
    - **Hat and shoes**: **Keep hair under the hat** presses down hair that comes through the hat of the look, also modded hair that was never made for hats. **Set the height of the shoes** measures the soles and writes the height into the shoes, so that the feet do not sink into the floor. The plugin Simple Heels reads it in the game. **Save** adds the result to the look as a new version.
13. To make a picture of a look to post or send, select it and press **Card**. It has the photo of the look, the gear with its dyes, and the mods with their creators. Change the title, turn off what you do not want, and press **Copy** or **Save**.
14. To fix clothes that the body pokes through, open the look on the **3D** page, press **Fix clipping** and then **Start**. Dellow puts the character in standing, sitting and lying poses, and also in the pose that is shown, finds the skin that comes through the gear and moves the gear out of the way. Under **Gear to fix**, untick the pieces that should keep their shape. This also works after the fix, and shows how much skin comes through each piece. **Show the fixed gear** switches between before and after. **Save as new look** keeps the result, and your look stays as it is. It also works on an outfit from the **Mix** page, which is where it helps the most. The slider sets how far the gear may move. It only fixes skin that comes through clothes, gloves and shoes: not hair, tails, accessories, or two pieces of gear that go through each other. Skirts and other parts that swing in the game can still clip when they move.
15. To put a picture of your own on the skin, such as a tattoo, open the look on the **3D** page with Dellow graphics, press **Add a picture...** under **Tattoo** and click on the skin. Then set its size, turn and strength, or move it somewhere else. **Save** adds it to the look as a new version. Some skins use one texture for the left and the right side, so the picture shows on both, and Dellow tells you when that is the case.
16. Deleted looks stay in the recycle bin for 30 days. Restore them in Settings > Storage, where you can also back up all looks to one file or turn on weekly backups.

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
