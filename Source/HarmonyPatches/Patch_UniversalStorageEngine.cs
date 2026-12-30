using System;
using System.Collections.Generic;
using DigitalStorage.Backpack;
using DigitalStorage.Components;
using DigitalStorage.Core;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace DigitalStorage.HarmonyPatches
{
    [HarmonyPatch(typeof(ForbidUtility), nameof(ForbidUtility.IsForbidden), new[] { typeof(Thing), typeof(Pawn) })]
    internal static class Patch_ForbidUtility_IsForbidden_RemoteCoreItems
    {
        private static bool Prefix(Thing t, Pawn pawn, ref bool __result)
        {
            if (t == null || t.Spawned)
            {
                return true;
            }
            Building_StorageCore core = t.ParentHolder as Building_StorageCore;
            if (core == null)
            {
                return true;
            }
            if (pawn == null || !ForbidUtility.CaresAboutForbidden(pawn, cellTarget: false))
            {
                __result = false;
                return false;
            }
            Faction faction = pawn.Faction;
            Faction hostFaction = pawn.HostFaction;
            __result = t.IsForbidden(faction)
                || (hostFaction != null && t.IsForbidden(hostFaction))
                || core.IsForbidden(faction)
                || (hostFaction != null && core.IsForbidden(hostFaction));
            return false;
        }
    }

    [HarmonyPatch(typeof(ItemAvailability), nameof(ItemAvailability.ThingsAvailableAnywhere))]
    internal static class Patch_ItemAvailability_ThingsAvailableAnywhere
    {
        private static readonly AccessTools.FieldRef<ItemAvailability, Map> MapRef =
            AccessTools.FieldRefAccess<ItemAvailability, Map>("map");

        private static readonly AccessTools.FieldRef<ItemAvailability, Dictionary<int, bool>> CacheRef =
            AccessTools.FieldRefAccess<ItemAvailability, Dictionary<int, bool>>("cachedResults");

        private static void Postfix(ItemAvailability __instance, ThingDef need, int amount, Pawn pawn, ref bool __result)
        {
            if (__result || need == null || amount <= 0 || !UniversalStorageCore.CanPawnUseCore(pawn))
            {
                return;
            }
            Map map = MapRef(__instance);
            if (map == null)
            {
                return;
            }

            int total = 0;
            List<Thing> ground = map.listerThings.ThingsOfDef(need);
            if (ground != null)
            {
                for (int i = 0; i < ground.Count; i++)
                {
                    Thing g = ground[i];
                    if (g != null && !g.Destroyed && !g.IsForbidden(pawn))
                    {
                        total += g.stackCount;
                        if (total >= amount)
                        {
                            break;
                        }
                    }
                }
            }

            if (total < amount)
            {
                total += UniversalStorageCore.CountOf(map, need, pawn, true);
            }

            if (total >= amount)
            {
                __result = true;
                Dictionary<int, bool> cache = CacheRef(__instance);
                if (cache != null)
                {
                    int key = Gen.HashCombine(need.GetHashCode(), pawn.Faction);
                    cache[key] = true;
                }
            }
        }
    }

    [HarmonyPatch(typeof(RefuelWorkGiverUtility), nameof(RefuelWorkGiverUtility.FindEnoughReservableThings))]
    internal static class Patch_RefuelWorkGiverUtility_FindEnoughReservableThings
    {
        [ThreadStatic]
        private static bool inSearch;

        [ThreadStatic]
        private static List<Building_StorageCore> tmpRefuelCores;

        private static void Postfix(Pawn pawn, IntVec3 rootCell, IntRange desiredQuantity, Predicate<Thing> validThing, ref List<Thing> __result)
        {
            if (__result != null || inSearch || validThing == null || !UniversalStorageCore.CanPawnUseCore(pawn))
            {
                return;
            }
            Map map = pawn.Map;
            if (map == null)
            {
                return;
            }

            inSearch = true;
            try
            {
                if (tmpRefuelCores == null)
                {
                    tmpRefuelCores = new List<Building_StorageCore>(8);
                }
                UniversalStorageCore.CollectEnabledCores(map, true, tmpRefuelCores);
                if (tmpRefuelCores.Count == 0)
                {
                    return;
                }

                List<Thing> chosen = new List<Thing>();
                int accumulated = 0;
                for (int i = 0; i < tmpRefuelCores.Count && accumulated < desiredQuantity.max; i++)
                {
                    Building_StorageCore core = tmpRefuelCores[i];
                    if (!UniversalStorageCore.IsCoreAccessibleForPawn(core, pawn))
                    {
                        continue;
                    }
                    ThingOwner held = core.GetDirectlyHeldThings();
                    if (held == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < held.Count && accumulated < desiredQuantity.max; j++)
                    {
                        Thing t = held[j];
                        int free = UniversalStorageCore.GetAvailableStackCount(t);
                        if (t == null || t.Destroyed || free <= 0)
                        {
                            continue;
                        }
                        if (!UniversalStorageCore.IsCoreItemReservableForPawn(t, pawn))
                        {
                            continue;
                        }
                        bool threw;
                        if (!UniversalStorageCore.SafeValidate(validThing, t, out threw))
                        {
                            continue;
                        }
                        chosen.Add(t);
                        accumulated += free;
                    }
                }

                if (accumulated >= desiredQuantity.min && chosen.Count > 0)
                {
                    __result = chosen;
                }
            }
            finally
            {
                inSearch = false;
            }
        }
    }

    [HarmonyPatch(typeof(GenClosest), nameof(GenClosest.ClosestThingReachable))]
    internal static class Patch_GenClosest_ClosestThingReachable
    {
        [ThreadStatic]
        private static bool inSearch;

        [ThreadStatic]
        private static List<Building_StorageCore> tmpClosestCores;

        private static bool IsAllowedRequest(ThingRequest req)
        {
            if (req.IsUndefined)
            {
                return false;
            }
            if (req.singleDef != null)
            {
                return req.singleDef.category == ThingCategory.Item && req.singleDef.EverHaulable;
            }
            switch (req.group)
            {
                case ThingRequestGroup.FoodSource:
                case ThingRequestGroup.FoodSourceNotPlantOrTree:
                case ThingRequestGroup.Medicine:
                case ThingRequestGroup.Drug:
                case ThingRequestGroup.Shell:
                case ThingRequestGroup.Weapon:
                case ThingRequestGroup.Apparel:
                    return true;
                default:
                    return false;
            }
        }

        private static void Postfix(
            IntVec3 root,
            Map map,
            ThingRequest thingReq,
            PathEndMode peMode,
            TraverseParms traverseParams,
            float maxDistance,
            Predicate<Thing> validator,
            IEnumerable<Thing> customGlobalSearchSet,
            bool lookInHaulSources,
            ref Thing __result)
        {
            if (__result != null || lookInHaulSources || customGlobalSearchSet != null || inSearch || map == null)
            {
                return;
            }
            if (!IsAllowedRequest(thingReq))
            {
                return;
            }
            Pawn pawn = traverseParams.pawn;
            if (!UniversalStorageCore.CanPawnUseCore(pawn))
            {
                return;
            }

            inSearch = true;
            try
            {
                if (tmpClosestCores == null)
                {
                    tmpClosestCores = new List<Building_StorageCore>(8);
                }
                UniversalStorageCore.CollectEnabledCores(map, true, tmpClosestCores);
                if (tmpClosestCores.Count == 0)
                {
                    return;
                }

                Thing best = null;
                bool bestIsLocal = false;
                int bestStack = -1;

                for (int i = 0; i < tmpClosestCores.Count; i++)
                {
                    Building_StorageCore core = tmpClosestCores[i];
                    bool isLocal = core.Map == map;
                    if (best != null && bestIsLocal && !isLocal)
                    {
                        break;
                    }
                    if (!UniversalStorageCore.IsCoreAccessibleForPawn(core, pawn))
                    {
                        continue;
                    }
                    ThingOwner held = core.GetDirectlyHeldThings();
                    if (held == null)
                    {
                        continue;
                    }
                    for (int j = 0; j < held.Count; j++)
                    {
                        Thing t = held[j];
                        if (t == null || t.Destroyed || t.stackCount <= 0 || UniversalStorageCore.IsCoreItemBusy(t))
                        {
                            continue;
                        }
                        if (!thingReq.Accepts(t))
                        {
                            continue;
                        }
                        if (UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn))
                        {
                            continue;
                        }

                        bool threwInvalidPos;
                        bool ok = UniversalStorageCore.SafeValidate(validator, t, out threwInvalidPos);
                        if (!ok)
                        {
                            if (!threwInvalidPos || thingReq.singleDef == null)
                            {
                                continue;
                            }
                            if (!UniversalStorageCore.IsCoreItemReservableForPawn(t, pawn))
                            {
                                continue;
                            }
                        }

                        if (best == null || t.stackCount > bestStack)
                        {
                            best = t;
                            bestIsLocal = isLocal;
                            bestStack = t.stackCount;
                        }
                    }
                }

                if (best != null)
                {
                    __result = best;
                }
            }
            finally
            {
                inSearch = false;
            }
        }
    }

    /// <summary>
    /// 延迟物化（JIT Materialization）：搜索、警报与右键菜单探测阶段只读核心内容物，
    /// 仅在殖民者/己方机兵真正启动非原生容器兼容的 Job 时，才按精确数量将物品提取至脚下并标记防立即吸回。
    /// </summary>
    [HarmonyPatch(typeof(Pawn_JobTracker), nameof(Pawn_JobTracker.StartJob))]
    internal static class Patch_PawnJobTracker_StartJob_JITMaterialize
    {
        private static readonly AccessTools.FieldRef<Pawn_JobTracker, Pawn> PawnRef =
            AccessTools.FieldRefAccess<Pawn_JobTracker, Pawn>("pawn");

        [ThreadStatic]
        private static bool inMaterialize;

        private static bool IsCompletelySkippedJob(JobDef def, Pawn pawn)
        {
            if (def == null)
            {
                return true;
            }
            // 已挂载隐形背包的小人做 DoBill 走 0 距离背包路径；未挂背包的单位由 StartJob 原地取料。
            if (def == JobDefOf.DoBill && HediffComp_Backpack.For(pawn) != null)
            {
                return true;
            }
            return def.defName != null && def.defName.StartsWith("DigitalStorage_", StringComparison.Ordinal);
        }

        private static void Prefix(Pawn_JobTracker __instance, Job newJob)
        {
            if (inMaterialize || newJob == null || newJob.def == null)
            {
                return;
            }
            Pawn pawn = PawnRef(__instance);
            if (!UniversalStorageCore.CanPawnUseCore(pawn) || !pawn.Spawned || pawn.Map == null)
            {
                return;
            }
            if (IsCompletelySkippedJob(newJob.def, pawn))
            {
                return;
            }

            inMaterialize = true;
            try
            {
                Thing origA = newJob.targetA.HasThing ? newJob.targetA.Thing : null;
                Thing origB = newJob.targetB.HasThing ? newJob.targetB.Thing : null;

                TryMaterializeSingleTarget(ref newJob.targetA, TargetIndex.A, newJob, pawn);
                TryMaterializeSingleTarget(ref newJob.targetB, TargetIndex.B, newJob, pawn);
                TryMaterializeSingleTarget(ref newJob.targetC, TargetIndex.C, newJob, pawn);

                Thing mappedA = (origA != null && newJob.targetA.HasThing && !ReferenceEquals(newJob.targetA.Thing, origA)) ? newJob.targetA.Thing : null;
                Thing mappedB = (origB != null && newJob.targetB.HasThing && !ReferenceEquals(newJob.targetB.Thing, origB)) ? newJob.targetB.Thing : null;

                TryMaterializeQueue(newJob.targetQueueA, newJob.countQueue, newJob, pawn, origA, mappedA);
                TryMaterializeQueue(newJob.targetQueueB, newJob.countQueue, newJob, pawn, origB, mappedB);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[DigitalStorage] StartJob JIT materialization error for " + newJob.def.defName + ": " + ex, newJob.def.GetHashCode() ^ 0x4A17C3);
            }
            finally
            {
                inMaterialize = false;
            }
        }

        private static int ComputeSingleTargetWantCount(Job job, TargetIndex idx, Thing t, Pawn pawn)
        {
            int free = UniversalStorageCore.GetAvailableStackCount(t);
            if (free <= 0)
            {
                return 0;
            }
            if (idx == TargetIndex.A && (job.def == JobDefOf.Wear || job.def == JobDefOf.Equip))
            {
                return 1;
            }
            if (job.count > 0)
            {
                return Math.Min(free, job.count);
            }
            if (idx == TargetIndex.B)
            {
                Building_FermentingBarrel barrel = job.targetA.Thing as Building_FermentingBarrel;
                if (job.def == JobDefOf.FillFermentingBarrel && barrel != null)
                {
                    return Math.Min(free, Math.Max(1, barrel.SpaceLeftForWort));
                }
                if (job.def == JobDefOf.FixBrokenDownBuilding)
                {
                    return 1;
                }
                Pawn patient = job.targetA.Thing as Pawn;
                if (job.def == JobDefOf.TendPatient && patient != null)
                {
                    int medCount = Medicine.GetMedicineCountToFullyHeal(patient);
                    return Math.Min(free, Math.Max(1, medCount));
                }
                CompRefuelable refuelComp = job.targetA.Thing != null ? job.targetA.Thing.TryGetComp<CompRefuelable>() : null;
                if (refuelComp != null && refuelComp.Props != null && refuelComp.Props.fuelFilter != null && refuelComp.Props.fuelFilter.Allows(t))
                {
                    int fuelNeeded = refuelComp.GetFuelCountToFullyRefuel();
                    return Math.Min(free, Math.Max(1, fuelNeeded));
                }
            }
            if (idx == TargetIndex.A && (job.def == JobDefOf.Ingest || job.def == JobDefOf.FeedPatient || job.def == JobDefOf.DeliverFood))
            {
                Pawn eater = (job.def == JobDefOf.FeedPatient || job.def == JobDefOf.DeliverFood)
                    ? ((job.targetB.Thing as Pawn) ?? pawn)
                    : pawn;
                if (eater != null && t.def != null && t.def.IsNutritionGivingIngestible)
                {
                    float nutrition = FoodUtility.NutritionForEater(eater, t);
                    int wantEat = FoodUtility.WillIngestStackCountOf(eater, t.def, nutrition);
                    return Math.Min(free, Math.Max(1, wantEat));
                }
                return 1;
            }
            if (job.GetType().Name == "Job_Modification")
            {
                return 1;
            }
            return Math.Min(free, UniversalStorageCore.ComputeDefaultExtractCount(pawn, t));
        }

        private static void TryMaterializeSingleTarget(ref LocalTargetInfo target, TargetIndex idx, Job job, Pawn pawn)
        {
            if (!target.HasThing)
            {
                return;
            }
            Thing t = target.Thing;
            Building_StorageCore core;
            if (!UniversalStorageCore.IsInEnabledStorageCore(t, out core))
            {
                return;
            }

            int want = ComputeSingleTargetWantCount(job, idx, t, pawn);
            if (want <= 0)
            {
                return;
            }
            int reserveCount = (t.def != null && t.def.stackLimit > 1) ? Math.Min(want, t.stackCount) : -1;
            if (core.Map == pawn.Map && !pawn.CanReserve(t, 1, reserveCount, null, job.playerForced))
            {
                return;
            }
            Thing extracted;
            if (UniversalStorageCore.TryExtractForPawn(t, want, pawn, out extracted))
            {
                target = new LocalTargetInfo(extracted);
                if (idx == TargetIndex.B && job.def == JobDefOf.TendPatient && job.targetC.HasThing && job.targetC.Thing == core)
                {
                    job.targetC = LocalTargetInfo.Invalid;
                }
            }
        }

        private static void TryMaterializeQueue(List<LocalTargetInfo> queue, List<int> countQueue, Job job, Pawn pawn, Thing origSingle, Thing mappedSingle)
        {
            if (queue == null || queue.Count == 0)
            {
                return;
            }

            bool hasPerItemCounts = countQueue != null && countQueue.Count >= queue.Count;
            int remainingBudget = (!hasPerItemCounts && job.count > 0) ? job.count : -1;

            for (int i = 0; i < queue.Count; i++)
            {
                LocalTargetInfo entry = queue[i];
                if (!entry.HasThing)
                {
                    continue;
                }
                Thing t = entry.Thing;
                if (origSingle != null && mappedSingle != null && ReferenceEquals(t, origSingle))
                {
                    queue[i] = new LocalTargetInfo(mappedSingle);
                    if (remainingBudget > 0)
                    {
                        remainingBudget = Math.Max(0, remainingBudget - mappedSingle.stackCount);
                    }
                    continue;
                }
                Building_StorageCore core;
                if (!UniversalStorageCore.IsInEnabledStorageCore(t, out core))
                {
                    if (remainingBudget > 0 && t != null && !t.Destroyed)
                    {
                        remainingBudget = Math.Max(0, remainingBudget - t.stackCount);
                    }
                    continue;
                }

                int want;
                if (hasPerItemCounts && countQueue[i] > 0)
                {
                    want = Math.Min(t.stackCount, countQueue[i]);
                }
                else if (remainingBudget > 0)
                {
                    want = Math.Min(t.stackCount, remainingBudget);
                }
                else
                {
                    want = UniversalStorageCore.ComputeDefaultExtractCount(pawn, t);
                }

                if (want <= 0)
                {
                    continue;
                }
                int reserveCount = (t.def != null && t.def.stackLimit > 1) ? Math.Min(want, t.stackCount) : -1;
                if (core.Map == pawn.Map && !pawn.CanReserve(t, 1, reserveCount, null, job.playerForced))
                {
                    continue;
                }
                Thing extracted;
                if (UniversalStorageCore.TryExtractForPawn(t, want, pawn, out extracted))
                {
                    queue[i] = new LocalTargetInfo(extracted);
                    if (remainingBudget > 0)
                    {
                        remainingBudget = Math.Max(0, remainingBudget - extracted.stackCount);
                    }
                }
            }
        }
    }
}
