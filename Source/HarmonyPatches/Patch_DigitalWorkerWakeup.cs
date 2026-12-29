using DigitalStorage.Components;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DigitalStorage.HarmonyPatches
{
    // ============================================================================
    // 数字工人事件驱动唤醒钩子（原版地图变化时立即解除退避并刷新共享格子缓存）
    // 以及读档/新开档时的会话缓存清理。
    // ============================================================================

    [HarmonyPatch(typeof(DesignationManager), nameof(DesignationManager.AddDesignation), new[] { typeof(Designation) })]
    internal static class Patch_DigitalWorkerWake_OnAddDesignation
    {
        private static void Postfix(DesignationManager __instance)
        {
            if (__instance != null)
            {
                DigitalWorkerScheduler.WakeMap(__instance.map);
            }
        }
    }

    [HarmonyPatch(typeof(Blueprint), nameof(Blueprint.SpawnSetup), new[] { typeof(Map), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnBlueprintSpawn
    {
        private static void Postfix(Map map)
        {
            DigitalWorkerScheduler.WakeMap(map);
        }
    }

    // Frame 未重写 SpawnSetup，因此挂在 Building.SpawnSetup 并过滤 Frame 实例
    [HarmonyPatch(typeof(Building), nameof(Building.SpawnSetup), new[] { typeof(Map), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnFrameSpawn
    {
        private static void Postfix(Building __instance, Map map)
        {
            if (__instance is Frame)
            {
                DigitalWorkerScheduler.WakeMap(map);
            }
        }
    }

    [HarmonyPatch(typeof(Filth), nameof(Filth.SpawnSetup), new[] { typeof(Map), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnFilthSpawn
    {
        private static void Postfix(Map map)
        {
            DigitalWorkerScheduler.WakeMap(map);
        }
    }

    [HarmonyPatch(typeof(Area), "Set", new[] { typeof(IntVec3), typeof(bool) })]
    internal static class Patch_DigitalWorkerWake_OnRoofAreaSet
    {
        private static void Postfix(Area __instance, bool val)
        {
            if (val && (__instance is Area_BuildRoof || __instance is Area_NoRoof))
            {
                if (__instance.areaManager != null)
                {
                    DigitalWorkerScheduler.WakeMap(__instance.Map);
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
        }
    }
}
