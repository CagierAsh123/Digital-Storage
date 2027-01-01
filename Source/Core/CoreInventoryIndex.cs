using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DigitalStorage.AI;
using DigitalStorage.Components;
using HarmonyLib;
using RimWorld;
using Verse;

namespace DigitalStorage.Core
{
    /// <summary>
    /// 按 <see cref="CoreStorageContainer"/> 维护的 <c>ThingDef -&gt; List&lt;Thing&gt;</c> 倒排索引。
    /// 在 <see cref="ThingOwner{T}.NotifyAdded"/>、<see cref="ThingOwner{T}.NotifyRemoved"/> 与
    /// <see cref="CoreStorageContainer.AddLoaded"/> 处立即标脏，并在查询时附加 O(1) 的 <c>Count</c> 兜底校验，
    /// 把核心库存查询从 O(Cores × 3000) 降至 O(1)。
    /// </summary>
    internal static class CoreInventoryIndex
    {
        private static readonly List<Thing> EmptyList = new List<Thing>(0);

        private sealed class ContainerIndex
        {
            public readonly Dictionary<ThingDef, List<Thing>> ByDef = new Dictionary<ThingDef, List<Thing>>(64);
            public readonly List<List<Thing>> BucketPool = new List<List<Thing>>(64);
            public bool Dirty = true;
            public int IndexedCount = -1;

            public void Rebuild(ThingOwner held)
            {
                foreach (List<Thing> list in ByDef.Values)
                {
                    list.Clear();
                    BucketPool.Add(list);
                }
                ByDef.Clear();

                if (held != null)
                {
                    int count = held.Count;
                    for (int i = 0; i < count; i++)
                    {
                        Thing t = held[i];
                        if (t == null || t.Destroyed || t.def == null)
                        {
                            continue;
                        }
                        List<Thing> bucket;
                        if (!ByDef.TryGetValue(t.def, out bucket))
                        {
                            int poolLast = BucketPool.Count - 1;
                            if (poolLast >= 0)
                            {
                                bucket = BucketPool[poolLast];
                                BucketPool.RemoveAt(poolLast);
                            }
                            else
                            {
                                bucket = new List<Thing>(4);
                            }
                            ByDef[t.def] = bucket;
                        }
                        bucket.Add(t);
                    }
                    IndexedCount = count;
                }
                else
                {
                    IndexedCount = 0;
                }
                Dirty = false;
            }
            public void AddIncremental(Thing t)
            {
                if (Dirty)
                {
                    return;
                }
                if (t == null || t.Destroyed || t.def == null)
                {
                    Dirty = true;
                    return;
                }
                List<Thing> bucket;
                if (!ByDef.TryGetValue(t.def, out bucket))
                {
                    int poolLast = BucketPool.Count - 1;
                    if (poolLast >= 0)
                    {
                        bucket = BucketPool[poolLast];
                        BucketPool.RemoveAt(poolLast);
                    }
                    else
                    {
                        bucket = new List<Thing>(4);
                    }
                    ByDef[t.def] = bucket;
                }
                bucket.Add(t);
                IndexedCount++;
            }

            public void RemoveIncremental(Thing t)
            {
                if (Dirty)
                {
                    return;
                }
                if (t == null || t.def == null)
                {
                    Dirty = true;
                    return;
                }
                List<Thing> bucket;
                if (ByDef.TryGetValue(t.def, out bucket))
                {
                    int idx = bucket.IndexOf(t);
                    if (idx >= 0)
                    {
                        int last = bucket.Count - 1;
                        if (idx != last)
                        {
                            bucket[idx] = bucket[last];
                        }
                        bucket.RemoveAt(last);
                        if (bucket.Count == 0)
                        {
                            ByDef.Remove(t.def);
                            BucketPool.Add(bucket);
                        }
                        IndexedCount--;
                        return;
                    }
                }
                Dirty = true;
            }
        }

        private static readonly ConditionalWeakTable<ThingOwner, ContainerIndex> Indices =
            new ConditionalWeakTable<ThingOwner, ContainerIndex>();

        public static void MarkDirty(ThingOwner owner)
        {
            ContainerIndex idx;
            if (owner != null && Indices.TryGetValue(owner, out idx))
            {
                idx.Dirty = true;
            }
        }

        public static void OnThingAdded(ThingOwner owner, Thing item)
        {
            if (owner == null)
            {
                return;
            }
            ContainerIndex idx;
            if (Indices.TryGetValue(owner, out idx) && !idx.Dirty)
            {
                idx.AddIncremental(item);
            }
            Building_StorageCore core = owner.Owner as Building_StorageCore;
            if (item != null && item.def != null && core != null && core.Spawned && core.Map != null)
            {
                NotifyMaterialArrived(core.Map, item.def);
            }
        }

        public static void OnThingRemoved(ThingOwner owner, Thing item)
        {
            if (owner == null)
            {
                return;
            }
            ContainerIndex idx;
            if (Indices.TryGetValue(owner, out idx) && !idx.Dirty)
            {
                idx.RemoveIncremental(item);
            }
        }

        public static void NotifyMaterialArrived(Map map, ThingDef def)
        {
            if (map == null || def == null)
            {
                return;
            }
            CraftPVScheduler.NotifyCoreItemAdded(map, def);
            DigitalWorkerEventIndex.NotifyMaterialArrived(map, def);
        }

        /// <summary>
        /// P1-1: 利用倒排索引 O(1) 尝试合并到同 ThingDef 未满堆，替代原版 ThingOwner.TryAdd 对全核数千堆的线性扫描。
        /// </summary>
        public static int TryMergeIntoExistingStacks(Building_StorageCore core, Thing item, int maxCount)
        {
            if (core == null || item == null || item.Destroyed || item.def == null || maxCount <= 0)
            {
                return 0;
            }
            int stackLimit = item.def.stackLimit;
            if (stackLimit <= 1)
            {
                return 0;
            }

            List<Thing> stacks = GetStacksOfDef(core, item.def);
            if (stacks == null || stacks.Count == 0)
            {
                return 0;
            }

            ThingOwner held = core.GetDirectlyHeldThings();
            int remaining = Math.Min(maxCount, item.stackCount);
            int absorbed = 0;

            for (int i = 0; i < stacks.Count && remaining > 0; i++)
            {
                Thing existing = stacks[i];
                if (existing == null || existing.Destroyed || ReferenceEquals(existing, item) || existing.holdingOwner != held)
                {
                    continue;
                }
                int room = stackLimit - existing.stackCount;
                if (room <= 0 || !existing.CanStackWith(item))
                {
                    continue;
                }

                int take = Math.Min(remaining, room);
                bool wholeStack = take >= item.stackCount;
                Thing source = wholeStack ? item : item.SplitOff(take);
                if (source == null) break;
                int before = existing.stackCount;
                bool ok = existing.TryAbsorbStack(source, true);
                int delta = existing.stackCount - before;
                if (delta > 0)
                {
                    absorbed += delta;
                    remaining -= delta;
                }
                if (wholeStack)
                {
                    if (ok) break;
                }
                else if (!ok)
                {
                    if (!source.Destroyed && source.stackCount > 0)
                    {
                        item.TryAbsorbStack(source, false);
                    }
                    break;
                }
            }

            if (absorbed > 0 && core.Spawned && core.Map != null)
            {
                NotifyMaterialArrived(core.Map, item.def);
            }
            return absorbed;
        }

        public static Dictionary<ThingDef, List<Thing>> GetByDefMap(Building_StorageCore core)
        {
            if (core == null)
            {
                return null;
            }
            ThingOwner held = core.GetDirectlyHeldThings();
            if (held == null || held.Count == 0)
            {
                return null;
            }
            ContainerIndex idx = Indices.GetOrCreateValue(held);
            if (idx.Dirty || idx.IndexedCount != held.Count)
            {
                idx.Rebuild(held);
            }
            return idx.ByDef;
        }

        public static List<Thing> GetStacksOfDef(Building_StorageCore core, ThingDef def)
        {
            if (core == null || def == null)
            {
                return EmptyList;
            }
            Dictionary<ThingDef, List<Thing>> byDef = GetByDefMap(core);
            List<Thing> bucket;
            return (byDef != null && byDef.TryGetValue(def, out bucket)) ? bucket : EmptyList;
        }

        public static int CountRawInCore(Building_StorageCore core, ThingDef def)
        {
            if (core == null || def == null)
            {
                return 0;
            }
            ThingOwner held = core.GetDirectlyHeldThings();
            if (held == null || held.Count == 0)
            {
                return 0;
            }
            List<Thing> stacks = GetStacksOfDef(core, def);
            int total = 0;
            for (int i = 0; i < stacks.Count; i++)
            {
                Thing t = stacks[i];
                if (t != null && !t.Destroyed && t.holdingOwner == held && t.stackCount > 0)
                {
                    total += t.stackCount;
                }
            }
            return total;
        }

        [ThreadStatic]
        private static List<Building_StorageCore> tmpFreeCores;

        public static int CountFreeGlobal(Map localMap, ThingDef def)
        {
            if (def == null) return 0;
            if (tmpFreeCores == null) tmpFreeCores = new List<Building_StorageCore>(8);
            UniversalStorageCore.CollectEnabledCores(localMap, true, tmpFreeCores);
            int total = 0;
            for (int s = 0; s < tmpFreeCores.Count; s++)
            {
                Building_StorageCore core = tmpFreeCores[s];
                List<Thing> stacks = GetStacksOfDef(core, def);
                for (int i = 0; i < stacks.Count; i++)
                {
                    Thing t = stacks[i];
                    if (t != null && !t.Destroyed && t.stackCount > 0 && t.ParentHolder == core)
                    {
                        total += CraftIngredientClaims.FreeAmountOf(t);
                    }
                }
            }
            tmpFreeCores.Clear();
            return total;
        }

        public static int CountFreeOnMap(Map map, ThingDef def)
        {
            List<IHaulSource> sources = (map != null && map.haulDestinationManager != null)
                ? map.haulDestinationManager.AllHaulSourcesListForReading
                : null;
            if (def == null || sources == null) return 0;
            int total = 0;
            for (int s = 0; s < sources.Count; s++)
            {
                Building_StorageCore core = sources[s] as Building_StorageCore;
                if (core == null || !core.HaulSourceEnabled || !core.Spawned || core.Destroyed) continue;
                List<Thing> stacks = GetStacksOfDef(core, def);
                for (int i = 0; i < stacks.Count; i++)
                {
                    Thing t = stacks[i];
                    if (t != null && !t.Destroyed && t.stackCount > 0 && t.ParentHolder == core)
                    {
                        total += CraftIngredientClaims.FreeAmountOf(t);
                    }
                }
            }
            return total;
        }

        public static int CountFreeInCore(Building_StorageCore core, ThingDef def, Pawn pawn)
        {
            if (core == null || def == null)
            {
                return 0;
            }
            ThingOwner held = core.GetDirectlyHeldThings();
            if (held == null || held.Count == 0)
            {
                return 0;
            }
            List<Thing> stacks = GetStacksOfDef(core, def);
            int total = 0;
            for (int i = 0; i < stacks.Count; i++)
            {
                Thing t = stacks[i];
                if (t == null || t.Destroyed || t.holdingOwner != held)
                {
                    continue;
                }
                int free = UniversalStorageCore.GetAvailableStackCount(t);
                if (free <= 0)
                {
                    continue;
                }
                if (UniversalStorageCore.IsCoreOrItemForbiddenForPawn(t, pawn))
                {
                    continue;
                }
                total += free;
            }
            return total;
        }
    }

    [HarmonyPatch(typeof(ThingOwner<Thing>), "NotifyAdded")]
    internal static class Patch_CoreIndex_NotifyAdded
    {
        private static void Postfix(ThingOwner<Thing> __instance, Thing __0)
        {
            if (__instance is CoreStorageContainer)
            {
                CoreInventoryIndex.OnThingAdded(__instance, __0);
            }
        }
    }

    [HarmonyPatch(typeof(ThingOwner<Thing>), "NotifyRemoved")]
    internal static class Patch_CoreIndex_NotifyRemoved
    {
        private static void Postfix(ThingOwner<Thing> __instance, Thing __0)
        {
            if (__instance is CoreStorageContainer)
            {
                CoreInventoryIndex.OnThingRemoved(__instance, __0);
            }
        }
    }
}
