using System.Collections.Generic;
using DigitalStorage.Core;
using DigitalStorage.Settings;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DigitalStorage.HarmonyPatches
{
    /// <summary>
    /// 1. ResearchManager.FinishProject：完成研究时至少写入 1x 原始基线点数，确保在低倍率下
    ///    完成的项目日后恢复 1x 倍率或移除本 Mod 后依然保持已完成。
    /// </summary>
    [HarmonyPatch(typeof(ResearchManager), nameof(ResearchManager.FinishProject))]
    internal static class Patch_ResearchManager_FinishProject_StoreBaseline
    {
        private static void Postfix(ResearchManager __instance, ResearchProjectDef proj)
        {
            if (__instance == null || proj == null)
            {
                return;
            }

            float baselineBase;
            float baselineKnow;
            if (!DefMultipliers.TryGetResearchBaseline(proj, out baselineBase, out baselineKnow))
            {
                return;
            }

            if (proj.baseCost > 0f && baselineBase > proj.baseCost)
            {
                Dictionary<ResearchProjectDef, float> progress = DefMultipliers.RM_Progress(__instance);
                if (progress != null)
                {
                    progress[proj] = baselineBase;
                }
            }
            else if (ModsConfig.AnomalyActive && proj.knowledgeCost > 0f && baselineKnow > proj.knowledgeCost)
            {
                Dictionary<ResearchProjectDef, float> knowledge = DefMultipliers.RM_AnomalyKnowledge(__instance);
                if (knowledge != null)
                {
                    knowledge[proj] = baselineKnow;
                }
            }
        }
    }

    /// <summary>
    /// 2. ResearchProjectDef.ProgressApparent：已完成项目的显示值夹至 CostApparent，
    ///    避免低倍率下存入 1x 基线进度后 UI 显示如 "2000 / 20"。
    /// </summary>
    [HarmonyPatch(typeof(ResearchProjectDef), nameof(ResearchProjectDef.ProgressApparent), MethodType.Getter)]
    internal static class Patch_ResearchProjectDef_ProgressApparent_ClampFinished
    {
        private static void Postfix(ResearchProjectDef __instance, ref float __result)
        {
            if (__instance == null || !__instance.IsFinished)
            {
                return;
            }
            float cap = __instance.CostApparent;
            if (__result > cap)
            {
                __result = cap;
            }
        }
    }

    /// <summary>
    /// 3. 跨档 / 新开档重置 CoreTier 静态缓存，防止上一档满级缓存泄漏到新存档。
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.InitNewGame))]
    internal static class Patch_CoreTier_ResetOnNewGame
    {
        private static void Prefix()
        {
            CoreTier.ResetCache();
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.LoadGame))]
    internal static class Patch_CoreTier_ResetOnLoadGame
    {
        private static void Prefix()
        {
            CoreTier.ResetCache();
        }
    }

    [HarmonyPatch(typeof(Game), nameof(Game.FinalizeInit))]
    internal static class Patch_CoreTier_ResetOnFinalizeInit
    {
        private static void Prefix()
        {
            CoreTier.ResetCache();
        }
    }
}
