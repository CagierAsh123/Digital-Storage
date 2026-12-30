using System;
using System.Collections.Generic;
using DigitalStorage.Components;
using DigitalStorage.Core;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DigitalStorage.HarmonyPatches
{
    /// <summary>
    /// <b>别让"游离物品"混进搬运列表</b> —— 2026-10-22 报障的止血那一半。
    ///
    /// <para><b>报障链条</b>：小人搬东西进核心时日志先出现
    /// <c>Tried to add BlocksSandstone158578 to ThingOwner but this thing is already in another container.
    /// owner=DigitalStorage_StorageCore103138, current container owner=null.</c>
    /// 之后那块砖既不在图上（<c>Map == null</c>）也不属于任何容器，接着每个"结束当前任务"的小人
    /// 都刷一条 <c>NullReferenceException at Verse.GridsUtility.Fogged</c>。</para>
    ///
    /// <para><b>为什么"Map 为空"就一定会炸</b>：<c>GridsUtility.Fogged(Thing t)</c> 是
    /// <c>t.MapHeld.fogGrid.IsFogged(t.PositionHeld)</c>；<c>Thing.MapHeld</c> 沿
    /// <c>holdingOwner.Owner</c> 链找地图，链断了就是 null。
    /// 而 <c>Pawn_JobTracker.TryOpportunisticJob</c> 的顺手搬运扫描遍历
    /// <c>map.listerHaulables.ThingsPotentiallyNeedingHauling()</c>，
    /// 对每一件调 <c>HaulAIUtility.PawnCanAutomaticallyHaulFast_NewTemp</c>，第一行就是 <c>t.Fogged()</c>。
    /// 原版 <c>ListerHaulables.ShouldBeHaulable</c> <b>不看 <c>Map</c></b>，
    /// 所以只要这种物品进过一次列表，就会一直刷。</para>
    ///
    /// <para><b>这里只做一件最小的事</b>：<c>MapHeld == null</c> 的东西永远不该被判成
    /// "值得去搬" —— 它连一个能放下的地图都没有，原版拿它也没法干活，只会空引用。
    /// 判据取 <c>MapHeld</c> 而不是 <c>Spawned</c>：核心/背包/随身携带里的内容物是
    /// despawned 但 <c>MapHeld</c> 有值，它们**必须**照旧参与搬运判定（那是本 mod 的搬出路径）。</para>
    /// </summary>
    [HarmonyPatch(typeof(ListerHaulables), "ShouldBeHaulable")]
    internal static class Patch_ListerHaulables_ShouldBeHaulable_Limbo
    {
        private static readonly AccessTools.FieldRef<ListerHaulables, Map> MapOf =
            AccessTools.FieldRefAccess<ListerHaulables, Map>("map");

        private static bool Prefix(ListerHaulables __instance, Thing t, ref bool __result)
        {
            if (t == null || t.Destroyed)
            {
                __result = false;
                return false;
            }
            Map heldMap = t.MapHeld;
            if (heldMap == null)
            {
                // 无主或跨图飞行中（例如逆重飞船在途核心内容物）：不判"可搬"
                __result = false;
                return false;
            }
            Map listMap = (__instance != null) ? MapOf(__instance) : null;
            if (listMap != null && heldMap != listMap)
            {
                // 属于另一张地图的物品不能混进本图搬运表
                __result = false;
                return false;
            }
            return true;
        }
    }

    /// <summary>
    /// <b>已有存档里的游离物品：救出来</b> —— 上面那道闸只防"新进"，老存档里已经躺进
    /// <c>listerHaulables</c> 的东西需要有人把它捞出来，否则红字会一直刷到玩家放弃这个档。
    ///
    /// <para>每 256 tick 随 <c>ListerHaulables.ListerHaulablesTick</c> 收一次
    /// （按地图 <c>uniqueID</c> 错峰，避免多图同 tick 全扫）：
    /// <list type="bullet">
    /// <item>已销毁、已迁往其他地图、或仍安全待在有效容器内（例如在途逆重飞船的存储核心/商队背包，
    ///   <c>t.holdingOwner.Owner != null</c> 且未销毁）的残留引用：<b>仅从本图搬运表摘除</b>，
    ///   绝不强行从原容器抠出空投；</item>
    /// <item>真正无主游离的物品（<c>MapHeld == null</c> 且无有效持有者）：<b>先从搬运表摘除旧引用</b>，
    ///   再尝试塞进最近核心或落到地面（落地时原版 <c>Notify_Spawned</c> 会重新登记进搬运表，
    ///   不会被事后的 <c>Notify_DeSpawned</c> 误删导致地面物品彻底隐身）。</item>
    /// </list></para>
    /// </summary>
    [HarmonyPatch(typeof(ListerHaulables), "ListerHaulablesTick")]
    internal static class Patch_ListerHaulables_LimboRescue
    {
        private const int SweepInterval = 256;

        /// <summary><c>ListerHaulables.map</c> 是 private readonly，取一次引用委托，热路径无反射开销。</summary>
        private static readonly AccessTools.FieldRef<ListerHaulables, Map> MapOf =
            AccessTools.FieldRefAccess<ListerHaulables, Map>("map");

        private static readonly List<Thing> scratch = new List<Thing>();

        private static bool IsOwnedByLiveHolder(Thing t)
        {
            ThingOwner holder = t.holdingOwner;
            if (holder == null) return false;
            IThingHolder owner = holder.Owner;
            if (owner == null) return false;
            if (owner is Thing ownerThing && ownerThing.Destroyed) return false;
            return true;
        }

        private static void Postfix(ListerHaulables __instance)
        {
            Map map = MapOf(__instance);
            if (map == null) return;
            if ((Find.TickManager.TicksGame + map.uniqueID) % SweepInterval != 0) return;

            ICollection<Thing> haulables = __instance.ThingsPotentiallyNeedingHauling();
            if (haulables == null || haulables.Count == 0) return;

            scratch.Clear();
            foreach (Thing t in haulables)
            {
                if (t == null) continue;
                Map heldMap = t.MapHeld;
                if (t.Destroyed || heldMap == null || heldMap != map) scratch.Add(t);
            }
            if (scratch.Count == 0) return;

            int saved = 0;
            int orphanedDropped = 0;
            for (int i = 0; i < scratch.Count; i++)
            {
                Thing t = scratch[i];
                if (t == null) continue;

                // 必须在 TrySalvage 之前摘除旧引用：若 TrySalvage 将物品 GenPlace 到本图地面，
                // 原版 Notify_Spawned 会把它重新加入 listerHaulables；若在事后再调 Notify_DeSpawned，
                // 会把刚落地的物品立刻删出搬运表，导致小人与自动收纳都再也看不见它。
                haulables.Remove(t);

                if (t.Destroyed) continue;

                // 属于另一张地图、或安全存放在有效容器里（如飞行中的逆重飞船存储核心/运输舱/商队）
                // 的物品不是游离物品——仅清理旧地图搬运表中的残留引用，绝不抠出。
                Map heldMap = t.MapHeld;
                if ((heldMap != null && heldMap != map) || t.Spawned || IsOwnedByLiveHolder(t)) continue;

                orphanedDropped++;
                try
                {
                    if (TrySalvage(map, t)) saved++;
                }
                catch (Exception e)
                {
                    Log.ErrorOnce("[DigitalStorage] 救游离物品时出错：" + e, 0x4C494D42);
                }
            }

            if (saved > 0 || orphanedDropped > 0)
            {
                Log.Warning("[DigitalStorage] 搬运列表里发现游离物品（不属于任何容器、没有地图，会让小人搬运时刷空引用）："
                            + "救回 " + saved + " 件、摘掉 " + orphanedDropped + " 件。地图=" + map);
            }
            scratch.Clear();
        }

        /// <summary>
        /// 给游离物品找去处：先当未落地物品塞进最近的核心，再落到地面。
        ///
        /// <para>注意先 <c>holder.Remove(t)</c> 清指针：它可能还挂在一个**无主容器**上，
        /// 不清掉的话任何 <c>TryAdd</c> 都只会打一条 "already in another container" 并拒绝。</para>
        /// </summary>
        private static bool TrySalvage(Map map, Thing t)
        {
            if (t == null || t.Destroyed) return false;

            ThingOwner holder = t.holdingOwner;
            if (holder != null) holder.Remove(t);
            if (t.Spawned) return true;   // 其实在地图上（MapHeld 为 null 不可能，防御一下）

            Building_StorageCore core = DigitalDropRedirect.NearestUsableCore(map, map.Center);
            if (core != null && core.TryStoreIgnoringFilter(t, t.stackCount) == t.stackCount) return true;

            IntVec3 cell = (core != null) ? core.PositionHeld : map.Center;
            if (cell.IsValid && GenPlace.TryPlaceThing(t, cell, map, ThingPlaceMode.Near, out Thing _)) return true;

            return false;
        }
    }
}
