using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using DigitalStorage.Components;
using DigitalStorage.Core;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace DigitalStorage.Compatibility
{
    /// <summary>
    /// 第三方可选 Mod 软依赖兼容适配层（零编译期 DLL 依赖，未安装对应 Mod 自动静默跳过）。
    /// 在 <c>HarmonyInit</c> 完成本 Mod 主体挂载之后单独隔离调用，任何异常不影响本体功能。
    /// 覆盖：Dubs Mint Menus、The Dead Man's Switch (DMS)、Fortified Features Framework (FFF)、Exosuit Framework。
    /// </summary>
    internal static class SoftCompatAdapters
    {
        internal static int InstalledCount { get; private set; }

        internal static void Install(Harmony harmony)
        {
            InstalledCount = 0;
            if (harmony == null)
            {
                return;
            }
            int applied = 0;
            applied += TryInstall("DubsMintMenus", delegate { return Patch_DubsMintMenus.Apply(harmony); });
            applied += TryInstall("DMS", delegate { return Patch_DMS.Apply(harmony); });
            applied += TryInstall("Fortified", delegate { return Patch_Fortified.Apply(harmony); });
            applied += TryInstall("Exosuit", delegate { return Patch_Exosuit.Apply(harmony); });
            applied += TryInstall("ModSubcoreScanners", delegate { return Patch_ModSubcoreScanners.Apply(harmony); });
            applied += TryInstall("VREAndroids", delegate { return Patch_VREAndroids.Apply(harmony); });
            applied += TryInstall("Rimatomics", delegate { return Patch_Rimatomics.Apply(harmony); });
            InstalledCount = applied;
        }

        private static int TryInstall(string name, Func<int> applyFn)
        {
            try
            {
                return applyFn();
            }
            catch (Exception ex)
            {
                Log.Error("[DigitalStorage] 第三方软兼容适配失败（已跳过）：" + name + " :: " + ex);
                return 0;
            }
        }
    }

    internal static class Patch_DubsMintMenus
    {
        private static FieldInfo allMapGearCachedField;

        internal static int Apply(Harmony harmony)
        {
            Type gearType = AccessTools.TypeByName("DubsMintMenus.MintPawns_Gear");
            if (gearType == null)
            {
                return 0;
            }
            MethodInfo allMapGear = AccessTools.Method(gearType, "AllMapGear", Type.EmptyTypes);
            if (allMapGear == null)
            {
                return 0;
            }
            allMapGearCachedField = AccessTools.Field(gearType, "AllMapGearCached");
            harmony.Patch(allMapGear, postfix: new HarmonyMethod(typeof(Patch_DubsMintMenus), nameof(AllMapGear_Postfix)));
            return 1;
        }

        private static void AllMapGear_Postfix(object __instance, ref List<Thing> __result)
        {
            Map map = Find.CurrentMap;
            if (map == null || map.haulDestinationManager == null)
            {
                return;
            }
            List<IHaulSource> haulSources = map.haulDestinationManager.AllHaulSourcesListForReading;
            if (haulSources == null || haulSources.Count == 0)
            {
                return;
            }

            List<Thing> list = __result ?? new List<Thing>();
            HashSet<Thing> seen = null;
            bool addedAny = false;

            for (int i = 0; i < haulSources.Count; i++)
            {
                IHaulSource source = haulSources[i];
                if (source == null || !source.HaulSourceEnabled)
                {
                    continue;
                }
                Thing srcThing = source as Thing;
                if (srcThing != null && (srcThing.Destroyed || !srcThing.Spawned || srcThing.Fogged()))
                {
                    continue;
                }
                ThingOwner held = source.GetDirectlyHeldThings();
                if (held == null || held.Count == 0)
                {
                    continue;
                }
                for (int j = 0; j < held.Count; j++)
                {
                    Thing t = held[j];
                    if (t == null || t.Destroyed || t.stackCount <= 0 || t.def == null)
                    {
                        continue;
                    }
                    if (!t.def.IsWeapon && !t.def.IsApparel)
                    {
                        continue;
                    }
                    if (UniversalStorageCore.IsCoreItemBusy(t))
                    {
                        continue;
                    }
                    if (t.MapHeld != map || t.Fogged())
                    {
                        continue;
                    }
                    if (seen == null)
                    {
                        seen = new HashSet<Thing>(list);
                    }
                    if (seen.Add(t))
                    {
                        list.Add(t);
                        addedAny = true;
                    }
                }
            }

            if (addedAny)
            {
                list.Sort(CompareByQualityDesc);
                __result = list;
                if (allMapGearCachedField != null && __instance != null)
                {
                    allMapGearCachedField.SetValue(__instance, list);
                }
            }
        }

        private static int CompareByQualityDesc(Thing a, Thing b)
        {
            QualityCategory q1;
            QualityCategory qa = (a != null && a.TryGetQuality(out q1)) ? q1 : QualityCategory.Awful;
            QualityCategory q2;
            QualityCategory qb = (b != null && b.TryGetQuality(out q2)) ? q2 : QualityCategory.Awful;
            return qb.CompareTo(qa);
        }
    }

    internal static class Patch_DMS
    {
        private static FieldInfo requestedCountField;
        private static PropertyInfo matchingCountProp;
        private static PropertyInfo matchingPlannedCountProp;
        private static MethodInfo matchesMethod;

        internal static int Apply(Harmony harmony)
        {
            Type supplyType = AccessTools.TypeByName("DMS.CompSupplyRequest");
            if (supplyType == null)
            {
                return 0;
            }
            MethodInfo autoDesignate = AccessTools.Method(supplyType, "AutoDesignate", Type.EmptyTypes);
            if (autoDesignate == null)
            {
                return 0;
            }

            requestedCountField = AccessTools.Field(supplyType, "requestedCount");
            matchingCountProp = AccessTools.Property(supplyType, "MatchingCount");
            matchingPlannedCountProp = AccessTools.Property(supplyType, "MatchingPlannedCount");
            matchesMethod = AccessTools.Method(supplyType, "Matches", new[] { typeof(Thing) });
            if (requestedCountField == null || matchingCountProp == null || matchingPlannedCountProp == null || matchesMethod == null)
            {
                return 0;
            }

            harmony.Patch(autoDesignate, postfix: new HarmonyMethod(typeof(Patch_DMS), nameof(AutoDesignate_Postfix)));
            return 1;
        }

        private static void AutoDesignate_Postfix(CompTransporter __instance)
        {
            if (__instance == null || __instance.parent == null || !__instance.parent.Spawned)
            {
                return;
            }
            Map map = __instance.parent.Map;
            if (map == null)
            {
                return;
            }

            int requested = (int)requestedCountField.GetValue(__instance);
            int matching = (int)matchingCountProp.GetValue(__instance);
            int planned = (int)matchingPlannedCountProp.GetValue(__instance);
            int remaining = requested - matching - planned;
            if (remaining <= 0)
            {
                return;
            }

            HashSet<Thing> alreadyQueued = new HashSet<Thing>();
            if (__instance.leftToLoad != null)
            {
                for (int i = 0; i < __instance.leftToLoad.Count; i++)
                {
                    TransferableOneWay tr = __instance.leftToLoad[i];
                    if (tr != null && tr.things != null)
                    {
                        for (int j = 0; j < tr.things.Count; j++)
                        {
                            alreadyQueued.Add(tr.things[j]);
                        }
                    }
                }
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(map, false, cores);
            if (cores.Count == 0)
            {
                return;
            }

            bool addedAny = false;
            for (int i = 0; i < cores.Count && remaining > 0; i++)
            {
                Building_StorageCore core = cores[i];
                if (core.IsForbidden(Faction.OfPlayer))
                {
                    continue;
                }
                if (!map.reachability.CanReach(__instance.parent.Position, core, PathEndMode.Touch, TraverseParms.For(TraverseMode.PassDoors)))
                {
                    continue;
                }
                ThingOwner held = core.GetDirectlyHeldThings();
                if (held == null)
                {
                    continue;
                }
                for (int j = 0; j < held.Count && remaining > 0; j++)
                {
                    Thing item = held[j];
                    if (item == null || item.Destroyed || item.stackCount <= 0 || UniversalStorageCore.IsCoreItemBusy(item))
                    {
                        continue;
                    }
                    if (item.IsForbidden(Faction.OfPlayer) || alreadyQueued.Contains(item))
                    {
                        continue;
                    }
                    if (!(bool)matchesMethod.Invoke(__instance, new object[] { item }))
                    {
                        continue;
                    }
                    int take = Mathf.Min(remaining, item.stackCount);
                    TransferableOneWay tr = new TransferableOneWay();
                    tr.things.Add(item);
                    __instance.AddToTheToLoadList(tr, take);
                    alreadyQueued.Add(item);
                    remaining -= take;
                    addedAny = true;
                }
            }

            if (addedAny)
            {
                if (!__instance.LoadingInProgressOrReadyToLaunch)
                {
                    TransporterUtility.InitiateLoading(Gen.YieldSingle(__instance));
                }
                Messages.Message("DMS_SupplyPod_Designated".Translate(), __instance.parent, MessageTypeDefOf.TaskCompletion, false);
            }
        }
    }

    internal static class Patch_Fortified
    {
        private static MethodInfo modAvailableCountMethod;

        private static MethodInfo mechApparelScoreRawMethod;
        private static MethodInfo mechApparelScoreGainMethod;
        private static FieldInfo mechApparelNeededWarmthField;
        private static MethodInfo mechCalcNeededWarmthMethod;

        private static MethodInfo hardpointsIsUsableFromAirMethod;
        private static MethodInfo hardpointsAmmoNeededMethod;
        private static MethodInfo refitSlotForMissileMethod;
        private static MethodInfo strikeSortiesMayArmWithMethod;
        private static FieldInfo hardpointPodField;
        private static FieldInfo podAmmoDefField;
        private static FieldInfo podAmmoPerPassField;

        internal static int Apply(Harmony harmony)
        {
            int applied = 0;

            Type modUtilType = AccessTools.TypeByName("Fortified.ModificationUtility");
            if (modUtilType != null)
            {
                MethodInfo getCandidates = AccessTools.Method(modUtilType, "GetCandidates",
                    new[] { typeof(Map), typeof(ThingDef), typeof(Pawn), typeof(IntVec3), typeof(bool) });
                modAvailableCountMethod = AccessTools.Method(modUtilType, "AvailableCount", new[] { typeof(Thing), typeof(Pawn) });
                if (getCandidates != null)
                {
                    harmony.Patch(getCandidates, postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(ModificationGetCandidates_Postfix)));
                    applied++;
                }
            }

            Type mechApparelType = AccessTools.TypeByName("Fortified.HumanlikeMechApparelUtility");
            Type mechApparelGenType = AccessTools.TypeByName("Fortified.MechApparelGenerator");
            if (mechApparelType != null)
            {
                MethodInfo tryMakeJob = AccessTools.Method(mechApparelType, "TryMakeJob_OptimizeApparel", new[] { typeof(Pawn) });
                mechApparelScoreRawMethod = AccessTools.Method(mechApparelType, "ApparelScoreRaw", new[] { typeof(Pawn), typeof(Apparel) });
                mechApparelScoreGainMethod = AccessTools.Method(mechApparelType, "ApparelScoreGain", new[] { typeof(Pawn), typeof(Apparel), typeof(List<float>) });
                mechApparelNeededWarmthField = AccessTools.Field(mechApparelType, "neededWarmth");
                if (mechApparelGenType != null)
                {
                    mechCalcNeededWarmthMethod = AccessTools.Method(mechApparelGenType, "CalculateNeededWarmth");
                }
                if (tryMakeJob != null && mechApparelScoreRawMethod != null && mechApparelScoreGainMethod != null)
                {
                    harmony.Patch(
                        tryMakeJob,
                        prefix: new HarmonyMethod(typeof(Patch_Fortified), nameof(MechOptimizeApparel_Prefix)),
                        postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(MechOptimizeApparel_Postfix)));
                    applied++;
                }
            }

            Type paintWorkType = AccessTools.TypeByName("Fortified.PaintWork");
            if (paintWorkType != null)
            {
                MethodInfo tryFindDye = AccessTools.Method(paintWorkType, "TryFindDye", new[] { typeof(Pawn), typeof(int), typeof(Thing).MakeByRefType() });
                if (tryFindDye != null)
                {
                    harmony.Patch(tryFindDye, postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(PaintWorkTryFindDye_Postfix)));
                    applied++;
                }
            }

            Type hardpointsType = AccessTools.TypeByName("Fortified.AerocraftHardpoints");
            Type refitType = AccessTools.TypeByName("Fortified.AerocraftRefit");
            Type strikeSortiesType = AccessTools.TypeByName("Fortified.StrikeSorties");
            if (hardpointsType != null)
            {
                hardpointsIsUsableFromAirMethod = AccessTools.Method(hardpointsType, "IsUsableFromAir", new[] { typeof(Thing) });
                hardpointsAmmoNeededMethod = AccessTools.Method(hardpointsType, "AmmoNeeded");
                MethodInfo availableOnMap = AccessTools.Method(hardpointsType, "AvailableOnMap", new[] { typeof(Map) });
                if (availableOnMap != null && hardpointsIsUsableFromAirMethod != null)
                {
                    harmony.Patch(availableOnMap, postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(AerocraftAvailableOnMap_Postfix)));
                    applied++;
                }
            }
            if (refitType != null)
            {
                refitSlotForMissileMethod = AccessTools.Method(refitType, "SlotForMissile");
                if (strikeSortiesType != null)
                {
                    strikeSortiesMayArmWithMethod = AccessTools.Method(strikeSortiesType, "MayArmWith");
                }
                MethodInfo findMissileSource = AccessTools.Method(refitType, "FindMissileSource");
                if (findMissileSource != null && refitSlotForMissileMethod != null && strikeSortiesMayArmWithMethod != null && hardpointsIsUsableFromAirMethod != null)
                {
                    harmony.Patch(findMissileSource, postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(FindMissileSource_Postfix)));
                    applied++;
                }

                MethodInfo tryGatherAmmo = AccessTools.Method(refitType, "TryGatherAmmo");
                Type hardpointType = AccessTools.TypeByName("Fortified.AerocraftHardpoint");
                if (tryGatherAmmo != null && hardpointType != null && hardpointsAmmoNeededMethod != null)
                {
                    hardpointPodField = AccessTools.Field(hardpointType, "pod");
                    if (hardpointPodField != null)
                    {
                        podAmmoDefField = AccessTools.Field(hardpointPodField.FieldType, "ammoDef");
                        podAmmoPerPassField = AccessTools.Field(hardpointPodField.FieldType, "ammoPerPass");
                        if (podAmmoDefField != null && podAmmoPerPassField != null)
                        {
                            harmony.Patch(tryGatherAmmo, postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(TryGatherAmmo_Postfix)));
                            applied++;
                        }
                    }
                }
            }

            Type missileCostType = AccessTools.TypeByName("Fortified.MissileAssemblyCost");
            if (missileCostType != null)
            {
                MethodInfo countOnMap = AccessTools.Method(missileCostType, "CountOnMap", new[] { typeof(Map), typeof(ThingDef) });
                if (countOnMap != null)
                {
                    harmony.Patch(countOnMap, postfix: new HarmonyMethod(typeof(Patch_Fortified), nameof(MissileCountOnMap_Postfix)));
                    applied++;
                }
            }

            return applied;
        }

        private static void ModificationGetCandidates_Postfix(Map map, ThingDef def, Pawn actor, bool requireReachableAndReservable, List<Thing> __result)
        {
            if (__result == null || map == null || def == null)
            {
                return;
            }
            if (actor != null && !UniversalStorageCore.CanPawnUseCore(actor))
            {
                return;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(map, true, cores);
            if (cores.Count == 0)
            {
                return;
            }

            HashSet<Thing> seen = __result.Count > 0 ? new HashSet<Thing>(__result) : null;
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
                if (!UniversalStorageCore.IsCoreAccessibleForPawn(core, actor))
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
                    if (t == null || t.Destroyed || t.def != def || t.stackCount <= 0 || UniversalStorageCore.IsCoreItemBusy(t))
                    {
                        continue;
                    }
                    if (actor != null)
                    {
                        if (t.IsForbidden(actor))
                        {
                            continue;
                        }
                        if (requireReachableAndReservable)
                        {
                            if (modAvailableCountMethod != null && (int)modAvailableCountMethod.Invoke(null, new object[] { t, actor }) <= 0)
                            {
                                continue;
                            }
                            if (core.Map == actor.Map && !actor.CanReserve(t))
                            {
                                continue;
                            }
                        }
                    }
                    else if (t.IsForbidden(Faction.OfPlayer))
                    {
                        continue;
                    }

                    if (seen == null || seen.Add(t))
                    {
                        __result.Add(t);
                    }
                }
            }
        }

        private static void MechOptimizeApparel_Prefix(Pawn pawn, out bool __state)
        {
            __state = pawn != null
                && UniversalStorageCore.CanPawnUseCore(pawn)
                && pawn.Spawned
                && pawn.Map != null
                && pawn.outfits != null
                && pawn.apparel != null
                && !QuestUtility.IsQuestLodger(pawn)
                && (DebugViewSettings.debugApparelOptimize || Find.TickManager.TicksGame >= pawn.mindState.nextApparelOptimizeTick);
        }

        private static void MechOptimizeApparel_Postfix(Pawn pawn, bool __state, ref Job __result)
        {
            if (!__state || __result != null || pawn == null || pawn.Map == null || pawn.outfits == null || pawn.apparel == null)
            {
                return;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(pawn.Map, false, cores);
            if (cores.Count == 0)
            {
                return;
            }

            ApparelPolicy policy = pawn.outfits.CurrentApparelPolicy;
            if (policy == null || policy.filter == null)
            {
                return;
            }

            if (mechCalcNeededWarmthMethod != null && mechApparelNeededWarmthField != null)
            {
                try
                {
                    object warmth = mechCalcNeededWarmthMethod.Invoke(null, new object[] { pawn, pawn.Map.Tile, GenLocalDate.Twelfth(pawn) });
                    mechApparelNeededWarmthField.SetValue(null, warmth);
                }
                catch
                {
                }
            }

            List<Apparel> worn = pawn.apparel.WornApparel;
            List<float> wornScores = new List<float>(worn.Count);
            for (int i = 0; i < worn.Count; i++)
            {
                wornScores.Add((float)mechApparelScoreRawMethod.Invoke(null, new object[] { pawn, worn[i] }));
            }

            Apparel best = null;
            float bestGain = 0f;
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
                if (!core.ApparelSourceEnabled || UniversalStorageCore.IsCoreOrItemForbiddenForPawn(core, pawn))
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
                    Apparel ap = held[j] as Apparel;
                    if (ap == null || ap.Destroyed || UniversalStorageCore.IsCoreItemBusy(ap))
                    {
                        continue;
                    }
                    if (!policy.filter.Allows(ap) || ap.IsForbidden(pawn) || ap.IsBurning())
                    {
                        continue;
                    }
                    if (ap.def.apparel.gender != Gender.None && ap.def.apparel.gender != pawn.gender)
                    {
                        continue;
                    }
                    float gain = (float)mechApparelScoreGainMethod.Invoke(null, new object[] { pawn, ap, wornScores });
                    if (gain < 0.05f || gain < bestGain)
                    {
                        continue;
                    }
                    if (CompBiocodable.IsBiocoded(ap) && !CompBiocodable.IsBiocodedFor(ap, pawn))
                    {
                        continue;
                    }
                    if (!ApparelUtility.HasPartsToWear(pawn, ap.def))
                    {
                        continue;
                    }
                    if (!ap.def.apparel.developmentalStageFilter.Has(pawn.DevelopmentalStage))
                    {
                        continue;
                    }
                    best = ap;
                    bestGain = gain;
                }
            }

            if (best != null)
            {
                __result = JobMaker.MakeJob(JobDefOf.Wear, best);
            }
        }

        private static void PaintWorkTryFindDye_Postfix(Pawn pawn, int needed, ref Thing dye, ref bool __result)
        {
            if (__result || needed <= 0 || !UniversalStorageCore.CanPawnUseCore(pawn) || pawn.Map == null)
            {
                return;
            }
            ThingDef dyeDef = DefDatabase<ThingDef>.GetNamedSilentFail("Dye");
            if (dyeDef == null)
            {
                return;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(pawn.Map, true, cores);
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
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
                    if (t == null || t.Destroyed || t.def != dyeDef || t.stackCount < needed || UniversalStorageCore.IsCoreItemBusy(t))
                    {
                        continue;
                    }
                    if (t.IsForbidden(pawn))
                    {
                        continue;
                    }
                    if (core.Map == pawn.Map && !pawn.CanReserve(t))
                    {
                        continue;
                    }
                    dye = t;
                    __result = true;
                    return;
                }
            }
        }

        private static IEnumerable<Thing> AerocraftAvailableOnMap_Postfix(IEnumerable<Thing> __result, Map map)
        {
            HashSet<Thing> seen = new HashSet<Thing>();
            if (__result != null)
            {
                foreach (Thing item in __result)
                {
                    if (item != null && seen.Add(item))
                    {
                        yield return item;
                    }
                }
            }
            if (map == null || hardpointsIsUsableFromAirMethod == null)
            {
                yield break;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(map, false, cores);
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
                if (core.IsForbidden(Faction.OfPlayer))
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
                    if (t == null || t.Destroyed || UniversalStorageCore.IsCoreItemBusy(t) || !seen.Add(t))
                    {
                        continue;
                    }
                    if ((bool)hardpointsIsUsableFromAirMethod.Invoke(null, new object[] { t }))
                    {
                        yield return t;
                    }
                }
            }
        }

        private static void FindMissileSource_Postfix(Pawn pawn, Thing target, object comp, bool forced, ref Thing __result)
        {
            if (!UniversalStorageCore.CanPawnUseCore(pawn) || pawn.Map == null)
            {
                return;
            }
            if (__result != null && !(__result is Building_StorageCore))
            {
                return;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            Building_StorageCore pickedCore = __result as Building_StorageCore;
            if (pickedCore != null && pickedCore.HaulSourceEnabled)
            {
                cores.Add(pickedCore);
            }
            else
            {
                UniversalStorageCore.CollectEnabledCores(pawn.Map, true, cores);
            }

            __result = null;
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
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
                    Thing item = held[j];
                    if (item == null || item.Destroyed || item.stackCount <= 0 || UniversalStorageCore.IsCoreItemBusy(item))
                    {
                        continue;
                    }
                    if (item.IsForbidden(pawn))
                    {
                        continue;
                    }
                    if (!(bool)hardpointsIsUsableFromAirMethod.Invoke(null, new object[] { item }))
                    {
                        continue;
                    }
                    if ((int)refitSlotForMissileMethod.Invoke(null, new object[] { target, comp, item }) < 0)
                    {
                        continue;
                    }
                    if (!(bool)strikeSortiesMayArmWithMethod.Invoke(null, new object[] { comp, item }))
                    {
                        continue;
                    }
                    if (core.Map == pawn.Map && !pawn.CanReserve(item, 1, 1, null, forced))
                    {
                        continue;
                    }
                    __result = item;
                    return;
                }
            }
        }

        private static void TryGatherAmmo_Postfix(Pawn pawn, object h, List<Thing> sources, List<int> counts, ref bool __result)
        {
            if (__result || h == null || sources == null || counts == null || !UniversalStorageCore.CanPawnUseCore(pawn) || pawn.Map == null)
            {
                return;
            }
            object pod = hardpointPodField.GetValue(h);
            if (pod == null)
            {
                return;
            }
            ThingDef ammoDef = podAmmoDefField.GetValue(pod) as ThingDef;
            int ammoPerPass = (int)podAmmoPerPassField.GetValue(pod);
            if (ammoDef == null || ammoPerPass <= 0)
            {
                return;
            }

            int needed = Mathf.Min((int)hardpointsAmmoNeededMethod.Invoke(null, new object[] { h }), pawn.carryTracker.MaxStackSpaceEver(ammoDef));
            needed -= needed % ammoPerPass;
            if (needed <= 0)
            {
                return;
            }

            sources.Clear();
            counts.Clear();
            int gathered = 0;
            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(pawn.Map, true, cores);

            for (int i = 0; i < cores.Count && gathered < needed; i++)
            {
                Building_StorageCore core = cores[i];
                if (!UniversalStorageCore.IsCoreAccessibleForPawn(core, pawn))
                {
                    continue;
                }
                ThingOwner held = core.GetDirectlyHeldThings();
                if (held == null)
                {
                    continue;
                }
                for (int j = 0; j < held.Count && gathered < needed; j++)
                {
                    Thing item = held[j];
                    if (item == null || item.Destroyed || item.def != ammoDef || item.stackCount <= 0 || UniversalStorageCore.IsCoreItemBusy(item))
                    {
                        continue;
                    }
                    if (item.IsForbidden(pawn))
                    {
                        continue;
                    }
                    int available = core.Map == pawn.Map
                        ? pawn.Map.reservationManager.CanReserveStack(pawn, item, 10)
                        : item.stackCount;
                    int take = Mathf.Min(needed - gathered, available);
                    if (take <= 0)
                    {
                        continue;
                    }
                    sources.Add(item);
                    counts.Add(take);
                    gathered += take;
                }
            }

            if (gathered < ammoPerPass)
            {
                sources.Clear();
                counts.Clear();
                return;
            }

            int excess = gathered % ammoPerPass;
            while (excess > 0 && counts.Count > 0)
            {
                int last = counts.Count - 1;
                int trim = Mathf.Min(excess, counts[last]);
                counts[last] -= trim;
                excess -= trim;
                if (counts[last] <= 0)
                {
                    counts.RemoveAt(last);
                    sources.RemoveAt(last);
                }
            }

            __result = sources.Count > 0;
        }

        private static void MissileCountOnMap_Postfix(Map map, ThingDef def, ref int __result)
        {
            if (map == null || def == null || def.CountAsResource)
            {
                return;
            }
            __result += UniversalStorageCore.CountOf(map, def, null, true);
        }
    }

    internal static class Patch_Exosuit
    {
        private static Type bayType;
        private static Type compSuitModuleType;
        private static PropertyInfo moduleWreckedProp;
        private static PropertyInfo modulePropsProp;
        private static FieldInfo moduleOccupiedSlotsField;
        private static FieldInfo slotIsCoreFrameField;
        private static MethodInfo isModuleReservedByAnyGantryMethod;

        private static FieldInfo pendingModuleWorkField;
        private static FieldInfo pendingWorkPilotField;
        private static PropertyInfo dockedPilotProp;
        private static MethodInfo cancelDockedWorkMethod;
        private static FieldInfo reqModuleToInstallField;
        private static FieldInfo reqRemoveCompletedField;
        private static FieldInfo reqTargetSlotField;

        private static MethodInfo hasPendingRemoveMethod;
        private static MethodInfo getPendingInstallMethod;
        private static MethodInfo hasConflictingPendingRemoveMethod;
        private static JobDef installModuleAtGantryJobDef;

        internal static int Apply(Harmony harmony)
        {
            bayType = AccessTools.TypeByName("Exosuit.Building_MaintenanceBay");
            compSuitModuleType = AccessTools.TypeByName("Exosuit.CompSuitModule");
            Type slotDefType = AccessTools.TypeByName("Exosuit.SlotDef");
            if (bayType == null || compSuitModuleType == null || slotDefType == null)
            {
                return 0;
            }

            moduleWreckedProp = AccessTools.Property(compSuitModuleType, "Wrecked");
            modulePropsProp = AccessTools.Property(compSuitModuleType, "Props");
            moduleOccupiedSlotsField = modulePropsProp != null ? AccessTools.Field(modulePropsProp.PropertyType, "occupiedSlots") : null;
            slotIsCoreFrameField = AccessTools.Field(slotDefType, "isCoreFrame");
            isModuleReservedByAnyGantryMethod = AccessTools.Method(bayType, "IsModuleReservedByAnyGantry", new[] { typeof(Thing), bayType });

            int applied = 0;

            MethodInfo getAvailableModules = AccessTools.Method(bayType, "GetAvailableModules", new[] { slotDefType, typeof(bool) });
            if (getAvailableModules != null && moduleWreckedProp != null && modulePropsProp != null && moduleOccupiedSlotsField != null && slotIsCoreFrameField != null)
            {
                harmony.Patch(getAvailableModules, postfix: new HarmonyMethod(typeof(Patch_Exosuit), nameof(GetAvailableModules_Postfix)));
                applied++;
            }

            MethodInfo findModuleInStorage = AccessTools.Method(bayType, "FindModuleInStorage", new[] { typeof(ThingDef) });
            if (findModuleInStorage != null)
            {
                harmony.Patch(findModuleInStorage, postfix: new HarmonyMethod(typeof(Patch_Exosuit), nameof(FindModuleInStorage_Postfix)));
                applied++;
            }

            MethodInfo cleanupPending = AccessTools.Method(bayType, "CleanupInvalidPendingWork", Type.EmptyTypes);
            pendingModuleWorkField = AccessTools.Field(bayType, "pendingModuleWork");
            pendingWorkPilotField = AccessTools.Field(bayType, "pendingWorkPilot");
            dockedPilotProp = AccessTools.Property(bayType, "DockedPilot");
            cancelDockedWorkMethod = AccessTools.Method(bayType, "CancelDockedWork", new[] { typeof(Pawn) });
            if (cleanupPending != null && pendingModuleWorkField != null && pendingWorkPilotField != null && dockedPilotProp != null && cancelDockedWorkMethod != null)
            {
                Type reqType = pendingModuleWorkField.FieldType.IsGenericType
                    ? pendingModuleWorkField.FieldType.GetGenericArguments()[0]
                    : null;
                if (reqType != null)
                {
                    reqModuleToInstallField = AccessTools.Field(reqType, "moduleToInstall");
                    reqRemoveCompletedField = AccessTools.Field(reqType, "removeCompleted");
                    reqTargetSlotField = AccessTools.Field(reqType, "targetSlot");
                    if (reqModuleToInstallField != null && reqRemoveCompletedField != null && reqTargetSlotField != null)
                    {
                        harmony.Patch(cleanupPending, prefix: new HarmonyMethod(typeof(Patch_Exosuit), nameof(CleanupInvalidPendingWork_Prefix)));
                        applied++;
                    }
                }
            }

            Type wgModuleType = AccessTools.TypeByName("Exosuit.WorkGiver_ModuleAtGantry");
            Type exoJobDefOfType = AccessTools.TypeByName("Exosuit.JobDefOf");
            if (wgModuleType != null && exoJobDefOfType != null)
            {
                MethodInfo jobOnThing = AccessTools.Method(wgModuleType, "JobOnThing", new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
                hasPendingRemoveMethod = AccessTools.Method(bayType, "HasPendingRemove", Type.EmptyTypes);
                getPendingInstallMethod = AccessTools.Method(bayType, "GetPendingInstall", Type.EmptyTypes);
                hasConflictingPendingRemoveMethod = AccessTools.Method(bayType, "HasConflictingPendingRemove", new[] { typeof(Thing) });
                FieldInfo jobField = AccessTools.Field(exoJobDefOfType, "WG_InstallModuleAtGantry");
                installModuleAtGantryJobDef = jobField != null ? jobField.GetValue(null) as JobDef : null;

                if (jobOnThing != null && hasPendingRemoveMethod != null && getPendingInstallMethod != null && hasConflictingPendingRemoveMethod != null && installModuleAtGantryJobDef != null)
                {
                    harmony.Patch(jobOnThing, prefix: new HarmonyMethod(typeof(Patch_Exosuit), nameof(WorkGiverModuleAtGantry_JobOnThing_Prefix)));
                    applied++;
                }
            }

            return applied;
        }

        private static bool IsReservedByAnyGantry(Thing module, Thing excludeBay)
        {
            if (isModuleReservedByAnyGantryMethod == null)
            {
                return false;
            }
            return (bool)isModuleReservedByAnyGantryMethod.Invoke(null, new object[] { module, excludeBay });
        }

        private static ThingComp GetCompSuitModule(Thing t)
        {
            ThingWithComps twc = t as ThingWithComps;
            if (twc == null || twc.AllComps == null)
            {
                return null;
            }
            List<ThingComp> comps = twc.AllComps;
            for (int i = 0; i < comps.Count; i++)
            {
                ThingComp c = comps[i];
                if (c != null && compSuitModuleType.IsInstanceOfType(c))
                {
                    return c;
                }
            }
            return null;
        }

        private static IEnumerable<Thing> GetAvailableModules_Postfix(IEnumerable<Thing> __result, Thing __instance, object slotDef, bool IsCore)
        {
            HashSet<Thing> seen = new HashSet<Thing>();
            if (__result != null)
            {
                foreach (Thing item in __result)
                {
                    if (item != null && seen.Add(item))
                    {
                        yield return item;
                    }
                }
            }
            if (__instance == null || !__instance.Spawned || __instance.Map == null)
            {
                yield break;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(__instance.Map, false, cores);
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
                if (core.IsForbidden(Faction.OfPlayer))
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
                    if (t == null || t.Destroyed || UniversalStorageCore.IsCoreItemBusy(t) || t.IsForbidden(Faction.OfPlayer))
                    {
                        continue;
                    }
                    ThingComp modComp = GetCompSuitModule(t);
                    if (modComp == null || (bool)moduleWreckedProp.GetValue(modComp))
                    {
                        continue;
                    }
                    if (IsReservedByAnyGantry(t, __instance))
                    {
                        continue;
                    }
                    object props = modulePropsProp.GetValue(modComp);
                    IList occupiedSlots = props != null ? moduleOccupiedSlotsField.GetValue(props) as IList : null;
                    if (occupiedSlots == null)
                    {
                        continue;
                    }
                    bool matches = false;
                    if (IsCore)
                    {
                        for (int k = 0; k < occupiedSlots.Count; k++)
                        {
                            object s = occupiedSlots[k];
                            if (s != null && (bool)slotIsCoreFrameField.GetValue(s))
                            {
                                matches = true;
                                break;
                            }
                        }
                    }
                    else
                    {
                        for (int k = 0; k < occupiedSlots.Count; k++)
                        {
                            if (occupiedSlots[k] == slotDef)
                            {
                                matches = true;
                                break;
                            }
                        }
                    }
                    if (matches && seen.Add(t))
                    {
                        yield return t;
                    }
                }
            }
        }

        private static void FindModuleInStorage_Postfix(Thing __instance, ThingDef moduleDef, ref Thing __result)
        {
            if (__result != null || moduleDef == null || __instance == null || !__instance.Spawned || __instance.Map == null)
            {
                return;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(4);
            UniversalStorageCore.CollectEnabledCores(__instance.Map, false, cores);
            for (int i = 0; i < cores.Count; i++)
            {
                Building_StorageCore core = cores[i];
                if (core.IsForbidden(Faction.OfPlayer))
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
                    if (t == null || t.Destroyed || t.def != moduleDef || UniversalStorageCore.IsCoreItemBusy(t) || t.IsForbidden(Faction.OfPlayer))
                    {
                        continue;
                    }
                    if (IsReservedByAnyGantry(t, __instance))
                    {
                        continue;
                    }
                    __result = t;
                    return;
                }
            }
        }

        private static bool CleanupInvalidPendingWork_Prefix(object __instance)
        {
            if (__instance == null)
            {
                return true;
            }
            Pawn pendingPilot = pendingWorkPilotField.GetValue(__instance) as Pawn;
            Pawn dockedPilot = dockedPilotProp.GetValue(__instance) as Pawn;
            if (pendingPilot != null && pendingPilot != dockedPilot)
            {
                cancelDockedWorkMethod.Invoke(__instance, new object[] { pendingPilot });
            }
            IList pendingList = pendingModuleWorkField.GetValue(__instance) as IList;
            if (pendingList == null)
            {
                return false;
            }
            for (int i = pendingList.Count - 1; i >= 0; i--)
            {
                object req = pendingList[i];
                if (req == null)
                {
                    pendingList.RemoveAt(i);
                    continue;
                }
                Thing mod = reqModuleToInstallField.GetValue(req) as Thing;
                if (mod == null)
                {
                    continue;
                }
                Building_StorageCore unusedCore;
                bool valid = !mod.Destroyed && (mod.Spawned || UniversalStorageCore.IsInEnabledStorageCore(mod, out unusedCore));
                if (!valid)
                {
                    if ((bool)reqRemoveCompletedField.GetValue(req))
                    {
                        Def slot = reqTargetSlotField.GetValue(req) as Def;
                        Log.Warning("[Exosuit] 待安装模块已丢失，槽位 " + (slot != null ? slot.label : "?") + " 的替换工作已取消");
                    }
                    pendingList.RemoveAt(i);
                }
            }
            return false;
        }

        private static bool WorkGiverModuleAtGantry_JobOnThing_Prefix(Pawn pawn, Thing t, bool forced, ref Job __result)
        {
            if (pawn == null || t == null || !bayType.IsInstanceOfType(t))
            {
                return true;
            }
            if ((bool)hasPendingRemoveMethod.Invoke(t, null))
            {
                return true;
            }
            Thing pendingInstall = getPendingInstallMethod.Invoke(t, null) as Thing;
            if (pendingInstall == null || pendingInstall.Spawned)
            {
                return true;
            }
            Building_StorageCore unusedCore;
            if (!UniversalStorageCore.IsInEnabledStorageCore(pendingInstall, out unusedCore) || UniversalStorageCore.IsCoreItemBusy(pendingInstall))
            {
                return true;
            }
            if ((bool)hasConflictingPendingRemoveMethod.Invoke(t, new object[] { pendingInstall }))
            {
                __result = null;
                return false;
            }
            if (!pendingInstall.IsForbidden(pawn) && pawn.CanReserve(pendingInstall, 1, -1, null, forced))
            {
                __result = JobMaker.MakeJob(installModuleAtGantryJobDef, t, pendingInstall);
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// 通用适配所有继承 <see cref="Building_Enterable"/> 且自带 <c>subcoreScannerFixedIngredients</c> 的第三方扫描仪建筑
    /// （如 Vanilla Races Expanded - Android 的人格分析仪 <c>Building_SubcorePolyanalyzer</c>）。
    /// 不硬编码具体 Mod 类型：启动时按结构特征自动发现并挂载 15-tick 错相直供（支持本图优先 + 跨图核心）。
    /// </summary>
    internal static class Patch_ModSubcoreScanners
    {
        private sealed class ScannerAdapter
        {
            public Func<object, SubcoreScannerState> GetState;
            public Func<object, ThingDef, int> GetRequiredCountOf;
        }

        private static readonly Dictionary<Type, ScannerAdapter> Adapters = new Dictionary<Type, ScannerAdapter>();

        internal static int Apply(Harmony harmony)
        {
            Adapters.Clear();
            List<Type> subtypes = GenTypes.AllSubclassesNonAbstract(typeof(Building_Enterable));
            if (subtypes == null || subtypes.Count == 0)
            {
                return 0;
            }

            HarmonyMethod tickPostfix = new HarmonyMethod(typeof(Patch_ModSubcoreScanners), nameof(ScannerTick_Postfix));
            int patched = 0;

            for (int i = 0; i < subtypes.Count; i++)
            {
                Type t = subtypes[i];
                if (t == null || typeof(Building_SubcoreScanner).IsAssignableFrom(t))
                {
                    continue;
                }
                try
                {
                    PropertyInfo stateProp = AccessTools.Property(t, "State");
                    if (stateProp == null || stateProp.PropertyType != typeof(SubcoreScannerState) || stateProp.GetGetMethod(true) == null)
                    {
                        continue;
                    }
                    MethodInfo reqMethod = AccessTools.Method(t, "GetRequiredCountOf", new[] { typeof(ThingDef) });
                    if (reqMethod == null || reqMethod.ReturnType != typeof(int))
                    {
                        continue;
                    }
                    MethodInfo tickMethod = AccessTools.DeclaredMethod(t, "Tick", Type.EmptyTypes)
                        ?? AccessTools.DeclaredMethod(t, "TickInterval", new[] { typeof(int) });
                    if (tickMethod == null)
                    {
                        continue;
                    }

                    MethodInfo stateGetter = stateProp.GetGetMethod(true);
                    Adapters[t] = new ScannerAdapter
                    {
                        GetState = delegate (object obj) { return (SubcoreScannerState)stateGetter.Invoke(obj, null); },
                        GetRequiredCountOf = delegate (object obj, ThingDef def) { return (int)reqMethod.Invoke(obj, new object[] { def }); }
                    };
                    harmony.Patch(tickMethod, postfix: tickPostfix);
                    patched++;
                }
                catch (Exception ex)
                {
                    Log.ErrorOnce("[DigitalStorage] 扫描仪通用直供适配跳过 " + t.FullName + " :: " + ex, t.GetHashCode() ^ 0x51C0DE);
                }
            }

            return patched;
        }

        private static void ScannerTick_Postfix(Building_Enterable __instance)
        {
            if (__instance == null || !__instance.Spawned || Find.TickManager == null)
            {
                return;
            }
            if ((Find.TickManager.TicksGame + __instance.thingIDNumber) % 15 != 0)
            {
                return;
            }

            ScannerAdapter adapter;
            if (!Adapters.TryGetValue(__instance.GetType(), out adapter))
            {
                return;
            }
            List<IngredientCount> required = __instance.def != null && __instance.def.building != null
                ? __instance.def.building.subcoreScannerFixedIngredients
                : null;
            if (required == null || required.Count == 0)
            {
                return;
            }
            if (adapter.GetState(__instance) != SubcoreScannerState.WaitingForIngredients)
            {
                return;
            }

            Map map = __instance.Map;
            if (map == null)
            {
                return;
            }
            ReservationManager resMgr = map.reservationManager;
            if (resMgr != null && resMgr.IsReservedByAnyoneOf(__instance, Faction.OfPlayer))
            {
                return;
            }
            ThingOwner dest = __instance.GetDirectlyHeldThings();
            if (dest == null)
            {
                return;
            }

            List<Building_StorageCore> cores = null;
            for (int i = 0; i < required.Count; i++)
            {
                ThingDef def = required[i] != null ? required[i].FixedIngredient : null;
                if (def == null)
                {
                    continue;
                }
                int need = adapter.GetRequiredCountOf(__instance, def);
                if (need <= 0)
                {
                    continue;
                }
                if (cores == null)
                {
                    cores = CoreSupply.CoresNearestFirst(map, __instance.Position);
                    if (cores.Count == 0)
                    {
                        return;
                    }
                }
                TransferIngredientFromCores(cores, dest, def, need);
            }
        }

        private static void TransferIngredientFromCores(List<Building_StorageCore> cores, ThingOwner dest, ThingDef def, int need)
        {
            for (int c = 0; c < cores.Count && need > 0; c++)
            {
                Building_StorageCore core = cores[c];
                if (core == null || !core.IsUsableNow || !core.HaulSourceEnabled)
                {
                    continue;
                }
                ThingOwner owner = core.GetDirectlyHeldThings();
                if (owner == null)
                {
                    continue;
                }
                ReservationManager coreRes = core.Map != null ? core.Map.reservationManager : null;
                for (int k = owner.Count - 1; k >= 0 && need > 0; k--)
                {
                    Thing t = owner[k];
                    if (t == null || t.Destroyed || t.def != def)
                    {
                        continue;
                    }
                    if (coreRes != null && coreRes.IsReservedByAnyoneOf(t, Faction.OfPlayer))
                    {
                        continue;
                    }
                    int free = UniversalStorageCore.GetAvailableStackCount(t);
                    if (free <= 0)
                    {
                        continue;
                    }
                    int before = t.stackCount;
                    owner.TryTransferToContainer(t, dest, Math.Min(need, free), true);
                    int moved = owner.Contains(t) ? before - t.stackCount : before;
                    if (moved > 0)
                    {
                        need -= moved;
                    }
                }
            }
        }
    }

    /// <summary>
    /// 软兼容 Vanilla Races Expanded - Android 的仿生人制造站（<c>Building_AndroidCreationStation</c>）：
    /// 其 <c>AndroidCreationUtility.TryFindBestIngredientsHelper</c> 仅扫描本图地面 <c>Spawned</c> 散落物且
    /// <c>WorkGiver_CreateAndroid</c> 对选中的材料做 <c>CanReserveAndReach</c> 校验，导致无法调用数字存储核心（含跨图核心）材料。
    /// 在原版 <c>JobOnThing</c> 返回 null 时，按「本图地面 + 本图核心 → 跨图核心」兜底匹配材料，由既有 <c>StartJob</c> JIT 落地机制自动取物。
    /// </summary>
    internal static class Patch_VREAndroids
    {
        private delegate bool TryFindInSetNoMixDelegate(
            List<Thing> availableThings,
            List<IngredientCount> ingredients,
            List<ThingCount> chosen,
            IntVec3 rootCell,
            bool alreadySorted,
            List<IngredientCount> missingIngredients,
            Bill bill);

        private static Type stationType;
        private static FieldInfo curProjectField;
        private static FieldInfo unfinishedField;
        private static FieldInfo workDoneField;
        private static MethodInfo readyMethod;
        private static MethodInfo requiredMethod;
        private static FieldInfo createJobDefField;
        private static TryFindInSetNoMixDelegate tryFindInSetNoMix;

        internal static int Apply(Harmony harmony)
        {
            Type wgType = AccessTools.TypeByName("VREAndroids.WorkGiver_CreateAndroid");
            stationType = AccessTools.TypeByName("VREAndroids.Building_AndroidCreationStation");
            Type defOfType = AccessTools.TypeByName("VREAndroids.VREA_DefOf");
            if (wgType == null || stationType == null || defOfType == null)
            {
                return 0;
            }

            MethodInfo jobOnThing = AccessTools.Method(wgType, "JobOnThing", new[] { typeof(Pawn), typeof(Thing), typeof(bool) });
            curProjectField = AccessTools.Field(stationType, "curAndroidProject");
            unfinishedField = AccessTools.Field(stationType, "unfinishedAndroid");
            workDoneField = AccessTools.Field(stationType, "currentWorkAmountDone");
            readyMethod = AccessTools.Method(stationType, "ReadyForAssembling", new[] { typeof(Pawn), typeof(string).MakeByRefType() });
            requiredMethod = AccessTools.Method(stationType, "RequiredIngredients", Type.EmptyTypes);
            createJobDefField = AccessTools.Field(defOfType, "VREA_CreateAndroid");

            MethodInfo noMix = AccessTools.Method(typeof(WorkGiver_DoBill), "TryFindBestIngredientsInSet_NoMixHelper");
            if (jobOnThing == null || curProjectField == null || unfinishedField == null || workDoneField == null
                || readyMethod == null || requiredMethod == null || createJobDefField == null || noMix == null)
            {
                return 0;
            }

            tryFindInSetNoMix = AccessTools.MethodDelegate<TryFindInSetNoMixDelegate>(noMix);
            if (tryFindInSetNoMix == null)
            {
                return 0;
            }

            harmony.Patch(jobOnThing, postfix: new HarmonyMethod(typeof(Patch_VREAndroids), nameof(WorkGiverCreateAndroid_JobOnThing_Postfix)));
            return 1;
        }

        private static void WorkGiverCreateAndroid_JobOnThing_Postfix(WorkGiver_Scanner __instance, Pawn pawn, Thing thing, bool forced, ref Job __result)
        {
            if (__result != null || pawn == null || thing == null || !stationType.IsInstanceOfType(thing))
            {
                return;
            }
            if (!UniversalStorageCore.CanPawnUseCore(pawn) || !pawn.Spawned || pawn.Map == null)
            {
                return;
            }

            JobDef createJobDef = createJobDefField.GetValue(null) as JobDef;
            if (createJobDef == null || (pawn.CurJob != null && pawn.CurJob.def == createJobDef))
            {
                return;
            }

            Danger maxDanger = __instance != null ? __instance.MaxPathDanger(pawn) : Danger.Some;
            if (!pawn.CanReserveAndReach(thing, PathEndMode.InteractionCell, maxDanger, 1, -1, null, forced))
            {
                return;
            }

            Thing unfinished = unfinishedField.GetValue(thing) as Thing;
            if (unfinished != null && !pawn.CanReserveAndReach(unfinished, PathEndMode.InteractionCell, maxDanger, 1, -1, null, forced))
            {
                return;
            }

            object[] readyArgs = new object[] { pawn, null };
            if (!(bool)readyMethod.Invoke(thing, readyArgs))
            {
                return;
            }

            if (curProjectField.GetValue(thing) != null && (float)workDoneField.GetValue(thing) > 0f)
            {
                return;
            }

            IEnumerable<IngredientCount> reqEnum = requiredMethod.Invoke(thing, null) as IEnumerable<IngredientCount>;
            if (reqEnum == null)
            {
                return;
            }
            List<IngredientCount> required = new List<IngredientCount>(reqEnum);
            if (required.Count == 0)
            {
                return;
            }

            Map map = pawn.Map;
            List<Thing> candidates = new List<Thing>(32);
            List<ThingCount> chosen = new List<ThingCount>(8);

            // 1. 收集地面可用候选
            AppendGroundCandidates(map, pawn, maxDanger, required, candidates);

            // 2. 收集本图与跨图可用核心
            List<Building_StorageCore> cores = new List<Building_StorageCore>(8);
            UniversalStorageCore.CollectEnabledCores(map, true, cores);

            // Pass 1: 地面 + 本图核心
            AppendCoreCandidates(cores, map, true, pawn, required, candidates);
            bool solved = candidates.Count > 0 && tryFindInSetNoMix(candidates, required, chosen, thing.Position, false, null, null);

            // Pass 2: 追加跨图核心兜底
            if (!solved)
            {
                int beforeRemote = candidates.Count;
                AppendCoreCandidates(cores, map, false, pawn, required, candidates);
                if (candidates.Count > beforeRemote)
                {
                    chosen.Clear();
                    solved = tryFindInSetNoMix(candidates, required, chosen, thing.Position, false, null, null);
                }
            }

            if (!solved || chosen.Count == 0)
            {
                return;
            }

            Job job = JobMaker.MakeJob(createJobDef);
            job.targetA = thing;
            job.targetQueueB = new List<LocalTargetInfo>(chosen.Count);
            job.countQueue = new List<int>(chosen.Count);
            for (int i = 0; i < chosen.Count; i++)
            {
                job.targetQueueB.Add(chosen[i].Thing);
                job.countQueue.Add(chosen[i].Count);
            }
            __result = job;
        }

        private static void AppendGroundCandidates(Map map, Pawn pawn, Danger maxDanger, List<IngredientCount> required, List<Thing> dest)
        {
            if (map == null || map.listerThings == null)
            {
                return;
            }
            HashSet<ThingDef> seenDefs = new HashSet<ThingDef>();
            for (int i = 0; i < required.Count; i++)
            {
                IngredientCount ing = required[i];
                if (ing == null || ing.filter == null) continue;
                ThingDef fixedDef = ing.IsFixedIngredient ? ing.FixedIngredient : null;
                if (fixedDef != null)
                {
                    if (!seenDefs.Add(fixedDef)) continue;
                    List<Thing> list = map.listerThings.ThingsOfDef(fixedDef);
                    if (list == null) continue;
                    for (int j = 0; j < list.Count; j++)
                    {
                        Thing t = list[j];
                        if (t != null && t.Spawned && !t.Destroyed && !t.IsForbidden(pawn)
                            && ing.filter.Allows(t)
                            && pawn.CanReserveAndReach(t, PathEndMode.Touch, maxDanger, 1, -1, null, false))
                        {
                            dest.Add(t);
                        }
                    }
                }
            }
        }

        private static void AppendCoreCandidates(List<Building_StorageCore> cores, Map localMap, bool wantLocal, Pawn pawn, List<IngredientCount> required, List<Thing> dest)
        {
            HashSet<ThingDef> seenDefs = new HashSet<ThingDef>();
            for (int c = 0; c < cores.Count; c++)
            {
                Building_StorageCore core = cores[c];
                if ((core.Map == localMap) != wantLocal)
                {
                    continue;
                }
                if (!UniversalStorageCore.IsCoreAccessibleForPawn(core, pawn))
                {
                    continue;
                }
                ReservationManager coreRes = core.Map != null ? core.Map.reservationManager : null;
                seenDefs.Clear();
                for (int i = 0; i < required.Count; i++)
                {
                    IngredientCount ing = required[i];
                    if (ing == null || ing.filter == null) continue;
                    ThingDef fixedDef = ing.IsFixedIngredient ? ing.FixedIngredient : null;
                    if (fixedDef != null)
                    {
                        if (!seenDefs.Add(fixedDef)) continue;
                        List<Thing> stacks = CoreInventoryIndex.GetStacksOfDef(core, fixedDef);
                        for (int j = 0; j < stacks.Count; j++)
                        {
                            Thing t = stacks[j];
                            if (t == null || t.Destroyed || t.stackCount <= 0 || t.ParentHolder != core) continue;
                            if (UniversalStorageCore.IsCoreItemBusy(t) || UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn)) continue;
                            if (coreRes != null && coreRes.IsReservedByAnyoneOf(t, Faction.OfPlayer)) continue;
                            if (ing.filter.Allows(t))
                            {
                                dest.Add(t);
                            }
                        }
                    }
                    else
                    {
                        ThingOwner held = core.GetDirectlyHeldThings();
                        if (held == null) continue;
                        for (int j = 0; j < held.Count; j++)
                        {
                            Thing t = held[j];
                            if (t == null || t.Destroyed || t.stackCount <= 0) continue;
                            if (UniversalStorageCore.IsCoreItemBusy(t) || UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn)) continue;
                            if (coreRes != null && coreRes.IsReservedByAnyoneOf(t, Faction.OfPlayer)) continue;
                            if (ing.filter.Allows(t))
                            {
                                dest.Add(t);
                            }
                        }
                    }
                }
            }
        }
    }

    /// <summary>
    /// 软兼容 边缘核能（Rimatomics）使用自定义地面候选集的装载工作：
    /// 1) 反应堆装填燃料棒（<c>WorkGiver_LoadFuelModule.FindAssembly</c>）
    /// 2) 钚提取器装填乏燃料棒（<c>WorkGiver_LoadPlutoniumProc.FindAssembly</c>）
    /// 3) 电磁炮装弹（<c>WorkGiver_LoadMagazine.FindAmmo</c>）
    /// 地面无可用料时按「本图核心优先 → 跨图可用核心兜底」从 <see cref="CoreInventoryIndex"/> O(1) 检索，
    /// 严格沿用原 Mod 筛选条件，开工时由既有 <c>StartJob</c> JIT 落地机制自动取出。
    /// </summary>
    internal static class Patch_Rimatomics
    {
        private static FieldInfo fuelRodsField;
        private static FieldInfo fuelRodsMoxField;
        private static Type nuclearFuelType;
        private static FieldInfo fuelLevelField;
        private static PropertyInfo fuelMoxProp;
        private static PropertyInfo fuelReprocessableProp;
        private static Type fuelFilterType;
        private static PropertyInfo fuelLifeFilterProp;
        private static MethodInfo reactorGetStoreSettingsMethod;
        private static FieldInfo railgunGunField;

        internal static int Apply(Harmony harmony)
        {
            Type dubDefType = AccessTools.TypeByName("Rimatomics.DubDef");
            nuclearFuelType = AccessTools.TypeByName("Rimatomics.Item_NuclearFuel");
            fuelFilterType = AccessTools.TypeByName("Rimatomics.IFuelFilter");
            if (dubDefType == null || nuclearFuelType == null || fuelFilterType == null)
            {
                return 0;
            }

            fuelRodsField = AccessTools.Field(dubDefType, "FuelRods");
            fuelRodsMoxField = AccessTools.Field(dubDefType, "FuelRodsMOX");
            fuelLevelField = AccessTools.Field(nuclearFuelType, "FuelLevel");
            fuelMoxProp = AccessTools.Property(nuclearFuelType, "MOX");
            fuelReprocessableProp = AccessTools.Property(nuclearFuelType, "Reprocessable");
            fuelLifeFilterProp = AccessTools.Property(fuelFilterType, "FuelLifeFilter");
            if (fuelRodsField == null || fuelRodsMoxField == null || fuelLevelField == null
                || fuelMoxProp == null || fuelReprocessableProp == null || fuelLifeFilterProp == null)
            {
                return 0;
            }

            int patched = 0;

            Type wgReactor = AccessTools.TypeByName("Rimatomics.WorkGiver_LoadFuelModule");
            Type reactorType = AccessTools.TypeByName("Rimatomics.reactorCore");
            if (wgReactor != null && reactorType != null)
            {
                reactorGetStoreSettingsMethod = AccessTools.Method(reactorType, "GetStoreSettings", Type.EmptyTypes);
                MethodInfo findReactorFuel = AccessTools.Method(wgReactor, "FindAssembly", new[] { typeof(Pawn), reactorType, typeof(bool) });
                if (reactorGetStoreSettingsMethod != null && findReactorFuel != null)
                {
                    harmony.Patch(findReactorFuel, postfix: new HarmonyMethod(typeof(Patch_Rimatomics), nameof(LoadFuelModule_FindAssembly_Postfix)));
                    patched++;
                }
            }

            Type wgProc = AccessTools.TypeByName("Rimatomics.WorkGiver_LoadPlutoniumProc");
            if (wgProc != null)
            {
                MethodInfo findProcFuel = AccessTools.Method(wgProc, "FindAssembly", new[] { typeof(Pawn), typeof(Thing) });
                if (findProcFuel != null)
                {
                    harmony.Patch(findProcFuel, postfix: new HarmonyMethod(typeof(Patch_Rimatomics), nameof(LoadPlutoniumProc_FindAssembly_Postfix)));
                    patched++;
                }
            }

            Type wgMag = AccessTools.TypeByName("Rimatomics.WorkGiver_LoadMagazine");
            Type railgunType = AccessTools.TypeByName("Rimatomics.Building_Railgun");
            if (wgMag != null && railgunType != null)
            {
                railgunGunField = AccessTools.Field(railgunType, "gun");
                MethodInfo findAmmo = AccessTools.Method(wgMag, "FindAmmo", new[] { typeof(Pawn), railgunType });
                if (findAmmo != null)
                {
                    harmony.Patch(findAmmo, postfix: new HarmonyMethod(typeof(Patch_Rimatomics), nameof(LoadMagazine_FindAmmo_Postfix)));
                    patched++;
                }
            }

            return patched;
        }

        private static void LoadFuelModule_FindAssembly_Postfix(Pawn pawn, object core, bool MOX, ref Thing __result)
        {
            if (__result != null || pawn == null || core == null || !UniversalStorageCore.CanPawnUseCore(pawn) || pawn.Map == null)
            {
                return;
            }
            if (!fuelFilterType.IsInstanceOfType(core))
            {
                return;
            }

            StorageSettings settings = reactorGetStoreSettingsMethod.Invoke(core, null) as StorageSettings;
            if (settings == null)
            {
                return;
            }
            FloatRange lifeFilter = (FloatRange)fuelLifeFilterProp.GetValue(core, null);

            ThingDef primaryDef = (MOX ? fuelRodsMoxField.GetValue(null) : fuelRodsField.GetValue(null)) as ThingDef;
            ThingDef secondaryDef = (MOX ? fuelRodsField.GetValue(null) : fuelRodsMoxField.GetValue(null)) as ThingDef;

            __result = FindFuelInCores(pawn, primaryDef, secondaryDef, delegate (Thing t)
            {
                if (!settings.AllowedToAccept(t)) return false;
                if ((bool)fuelMoxProp.GetValue(t, null) != MOX) return false;
                float level = (float)fuelLevelField.GetValue(t);
                return lifeFilter.Includes(level);
            });
        }

        private static void LoadPlutoniumProc_FindAssembly_Postfix(Pawn pawn, Thing proc, ref Thing __result)
        {
            if (__result != null || pawn == null || proc == null || !UniversalStorageCore.CanPawnUseCore(pawn) || pawn.Map == null)
            {
                return;
            }
            if (!fuelFilterType.IsInstanceOfType(proc))
            {
                return;
            }

            FloatRange lifeFilter = (FloatRange)fuelLifeFilterProp.GetValue(proc, null);
            ThingDef moxDef = fuelRodsMoxField.GetValue(null) as ThingDef;
            ThingDef stdDef = fuelRodsField.GetValue(null) as ThingDef;

            __result = FindFuelInCores(pawn, moxDef, stdDef, delegate (Thing t)
            {
                if (!(bool)fuelReprocessableProp.GetValue(t, null)) return false;
                float level = (float)fuelLevelField.GetValue(t);
                return lifeFilter.Includes(level);
            });
        }

        private static void LoadMagazine_FindAmmo_Postfix(Pawn pawn, object railgun, ref Thing __result)
        {
            if (__result != null || pawn == null || railgun == null || !UniversalStorageCore.CanPawnUseCore(pawn) || pawn.Map == null)
            {
                return;
            }
            Thing gun = (railgun is Building_TurretGun turret)
                ? turret.gun
                : (railgunGunField != null ? railgunGunField.GetValue(railgun) as Thing : null);
            CompChangeableProjectile comp = gun != null ? gun.TryGetComp<CompChangeableProjectile>() : null;
            ThingFilter filter = (comp != null && comp.allowedShellsSettings != null) ? comp.allowedShellsSettings.filter : null;
            if (filter == null)
            {
                return;
            }

            List<Building_StorageCore> cores = new List<Building_StorageCore>(8);
            UniversalStorageCore.CollectEnabledCores(pawn.Map, true, cores);
            for (int c = 0; c < cores.Count; c++)
            {
                Building_StorageCore storageCore = cores[c];
                if (!UniversalStorageCore.IsCoreAccessibleForPawn(storageCore, pawn))
                {
                    continue;
                }
                ReservationManager coreRes = storageCore.Map != null ? storageCore.Map.reservationManager : null;
                foreach (ThingDef def in filter.AllowedThingDefs)
                {
                    if (def == null) continue;
                    List<Thing> stacks = CoreInventoryIndex.GetStacksOfDef(storageCore, def);
                    for (int i = 0; i < stacks.Count; i++)
                    {
                        Thing t = stacks[i];
                        if (t == null || t.Destroyed || t.stackCount <= 0 || t.ParentHolder != storageCore) continue;
                        if (UniversalStorageCore.IsCoreItemBusy(t) || UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn)) continue;
                        if (coreRes != null && coreRes.IsReservedByAnyoneOf(t, Faction.OfPlayer)) continue;
                        if (filter.Allows(t))
                        {
                            __result = t;
                            return;
                        }
                    }
                }
            }
        }

        private static Thing FindFuelInCores(Pawn pawn, ThingDef firstDef, ThingDef secondDef, Predicate<Thing> extraMatch)
        {
            List<Building_StorageCore> cores = new List<Building_StorageCore>(8);
            UniversalStorageCore.CollectEnabledCores(pawn.Map, true, cores);
            for (int c = 0; c < cores.Count; c++)
            {
                Building_StorageCore storageCore = cores[c];
                if (!UniversalStorageCore.IsCoreAccessibleForPawn(storageCore, pawn))
                {
                    continue;
                }
                ReservationManager coreRes = storageCore.Map != null ? storageCore.Map.reservationManager : null;
                for (int d = 0; d < 2; d++)
                {
                    ThingDef def = (d == 0) ? firstDef : secondDef;
                    if (def == null || (d == 1 && def == firstDef)) continue;
                    List<Thing> stacks = CoreInventoryIndex.GetStacksOfDef(storageCore, def);
                    for (int i = 0; i < stacks.Count; i++)
                    {
                        Thing t = stacks[i];
                        if (t == null || t.Destroyed || t.stackCount <= 0 || t.ParentHolder != storageCore) continue;
                        if (!nuclearFuelType.IsInstanceOfType(t)) continue;
                        if (UniversalStorageCore.IsCoreItemBusy(t) || UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn)) continue;
                        if (coreRes != null && coreRes.IsReservedByAnyoneOf(t, Faction.OfPlayer)) continue;
                        if (extraMatch(t))
                        {
                            return t;
                        }
                    }
                }
            }
            return null;
        }
    }
}
