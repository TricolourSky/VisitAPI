# VisitAPI

**English** | [简体中文](README.zh-CN.md)

A story framework for SPT: it injects the **content packs** authors write into the game's native story system. Quests, trader dialogue, story chapters, notes and profile variables are all built into EFT 1.3's own data and run on the game's own NarrateSystem; the few things the stock game can't do (dialogue points at custom coordinates, video backgrounds in dialogue and the like) are filled in by the client plugin.

> For: **SPT 5.0.0** (EFT 1.3.5) · client plugin + server mod + script editor · current version **1.4.1**
>
> Still on SPT 4.1.x? Use [1.3.7](https://github.com/TricolourSky/VisitAPI/releases/tag/V1.3.7).

![Visit dialogue](docs/Dialogue.png)

## What VisitAPI is

- **It injects story, not traders.** Quests, dialogue, chapters, notes, items, scripted spawns… come in through content packs. The trader itself (name, portrait, assortment) belongs to a trader mod: your own traders are registered by your own trader mod, and the stock traders are already there.
- **One content pack = one folder.** It lives under `SPT_Runtime\user\mods\VisitAPI-Server\packs\`, and the script sources, translations, images, sounds and built data are all inside that folder. Drop it in and it works; take it out and it's gone.
- **Two kinds of content pack**: story for a **custom trader** (registered by your trader mod), and an "add-on pack" that adds dialogue to a **stock trader** (a few lines on Prapor's main page, say). One pack can hold both.
- **The editor ships with it.** `VisitAPI.Editor.exe` writes scripts (`.dlg`) and quests, and builds them straight into the content pack when you save. The full script syntax (nodes, options, conditions, trigger points, quests, chapters…) is on the editor's Guide page; this README doesn't repeat it. The editor's interface comes in Chinese and English, and build errors, warnings and notices follow the interface language; the server log gives every line in both Chinese and English.

## Features

### Dialogue

- **Visit dialogue** - Custom traders get the stock Visit button too, and it opens the dialogue you wrote.
- **Extra lines for stock traders** - Add your own options to the main page of 12 stock traders such as Prapor and Therapist. Several packs can do it at once.
- **Branching options** - Options show or hide based on quest progress, carried items and earlier choices. The opening line can also change with level and standing.
- **Options that do things** - One click can accept or complete a quest, hand over items, or change standing.
- **Key decision window** - A confirmation window with two pictures appears before an important choice.
- **Backgrounds and sound** - Give any dialogue pictures, videos, music, voice lines or your own 3D scene.
- **Stock animations and voices** - Lines written for a stock trader can use his own animations and Russian voice clips.
- **Multiple languages** - One translation file per language. The game picks the right one and falls back to English.

### Quests and chapters

- **Quests** - Standard SPT quest format, with objectives, rewards and mail.
- **Story chapters** - Shown in the stock Story tab with a banner, objectives, journal and related items. A chapter can have several endings.
- **Any-one-of objectives** - Group several objectives so that finishing any one of them is enough.
- **Chat invites** - When a quest becomes available, the trader messages the player, and one click opens the dialogue.
- **Timed contact** - A trader can get in touch after a delay, with a gold phone badge on the portrait.
- **Story items** - Quest items can have their own models and set spawn points on the map.

### Raids and hideout

- **Trigger points** - Walking to a set spot can open a dialogue, or accept or complete a quest.
- **Hint cards** - A small card slides in on the right when the player enters a raid, reaches a place or moves a quest forward.
- **Characters in raids** - Story characters can appear in a raid. Press F to talk to them.
- **Scripted spawns** - Spawn enemies or allies at a set place based on quest progress, and let them walk a route.
- **AI teammates** - A story can unlock up to four teammates who join your raid and follow voice commands.
- **Characters in the hideout** - They walk around, sit down and look at the player. Press F to talk.

## Installing

**Requirements**: SPT 5.0.0 (EFT 1.3.5.48982). No other mods are needed. Only the editor also needs the .NET 10 Desktop Runtime (x64, [download](https://dotnet.microsoft.com/download/dotnet/10.0)), which SPT itself doesn't use; without it, double-clicking the editor brings up .NET's download prompt.

Download `VisitAPI-1.4.1.zip` from [Releases](https://github.com/TricolourSky/VisitAPI/releases), close the game and the SPT server, and extract it into the game's root folder (the one that holds `BepInEx` and `SPT_Runtime`). You get:

```
BepInEx\plugins\VisitAPI\VisitAPI.Client.dll    client plugin
BepInEx\plugins\VisitAPI\VisitAPI.Fika.dll      co-op part, only loads when Fika is installed
SPT_Runtime\user\mods\VisitAPI-Server\
    VisitAPI-Server.dll                         server mod
    packs\                                      content packs go here, one folder each
    examples\                                   sample pack; copy it into packs\ to use it
VisitAPI.Editor.exe                             script editor (only needed to write story)
```

VisitAPI has no story of its own, so it's normal to see no change at this point.

- **Installing a content pack**: put its folder in `packs\`, then **restart the SPT server, then the game**. The server reads content packs once, at startup; the game reads the dialogue and trigger tables as it starts (pictures and sounds are fetched the first time they're used).
- **Removing a content pack**: close the server and the game, and take the folder out of `packs\`.
  - The profile keeps working. SPT 5.0 sets the pack's quests, items and mail aside and gives them back if you put the pack in again. To be safe, back up `SPT_Runtime\user\profiles\` first.
- **The editor**: keep it in the game's root folder (it finds the game from its own location). Double-click it: by default it opens in its own window (this needs the WebView2 runtime; without it, it opens in your browser), it listens only on this machine (`127.0.0.1`), and it quits when you close the window. First pick a content pack on the **Content pack** plate in the top bar (the Dialogue, Chapters, Quests and Hints pages share one pack); the Dialogue page reads and writes that pack's scripts. To start a new pack, choose **+ New content pack…** in the plate's card and give it a name: the editor creates the folders and a minimal `pack.json`, and switches to it. The editor keeps its own settings, logs and backups in `%LOCALAPPDATA%\VisitAPI Editor\` (one folder per game folder; the last row of the About page opens it), so the game's root folder holds only the exe. To remove the editor completely, delete that folder and `%TEMP%\.net\VisitAPI.Editor\` too.
- **Upgrading from 4.1**: for 4.1 scripts, press **Open** on the editor's Dialogue page and choose **Import from 4.1.6…** to convert them to the new syntax. 4.1 quests and chapters are not converted; you need to rebuild them in the editor. The EFT11 add-on is for 4.1 only.

## What a content pack looks like

```
packs\<pack name>\
```

| File / folder | What goes in | Who writes it |
|---|---|---|
| `pack.json` | the pack's ID card (see below) | made by the editor, filled in by you |
| `scripts\` | scripts `<traderId>.dlg` and their translations `<traderId>.<lang>.loc`. The game doesn't read them; the editor reads and writes them | the editor's Dialogue page |
| `quests\`, `locales\` | quests, text (`quests\<traderId>_starter.json` is built from the script — don't edit it) | the editor's Quests page |
| `zones\` | quest zones, dialogue trigger points (`<traderId>.json` is built from the script); subtitles, press-F use points and timed zones go in a separate hand-written file | the editor / by hand |
| `hints\` | hint windows: `.hints` sources + the `.json` built from them | the editor |
| `dialogue\` `media\` `finish\` `fail\` `confirm\` `standing\` `talk\` `screens\` `scene\` | native data built from the scripts | the editor, when you save — **don't edit by hand** |
| `editor-build.json` | the editor's ledger: which files it generated (the game doesn't read it) | the editor |
| `images\dialogue\` | dialogue backgrounds `.png` / `.jpg`, videos `.mp4` / `.webm` | you |
| `images\choices\` | the two pictures of a key-choice window, `<key>_yes.png` / `<key>_no.png` (700×410) | you |
| `images\banners\`, `images\icons\` | quest banners, chapter icons | you |
| `audio\` | voice and music in dialogue, `.wav` only (PCM 8/16/24/32-bit or 32-bit float) | you |
| `voice\<traderId>\` | recordings for `voice` on a custom trader's lines (see "Your own voice and lip-sync") | you |
| `scenes\` | your own 3D scene bundles (for `scene` in a script header) | you |
| `npcs\` `spawns\` `routes\` `effects\` `playerspawn\` `companions\` | in-raid NPC talk, scripted spawns, routes, body effects after a dialogue, fixed player spawns, in-raid companions | by hand |
| `hideout\` `poses\` `motions\` | characters in the hideout that you can talk to with F; given spots and paths they walk around on their own, sit down at a sofa and look at the player who comes close; plus their poses and motions | by hand |
| `items\` + `bundles.json` + `bundles\`, `loot\` | quest items (templates, models) and their spawn points on the maps | by hand |
| `variables\`, `botloot\` | variable groups, items that bots carry | by hand |

- The folders marked "by hand" have no format documentation yet; follow an existing pack.
- `map` in hand-written `spawns` and `locations` in `zones` / `npcs` take the game's map ids (case-insensitive: Customs is `bigmap`, Factory `factory4_day`, the hideout `hideout`); a wrong one is named in the server log at startup.
- Packs load in folder-name order. When two packs carry the same id (a quest, an item, a text key, a story spawn, a raid NPC…), the server log names it and the pack loaded first wins. Routes don't clash: a spawn uses the route from its own pack, and only borrows another pack's route of that name when its own pack has none (if several packs have one, the first is used and the log mentions it). Hand-written `talk` / `join` in spawns and effects can point at a node of an add-on script too (`script` is the trader id; the pack's own script is tried first).
- Every folder in `packs\` is a pack, so don't keep backups or copies in there; when two packs have the same name, the later one isn't loaded at all (the log names it).
- **Don't rename a pack's folder once it's out**: the ids of add-on scripts and hint windows are computed from it, so renaming it breaks players' saved progress.
- A pack that carries model bundles (`bundles.json` + `bundles\`) should have a folder name in plain English letters, without spaces.
- A `traders\` folder in a pack registers no trader; the server only warns about it at startup (see the next section).

**pack.json**

```json
{
  "name": "My Story",
  "version": "1.0.0",
  "author": "",
  "description": { "ch": "一句话介绍", "en": "One-line description" },
  "requires": "~1.4",
  "needs": ["Another Pack"]
}
```

- `name`: the pack's name; the folder name if left out.
- `requires`: which VisitAPI versions the pack needs; optional. If it doesn't match, the server logs an error at startup and loads the pack anyway.
- `needs`: packs recommended alongside this one (by name or folder name); a missing one is only a notice.
- `version` / `author` / `description`: for people to read; VisitAPI doesn't read them.
- `escort` (optional): the AI teammates' settings (`role` bot type, `difficulty`, `names` / `nameTypes` / `excludeNames` for naming them, `label` for what they're called, `allies` for friendly bot types). `allies` takes bot type names (case-insensitive): VisitAPI doesn't force the teammates and these bot types into enemies, they follow the game's own friend-or-foe rules; without it no bot type counts as friendly. For Black Division teammates, for example: `"allies": ["blackDivision", "bossBullyBlackDiv", "followerBullyBlackDiv", "pmcBotBlackDiv", "pmcBotBlackDivSeason"]` (every bot type in the game whose name contains BlackDiv). If several packs have one, the first by folder name counts. Teammates unlock when a script does `set escort_max=N` (1–4); only custom-trader scripts count.
- The server reads a folder without `pack.json` anyway (using the folder name); picking it in the editor writes a minimal `pack.json` into it.

## Content packs for a custom trader

The trader is registered by **your own trader mod** (name, portrait, assortment…) — follow SPT's own trader mod tutorial for that; VisitAPI doesn't touch any of it. The only things to line up:

- Register the trader in SPT's `TraderRegistration` load stage. VisitAPI hangs the dialogue on the trader in the later `PostLoad` stage; a trader that isn't in the trader table by then gets no dialogue (the server log reports it missing from the trader table).
- Leave `mainDialogue` empty in the trader's `base.json`: VisitAPI fills in the dialogue built from the script when the server starts.
- Name the script `<traderId>.dlg`, with the header line `trader  Name  traderId`. The name only shows in the editor; the name in game (and its translations) comes from your trader mod.
- Keep a custom trader's script in one pack only: if two packs both have one, the one loaded later doesn't attach.
- Once installed, the Visit button on the trader screen works and opens the dialogue. If the trader is unlocked by a quest in the pack (a trader-unlock quest reward), VisitAPI hides the trader from the trader list until then; for old profiles that have no record of this trader, VisitAPI adds one when the server starts.

## Adding dialogue to a stock trader (add-on packs)

A stock trader's main page has a placeholder row the stock game left for "embedded quests", where the game embeds dialogue hung on quests. VisitAPI takes that stock route: you write an "add-on script", and at startup the server makes an invisible hidden quest to hang it on. Not one line of the stock dialogue files changes, and several packs adding lines to the same trader each hang their own without getting in each other's way.

### Writing one

The full sample is in [`examples\Prapor Addon\`](examples/Prapor%20Addon/); copy the whole folder into `packs\` and it works. Its script is `scripts\54cb50c76803fa8b248b4571.dlg` (written in Chinese, with an English `.en.loc` next to it; shown here in English):

```
addon
trader  Prapor  54cb50c76803fa8b248b4571
start   open

<open>
- (VisitAPI sample) How have you been?  -> chat

<chat>
Can't complain. The roads are rough these days, so bring a few extra mags when you head out.  -> chat2  anim SmallYes2  voice GreetPos1

<chat2>
If you have business, say it. Otherwise don't keep me from my trade.  anim GetOut4  voice AboutOrd5
- Back to business.  -> @start
- I'll be going.
```

In game, Prapor's main page gets "(VisitAPI sample) How have you been?" at the top. Pick it and he says two lines (with stock motions and his Russian voice); "Back to business." goes back to his main page, and "I'll be going." closes the dialogue.

- Write an `addon` line in the header. When the editor saves a script for a stock trader that can take added lines, it adds the line itself. The file name and the `trader` line use the trader id as usual.
- The options in the **opening node** (the one `start` names) are the lines that go onto the main page:
  - player options only — no trader lines, no narration;
  - every option needs `-> node` into another node of this script;
  - on those options, only `if` / `ifnot` / `ifvar` / `done` / `once` / `set` (when the option shows, setting a variable). Taking quests, handing things over, changing standing and the like go in the nodes after it.
- Going back to the main page is `-> @start`. No jumping back to the opening node, and no jumping into another script.
- **Not allowed** (the build stops on them): narration `>` (a stock trader's dialogue has none; put it in a line or an option), `when` / `first` / `tab` / `scene`, and trigger points that open the dialogue (trigger points that take, finish or fail a quest or start a chapter are fine).
- **Don't use** `bg`, `bgm` or `audio`: the build doesn't stop them, but a stock trader has his own 3D room. `bg` covers the room with a flat picture; `audio` / `bgm` come out of the plugin's speaker rather than the trader's mouth, and `bgm` keeps playing after you're back on the main page. For voice, use `voice` from the next section.
- The story page's visit button beside a quest objective (text key `<conditionId> talk`) is only for custom traders: quests in an add-on script don't get one. The gold phone on a trader's portrait (`dialogOnly` quests, timed quests) lights up on stock traders too, meaning "go talk to him": clicking the trader opens his 3D room as usual, with your added options on the main page; only custom traders get the gold Visit button.
- In-raid "press F to use" points (`interact` under a zone's `subtitles`) don't need a `trader`: the game's "press F" prompt doesn't look at it.

### Traders that take added lines

| Can | Can't |
|---|---|
| Prapor, Therapist, Fence, Skier, Mechanic, Ragman, Jaeger, Lightkeeper, BTR (`trader_btr`), Kerman (`trader_kerman`), Voevoda (`trader_voevoda`), the Scientist (`trader_scientist`) | Peacekeeper, Ref, Taran (no main dialogue in the stock game); the radio (`trader_radio`, no spot on its main page for embedded options) |

The added options appear where the stock "embedded quests" row sits: on most traders that is the first option of the main page, on Mechanic the third, and on Lightkeeper and the Scientist the second. The editor won't let you save an add-on script for a trader that can't take one.

### What the profile gains

Each add-on script comes with one hidden quest (under `trader_player`, invisible in the quest lists). SPT starts it when it hands out quests and writes it into the profile as in progress, where it stays without affecting any other quest; once the pack is removed, SPT cleans it up the next time that profile logs in.

## Stock motions and voices

After a trader's line, write:

```
Can't complain. The roads are rough these days, so bring a few extra mags when you head out.  -> chat2  anim SmallYes2  voice GreetPos1
```

- `anim name` is one of the trader's body motions; `voice name` is a stock recorded voice line (Russian) together with its lip-sync. One of each per line, and on trader lines only (on narration, an option or a node header the build reports an error); `voice` and `audio` on the same line are either-or.
- The names must be ones that **the trader saying the line** uses in the stock game: each trader's motions are his own set (Therapist can't do Prapor's), and the voices are recorded trader by trader too.
- No timings to fill in: at startup the server takes them from the stock line that uses the name, and the subtitle lasts as long as the voice. A wrong name is named in the server log; the line still shows, just without the sound or the motion.
- You only see them at stock traders with a 3D room: Prapor, Therapist, Fence, Skier, Mechanic, Ragman, Jaeger (Peacekeeper has a room but can't take added lines). Lightkeeper, Kerman, Voevoda and the Scientist have stock voices but no motions, and whether their flat dialogue screens play them hasn't been tested yet; BTR has neither.
- In the editor you don't need to remember names: **Stock motion · voice**, the rightmost button at the top right of the line box, lists the trader's stock motions and voices together with the stock lines that use them, and you can search them.
- One trader line per node. Lines spoken one after another go in separate nodes joined with `-> next node`, and in game they follow straight on as in the stock dialogue (with two lines in one node, the editor can show the script but not edit it).

## Your own voice and lip-sync (interface)

VisitAPI only hands the name to the game; it doesn't turn recordings into lip-sync.

- Stock traders: write `voice name seconds` (e.g. `voice my_line_01 4.2`, at most 600 seconds). The server doesn't check the stock data and doesn't warn; the name goes to the game as it is, and the line holds for `seconds` seconds, subtitle included. For the trader to speak in his 3D room with his mouth moving, your own client plugin has to register the recording and its uLipSync-baked lip-sync under that name in that trader's lip-sync table (the `LipSyncDictionary` on the trader in the room; the game ships uLipSync). VisitAPI hasn't tested this route.
- Custom traders: write `voice name`, and the plugin plays the recording `voice\<traderId>\<name>.wav` from the pack (WAV only; in the flat dialogue screen, without lip-sync); if the pack has no such file, the server log says so. `anim` does nothing on a custom trader, and the server log says that too.

## Example

- [`examples\Prapor Addon\`](examples/Prapor%20Addon/): one small-talk option on Prapor's main page, and he answers with two lines, both with stock motions and voices. No quests, no profile variables. Copy the whole folder into `packs\`, restart the server, then the game, and click Visit at Prapor's to see it; when you're done with it, just take the folder out.

## Configuration

`BepInEx\config\com.sora.visitapi.cfg`, created the first time you start the game:

| Key | Default | What it does |
|---|---|---|
| `[Dialogue]` `VoiceVolume` | `1` | volume of dialogue voice lines (0–1), on top of the game's own sliders |
| `[Dialogue]` `BgmVolume` | `0.5` | volume of dialogue background music (0–1), on top of the game's music slider |
| `[Dialogue]` `Scenes` | `true` | load author-made 3D scenes; turn it off to always use flat backgrounds |
| `[General]` `Verbose` | `false` | write extra diagnostic lines to the log; turn it on only when reporting a problem |
| `[Triggers]` `SpawnCheckDelaySeconds` | `20` | if the player spawns inside a trigger zone, wait at least this many seconds before it fires |
| `[Triggers]` `SpawnCheckDistanceMeters` | `10` | same case: the player must also have moved this far from the spawn point |

Need coordinates for a trigger point? Press **F11** in the hideout or in a raid, and `BepInEx\LogOutput.log` gets a `[coord] (x, y, z)  location=…` line.

## Known issues

- **Fika**: every machine that joins the raid needs the client plugin (the folder `BepInEx\plugins\VisitAPI`), a headless host included. Content packs only go on the server. Story characters that show up in the raid and join you come no matter who hosts, headless hosts included. AI teammates you invite to your group from the main menu (`escort`) only come when you play alone or host the raid yourself, not in raids you join or raids run by a headless host.
- **Some content is still written by hand**: raid characters, scripted spawns, hideout characters and story items have no page in the editor yet. For now, use an existing pack as a reference.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and an installed copy of SPT 5.0.0. Start the game once before building the client: it references `BepInEx\interop\`, which is generated on first launch. The server mod references the official NuGet packages.

```
dotnet build Client\VisitAPI.Client.csproj -c Release -p:GameDir=<your SPT folder>
dotnet build Server\VisitAPI.Server.csproj -c Release -p:SptDir=<your SPT folder>\SPT_Runtime
dotnet build Fika\VisitAPI.Fika.csproj -c Release -p:GameDir=<your SPT folder>
```

The last one is the small co-op part and needs Fika installed in that folder. The build copies the DLLs into the game folder; add `-p:SkipDeploy=true` to build without copying.

| Folder | What it is |
|---|---|
| `Client\` | client plugin (BepInEx 6, IL2CPP) |
| `Fika\` | co-op messages for Fika; loaded by the client plugin only when Fika is installed |
| `Server\` | server mod |
| `Compiler\` | the `.dlg` script compiler; the [editor](https://github.com/TricolourSky/VisitAPI-Editor) is built with this same source |
| `tools\DlgConvert\` | converts 4.1 scripts to the new syntax; the editor's import uses it |
| `examples\` | sample content pack |

## Contributing

Issues and pull requests are welcome. Please read [CONTRIBUTING.md](CONTRIBUTING.md) first, and don't attach game files, decompiled sources or extracted assets.

## License

VisitAPI and VisitAPI Editor are released under the [MIT License](LICENSE), Copyright (c) 2026 TricolourSky. Content packs made with VisitAPI belong to their own authors; check each pack for its license.

This repository contains no game assets. Not affiliated with Battlestate Games or the SPT team.
