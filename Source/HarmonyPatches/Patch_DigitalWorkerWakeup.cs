using DigitalStorage.AI;
using DigitalStorage.Components;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DigitalStorage.HarmonyPatches
{
    // ============================================================================
    // 数字工人事件驱动唤醒钩子（原版地图变化时立即解除退避、写入 epoll 就绪队列、
    // 标记 16x16 空间脏块并刷新共享格子缓存）以及读档/新开档时的会话缓存清理。
    // ============================================================================

    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), new[] { typeof(Designation) })]
    internal static class Patch_DigitalWorkerWake_OnAddDesignation
    {
        private static void Postfix(DesignationManager __instance, Designation __0)
        {
            if (__instance != null)
            {
                DigitalWorkerScheduler.WakeMap(__instance.map);
                DigitalWorkerEventIndex.PushDesignation(__instance.map, __0);
            }
        }
    }

    [HarmonyPatch(typeof(Blueprint), nameof(Blueprint.SpawnSetup), new[] { typeof(Map), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnBlueprintSpawn
    {
        private static void Postfix(Blueprint __instance, Map map)
        {
            DigitalWorkerScheduler.WakeMap(map);
            DigitalWorkerEventIndex.PushConstructThing(map, __instance);
        }
    }

    // Frame 未重写 SpawnSetup，因此挂在 Building.SpawnSetup 并过滤 Frame 实例及屋顶支撑建筑
    [HarmonyPatch(typeof(Building), nameof(Building.SpawnSetup), new[] { typeof(Map), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnFrameSpawn
    {
        private static void Postfix(Building __instance, Map map)
        {
            if (__instance is Frame)
            {
                DigitalWorkerScheduler.WakeMap(map);
                DigitalWorkerEventIndex.PushConstructThing(map, __instance);
            }
            else if (__instance != null && __instance.def != null && __instance.def.holdsRoof)
            {
                DigitalWorkerEventIndex.MarkCellDirty(map, __instance.Position, 1);
            }
        }
    }

    [HarmonyPatch(typeof(Filth), nameof(Filth.SpawnSetup), new[] { typeof(Map), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnFilthSpawn
    {
        private static void Postfix(Filth __instance, Map map)
        {
            DigitalWorkerScheduler.WakeMap(map);
            DigitalWorkerEventIndex.PushFilth(map, __instance);
        }
    }

    [HarmonyPatch(typeof(Area), "Set", new[] { typeof(IntVec3), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnRoofAreaSet
    {
        private static void Postfix(Area __instance, IntVec3 __0, bool __1)
        {
            if (__1 && (__instance is Area_BuildRoof || __instance is Area_NoRoof))
            {
                if (__instance.areaManager != null)
                {
                    DigitalWorkerScheduler.WakeMap(__instance.Map);
                    DigitalWorkerEventIndex.MarkCellDirty(__instance.Map, __0, 1);
                }
            }
        }
    }

    [HarmonyPatch(typeof(ListerBuildingsRepairable), nameof(ListerBuildingsRepairable.Notify_BuildingTookDamage), new[] { typeof(Building) })]
    internal static class Patch_DigitalWorkerWake_OnBuildingDamaged
    {
        private static void Postfix(Building b)
        {
            if (b != null)
            {
                DigitalWorkerScheduler.WakeMap(b.Map);
                DigitalWorkerEventIndex.PushRepairThing(b.Map, b);
            }
        }
    }

    [HarmonyPatch(typeof(CompBreakdownable), nameof(CompBreakdownable.DoBreakdown))]
    internal static class Patch_DigitalWorkerWake_OnBuildingBreakdown
    {
        private static void Postfix(CompBreakdownable __instance)
        {
            if (__instance != null && __instance.parent != null)
            {
                DigitalWorkerScheduler.WakeMap(__instance.parent.Map);
                DigitalWorkerEventIndex.PushRepairThing(__instance.parent.Map, __instance.parent);
            }
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    internal static class Patch_DigitalWorkerWake_OnGameFinalizeInit
    {
        private static void Postfix()
        {
            DigitalWorkerScheduler.ClearAll();
            DigitalWorkerClaims.ClearAll();
            DigitalWorkerEventIndex.ClearAll();
            CrossProxyMaterialLease.ClearAll();
        }
    }
}
