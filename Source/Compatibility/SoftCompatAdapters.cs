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
                if (!core.ApparelSourceEnabled || core.IsForbidden(pawn))
                {
                    continue;
                }
                if (!pawn.CanReserveAndReach(core, PathEndMode.InteractionCell, pawn.NormalMaxDanger()))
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
}
