using System;
using System.Collections.Generic;
using DigitalStorage.Components;
using DigitalStorage.Core;
using RimWorld;
using Verse;
using Verse.AI;

namespace DigitalStorage.Services
{
    /// <summary>
    /// <b>料斗（<c>Hopper</c>）的隔空投料。</b>
    ///
    /// <para><b>断在哪</b>：给料斗投料的是 <c>WorkGiver_CookFillHopper.HopperFillFoodJob</c>，
    /// 它的候选来源是 <c>pawn.Map.listerThings.ThingsOfDef/ThingsInGroup</c> —— 纯地图扫描。
    /// 本 mod 的内容物是容器里未 Spawned 的真实 Thing（硬约束：内容物绝不进 <c>listerThings</c>）
    /// ⇒ 核心里的生食对营养膏机完全不存在；丢在地上的生食又会被自动收纳吸回核心。
    /// 结果就是营养膏机（含 1.6 的其它吃料斗的机器）永远没有原料。</para>
    ///
    /// <para><b>为什么用 MapComponent 而不是打 Tick 补丁</b>：料斗的 Def 是
    /// <c>&lt;tickerType&gt;Never&lt;/tickerType&gt;</c>（<c>Buildings_Production.xml:1850</c>），
    /// 它的类 <c>Building_Storage</c> 自己也没有 <c>Tick</c> —— 根本没有可挂的每帧入口。
    /// <c>Map</c> 会自动实例化所有非抽象 <c>MapComponent</c> 子类（<c>Map.cs:713</c>），
    /// <c>MapComponentTick</c> 每 tick 都被 <c>MapComponentUtility</c> 调（并自带 try/catch），
    /// 于是这里成了最省事的"给不 tick 的建筑补一个节拍"的地方。</para>
    ///
    /// <para><b>闸门全部抄原版</b>（<c>WorkGiver_CookFillHopper</c>）：</para>
    /// <list type="bullet">
    /// <item>只看**格子上**已有的是不是原料（<c>Building_NutrientPasteDispenser.IsAcceptableFeedstock</c>），
    /// 那一堆超过 35% 堆叠就不再补（原版同一道闸，免得把料斗一直塞爆）；</item>
    /// <item>格子上已有原料时**只补同一个 def**（原版就是拿 <c>firstItem.def</c> 去 <c>ThingsOfDef</c> 找的）；</item>
    /// <item>候选必须是 <c>IsNutritionGivingIngestible</c> 且 preferability 为 <c>RawBad/RawTasty</c>（生食），
    /// 且料斗自己的过滤器 <c>AllowedToAccept</c> 认它；</item>
    /// <item>落地用 <c>ThingPlaceMode.Direct</c> —— 原版搬运工把料放上格子走的就是这一条
    /// （<c>Toils_Haul.PlaceHauledThingInCell:347</c> 的 <c>TryDropCarriedThing(…, Direct, …)</c>），
    /// 放不下就由 <see cref="CoreSupply.TakeAndPlace"/> 原样还回核心。</item>
    /// </list>
    ///
    /// <para><b>唯一没抄的一道闸：优先级</b>。原版会跳过"当前储存优先级 ≥ 料斗优先级"的料
    /// （<c>StoreUtility.CurrentStoragePriorityOf(thing) &gt;= 料斗优先级</c>），本补丁**故意不抄** ——
    /// 那道闸管的是"别让 pawn 从更好的**格子储存**里把货搬走"，而核心是虚拟整仓：
    /// 玩家把核心设成「重要」（很常见）时，抄了它就会把料斗彻底饿死，与「任何位置隔空取放、不加限制」
    /// 的既定方向冲突。</para>
    /// </summary>
    public class MapComponent_HopperSupply : MapComponent
    {
        private const float AlreadyFilledFraction = 0.35f;

        private static readonly List<Thing> tmpCandidates = new List<Thing>();
        private static List<ThingDef> cachedHopperDefs;

        private static List<ThingDef> GetHopperDefs()
        {
            if (cachedHopperDefs != null) return cachedHopperDefs;
            List<ThingDef> defs = new List<ThingDef>();
            List<ThingDef> all = DefDatabase<ThingDef>.AllDefsListForReading;
            for (int i = 0; i < all.Count; i++)
            {
                ThingDef d = all[i];
                if (d != null && d.building != null && d.building.isHopper)
                {
                    defs.Add(d);
                }
            }
            cachedHopperDefs = defs;
            return cachedHopperDefs;
        }

        public MapComponent_HopperSupply(Map map) : base(map)
        {
        }

        public override void MapComponentTick()
        {
            if (map == null || Find.TickManager == null) return;

            // 相位节流：每 15 tick 扫一次本图料斗（0.25 秒内到账，人眼无差别）。
            if ((Find.TickManager.TicksGame + map.uniqueID) % 15 != 0) return;

            List<ThingDef> hopperDefs = GetHopperDefs();
            if (hopperDefs.Count == 0) return;

            List<Building_Storage> hoppers = new List<Building_Storage>();
            try
            {
                for (int i = 0; i < hopperDefs.Count; i++)
                {
                    List<Thing> things = map.listerThings != null ? map.listerThings.ThingsOfDef(hopperDefs[i]) : null;
                    if (things == null) continue;
                    for (int j = 0; j < things.Count; j++)
                    {
                        Building_Storage hs = things[j] as Building_Storage;
                        if (hs != null && hs.Spawned && !hs.Destroyed && hs.Faction == Faction.OfPlayer)
                        {
                            hoppers.Add(hs);
                        }
                    }
                }
            }
            catch (Exception)
            {
                return;
            }
            if (hoppers.Count == 0) return;

            tmpCandidates.Clear();
            try
            {
                CoreSupply.GatherContents(map, hoppers[0].Position, tmpCandidates);
            }
            catch (Exception e)
            {
                Log.ErrorOnce("[DigitalStorage] 料斗候选汇总异常（本轮跳过）：" + e, 0x44534851);
                return;
            }
            if (tmpCandidates.Count == 0) return;

            for (int i = 0; i < hoppers.Count; i++)
            {
                try
                {
                    TrySupply(hoppers[i], tmpCandidates);
                }
                catch (Exception e)
                {
                    Log.ErrorOnce("[DigitalStorage] 料斗投料异常（这一台跳过，其余继续）：" + e, 0x44534850);
                }
            }
        }

        private void TrySupply(Building_Storage hopper, List<Thing> candidates)
        {
            if (hopper == null || hopper.Destroyed || !hopper.Spawned) return;

            SlotGroup slotGroup = hopper.GetSlotGroup();
            if (slotGroup == null || slotGroup.Settings == null) return;

            IntVec3 cell = hopper.Position;

            Thing existing = null;
            List<Thing> cellThings = cell.GetThingList(map);
            for (int i = 0; i < cellThings.Count; i++)
            {
                Thing t = cellThings[i];
                if (t == null || t.def == null) continue;
                if (t.def.category != ThingCategory.Item) continue;
                if (!Building_NutrientPasteDispenser.IsAcceptableFeedstock(t.def)) continue;
                existing = t;
            }

            int capacity;
            if (existing != null)
            {
                int stackLimit = Math.Max(1, existing.def.stackLimit);
                if ((float)existing.stackCount / stackLimit > AlreadyFilledFraction) return;
                capacity = stackLimit - existing.stackCount;
            }
            else
            {
                capacity = 0;
            }
            if (existing != null && capacity <= 0) return;

            ReservationManager resMgr = map.reservationManager;
            if (resMgr != null && resMgr.IsReservedByAnyoneOf(hopper, Faction.OfPlayer)) return;

            Thing pick = null;
            int pickFree = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                Thing t = candidates[i];
                if (t == null || t.Destroyed || t.def == null) continue;
                Building_StorageCore core = t.ParentHolder as Building_StorageCore;
                if (core == null || !UniversalStorageCore.IsCoreOwnedByPlayer(core) || !core.HaulSourceEnabled) continue;
                if (t.IsForbidden(Faction.OfPlayer)) continue;
                ReservationManager coreRes = (core.Map != null) ? core.Map.reservationManager : resMgr;
                if (coreRes != null && coreRes.IsReservedByAnyoneOf(t, Faction.OfPlayer)) continue;

                int free = UniversalStorageCore.GetAvailableStackCount(t);
                if (free <= 0) continue;

                if (existing != null && t.def != existing.def) continue;
                if (!t.def.IsNutritionGivingIngestible || t.def.ingestible == null) continue;

                FoodPreferability preferability = t.def.ingestible.preferability;
                if (preferability != FoodPreferability.RawBad && preferability != FoodPreferability.RawTasty) continue;

                if (!Building_NutrientPasteDispenser.IsAcceptableFeedstock(t.def)) continue;
                if (!slotGroup.Settings.AllowedToAccept(t)) continue;

                pick = t;
                pickFree = free;
                break;
            }
            if (pick == null) return;

            int count = existing != null
                ? Math.Min(pickFree, capacity)
                : Math.Min(pickFree, Math.Max(1, pick.def.stackLimit));
            if (count <= 0) return;

            CoreSupply.TakeAndPlace(pick, count,
                taken => GenPlace.TryPlaceThing(taken, cell, map, ThingPlaceMode.Direct));
        }
    }
}
