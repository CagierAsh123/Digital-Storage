using System;
using System.Collections.Generic;
using System.Reflection;
using DigitalStorage.AI;
using DigitalStorage.Components;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace DigitalStorage.HarmonyPatches
{
    [HarmonyPatch(typeof(Building), nameof(Building.SpawnSetup))]
    internal static class Patch_Building_SpawnSetup_NotifyCraftProxies
    {
        private static void Postfix(Building __instance, Map map, bool respawningAfterLoad)
        {
            if (map == null || !(__instance is IBillGiver))
            {
                return;
            }
            List<RecipeDef> allRecipes = (__instance.def != null) ? __instance.def.AllRecipes : null;
            if (allRecipes == null || allRecipes.Count == 0)
            {
                return;
            }
            // During active play (newly built/reinstalled bench), rescan nearby proxies immediately so paused UI stays fresh.
            // During bulk map load/gravship landing, FinalizeLoading/PlaceGravshipInMap rescans once everything has spawned.
            bool immediate = !respawningAfterLoad && Scribe.mode == LoadSaveMode.Inactive;
            CompBillAutomation.NotifyProxiesOfBenchChange(map, __instance, immediate);
        }
    }

    [HarmonyPatch(typeof(Building), nameof(Building.DeSpawn))]
    internal static class Patch_Building_DeSpawn_NotifyCraftProxies
    {
        private static void Prefix(Building __instance, out Map __state)
        {
            __state = (__instance is IBillGiver) ? __instance.Map : null;
        }

        private static void Postfix(Building __instance, Map __state)
        {
            if (__state == null || Scribe.mode != LoadSaveMode.Inactive)
            {
                return;
            }
            CompBillAutomation.NotifyProxiesOfBenchChange(__state, __instance, true);
        }
    }

    [HarmonyPatch(typeof(Map), nameof(Map.FinalizeLoading))]
    internal static class Patch_Map_FinalizeLoading_RescanCraftProxies
    {
        private static void Postfix(Map __instance)
        {
            CompBillAutomation.RescanAllProxiesOnMap(__instance);
        }
    }

    [HarmonyPatch]
    internal static class Patch_GravshipPlacement_RescanCraftProxies
    {
        private static bool Prepare()
        {
            return TargetMethod() != null;
        }

        private static MethodBase TargetMethod()
        {
            Type t = AccessTools.TypeByName("RimWorld.GravshipPlacementUtility");
            return (t != null) ? AccessTools.Method(t, "PlaceGravshipInMap") : null;
        }

        private static void Postfix(Map map)
        {
            if (map != null)
            {
                CompBillAutomation.RescanAllProxiesOnMap(map);
            }
        }
    }

    [HarmonyPatch(typeof(ReservationUtility), nameof(ReservationUtility.CanReserveSittableOrSpot),
        new[] { typeof(Pawn), typeof(IntVec3), typeof(Thing), typeof(bool) })]
    internal static class Patch_ReservationUtility_CanReserveSittableOrSpot_BillProbe
    {
        private static bool Prefix(ref bool __result)
        {
            if (!BillProbe.InBillProbe)
            {
                return true;
            }
            // Digital Crafting Proxy does not physically stand on the stool/interaction cell;
            // colonist use of the bench itself is already guarded by IsReservedByAnyoneOf(bench).
            __result = true;
            return false;
        }
    }

    [HarmonyPatch(typeof(WorkGiver_DoBill), "GetBillGiverRootCell")]
    internal static class Patch_WorkGiver_DoBill_GetBillGiverRootCell_BillProbe
    {
        private static void Postfix(Thing billGiver, Pawn forPawn, ref IntVec3 __result)
        {
            if (!BillProbe.InBillProbe || billGiver == null || forPawn == null || forPawn.Map == null)
            {
                return;
            }
            Map map = forPawn.Map;
            if (__result.InBounds(map) && __result.GetRegion(map) != null)
            {
                return;
            }

            // Bench is pushed against a wall or has no interaction cell & is impassable:
            // fall back to any adjacent (or occupied) cell with a valid Region so core ingredient lookup works.
            foreach (IntVec3 c in GenAdj.CellsAdjacent8Way(billGiver))
            {
                if (c.InBounds(map) && c.GetRegion(map) != null)
                {
                    __result = c;
                    return;
                }
            }
            foreach (IntVec3 c in GenAdj.OccupiedRect(billGiver))
            {
                if (c.InBounds(map) && c.GetRegion(map) != null)
                {
                    __result = c;
                    return;
                }
            }
        }
    }

    [HarmonyPatch]
    internal static class Patch_ResearchManager_InvalidateCraftMenuCache
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            string[] names = new string[] { "FinishProject", "DebugSetAllProjectsFinished", "ResetAllProgress" };
            for (int i = 0; i < names.Length; i++)
            {
                MethodInfo m = AccessTools.Method(typeof(ResearchManager), names[i]);
                if (m != null)
                {
                    yield return m;
                }
            }
        }

        private static void Postfix()
        {
            CraftUnlocks.BumpResearchVersion();
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    internal static class Patch_CraftRuntime_ResetOnFinalizeInit
    {
        private static void Prefix()
        {
            CraftPVScheduler.ClearAll();
            CraftNotificationManager.Reset();
            CraftUnlocks.BumpResearchVersion();
        }
    }
}
