using System;
using System.Collections.Generic;
using DigitalStorage.AI;
using DigitalStorage.Components;
using DigitalStorage.Core;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;
using Verse.AI;

namespace DigitalStorage.Backpack
{
    public class HediffCompProperties_Backpack : HediffCompProperties
    {
        // 每个原料队列目标需要独立堆位
        public int capacityStacks = 8;

        public HediffCompProperties_Backpack()
        {
            compClass = typeof(HediffComp_Backpack);
        }
    }

    /// <summary>
    /// 「背包」：挂在 pawn 身上的**私有** ThingOwner。
    ///
    /// <para><b>它解决什么</b>：原版 bill 取料时，<c>JobDriver_DoBill.cs:121</c> 会先
    /// <c>GotoThing(ingredientInd, ClosestTouch, canGotoSpawnedParent: true)</c>；
    /// 目标取 <c>SpawnedParentOrMe</c>，而核心内容物的它是**核心建筑**（<c>Building_StorageCore</c>）
    /// ⇒ 小人必须先走到核心门口。原料挪进背包后，
    /// <c>SpawnedParentOrMe</c> = <b>小人自己</b>（链条 物品 → 本 comp → Pawn）
    /// ⇒ 这一跳变成 0 距离，原版后续 toil 一字不改。</para>
    ///
    /// <para><b>为什么不做成 haul source</b>（实验版曾注册，现已撤掉）：原版 bill 的容器扫描
    /// <c>WorkGiver_DoBill.cs:483</c> 硬要求
    /// <c>item is Thing { Spawned: not false, Position: var position }</c> —— 本 comp 不是 Thing，
    /// <b>永远进不了原版的取料视野</b>（实测：注册与否对原版行为毫无差别）。
    /// 而注册反而会被本 mod 自己的 <c>HaulSourceContents</c> 收集到 ——
    /// 交易列表 / 资源统计 / 建造选材都会看见背包里的东西。
    /// 现在改由 <c>Patch_JobDriver_DoBill_LoadIngredients</c> 在作业开始时把原料挪进来，
    /// 所以背包不需要、也不应该是 haul source。</para>
    ///
    /// <para><b>为什么不 tick 内容物</b>：没有任何东西调用它的 <c>ThingOwner.DoTick()</c>
    /// （不是 Spawned，也不是 IThingHolderTickable）⇒ 内容物不腐烂、不耗性能。
    /// 背包只是"从核心到工作台"的短途载体，生命周期以秒计。</para>
    ///
    /// <para><b>生命周期</b>：默认空 —— 取料 toil 只在作业开始时按需放入（<see cref="TryAbsorb"/>）；
    /// 每 ~250 tick 检查一次，不在做 bill 就把残留<b>退回核心</b>；
    /// 倒地 / 死亡 / hediff 被移除 ⇒ 先退核心，退不掉才落地，<b>绝不销毁物品</b>。</para>
    /// </summary>
    public class HediffComp_Backpack : HediffComp, IThingHolder
    {
        private ThingOwner backpack;

        public HediffCompProperties_Backpack Props => (HediffCompProperties_Backpack)props;

        // ===================================================================
        // IThingHolder
        // ===================================================================

        /// <summary>
        /// 【地层】链条 <c>物品 → 本 comp → Pawn</c>。
        /// <c>Thing.SpawnedParentOrMe</c> 沿持有者链上爬、**不要求链上是 Thing**
        /// ⇒ 背包内容物的 <c>SpawnedParentOrMe</c> = 小人本人。
        /// 这也是 <c>ErrorCheckForCarry</c>（<c>Toils_Haul.cs:14</c> 要 <c>SpawnedOrAnyParentSpawned</c>）
        /// 与 <c>GotoThing</c>（<c>Toils_Goto.cs:20</c> 运行期取 <c>SpawnedParentOrMe</c>）两处的共同地基。
        /// </summary>
        public IThingHolder ParentHolder => Pawn;

        public ThingOwner GetDirectlyHeldThings()
        {
            if (backpack == null) backpack = new ThingOwner<Thing>(this);
            return backpack;
        }

        public void GetChildHolders(List<IThingHolder> outChildren)
        {
            ThingOwnerUtility.AppendThingHoldersFromThings(outChildren, GetDirectlyHeldThings());
        }

        public int Count => GetDirectlyHeldThings().Count;

        // ===================================================================
        // 查找
        // ===================================================================

        /// <summary>pawn 身上的背包；没有返回 null（非玩家阵营 / 未植入 ⇒ 原版流程照走）。</summary>
        public static HediffComp_Backpack For(Pawn pawn)
        {
            if (pawn == null || pawn.health == null || pawn.health.hediffSet == null) return null;

            List<Hediff> hediffs = pawn.health.hediffSet.hediffs;
            for (int i = 0; i < hediffs.Count; i++)
            {
                HediffWithComps withComps = hediffs[i] as HediffWithComps;
                if (withComps == null || withComps.comps == null) continue;

                for (int j = 0; j < withComps.comps.Count; j++)
                {
                    HediffComp_Backpack bag = withComps.comps[j] as HediffComp_Backpack;
                    if (bag != null) return bag;
                }
            }
            return null;
        }

        // ===================================================================
        // 取入 / 退回
        // ===================================================================

        /// <summary>
        /// 把 <paramref name="source"/> 现在所在的容器里的 <paramref name="count"/> 个挪进背包。
        /// 返回**实际进入背包的那件 Thing**（失败返回 null）。
        ///
        /// <para><b>返回值必须是 Thing、不能只是数量</b>：拆堆时进入背包的是
        /// <c>SplitOff</c> **新建的 Thing**，与 <paramref name="source"/> 不是同一个对象。
        /// 调用方（bill 取料 toil）必须拿它去改写作业的队列目标 —— 否则
        /// <c>job.targetQueueB</c> 仍指着核心里原来那一摞，
        /// 原版 <c>GotoThing(..., canGotoSpawnedParent: true)</c> 解析出来还是核心
        /// ⇒ 小人照样走向核心（2026-10-02 实测就是这么走的）。</para>
        ///
        /// <para><b>绝不丢物</b>：每一步失败都原路退回；退回顺序 = 原容器 → 脚下 → 背包（兜底）。</para>
        /// </summary>
        public Thing TryAbsorb(Thing source, int count)
        {
            if (source == null || source.Destroyed || count <= 0) return null;
            Pawn pawn = Pawn;
            if (pawn == null) return null;

            ThingOwner held = GetDirectlyHeldThings();
            if (ReferenceEquals(source.ParentHolder, this)) return source; // 已经在背包里，就是它自己

            // 直接问"装着它的那个 ThingOwner 实例"。Thing.holdingOwner 是 public 字段
            // （Thing.cs:39），而 ThingOwner.Contains 的实现就是 `item.holdingOwner == this`
            // （ThingOwner.cs:609）—— 所以从 ParentHolder 反推 owner 是绕路，还可能推错实例。
            ThingOwner owner = source.holdingOwner;
            if (owner == null || owner.Owner is Map)
            {
                // 地上的东西：holdingOwner 是 Map 自己的容器 ⇒ 不能用（也不该用）
                IThingHolder holder = source.ParentHolder as IThingHolder;
                owner = (holder == null) ? null : holder.GetDirectlyHeldThings();
            }
            if (owner == null || owner.Owner is Map || !owner.Contains(source)) return null;
            Building_StorageCore core = owner.Owner as Building_StorageCore;
            if (core != null && !core.IsUsableNow) return null;

            int want = (count < source.stackCount) ? count : source.stackCount;
            if (want <= 0) return null;
            if (!CanFit(source)) return null;

            Thing taken;
            if (want >= source.stackCount)
            {
                owner.Remove(source);
                taken = source;
            }
            else
            {
                // SplitOff 只动这一堆，不触碰 owner 的其它条目。
                // ⚠️ 这里返回的是**新建的 Thing**：调用方必须把它写回作业队列目标。
                taken = source.SplitOff(want);
            }
            if (taken == null) return null;

            if (held.TryAdd(taken, false)) return taken;

            Return(owner, taken);
            return null;
        }

        // 队列目标不能合堆销毁, 每件原料都需要独立空位
        private bool CanFit(Thing t)
        {
            ThingOwner held = GetDirectlyHeldThings();
            if (held.Contains(t)) return true;
            return held.Count < Props.capacityStacks;
        }

        /// <summary>退回：原容器 → 脚下 → 背包兜底。三条都失败才报错（正常永不发生）。</summary>
        private void Return(ThingOwner owner, Thing taken)
        {
            if (taken == null || taken.Destroyed) return;
            if (owner != null && owner.TryAdd(taken, true)) return;

            Pawn pawn = Pawn;
            Map map = (pawn == null) ? null : pawn.MapHeld;
            if (map != null && pawn.PositionHeld.IsValid
                && GenPlace.TryPlaceThing(taken, pawn.PositionHeld, map, ThingPlaceMode.Near, out Thing dropped))
            {
                // 落地即盖"刚被取出"戳，否则自动收纳 15 tick 一轮就把它吸回核心，
                // 而背包下次装料又把它取出来 —— 玩家看到的就是"取—吸"循环。
                if (dropped != null && !dropped.Destroyed) CompAutoIngest.MarkWithdrawn(dropped);
                return;
            }

            if (!GetDirectlyHeldThings().TryAdd(taken, false))
                Log.Error("[DigitalStorage] 背包：物品退不回原容器也放不下：" + taken);
        }

        /// <summary>
        /// 把背包内容按「本图核心（优先级降序 → 距离升序）→ 跨图核心（优先级降序）」依次退回己方可用核心。
        /// </summary>
        public int ReturnContentsToCore()
        {
            ThingOwner held = GetDirectlyHeldThings();
            if (held == null || held.Count == 0) return 0;

            Pawn pawn = Pawn;
            Map localMap = pawn != null ? pawn.MapHeld : null;
            IntVec3 origin = pawn != null ? pawn.PositionHeld : IntVec3.Invalid;

            List<Building_StorageCore> cores = CollectOrderedDestinationCores(localMap, origin);
            if (cores.Count == 0) return 0;

            int totalStored = 0;
            for (int i = held.Count - 1; i >= 0; i--)
            {
                Thing item = held[i];
                if (item == null || item.Destroyed || item.stackCount <= 0) continue;

                for (int c = 0; c < cores.Count; c++)
                {
                    if (item.Destroyed || item.stackCount <= 0 || !ReferenceEquals(item.holdingOwner, held)) break;
                    Building_StorageCore core = cores[c];
                    if (!core.Accepts(item)) continue;
                    int stored = core.TryStore(item, item.stackCount);
                    if (stored > 0) totalStored += stored;
                }
            }
            return totalStored;
        }

        private static List<Building_StorageCore> CollectOrderedDestinationCores(Map localMap, IntVec3 origin)
        {
            List<Building_StorageCore> local = new List<Building_StorageCore>();
            List<Building_StorageCore> remote = new List<Building_StorageCore>();
            List<Map> maps = Find.Maps;
            if (maps != null)
            {
                for (int m = 0; m < maps.Count; m++)
                {
                    Map map = maps[m];
                    List<IHaulSource> sources = map != null && map.haulDestinationManager != null
                        ? map.haulDestinationManager.AllHaulSourcesListForReading
                        : null;
                    if (sources == null) continue;

                    for (int i = 0; i < sources.Count; i++)
                    {
                        Building_StorageCore core = sources[i] as Building_StorageCore;
                        if (core != null
                            && UniversalStorageCore.IsCoreOwnedByPlayer(core)
                            && core.IsUsableNow
                            && core.HaulDestinationEnabled)
                        {
                            if (map == localMap) local.Add(core);
                            else remote.Add(core);
                        }
                    }
                }
            }

            if (local.Count > 1)
            {
                local.Sort((a, b) =>
                {
                    int prio = ((int)b.GetStoreSettings().Priority).CompareTo((int)a.GetStoreSettings().Priority);
                    if (prio != 0) return prio;
                    if (origin.IsValid)
                    {
                        int da = (a.Position - origin).LengthHorizontalSquared;
                        int db = (b.Position - origin).LengthHorizontalSquared;
                        return da.CompareTo(db);
                    }
                    return 0;
                });
            }
            if (remote.Count > 1)
            {
                remote.Sort((a, b) => ((int)b.GetStoreSettings().Priority).CompareTo((int)a.GetStoreSettings().Priority));
            }

            local.AddRange(remote);
            return local;
        }

        /// <summary>
        /// 清空到背包之外（落地优先并标记防吸回；离图远行队内若死亡/叛变则转交己方同行成员，绝不丢物或资敌）。
        /// </summary>
        public void EjectAll()
        {
            ThingOwner held = GetDirectlyHeldThings();
            if (held == null || held.Count == 0) return;

            Pawn pawn = Pawn;
            Map map = pawn != null ? pawn.MapHeld : null;
            if (map != null && pawn.PositionHeld.IsValid)
            {
                held.TryDropAll(pawn.PositionHeld, map, ThingPlaceMode.Near, (dropped, _) =>
                {
                    if (dropped != null && !dropped.Destroyed)
                    {
                        CompAutoIngest.MarkWithdrawn(dropped);
                    }
                });
            }

            if (held.Count == 0 || pawn == null) return;

            Caravan caravan = pawn.GetCaravan();
            if (caravan != null && (pawn.Dead || pawn.Faction != Faction.OfPlayer))
            {
                TransferBackpackToCaravan(held, pawn, caravan);
                return;
            }

            if (pawn.Faction == Faction.OfPlayer && pawn.inventory != null && pawn.inventory.innerContainer != null)
            {
                for (int i = held.Count - 1; i >= 0; i--)
                {
                    Thing t = held[i];
                    if (t == null || t.Destroyed) continue;

                    Thing taken = held.Take(t, t.stackCount);
                    if (taken != null && !pawn.inventory.innerContainer.TryAdd(taken, true))
                    {
                        if (caravan != null)
                        {
                            CaravanInventoryUtility.GiveThing(caravan, taken);
                        }
                        else
                        {
                            held.TryAdd(taken, false);
                        }
                    }
                }
            }
        }

        internal static void TransferBackpackToCaravan(ThingOwner held, Pawn excludePawn, Caravan caravan)
        {
            if (held == null || held.Count == 0 || caravan == null) return;

            List<Pawn> ignore = new List<Pawn> { excludePawn };
            for (int i = held.Count - 1; i >= 0; i--)
            {
                Thing item = held[i];
                if (item == null || item.Destroyed) continue;

                Thing taken = held.Take(item, item.stackCount);
                if (taken == null) continue;

                Pawn receiver = CaravanInventoryUtility.FindPawnToMoveInventoryTo(
                    taken, caravan.PawnsListForReading, ignore, excludePawn);
                if (receiver != null && receiver.inventory != null && receiver.inventory.innerContainer != null
                    && receiver.inventory.innerContainer.TryAdd(taken, true))
                {
                    continue;
                }
                CaravanInventoryUtility.GiveThing(caravan, taken);
            }
        }

        // ===================================================================
        // 默认清空（用户决策 2）
        // ===================================================================

        /// <summary>
        /// 「背包默认是空的」。~250 tick 一次（<c>Pawn.HealthTickInterval</c> → <c>Hediff.TickInterval</c>），
        /// 成本 = 一次字段判空。注意 <c>HealthTickInterval</c> 对**已死亡**的 pawn 直接 return，
        /// 所以死亡那条路走 <c>Patch_BackpackEjectOnDeath</c>。
        /// </summary>
        public override void CompPostTickInterval(ref float severityAdjustment, int delta)
        {
            base.CompPostTickInterval(ref severityAdjustment, delta);
            if (backpack == null || backpack.Count == 0) return;

            // 这条路每 ~250 tick 会跑在**每一个**植入了背包的 pawn 身上（含别的 mod 的机械族），
            // 所以整段自吞异常：我们只是顺手带个背包，绝不该有能力打断别人的 Tick。
            try
            {
                Pawn pawn = Pawn;
                if (pawn == null) return;

                // 倒地 / 死亡：先退核心（干净），退不掉才落地
                if (pawn.Dead || pawn.Downed)
                {
                    ReturnContentsToCore();
                    if (Count > 0) EjectAll();
                    return;
                }

                // 正在做 bill：料还在用（取料 toil 之后、原版把料放到工作台之前的那几 tick）
                Job cur = (pawn.jobs == null) ? null : pawn.jobs.curJob;
                if (cur != null && cur.def == JobDefOf.DoBill) return;

                ReturnContentsToCore();
                // 核心全满/断电导致退不回时，立即弹出避免物品长期困在不可见的虚拟背包内
                if (Count > 0) EjectAll();
            }
            catch (Exception e)
            {
                Log.ErrorOnce("[DigitalStorage] 背包清理失败（物品仍在背包里，不会丢）：" + e, 0x44534253);
            }
        }

        // ===================================================================
        // 存档 / 生成
        // ===================================================================

        public override void CompExposeData()
        {
            base.CompExposeData();
            Scribe_Deep.Look(ref backpack, "dsBackpack", this);
        }

        public override void CompPostMake()
        {
            base.CompPostMake();
            if (backpack == null) backpack = new ThingOwner<Thing>(this);
        }

        public override void CompPostPostAdd(DamageInfo? dinfo)
        {
            base.CompPostPostAdd(dinfo);
            if (backpack == null) backpack = new ThingOwner<Thing>(this);
        }

        public override void CompPostPostRemoved()
        {
            base.CompPostPostRemoved();
            // hediff 被移除（含死亡后清理）⇒ 先退核心再弹出，确保绝不丢物
            try
            {
                if (Count > 0) ReturnContentsToCore();
                if (Count > 0) EjectAll();
            }
            catch (Exception e)
            {
                Log.ErrorOnce("[DigitalStorage] 背包移除时清空失败（物品仍在背包对象里）：" + e, 0x44534254);
            }
        }
    }

    /// <summary>
    /// 死亡前抢救虚拟背包内容物（尤其是远行队中死亡时，Postfix 阶段远行队成员已被移除）。
    /// </summary>
    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Kill))]
    internal static class Patch_Pawn_Kill_RescueBackpackPreDeath
    {
        private static void Prefix(Pawn __instance)
        {
            RescueBackpackBeforeRemoval(__instance, isDeathOrVanish: true);
        }

        internal static void RescueBackpackBeforeRemoval(Pawn pawn, bool isDeathOrVanish)
        {
            if (pawn == null || pawn.Destroyed) return;
            try
            {
                HediffComp_Backpack bp = HediffComp_Backpack.For(pawn);
                if (bp == null || bp.Count <= 0) return;

                bp.ReturnContentsToCore();
                if (bp.Count <= 0) return;

                if (pawn.MapHeld != null && pawn.PositionHeld.IsValid)
                {
                    bp.EjectAll();
                    return;
                }

                Caravan caravan = pawn.GetCaravan();
                if (caravan != null && isDeathOrVanish)
                {
                    HediffComp_Backpack.TransferBackpackToCaravan(bp.GetDirectlyHeldThings(), pawn, caravan);
                }
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[DigitalStorage] 死亡/消失前抢救背包内容物失败：" + ex, 0x44534255);
            }
        }
    }

    [HarmonyPatch(typeof(Pawn), nameof(Pawn.Destroy))]
    internal static class Patch_Pawn_Destroy_RescueBackpackOnVanish
    {
        private static void Prefix(Pawn __instance, DestroyMode mode)
        {
            if (mode == DestroyMode.Vanish)
            {
                Patch_Pawn_Kill_RescueBackpackPreDeath.RescueBackpackBeforeRemoval(__instance, isDeathOrVanish: true);
            }
        }
    }
}
