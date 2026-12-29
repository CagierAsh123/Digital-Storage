using System;
using System.Collections.Generic;
using DigitalStorage.AI;
using DigitalStorage.Core;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.AI;

namespace DigitalStorage.UI
{
    /// <summary>
    /// 阶段 4.4：右键地图空格 → "从数字存储取出…" → 选物品+数量 → 派 JobDriver_DS_Withdraw。
    /// 原版 FloatMenuOptionProvider 扩展点，零 Harmony。
    ///
    /// <para><b>4.0</b>：数据源从账本换成容器内容物；去掉芯片/代理点分支（纯轮椅）；
    /// job 直接带上"要取的那件 Thing"。</para>
    ///
    /// <para><b>取舍</b>：菜单按 <c>ThingDef</c> 归组（同类合并显示总数），
    /// 真正取哪一件在派 job 时选"最大的一堆"。「全放开」之后同一 def 可能有品质/耐久差异，
    /// 按 def 归组就分不出来 —— 要精确挑某一件请用核心的 ITab 面板。</para>
    /// </summary>
    public class FloatMenuOptionProvider_DS_Withdraw : FloatMenuOptionProvider
    {
        protected override bool Drafted => false;
        protected override bool Undrafted => true;
        protected override bool Multiselect => false;

        protected override FloatMenuOption GetSingleOption(FloatMenuContext context)
        {
            Pawn pawn = context != null ? context.FirstSelectedPawn : null;
            if (pawn == null || pawn.Map == null || !UniversalStorageCore.CanPawnUseCore(pawn)) return null;

            Map map = pawn.Map;
            IntVec3 clickedCell = context.ClickedCell;
            if (!clickedCell.InBounds(map) || !pawn.CanReach(clickedCell, PathEndMode.ClosestTouch, Danger.Deadly)) return null;

            // 没有可用（已通电）核心就不出这个菜单项。跨图：别的图有也算。
            if (!CoreFinder.AnyUsableCoreGlobal(pawn)) return null;

            var availableByDef = new Dictionary<ThingDef, int>();
            var all = new List<Thing>();
            HaulSourceContents.GatherAllIncludingRemote(map, all);
            for (int i = 0; i < all.Count; i++)
            {
                Thing t = all[i];
                if (t == null || t.def == null || t.def.category != ThingCategory.Item) continue;
                if (!UniversalStorageCore.IsCoreItemReservableForPawn(t, pawn)) continue;
                int free = UniversalStorageCore.GetAvailableStackCount(t);
                if (free <= 0) continue;

                int cur;
                availableByDef.TryGetValue(t.def, out cur);
                availableByDef[t.def] = cur + free;
            }
            if (availableByDef.Count == 0) return null;

            var defs = new List<ThingDef>(availableByDef.Keys);
            defs.Sort((a, b) => string.Compare(a.LabelCap, b.LabelCap, StringComparison.Ordinal));

            return new FloatMenuOption("DS_WithdrawToSpot".Translate(), () =>
            {
                var subOptions = new List<FloatMenuOption>();
                for (int i = 0; i < defs.Count; i++)
                {
                    ThingDef def = defs[i];
                    int total = availableByDef[def];
                    int maxCarry = pawn.carryTracker != null ? pawn.carryTracker.AvailableStackSpace(def) : 0;
                    string label = "DS_WithdrawItemLabel".Translate(def.LabelCap, total);
                    if (maxCarry <= 0)
                    {
                        subOptions.Add(new FloatMenuOption(label + " (" + "CannotCarry".Translate() + ")", null));
                        continue;
                    }
                    subOptions.Add(new FloatMenuOption(label, () =>
                    {
                        Find.WindowStack.Add(new Dialog_WithdrawAmount(def.LabelCap, total, maxCarry, amount =>
                        {
                            Thing src = HaulSourceContents.FindBestIncludingRemote(
                                map,
                                t => UniversalStorageCore.GetAvailableStackCount(t),
                                t => t.def == def && UniversalStorageCore.IsCoreItemReservableForPawn(t, pawn));
                            if (src == null) return;

                            int clampedAmount = Math.Min(amount, UniversalStorageCore.GetAvailableStackCount(src));
                            if (clampedAmount <= 0) return;

                            var job = JobMaker.MakeJob(
                                DigitalStorage_JobDefOf.DigitalStorage_WithdrawToSpot, clickedCell);
                            job.SetTarget(TargetIndex.B, src);
                            Thing holder = src.ParentHolder as Thing;
                            if (holder != null) job.SetTarget(TargetIndex.C, holder);
                            job.count = clampedAmount;
                            pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc);
                        }));
                    }));
                }
                if (subOptions.Count > 0)
                    Find.WindowStack.Add(new FloatMenu(subOptions));
            });
        }
    }
}
