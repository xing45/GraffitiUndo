# GraffitiUndo ⚠（未完成 / WIP）

gogh 画布（涂鸦）**撤回** mod：Ctrl+Z 撤回上一笔（本机把快照 Blit 回 RT；联机 Stage 2 走 mod↔mod 通道，需双方都装）。

> **⚠ 状态：未完成（WIP）· v0.3.1** — 没做完的半成品，仅源码留档，勿当稳定版用。

- 需要 `ModSettingsHub.Api.dll`；安装：DLL → `<gogh>\Mods\`；构建：`dotnet build -c Release -p:GameDir="<gogh 安装目录>"`

文件：`GraffitiUndoMod.cs` · `GraffitiUndoNet.cs` · `Deps.cs` · `GraffitiUndo.csproj`
