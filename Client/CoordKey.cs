using System;
using Comfort.Common;
using EFT;
using UnityEngine;

namespace VisitAPI.Client;

/// F11 量坐标：按一下在控制台写一行 `[coord] (x, y, z)  location=地图id`，作者抄进剧本的触发点。
/// 坐标是镜头位置（对话点判距离用的也是 Camera.main），找不到镜头才退回脚底并注明；藏身处 location 是 hideout。
public static class CoordKey
{
    /// RaidWatcher 每帧调（菜单里也跑）。
    /// ⚠️ 数字必须用 Invariant 写小数点，系统语言是德语 / 法语时逗号抄进剧本就认不出。
    public static void Tick()
    {
        if (!Input.GetKeyDown(KeyCode.F11)) return;
        var world = Singleton<GameWorld>.Instantiated ? Singleton<GameWorld>.Instance : null;
        var player = world?.MainPlayer;
        if (player == null) { Plugin.L.LogWarning("[coord] no player - stand in the hideout or a raid"); return; }
        var cam = Camera.main;
        var pos = cam != null ? cam.transform.position : player.Transform.position;
        Plugin.L.LogInfo(FormattableString.Invariant($"[coord] ({pos.x:0.##}, {pos.y:0.##}, {pos.z:0.##})  location={world.LocationId}")
            + (cam == null ? "  (no camera found, these are the feet coordinates)" : ""));
    }
}
