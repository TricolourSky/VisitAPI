<!-- One topic per PR. Keep game files, decompiled code and extracted assets out of the diff. -->
<!-- 一个 PR 只做一件事。游戏文件、反编译代码、提取出来的资源不能进 diff。 -->

## What / 改了什么

<!-- What changes and why. Link the issue if there is one. -->
<!-- 改了什么、为什么。有 issue 就链上。 -->

## How it was tested / 怎么测的

- SPT version / SPT 版本:
- Fika installed / 是否装了 Fika: yes / no
- Steps run in game / 实机步骤:
- Relevant log lines, if any / 相关日志（有的话）:

## Checklist / 自检

- [ ] Client and Server both build with `-p:SkipDeploy=true`, 0 warnings, 0 errors
- [ ] No change to the `.dlg` syntax, ID scheme or content pack layout (or the issue that approved it is linked)
- [ ] New client patch classes are called from `ApplyPatches` in `Client/Plugin.cs`
- [ ] No game-derived files in the diff
