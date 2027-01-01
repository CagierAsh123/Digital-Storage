using System;
using System.Collections.Generic;
using System.Reflection;
using DigitalStorage.AI;
using DigitalStorage.Components;
using DigitalStorage.Core;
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

    /// <summary>
    /// BillProbe 专用核心索引快路径：
    /// 1. 仅从 CoreInventoryIndex 提取匹配 ThingDef 的堆叠，避免每单拷贝全核心数千堆叠；
    /// 2. 核心缺料时直接返回 false，跳过原版 99,999 区域全图 BFS（代理只允许消耗核心内物资），
    ///    彻底消除缺料时的 20-45ms 周期性主线程卡顿。
    /// </summary>
    [HarmonyPatch(typeof(WorkGiver_DoBill), "TryFindBestBillIngredients")]
    internal static class Patch_WorkGiver_DoBill_TryFindBestBillIngredients_BillProbeFast
    {
        private delegate IntVec3 GetRootCellDelegate(Thing billGiver, Pawn forPawn);
        private delegate bool TryFindInSetDelegate(List<Thing> availableThings, Bill bill, List<ThingCount> chosen, IntVec3 rootCell, bool alreadySorted, List<IngredientCount> missingIngredients);

        private static readonly MethodInfo M_GetRootCell = AccessTools.Method(typeof(WorkGiver_DoBill), "GetBillGiverRootCell", new Type[] { typeof(Thing), typeof(Pawn) });
        private static readonly MethodInfo M_TryFindInSet = AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestBillIngredientsInSet",
            new Type[] { typeof(List<Thing>), typeof(Bill), typeof(List<ThingCount>), typeof(IntVec3), typeof(bool), typeof(List<IngredientCount>) });

        private static readonly GetRootCellDelegate D_GetRootCell =
            (M_GetRootCell != null) ? (GetRootCellDelegate)Delegate.CreateDelegate(typeof(GetRootCellDelegate), M_GetRootCell) : null;
        private static readonly TryFindInSetDelegate D_TryFindInSet =
            (M_TryFindInSet != null) ? (TryFindInSetDelegate)Delegate.CreateDelegate(typeof(TryFindInSetDelegate), M_TryFindInSet) : null;

        [ThreadStatic]
        private static List<Thing> tmpCandidates;
        [ThreadStatic]
        private static HashSet<ThingDef> tmpSeenDefs;

        private static bool Prefix(Bill bill, Pawn pawn, Thing billGiver, List<ThingCount> chosen, List<IngredientCount> missingIngredients, ref bool __result)
        {
            if (!BillProbe.InBillProbe || D_GetRootCell == null || D_TryFindInSet == null)
            {
                return true;
            }
            if (bill == null || bill.recipe == null || pawn == null || pawn.Map == null || billGiver == null || chosen == null)
            {
                return true;
            }

            chosen.Clear();
            List<IngredientCount> ingredients = bill.recipe.ingredients;
            if (ingredients == null || ingredients.Count == 0)
            {
                __result = true;
                return false;
            }

            Map map = pawn.Map;
            IntVec3 rootCell = D_GetRootCell(billGiver, pawn);
            if (!rootCell.InBounds(map) || rootCell.GetRegion(map) == null)
            {
                __result = false;
                return false;
            }

            if (tmpCores == null) tmpCores = new List<Building_StorageCore>(8);
            UniversalStorageCore.CollectEnabledCores(map, true, tmpCores);
            if (tmpCores.Count == 0)
            {
                __result = false;
                return false;
            }

            bool allFixed = true;
            for (int i = 0; i < ingredients.Count; i++)
            {
                IngredientCount ing = ingredients[i];
                if (ing == null || !ing.IsFixedIngredient || ing.FixedIngredient == null)
                {
                    allFixed = false;
                    break;
                }
            }

            if (tmpCandidates == null) tmpCandidates = new List<Thing>(64);
            tmpCandidates.Clear();
            if (tmpSeenDefs == null) tmpSeenDefs = new HashSet<ThingDef>();
            tmpSeenDefs.Clear();

            float searchRadius = bill.ingredientSearchRadius;
            bool checkRadius = Math.Abs(999f - searchRadius) >= 1f;
            IntVec3 giverPos = billGiver.Position;

            try
            {
                // Pass 1: 本图核心优先（本图凑得齐就不扫跨图核心）
                CollectStacksForPass(tmpCores, map, true, checkRadius, giverPos, searchRadius, allFixed, bill, ingredients, pawn, tmpCandidates, tmpSeenDefs);
                if (tmpCandidates.Count > 0 && D_TryFindInSet(tmpCandidates, bill, chosen, rootCell, billGiver is Pawn, missingIngredients))
                {
                    __result = true;
                    return false;
                }

                // Pass 2: 跨图核心兜底（保留本图候选并追加跨图候选，支持跨地图混拼原料）
                int beforeRemote = tmpCandidates.Count;
                CollectStacksForPass(tmpCores, map, false, false, giverPos, searchRadius, allFixed, bill, ingredients, pawn, tmpCandidates, tmpSeenDefs);
                if (tmpCandidates.Count == 0 || tmpCandidates.Count == beforeRemote)
                {
                    __result = false;
                    return false;
                }

                chosen.Clear();
                if (missingIngredients != null) missingIngredients.Clear();
                __result = D_TryFindInSet(tmpCandidates, bill, chosen, rootCell, billGiver is Pawn, missingIngredients);
                return false;
            }
            finally
            {
                tmpCandidates.Clear();
                tmpSeenDefs.Clear();
                tmpCores.Clear();
            }
        }

        [ThreadStatic]
        private static List<Building_StorageCore> tmpCores;

        private static void CollectStacksForPass(
            List<Building_StorageCore> cores,
            Map localMap,
            bool wantLocal,
            bool checkRadius,
            IntVec3 giverPos,
            float searchRadius,
            bool allFixed,
            Bill bill,
            List<IngredientCount> ingredients,
            Pawn pawn,
            List<Thing> dest,
            HashSet<ThingDef> seenDefs)
        {
            for (int s = 0; s < cores.Count; s++)
            {
                Building_StorageCore core = cores[s];
                if ((core.Map == localMap) != wantLocal)
                {
                    continue;
                }
                if (wantLocal && checkRadius && !core.Position.InHorDistOf(giverPos, searchRadius))
                {
                    continue;
                }
                if (UniversalStorageCore.IsCoreOrItemForbiddenForPawn(core, pawn))
                {
                    continue;
                }

                Dictionary<ThingDef, List<Thing>> byDef = CoreInventoryIndex.GetByDefMap(core);
                if (byDef == null || byDef.Count == 0)
                {
                    continue;
                }

                if (allFixed)
                {
                    seenDefs.Clear();
                    for (int i = 0; i < ingredients.Count; i++)
                    {
                        ThingDef fixedDef = ingredients[i].FixedIngredient;
                        if (fixedDef == null || !seenDefs.Add(fixedDef))
                        {
                            continue;
                        }
                        List<Thing> stacks;
                        if (byDef.TryGetValue(fixedDef, out stacks))
                        {
                            AppendUsableStacks(stacks, core, bill, ingredients, pawn, dest);
                        }
                    }
                }
                else
                {
                    foreach (KeyValuePair<ThingDef, List<Thing>> kv in byDef)
                    {
                        ThingDef def = kv.Key;
                        if (def == null || !DefAllowedForBill(def, bill, ingredients))
                        {
                            continue;
                        }
                        AppendUsableStacks(kv.Value, core, bill, ingredients, pawn, dest);
                    }
                }
            }
        }

        private static bool DefAllowedForBill(ThingDef def, Bill bill, List<IngredientCount> ingredients)
        {
            if (!bill.IsFixedOrAllowedIngredient(def))
            {
                return false;
            }
            for (int i = 0; i < ingredients.Count; i++)
            {
                IngredientCount ing = ingredients[i];
                if (ing != null && ing.filter != null && ing.filter.Allows(def))
                {
                    return true;
                }
            }
            return false;
        }

        private static void AppendUsableStacks(List<Thing> stacks, Building_StorageCore core, Bill bill, List<IngredientCount> ingredients, Pawn pawn, List<Thing> dest)
        {
            if (stacks == null)
            {
                return;
            }
            for (int i = 0; i < stacks.Count; i++)
            {
                Thing t = stacks[i];
                if (t == null || t.Destroyed || t.stackCount <= 0 || t.ParentHolder != core)
                {
                    continue;
                }
                if (UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn) || !bill.IsFixedOrAllowedIngredient(t))
                {
                    continue;
                }
                bool matched = false;
                for (int k = 0; k < ingredients.Count; k++)
                {
                    IngredientCount ing = ingredients[k];
                    if (ing != null && ing.filter != null && ing.filter.Allows(t))
                    {
                        matched = true;
                        break;
                    }
                }
                if (matched)
                {
                    dest.Add(t);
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
