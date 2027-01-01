using System;
using System.Collections.Generic;
using DigitalStorage.AI;
using DigitalStorage.Components;
using DigitalStorage.Core;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DigitalStorage.HarmonyPatches
{
    /// <summary>
    /// G4: 喂食病人/囚犯时，食物从容器取。
    ///
    /// 原版 <c>FoodUtility.TryFindBestFoodSourceFor</c> 只在 map + 背包里搜食物 →
    /// 此 Postfix 在找不到时扫容器 → 取出放到喂食者脚下。
    /// 按 <c>FoodScoring.Score</c> 降序选最优食物。
    /// </summary>
    [HarmonyPatch(typeof(FoodUtility), "TryFindBestFoodSourceFor")]
    static class Patch_FeedFromStorage
    {
        static void Postfix(
            Pawn getter,
            Pawn eater,
            ref Thing foodSource,
            ref ThingDef foodDef,
            bool allowForbidden,
            bool allowCorpse,
            bool ignoreReservations,
            FoodPreferability minPrefOverride,
            ref bool __result)
        {
            if (__result || foodSource != null) return;
            if (getter?.Map == null || eater == null || !UniversalStorageCore.CanPawnUseCore(getter)) return;

            ThingFilter restrictionFilter = null;
            if (eater.foodRestriction != null)
            {
                FoodPolicy policy = eater.foodRestriction.GetCurrentRespectedRestriction(getter);
                if (policy != null) restrictionFilter = policy.filter;
            }

            // 纯只读查询：不在探测阶段提前落地，实际启动 Job 时由 Patch_PawnJobTracker_StartJob_JITMaterialize 按精确数量取出
            Thing best = HaulSourceContents.FindBestIncludingRemote(
                getter.Map,
                t => FoodScoring.Score(eater, t, getter),
                t =>
                {
                    if (t?.def == null || !t.def.IsNutritionGivingIngestible || !t.def.IsIngestible || t.def.ingestible == null)
                    {
                        return false;
                    }
                    if (!allowCorpse && t is Corpse)
                    {
                        return false;
                    }
                    if (minPrefOverride != FoodPreferability.Undefined && t.def.ingestible.preferability < minPrefOverride)
                    {
                        return false;
                    }
                    if (restrictionFilter != null && !restrictionFilter.Allows(t))
                    {
                        return false;
                    }
                    if (!eater.RaceProps.Eats(t.def.ingestible.foodType))
                    {
                        return false;
                    }
                    if (!UniversalStorageCore.IsCoreItemReservableForPawn(t, getter, allowForbidden: allowForbidden, ignoreReservations: ignoreReservations))
                    {
                        return false;
                    }
                    return FoodUtility.WillEat(eater, t, getter, careIfNotAcceptableForTitle: true, allowVenerated: false);
                });

            if (best != null)
            {
                foodSource = best;
                foodDef = best.def;
                __result = true;
            }
        }
    }
}
