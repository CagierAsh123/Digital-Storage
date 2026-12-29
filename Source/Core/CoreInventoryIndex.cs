using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
                if (pawn != null ? t.IsForbidden(pawn) : t.IsForbidden(Faction.OfPlayer))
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
        private static void Postfix(ThingOwner<Thing> __instance)
        {
            if (__instance is CoreStorageContainer)
            {
                CoreInventoryIndex.MarkDirty(__instance);
            }
        }
    }

    [HarmonyPatch(typeof(ThingOwner<Thing>), "NotifyRemoved")]
    internal static class Patch_CoreIndex_NotifyRemoved
    {
        private static void Postfix(ThingOwner<Thing> __instance)
        {
            if (__instance is CoreStorageContainer)
            {
                CoreInventoryIndex.MarkDirty(__instance);
            }
        }
    }
}
