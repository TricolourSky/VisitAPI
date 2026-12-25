# VisitAPI

[English](README.md) | **简体中文**

给 SPT 用的剧情框架：把作者写的**内容包**注入游戏原生的剧情系统。任务、商人对话、剧情章节、日记、存档变量，都编成 EFT 1.3 自带的数据，走游戏自己的 NarrateSystem；原生做不到的少数几样（按自定义坐标放的对话点、对话里的视频背景这类）由客户端插件补上。

> 适用：**SPT 5.0.0**（EFT 1.3.5）· 客户端插件 + 服务端模组 + 剧本编辑器 · 当前版本 **1.4.1**
>
> 还在用 SPT 4.1.x，请装 [1.3.7](https://github.com/TricolourSky/VisitAPI/releases/tag/V1.3.7)。

![访问对话](docs/Dialogue.png)

## VisitAPI 是什么

- **只注入剧情，不登记商人。** 任务、对话、章节、日记、物品、刷兵……由内容包带进来；商人本身（名字、头像、货架）归商人模组管：你自己的商人用你自己的商人模组登记，原版商人本来就在。
- **一个内容包 = 一个文件夹。** 放在 `SPT_Runtime\user\mods\VisitAPI-Server\packs\` 下面，剧本原文、译文、图片、声音、编译出来的数据都在这个文件夹里。放进去就生效，拿走就没了。
- **两种内容包**：给**自定义商人**讲故事的（商人由你的商人模组登记），和给**原版商人**加对话的「添加包」（比如给 Prapor 的入口页加几句话）。一个包里两种都可以有。
- **编辑器跟着一起发。** `VisitAPI.Editor.exe` 用来写剧本（`.dlg`）和任务，保存时直接编译进内容包。完整的剧本写法（节点、选项、条件、触发点、任务、章节……）在编辑器的「使用说明」页，这份 README 不重复。编辑器界面有中英两套，编译报错、警告和提示跟着界面语言走；服务端日志每行中英两份。

## 功能

### 对话

- **访问对话** - 自定义商人也能用原版的「访问」按钮，点开就是你写的对话。
- **给原版商人加话** - 在 Prapor、Therapist 等 12 位原版商人的入口页加上自己的选项，几个包可以同时加。
- **分支选项** - 选项能按任务进度、背包物品和玩家之前的选择出现或隐藏，开场白还能按等级和好感换。
- **选项做事** - 点一句话就能接任务、交任务、上交物品、加减好感。
- **关键抉择窗** - 做重要决定之前，弹出带两张图的确认窗。
- **背景和声音** - 每段对话都能配图片、视频、音乐、语音，也能放自己做的 3D 场景。
- **原版动作和语音** - 给原版商人写的台词，可以用他自己的动作和俄语原声。
- **多语言** - 一种语言一份译文，游戏自动显示对应的那份，没译的先用英文顶上。

### 任务和章节

- **任务** - 标准 SPT 任务格式，目标、奖励、邮件都能写。
- **剧情章节** - 显示在原版剧情页里，带横幅、目标、日记和相关物品，可以做多个结局。
- **多选一目标** - 几个目标编成一组，做完任意一个就算过。
- **聊天邀请** - 任务可以接的时候，商人在聊天里发信，点一下就进对话。
- **定时联系** - 商人隔一段时间再来找玩家，头像上亮起金色电话。
- **剧情道具** - 任务物品可以带自己的模型，并指定在地图上的刷新点。

### 战局和藏身处

- **触发点** - 玩家走到指定位置，就能打开对话，或者接任务、交任务。
- **提示小窗** - 进图、走到某处、任务推进时，屏幕右侧弹出一张小卡。
- **战局角色** - 剧情角色可以出现在战局里，按 F 就能聊。
- **剧情刷兵** - 按任务进度在指定位置刷出敌人或同伴，还能让他们沿路线走。
- **AI 队友** - 剧情可以解锁最多 4 名队友，跟你一起进战局，听语音指令行动。
- **藏身处角色** - 角色会在藏身处走动、坐下、看向玩家，按 F 聊天。

## 安装

**前提**：SPT 5.0.0（EFT 1.3.5.48982），不依赖别的模组。只有编辑器另外要 .NET 10 桌面运行时（.NET Desktop Runtime 10，x64，[下载](https://dotnet.microsoft.com/download/dotnet/10.0)）—— SPT 自己用不到它，没装的话双击编辑器会弹 .NET 的下载提示。

从 [Releases](https://github.com/TricolourSky/VisitAPI/releases) 下载 `VisitAPI-1.4.1.zip`，关掉游戏和 SPT 服务端，解压到游戏根目录（`BepInEx` 和 `SPT_Runtime` 所在的那一层），会得到：

```
BepInEx\plugins\VisitAPI\VisitAPI.Client.dll    客户端插件
BepInEx\plugins\VisitAPI\VisitAPI.Fika.dll      联机用，装了 FIKA 才会加载
SPT_Runtime\user\mods\VisitAPI-Server\
    VisitAPI-Server.dll                         服务端模组
    packs\                                      内容包放这里，一个包一个文件夹
    examples\                                   示例包，要用就拷进 packs\
VisitAPI.Editor.exe                             剧本编辑器（写剧情才用得上）
```

VisitAPI 本身不带剧情，装完看不到变化是正常的。

- **装内容包**：把包的文件夹放进 `packs\`，然后**重启 SPT 服务端、再开游戏**。服务端只在启动时读一次内容包；游戏一打开就把对话、触发点这些表读一遍（图片、声音第一次用到时才去取）。
- **撤内容包**：关掉服务端和游戏，把文件夹从 `packs\` 拿走。
  - 存档照常能用。SPT 5.0 会把这个包的任务、物品和邮件单独收起来，装回来再还给你。保险起见，先备份一次 `SPT_Runtime\user\profiles\`。
- **编辑器**：放在游戏根目录（它从自己的位置找游戏）。双击打开，默认开自己的窗口（要 WebView2 运行时，没有就用浏览器打开），只在本机 `127.0.0.1` 上，关掉窗口就退出。先点顶栏的「内容包」牌子选一个内容包（对话、章节、任务、提示窗四页用的是同一个包），对话页读写的就是这个包的剧本。新建一个包：在牌子的下拉卡里点「＋ 新建内容包…」、填个名字，编辑器会建好文件夹和一份最小的 `pack.json`，并换过去。编辑器自己的设置、日志和备份放在 `%LOCALAPPDATA%\VisitAPI Editor\` 里（每个游戏目录一个文件夹，「介绍」页最后一行能直接打开），游戏根目录只留这一个 exe；删编辑器时想清干净，就把这个文件夹和 `%TEMP%\.net\VisitAPI.Editor\` 一起删。
- **从 4.1 升级**：4.1 的剧本在编辑器「对话」页点「打开」，选「从 4.1.6 导入…」就能转成新写法；4.1 的任务和章节不会跟着转换，要在编辑器里重新做。4.1 用的 EFT11 附加包，5.0 不用装。

## 内容包长什么样

```
packs\<包名>\
```

| 文件 / 文件夹 | 放什么 | 谁来写 |
|---|---|---|
| `pack.json` | 包的名片（见下） | 编辑器建，你来填 |
| `scripts\` | 剧本 `<商人id>.dlg` 和它的译文 `<商人id>.<语言>.loc`。游戏不读，编辑器读写 | 编辑器对话页 |
| `quests\`、`locales\` | 任务、文案（`quests\<商人id>_starter.json` 是剧本编出来的，别手改） | 编辑器任务页 |
| `zones\` | 任务区域、对话触发点（`<商人id>.json` 是剧本编出来的）；字幕、「按 F 使用」点、计时区另建文件手写 | 编辑器 / 手写 |
| `hints\` | 提示小窗：`.hints` 原稿 + 编出来的 `.json` | 编辑器 |
| `dialogue\` `media\` `finish\` `fail\` `confirm\` `standing\` `talk\` `screens\` `scene\` | 剧本编出来的原生数据 | 编辑器保存时生成，**别手改** |
| `editor-build.json` | 编辑器的账本：哪些文件是它生成的（游戏不读） | 编辑器 |
| `images\dialogue\` | 对话背景 `.png` / `.jpg`，视频 `.mp4` / `.webm` | 你放 |
| `images\choices\` | 关键抉择窗的两张图 `<键名>_yes.png` / `<键名>_no.png`（700×410） | 你放 |
| `images\banners\`、`images\icons\` | 任务横幅、章节图标 | 你放 |
| `audio\` | 对话里的语音和音乐，只支持 `.wav`（PCM 8/16/24/32 位或 32 位浮点） | 你放 |
| `voice\<商人id>\` | 自定义商人台词上 `voice` 用的录音（见「自己的配音和嘴型」一节） | 你放 |
| `scenes\` | 自制 3D 场景包（剧本文件头 `scene` 用） | 你放 |
| `npcs\` `spawns\` `routes\` `effects\` `playerspawn\` `companions\` | 战局 NPC 对话、剧情刷兵、路线、对话后的身体效果、固定出生点、战局同伴 | 手写 |
| `hideout\` `poses\` `motions\` | 藏身处里的角色：能对着按 F 聊天；写了站点和路线的会自己走动、到了沙发就坐下、玩家走近会看过来；和他们的姿势、动作 | 手写 |
| `items\` + `bundles.json` + `bundles\`、`loot\` | 任务物品（模板、模型）和它们在地图上的刷新点 | 手写 |
| `variables\`、`botloot\` | 变量组、改 BOT 身上带的物品 | 手写 |

- 标「手写」的这几类目前还没有格式说明，只能照现成的包写。
- 标「手写」的 `spawns` 的 `map`、`zones` / `npcs` 的 `locations` 写游戏的地图 id（不分大小写：海关 `bigmap`、工厂 `factory4_day`、藏身处 `hideout`）；写错了开服日志会点名。
- 包按文件夹名的顺序加载。两个包带了同一个 id（任务、物品、文案键、剧情刷兵、战局 NPC……），服务端日志里点名，先加载的那个算。路线不算撞：刷兵用的路线先找自己包里的，自己包里没有才按名字借别的包的（好几个包都有时用排在前面的那个，日志提醒一句）。手写的 spawns / effects 里 `talk` / `join` 也能指加话剧本的节点（`script` 写商人 id，先找自己包里的剧本）。
- `packs\` 里每个文件夹都当一个包，别把备份、副本放进去；两个包的包名一样时，后一个整个不加载（日志点名）。
- **包的文件夹名发出去以后别改**：加话剧本和提示小窗的 id 是按它算的，改了玩家存档里的进度就对不上了。
- 带模型包（`bundles.json` + `bundles\`）的包，文件夹名用英文、不带空格。
- 包里放 `traders\` 不会登记商人，开服只会提醒一句（见下一节）。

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

- `name`：包名，不写就用文件夹名。
- `requires`：要哪个版本的 VisitAPI，可以不写；写了对不上，开服报错但照样加载。
- `needs`：建议一起装的包（写包名或文件夹名），没装只提示。
- `version` / `author` / `description`：给人看的，VisitAPI 不读。
- `escort`（可选）：AI 队友的设置（`role` 兵种、`difficulty` 难度、`names` / `nameTypes` / `excludeNames` 起名、`label` 称呼、`allies` 同阵营的兵种）。`allies` 写兵种名（不分大小写）：VisitAPI 不强行让队友和这些兵种互为敌人，照游戏自己的敌我来；不写就谁都不算同阵营。比如队友是黑色军团时写 `"allies": ["blackDivision", "bossBullyBlackDiv", "followerBullyBlackDiv", "pmcBotBlackDiv", "pmcBotBlackDivSeason"]`（游戏里名字带 BlackDiv 的全部兵种）。几个包都写了，按文件夹名排在最前面的那个算。队友要剧本里 `set escort_max=N`（1～4）才解锁，只认自定义商人的剧本。
- 没有 `pack.json` 的文件夹服务端照读（用文件夹名当包名）；在编辑器里选中它时会自动补一份最小的 `pack.json`。

## 自定义商人的内容包

商人用**你自己的商人模组**登记（名字、头像、货架……），照 SPT 官方的商人模组教程写就行，VisitAPI 不管这些。要配合的只有几点：

- 商人在 SPT 的 `TraderRegistration` 那一档登记。VisitAPI 在后面的 `PostLoad` 档才把对话挂到商人身上；那时商人还不在商人表里，对话就挂不上（开服日志会说「不在商人表里」）。
- 商人 `base.json` 的 `mainDialogue` 留空：VisitAPI 开服时自动填成剧本编出来的那段对话。
- 剧本文件叫 `<商人id>.dlg`，文件头写 `trader  名字  商人id`。这个名字只在编辑器里显示，游戏里的名字（和各语言译名）来自你的商人模组。
- 一个自定义商人的剧本只放在一个包里：两个包都写，后加载的那份接不上。
- 装好以后，商人页的「访问」按钮就能点，点了开对话。商人要靠包里的任务解锁的话（任务奖励里解锁这个商人），解锁前 VisitAPI 会把他从商人列表里藏起来；老存档里没有这个商人的记录，VisitAPI 开服时补上。

## 给原版商人加对话（添加包）

原版商人的入口页上有一行原版留的「嵌入任务」占位，游戏会把挂在任务上的对话嵌到那里。VisitAPI 走的就是这条原版的路：你写一份「加话剧本」，服务端开服时自动造一条看不见的隐藏任务把它挂上去。原版的对话文件一行都不改；几个包给同一个商人加话，各挂各的，不打架。

### 写法

完整示例在 [`examples\Prapor Addon\`](examples/Prapor%20Addon/)，整个文件夹拷进 `packs\` 就能用。剧本 `scripts\54cb50c76803fa8b248b4571.dlg`：

```
addon
trader  Prapor  54cb50c76803fa8b248b4571
start   open

<open>
- （VisitAPI 示例）最近怎么样？  -> chat

<chat>
还凑合。最近路上不太平，出门多带几个弹匣。  -> chat2  anim SmallYes2  voice GreetPos1

<chat2>
有正事就说，没事别耽误我做生意。  anim GetOut4  voice AboutOrd5
- 回到正题。  -> @start
- 我先走了。
```

进游戏后，Prapor 的入口页最上面多出「（VisitAPI 示例）最近怎么样？」。点进去他说两句（带原版动作和俄语原声），「回到正题。」回到他的入口页，「我先走了。」关掉对话。

- 文件头写一行 `addon`。编辑器存盘时发现商人是能加话的原版商人，会自己补上。文件名和 `trader` 行照常写商人 id。
- **开场节点**（`start` 指的那个）里的选项，就是嵌进入口页的那几句：
  - 只能写玩家选项，不能写台词、旁白；
  - 每个选项都要 `-> 节点`，进本剧本的另一个节点；
  - 选项上只能写 `if` / `ifnot` / `ifvar` / `done` / `once` / `set`（管什么时候出现、记个变量）。接任务、交东西、改好感这些写到后面的节点里。
- 回入口页写 `-> @start`。不能跳回开场节点，也不能跳到别的剧本。
- **不能写**（编译直接报错）：旁白 `>`（原版商人的对话没有旁白，要交代的写进台词或选项）、`when` / `first` / `tab` / `scene`、打开对话的触发点（接任务 / 交任务 / 让任务失败、开章节的触发点照常能写）。
- **别用** `bg`、`bgm`、`audio`：编译器不拦，但原版商人有自己的 3D 房间。`bg` 会拿一张平面图盖住房间；`audio` / `bgm` 从插件的喇叭出声，不是商人嘴里说的，`bgm` 回到入口页还接着放。配音用下一节的 `voice`。
- 剧情页任务目标旁的「对话」按钮（文案 `<条件id> talk`）只给自定义商人：加话剧本里的任务不会出这个按钮。商人头像上的金色电话（`dialogOnly` 任务、定时任务）原版商人也会亮，意思是「去他那儿对话」：点商人照常进 3D 房间，加的选项就在入口页上；「访问」按钮变金色只有自定义商人。
- 战局里「按 F 使用」的点（区域 `subtitles` 里的 `interact`）可以不写 `trader`：游戏的「按 F」提示不看商人，写不写都一样。

### 能加话的商人

| 能加 | 加不了 |
|---|---|
| Prapor、Therapist、Fence、Skier、Mechanic、Ragman、Jaeger、Lightkeeper（灯塔看守人）、BTR（`trader_btr`）、Kerman（`trader_kerman`）、Voevoda（`trader_voevoda`）、科学家（`trader_scientist`） | Peacekeeper、Ref、Taran（原版没有入口对话）；电台（`trader_radio`，入口页没有能嵌选项的位置） |

加的选项出现在原版「嵌入任务」那一行的位置：多数商人是入口页第一个选项，Mechanic 是第三个，Lightkeeper 和科学家是第二个。编辑器不让你给加不了的商人存加话剧本。

### 存档里会多什么

每份加话剧本对应一条隐藏任务（挂在 `trader_player` 名下，任务列表里看不见）。SPT 发任务时会把它开成「进行中」写进存档，之后一直停在那里，不影响别的任务；撤包后下次用这个存档登录游戏时 SPT 自己清掉。

## 原版动作 · 语音

在 NPC 台词后面写：

```
还凑合。最近路上不太平，出门多带几个弹匣。  -> chat2  anim SmallYes2  voice GreetPos1
```

- `anim 动作名` 是商人的身体动作，`voice 语音名` 是原版录好的语音（俄语）连同嘴型。一句各写一个，只能写在台词上（旁白、选项、节点头写了编译报错）；同一句 `voice` 和 `audio` 只能二选一。
- 名字要用**说这句话的那个商人**原版用过的：每个商人的动作是他自己那套（Prapor 的动作 Therapist 做不了），语音也是各录各的。
- 时长不用填：服务端开服时照原版用过这个名字的那句填上，字幕跟语音一样长。名字不对，开服日志里点名，那句照常显示，只是没有声音或动作。
- 只在有 3D 房间的原版商人那里看得到：Prapor、Therapist、Fence、Skier、Mechanic、Ragman、Jaeger（Peacekeeper 也有房间，但加不了话）。Lightkeeper、Kerman、Voevoda、科学家原版只有语音、没有动作，他们的平面对话屏里放不放还没实测；BTR 两样都没有。
- 编辑器里不用记名字：台词框右上角最右边的「原版动作 · 语音」，列出这个商人原版的动作和语音，连同原版用到它的那句台词，可以搜。
- 一个节点只写一句台词。连着说的几句，拆成几个节点、用 `-> 下一个节点` 接上，游戏里照原版直接接着说（一个节点写两句的话，编辑器只能看、不能改）。

## 自己的配音和嘴型（接口）

VisitAPI 只负责把名字交给游戏，不做「录音变嘴型」。

- 原版商人：写 `voice 名字 秒数`（比如 `voice my_line_01 4.2`，秒数不超过 600）。服务端不查原版、不提醒，名字原样交给游戏，这句停 `秒数` 秒，字幕也是。要商人在 3D 房间里开口、嘴在动，得由你自己的客户端插件把录音和 uLipSync 算好的嘴型，用这个名字登记进那个商人的口型表（房间里商人身上的 `LipSyncDictionary`；游戏自带 uLipSync）。这条路 VisitAPI 没有实测过。
- 自定义商人：写 `voice 名字`，插件放包里 `voice\<商人id>\<名字>.wav` 的录音（只支持 WAV；平面对话屏里放，没有嘴型）；包里没有这个文件，开服日志提醒。自定义商人写 `anim` 没有效果，开服日志也会提醒。

## 示例

- [`examples\Prapor Addon\`](examples/Prapor%20Addon/)：给 Prapor 的入口页加一句闲聊，他回两句，都带原版动作和语音。不接任务，不写存档变量。整个文件夹拷进 `packs\`，重启服务端、再开游戏，去 Prapor 那里点「访问」就能看到；不要了把文件夹拿走就行。

## 设置

`BepInEx\config\com.sora.visitapi.cfg`，第一次开游戏后生成：

| 键 | 默认 | 管什么 |
|---|---|---|
| `[Dialogue]` `VoiceVolume` | `1` | 对话语音的音量（0～1），再乘游戏自己的音量 |
| `[Dialogue]` `BgmVolume` | `0.5` | 对话背景音乐的音量（0～1），再乘游戏自己的音乐音量 |
| `[Dialogue]` `Scenes` | `true` | 加载作者做的 3D 场景；关掉就一律用平面背景 |
| `[General]` `Verbose` | `false` | 往日志里多写排查用的信息，报问题时再打开 |
| `[Triggers]` `SpawnCheckDelaySeconds` | `20` | 玩家一进图就站在触发区里时，至少过这么多秒才触发 |
| `[Triggers]` `SpawnCheckDistanceMeters` | `10` | 同上，还要离开出生点这么多米 |

写触发点要坐标：在藏身处或战局里按 **F11**，`BepInEx\LogOutput.log` 里会多一行 `[coord] (x, y, z)  location=…`。

## 已知问题

- **FIKA**：进同一局的每台电脑都要装客户端插件（`BepInEx\plugins\VisitAPI` 文件夹），专用主机（headless）那份游戏也要。内容包只放在服务端。战局里出现、会跟着玩家走的剧情角色，谁当房主都会来，专用主机也会来。出发前在主菜单邀请进队伍的 AI 队友（`escort`），只有自己一个人玩、或者自己当房主时才会来；加入别人的房间、专用主机开的局都不会来。
- **部分内容还要手写**：战局角色、剧情刷兵、藏身处角色和剧情道具，编辑器里还没有入口，目前只能照现成的包改。

## 从源码构建

要 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) 和一份装好的 SPT 5.0.0。编客户端之前先开一次游戏：它引用的 `BepInEx\interop\` 是第一次启动时生成的。服务端引的是官方 NuGet 包。

```
dotnet build Client\VisitAPI.Client.csproj -c Release -p:GameDir=<SPT 目录>
dotnet build Server\VisitAPI.Server.csproj -c Release -p:SptDir=<SPT 目录>\SPT_Runtime
dotnet build Fika\VisitAPI.Fika.csproj -c Release -p:GameDir=<SPT 目录>
```

最后一个是联机用的小插件，那份游戏里要先装好 FIKA。编完会直接把 DLL 拷进游戏目录；只编不拷，加 `-p:SkipDeploy=true`。

| 文件夹 | 是什么 |
|---|---|
| `Client\` | 客户端插件（BepInEx 6，IL2CPP） |
| `Fika\` | 和 FIKA 联机时收发消息，装了 FIKA 才由客户端插件加载 |
| `Server\` | 服务端模组 |
| `Compiler\` | `.dlg` 剧本的编译器。[编辑器](https://github.com/TricolourSky/VisitAPI-Editor)编译时用的也是这份源码 |
| `tools\DlgConvert\` | 把 4.1 的剧本转成新写法，编辑器的导入用的就是它 |
| `examples\` | 示例内容包 |

## 参与开发

欢迎提 issue 和 PR，先看一眼 [CONTRIBUTING.md](CONTRIBUTING.md)。不要在 issue 或 PR 里附游戏文件、反编译源码和提取出来的素材。

## 许可

VisitAPI 和 VisitAPI Editor 使用 [MIT 许可证](LICENSE)，Copyright (c) 2026 TricolourSky。用 VisitAPI 做的内容包归它自己的作者，许可看各自的说明。

仓库里没有游戏素材。本项目和 Battlestate Games、SPT 团队没有关系。
