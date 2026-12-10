# Power of Chaos Launcher

Launch **Yugi the Destiny**, **Kaiba the Revenge** and **Joey the Passion** from one place. Track your playtime, browse your card collection and choose built-in mods.

You need your own installed copies of the games. The launcher does not include the games or their original artwork, audio or saves.

## Download and start playing

**[Download the latest Windows launcher](https://github.com/BlueHarvey/Power-of-Chaos-Launcher/releases/latest)**

1. Under **Assets**, choose the **win-x64** launcher ZIP for most Windows PCs or the **win-x86** launcher ZIP for 32-bit Windows.
2. Extract the **entire ZIP** into a new folder. Keep all its files together.
3. Open **PowerOfChaos.Launcher.exe**.
4. Open **Settings → Add Game path**. Select a game's installation folder, or a parent folder containing all three games. Click **Find games** to add the detected games.
5. Select a game in **Games**, then click **Play**.

**If Windows asks whether the launcher is safe:** the launcher has no publisher signature, so Windows may warn the first time you open a downloaded copy, and again for each new version. The warning means Windows does not know the program yet, not that it found something in it. To avoid it, right-click the downloaded ZIP before extracting it, choose **Properties**, tick **Unblock** and confirm. Otherwise choose **More info**, then **Run anyway** in the warning. The **SHA256SUMS** file on the release page lets you check that your ZIP is the published one.

The Windows download includes the .NET runtime and components needed for the available mods. You do not need to install .NET, a development SDK or a separate mod bundle.

Use the launcher ZIP, rather than GitHub's **Source code** downloads or the separate component/source archives. The **HD artwork** release is a separate download and is not a launcher installer; the **HD card component** release is already inside the launcher ZIP.

Windows 10/11 editions supported by .NET 10 are the target. Windows 7/8.1 and native ARM64 game compatibility are not established. Linux/macOS users can build the launcher from source and configure a Wine runner; game compatibility depends on the platform and runner.

## What you can do

- Launch any of the three games you have added.
- Select a game to see its larger portrait, card count and playtime beside **Play**.
- Click a displayed path to copy it, or right-click it and choose **Copy path**.
- Browse owned and missing cards in **Collection**.
- Choose English, German, French, Italian, Spanish or Japanese under **Language**, beneath Settings. This changes the launcher interface and available card names, without changing your game files. The games start in this language too, unless you set another **Game language** under **Game locations**; see [Trilogy folders and voice languages](#trilogy-folders-and-voice-languages).
- Enable the available mods in **Mods**.

Settings and playtime are saved locally. No account is required. Playtime counts sessions started through this launcher, including time in menus; it does not recover hours played before you used the launcher.

## Profiles

When updating, close the old launcher and any running games, then extract the new ZIP into a new folder. Keep the games and the launcher data folder where they are. Existing game locations, card progress, and recorded playtime are available in **Player** when you open the new version.

Open **Profile** above About to create, rename, switch, or delete launcher profiles. You can keep up to five. **Player** starts with your existing save and launcher playtime. On Windows, play once on Player to create a shared save if you don’t already have one. Each additional profile starts with the starter deck of the title you first launch with it and keeps its own shared collection across the trilogy. The Profile page shows time for the active profile and across all your current profiles. The regular game cards show the active profile’s time.

**Reset cards** restores starter quantities for cards introduced by the selected title and replaces the shared active deck with that title’s starter deck. This can change shared card counts in other titles. Launcher playtime is kept. Reset and separate game profiles require a supported game build and the active shared save. Deleting the original Player profile removes its launcher entry and playtime while preserving the games' external shared save. **Restore original profile** on the Profile page brings it back with that save; unpacked games and **Temporary all cards** need the original profile. If a game closes without leaving a readable save for a separate profile, the launcher says so and keeps that profile's earlier progress.

## Trilogy folders and voice languages

**Add Game path → Find games** accepts both separate installations with `data.dat` and `Voice.dat` and a shared trilogy folder with the game executables beside unpacked `Data` and `Voice` folders. If a scan finds several copies of a game, **Multiple sources found** lists their folders and lets you pick the default.

To switch voices, add each language edition separately. The launcher reads an edition's voice language from the names in its `Voice.dat` or from its unpacked voice folders. **Game locations** lists every edition with its voice language; choose another one there if the detection is wrong.

**Game language** on the same page sets the language of the games. It follows the launcher's language unless you pick a fixed one, so the launcher can be in one language and the games in another. The launcher starts a game with the game's own language option, for example `-Leng`, the same way Speedy mode uses `-speedy`. It does so when that game's data contains the texts of that language; the inspected installations contain all six. No game file is changed. Modded Joey keeps its own language.

Voices are separate. They change only if you have added an edition whose voices are in that language, which **Play** then starts; if several editions match, choose a folder in the list. Without a matching edition the default edition starts and its installed voices play. How a game behaves with texts in one language and voices in another has not been verified for every title.

Unpacked games use the **Player** profile on Windows. An unpacked edition can create its own save in a separate Windows save location. The launcher blocks it if it could reach an existing save whose ownership cannot be verified. Once the unpacked edition creates a save during a tracked session, the launcher recognizes it on subsequent launches and protects it from other editions. Launcher patch mods, Temporary all cards and private profile mounting are unavailable for this layout. Expanded card pools may show no card count.

Keep the launcher open until the unpacked game closes so it can verify the save. If a session was interrupted and the launcher reports an unverified save, close all games and archive that edition's `system.dat` outside the shared save locations before starting with an empty Windows save location. Keep the archived file for recovery.

## Card editor and Modded Joey (experimental)

In **Mods**, choose your local Windows card editor and select **Open Card Editor**. Open the edited game’s unpacked `data` folder in the editor and mark each new card as available in Joey. The Toolset is a separate download, and its v1.3.2 editor requires 64-bit Windows. [YGO-PoC Toolset v1.3.2](https://github.com/bitemydusto/YGO-PoC-Toolset/releases/tag/v1.3.2)

Prepare a separate compatible Joey the Passion folder with your own loader and edited files. Keep the unpacked `data` folder beside `joey_pc.exe` and keep the original card slots in order. Use **Add Game path → Add as Modded Joey**, or select the folder under **Mods**. Then choose **Play Modded Joey** under **Games**. Modded Joey automatically uses its own save, playtime and launcher mod settings. Any save and playtime previously stored under the **Modded** profile carry over to the game entry. The **Help** button in Mods has the setup steps.

The **Modded Joey** entry shows its playtime and has a **Mods** button for its settings. **Speedy mode** works with the edited copy, and supported loaders also allow the startup skips. Choose display mode using Joey’s in-game options. [Modded Joey compatibility](docs/mods.md#modded-joey)

If Modded Joey has no registered save yet, **Play Modded Joey** lets the edited game create one. Reach its main menu and quit normally to finish setup. The launcher keeps the resulting progress and playtime. This works with only Modded Joey configured. If Windows reports conflicting save locations, the launcher leaves those saves alone and asks you to resolve the conflict.

Use **Mods → Choose Modded Joey save** on the Modded Joey game card to confirm the existing `system.dat` you use. The launcher checks the game’s active 32-bit Windows save setting before starting. If you have no Modded Joey save in the launcher yet, it uses your selected save to start tracking your cards separately. Existing Modded Joey progress takes precedence.

This integration is experimental. The launcher’s folder checks and save isolation have automated coverage. Custom card packs and persistence of new card quantities during live play still need testing. If a Modded session produces an unsupported save, the launcher restores the regular save and keeps a recovery copy of the Modded output when available.

After a save warning, open **Mods** from the Modded Joey game card and choose **Retry Modded Joey save** to use the last usable save or start fresh. The launcher preserves recovery copies. To start with a different edited folder, close all games and launcher windows, then rename the entire `%LOCALAPPDATA%/PowerOfChaosLauncher/profiles/modded` directory to keep it as a backup before selecting the new folder. Finish any pending save recovery before moving launcher data.

## Your card collection

| Game | Available cards |
| --- | ---: |
| Yugi the Destiny | 155 |
| Kaiba the Revenge | 466 |
| Joey the Passion | 771 |
| **Unique cards across all three** | **771** |

These are cumulative card pools: later games include cards from earlier games. Owning several copies of a card, or having it available in several games, adds only one to the unique total.

Expand a game in **Collection** to see the cards you own and the cards you are missing. The gallery uses small original images from your installed games, so **HD Cards is not required**. Hover over a card for its name, copy count and the first game where it is available. Clicking a card does not enlarge it.

The stock games share a collection save named **system.dat**. The launcher tries to find it automatically. If the count shows **—/155**, **—/466** or **—/771**, open Collection and select or paste the path to your save, then refresh. A dash means the save could not be read; it does not mean you own zero cards. A total based on only some readable games is marked as partial.

Browsing Collection does not change your save. Names come from the language tables in your installed games; an unavailable name falls back to the card ID. Custom saves or modified card tables may not be supported. [More about collection detection](docs/collection.md).

## Available mods

The Windows launcher includes these mods. Speedy mode requires version 0.3.4 or newer.

| Mod | What it does |
| --- | --- |
| **Skip Splash Screens** | Skips the publisher logos and opens the normal title menu. |
| **Skip character interactions** | Skips duel greetings, character dialogue and reaction cut-ins. Keeps card effects, duel music and the result presentation. |
| **Speedy mode** | Activates the game's built-in faster timing for duels and animations. Applies on the next launch and can be used with Original aspect ratio and HD card artwork. |
| **Play Windowed** | Starts all three games in a resizable window. With HD card artwork enabled, the window uses more of the available screen. |
| **Original aspect ratio** | Keeps the game's 4:3 picture when resizing or using borderless fullscreen. Use **Alt+Enter** to switch fullscreen mode. |
| **Temporary all cards** | Temporarily grants three copies of each card in your added games' supported pools, with an original-save backup for restoration. |
| **HD card artwork** | Draws the cards from high-resolution pictures. Needs the separate HD picture download; see below. |
| **New card rewards** | Every card you win is one you do not own yet, and you get three copies of it at once. |
| **Custom opponent decks** | Look at the decks your opponent plays, build your own and choose which ones the opponent uses. |

Executable mods require a supported game revision. The selected game's panel under **Games** says before you press **Play** when its version is not one the mods support. The launcher checks compatibility again before preparing a private launch copy and leaves installed executables and archives unchanged. If a revision is unsupported, untick those mods to launch normally. Another language edition can be such a revision.

A private launch copy for the startup and gameplay mods keeps the Windows compatibility settings of the installed game, such as a compatibility mode or a reduced colour mode. **Run as administrator** is not carried over. Copies for **Play Windowed**, **Original aspect ratio** and **HD card artwork** start without those settings, because their display component replaces the game's own display code. Launch copies for the startup and gameplay mods that have not been started for a month are removed from the launcher's data folder; copies for the display mods stay, because they can hold your screenshots. Changes to launch mods take effect on the next launch. Skipping character interactions can change the sequence of random choices compared with an unmodified run.

[Supported versions and mod details](docs/mods.md) · [Display options](docs/display.md)

### Before using Temporary all cards

**This mod temporarily replaces your shared save. Progress made while it is active belongs to the temporary profile.**

1. Close all three games.
2. Tick **Temporary all cards** in Mods. The launcher backs up the complete original save before unlocking cards.
3. When you want your normal profile back, close all games and untick the mod.

Restoration returns your original cards, decks, statistics and other save fields. **Progress made while the mod was active is not merged into your original profile.** The last temporary save is archived separately. Closing the launcher alone does not turn the mod off; its state survives launcher restarts.

Keep the backup directory: `%LOCALAPPDATA%/PowerOfChaosLauncher/temporary-collection`. Restore your normal profile before changing game locations. If the launcher reports an interrupted transaction, use **Restore original collection** when offered. Do not delete the backups to bypass a recovery message.

This feature requires Windows, a supported card table and an existing shared save that the launcher can identify and write. Choosing a different save just for Collection browsing does not change the mod's write target. [Backup and recovery details](docs/temporary-collection.md).

### HD card artwork

**Draws cards from high-resolution pictures in the card list, deck construction and duels.**

1. Download the [HD card artwork pack v3](https://github.com/BlueHarvey/Power-of-Chaos-Launcher/releases/tag/hd-card-artwork-v3) and extract it completely.
2. In Mods, select **Choose HD image folder** and pick the extracted folder.
3. Tick **HD card artwork** and press Play.

The game plays in a borderless 4:3 picture; Alt+Enter switches to a resizable window. Cards are in HD at every size and also while they move: dealt from the deck, flying to the field, flipping, fading, dimmed, breaking apart when destroyed, or under a translucent effect. Cursor, text, numbers and panels drawn over a card stay as the game drew them.

The Windows download includes the HD component from version 0.3.0 on; only the pictures are a separate download. [Mod details](docs/mods.md#hd-card-artwork) · [What has been verified](docs/hd-renderer-status.md) · [How the component works](tools/HdCards/README.md)

### Custom opponent decks

1. In **Mods**, press **Open opponent decks** and pick a game.
2. Select one of the game's own decks to see its cards. The **i** beside a card shows its text.
3. Press **Copy to my decks** (or **New deck**), add cards with **+**, remove them with **−**, then **Save deck** and give it a name. A deck needs 40 to 80 main cards and at most three copies of a card.
4. Tick the decks the opponent may use. With several ticked, each duel takes one of them at random; with none ticked, the game's own decks are used.
5. Tick **Custom opponent decks** and press Play.

[Mod details](docs/mods.md#custom-opponent-decks)

Local development builds can differ from the public download.

Future built-in mods will arrive through launcher updates. [Release and extension workflow](docs/releases.md).

## Troubleshooting

- **Game not found:** Select the installed game folder or a nearby parent. Discovery searches up to six folder levels below your selection and needs the expected executable, Data.dat and Voice.dat files.
- **Collection count is a dash:** Choose your shared system.dat in Collection and refresh. Missing, busy or unsupported saves cannot produce a reliable count.
- **A mod refuses to launch:** Check the supported versions above. Finding a game folder does not guarantee mod compatibility. Try with the executable/display mods unticked.
- **Files missing after extracting:** Extract the whole launcher ZIP again into a new folder. Do not move only the EXE out of the package.
- **The launcher is started as administrator:** The games then use the machine-wide save location rather than your per-user one, and so does the launcher. Start the launcher the same way each time, or your profiles will look at a different save.
- **Something else went wrong:** The launcher keeps a small diagnostic log, `launcher.log`, in `%LOCALAPPDATA%/PowerOfChaosLauncher`. It holds launcher messages, unexpected errors and local folder paths, and no game data.

For a reproducible bug, [open an issue](https://github.com/BlueHarvey/Power-of-Chaos-Launcher/issues) with the launcher version, Windows version, affected game, enabled mods, full error text and, if you can, `launcher.log`. Please do not attach game executables, archives or personal saves.

## For developers

The launcher is written in C# with Avalonia. Use the .NET SDK pinned in [global.json](global.json).

```sh
dotnet restore PowerOfChaos.Launcher.sln --locked-mode
dotnet build PowerOfChaos.Launcher.sln -c Release --no-restore
dotnet run --project src/PowerOfChaos.Launcher -c Release --no-build
```

Source builds need the appropriate components for display mods; see [display setup](docs/display.md) and [Windows packaging](docs/releases.md).

```sh
dotnet run --project tests/PowerOfChaos.Launcher.Tests -c Release
dotnet run --project tests/PowerOfChaos.Launcher.UiChecks -c Release
python tools/publication_guard.py --working-tree
```

Development tests use synthetic fixtures and fake game processes. They do not execute the original games. Automated checks do not establish gameplay compatibility for every installation or Wine runner.

Keep game files, saves, extracted assets, local settings and build outputs out of Git. Run the publication guard against the working tree and exact commit before publishing. See [publication rules](docs/publication.md) for the full boundary.

## License

The authored launcher code is [MIT licensed](LICENSE). Dependencies retain their own licenses and notices. The separate HD fan-art pack has its own notice and is not covered by the launcher's MIT license.

This is an independent fan project, not an official KONAMI product.
