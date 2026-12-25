# Contributing / 参与开发

Thanks for helping with VisitAPI. Please read this short page before opening an issue or a pull request.

感谢你为 VisitAPI 出力。提 issue 或 PR 之前，请先读完这一页。

## Ground rules / 基本规矩

- **No game files.** Never commit or attach anything taken from the game: decompiled sources, extracted assets, bundles, dialogue data, captured server responses. The repository holds original source code only.
  **不带游戏文件。** 反编译源码、提取的资源、模型包、对话数据、抓包响应，一律不能进仓库或附在 issue / PR 里。仓库只放原创源码。
- **Ask before changing formats.** Changes to the `.dlg` syntax, the way IDs are computed or the content pack layout can break existing scripts, packs and saves. Open an issue first. The syntax lives in `Compiler/`, which the [VisitAPI Editor](https://github.com/TricolourSky/VisitAPI-Editor) is built with too.
  **改格式之前先问。** 改 `.dlg` 语法、id 的算法或内容包布局，会让现有的剧本、内容包和存档出问题，先开 issue 讨论。语法的源码在 `Compiler/`，[VisitAPI Editor](https://github.com/TricolourSky/VisitAPI-Editor) 编译时用的也是这一份。
- **Register new patches.** A new client patch class only runs if `ApplyPatches` in `Client/Plugin.cs` calls it.
  **新补丁要登记。** 客户端的新补丁类要在 `Client/Plugin.cs` 的 `ApplyPatches` 里调用，不然不会生效。

## Reporting a bug / 报 Bug

Use the bug report template and include:

- your SPT and VisitAPI versions, whether Fika is installed, and the folders in `VisitAPI-Server/packs/`
- `BepInEx/LogOutput.log` and the latest log in `SPT_Runtime/user/logs/spt/`
- a screenshot if the problem is visible on screen

用 Bug 模板，并附上：

- SPT 和 VisitAPI 的版本、有没有装 Fika、`VisitAPI-Server/packs/` 里有哪些文件夹
- `BepInEx/LogOutput.log` 和 `SPT_Runtime/user/logs/spt/` 里最新的日志
- 画面上看得见的问题，再附一张截图

## Pull requests / 提 PR

1. Fork, branch from `main`, and keep one topic per pull request.
2. Build all three projects with `-p:SkipDeploy=true`: 0 warnings, 0 errors. The one in `Fika\` needs Fika installed in your SPT folder.
3. Test in game, and say what you tested.

1. Fork 后从 `main` 开分支，一个 PR 只做一件事。
2. 三个工程都加 `-p:SkipDeploy=true` 编一遍：0 警告，0 错误。`Fika\` 那个要那份 SPT 里装着 FIKA。
3. 进游戏测过，并写清楚测了什么。

How to build is in the README, under "Build from source".

怎么编译见 README 的「从源码构建」。
