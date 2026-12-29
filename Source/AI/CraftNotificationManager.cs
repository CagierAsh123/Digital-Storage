using System;
using System.Collections.Generic;
using System.Text;
using DigitalStorage.Components;
using RimWorld;
using UnityEngine;
using Verse;

namespace DigitalStorage.AI
{
    /// <summary>
    /// Optimizes CompBillAutomation (Crafting Proxy) notifications to eliminate toast &amp; audio spam:
    /// 1. Routine products stored into digital storage cores (DS_BA_Done) are silent:
    ///    original Props.messageIntervalTicks = 30 (0.5s) fired a TaskCompletion toast + chime every half-second
    ///    for ongoing Forever/Maintain/tree orders. CompletedCount stays accurate while skipping string
    ///    formatting &amp; toast spam.
    /// 2. Abnormal dropped products (DS_BA_DoneDropped — core full/unpowered) are preserved as actionable warnings,
    ///    aggregated per map across all crafting proxies with a 2s burst window (120 ticks) and a dual cooldown
    ///    (1800 game ticks AND 20 real seconds) so 3x/4x speed never buzzes continuously.
    /// 3. Order completion notifications (NotifyPlanDone / DS_BA_PlanDone) suppress duplicate notifications for
    ///    CraftJob intermediate sub-steps and CraftJob root plans (already announced once by DS_JOB_Done), keeping
    ///    DS_BA_PlanDone only for standalone finite-count orders, with a 5s real-time audio chime cooldown.
    /// </summary>
    internal static class CraftNotificationManager
    {
        private const int DropBurstWindowTicks = 120;
        private const int DropCooldownTicks = 1800;
        private const float DropCooldownRealtimeSeconds = 20f;
        private const float PlanDoneSoundCooldownSeconds = 5f;

        private sealed class MapDropState
        {
            public readonly Dictionary<string, int> Dropped = new Dictionary<string, int>();
            public int FirstPendingTick = -1;
            public int LastSentTick = -999999;
            public float LastSentRealtime = -999999f;
            public Thing LatestProxy;
        }

        private static readonly Dictionary<int, MapDropState> MapStates = new Dictionary<int, MapDropState>();
        private static float lastPlanDoneSoundRealtime = -999999f;

        internal static void Reset()
        {
            MapStates.Clear();
            lastPlanDoneSoundRealtime = -999999f;
        }

        internal static void RecordDropped(CompBillAutomation comp, Thing product)
        {
            if (comp == null || comp.parent == null || product == null)
            {
                return;
            }
            Map map = comp.parent.MapHeld;
            if (map == null)
            {
                return;
            }

            MapDropState state;
            if (!MapStates.TryGetValue(map.uniqueID, out state))
            {
                state = new MapDropState();
                MapStates[map.uniqueID] = state;
            }

            string key = BillCraftFunnel.DescribeProduct(product);
            int amount = Math.Max(1, product.stackCount);
            int existing;
            state.Dropped.TryGetValue(key, out existing);
            state.Dropped[key] = existing + amount;

            if (state.FirstPendingTick < 0)
            {
                state.FirstPendingTick = (Find.TickManager != null) ? Find.TickManager.TicksGame : 0;
            }
            state.LatestProxy = comp.parent;
        }

        internal static void TickFlush(CompBillAutomation comp, int now)
        {
            if (comp == null)
            {
                return;
            }

            // Defensive cleanup in case anything externally populates the legacy dictionaries.
            Dictionary<string, int> pendingStored = comp.PendingStoredInternal;
            if (pendingStored != null && pendingStored.Count > 0)
            {
                pendingStored.Clear();
            }
            Dictionary<string, int> pendingDropped = comp.PendingDroppedInternal;
            if (pendingDropped != null && pendingDropped.Count > 0)
            {
                MergeLegacyDropped(comp, pendingDropped, now);
                pendingDropped.Clear();
            }

            Map map = (comp.parent != null) ? comp.parent.MapHeld : null;
            MapDropState state;
            if (map == null || !MapStates.TryGetValue(map.uniqueID, out state) || state.Dropped.Count == 0)
            {
                return;
            }

            if (state.FirstPendingTick >= 0 && now - state.FirstPendingTick < DropBurstWindowTicks)
            {
                return;
            }

            float realtime = Time.realtimeSinceStartup;
            if (now - state.LastSentTick < DropCooldownTicks || realtime - state.LastSentRealtime < DropCooldownRealtimeSeconds)
            {
                return;
            }

            string summary = BuildCompactList(state.Dropped);
            state.Dropped.Clear();
            state.FirstPendingTick = -1;
            state.LastSentTick = now;
            state.LastSentRealtime = realtime;

            Thing anchor = (state.LatestProxy != null && !state.LatestProxy.Destroyed && state.LatestProxy.MapHeld == map)
                ? state.LatestProxy
                : comp.parent;
            state.LatestProxy = null;

            if (summary != null && anchor != null)
            {
                TargetInfo target = new TargetInfo(anchor.PositionHeld, anchor.MapHeld, false);
                Messages.Message("DS_BA_DoneDropped".Translate(summary), target, MessageTypeDefOf.CautionInput, false);
            }
        }

        internal static MessageTypeDef PickPlanDoneMessageType()
        {
            float realtime = Time.realtimeSinceStartup;
            if (realtime - lastPlanDoneSoundRealtime >= PlanDoneSoundCooldownSeconds)
            {
                lastPlanDoneSoundRealtime = realtime;
                return MessageTypeDefOf.TaskCompletion;
            }
            return MessageTypeDefOf.NeutralEvent;
        }

        private static void MergeLegacyDropped(CompBillAutomation comp, Dictionary<string, int> legacy, int now)
        {
            Map map = (comp != null && comp.parent != null) ? comp.parent.MapHeld : null;
            if (map == null)
            {
                return;
            }
            MapDropState state;
            if (!MapStates.TryGetValue(map.uniqueID, out state))
            {
                state = new MapDropState();
                MapStates[map.uniqueID] = state;
            }
            foreach (KeyValuePair<string, int> kv in legacy)
            {
                int existing;
                state.Dropped.TryGetValue(kv.Key, out existing);
                state.Dropped[kv.Key] = existing + Math.Max(1, kv.Value);
            }
            if (state.FirstPendingTick < 0)
            {
                state.FirstPendingTick = now;
            }
            state.LatestProxy = comp.parent;
        }

        private static string BuildCompactList(Dictionary<string, int> items)
        {
            if (items == null || items.Count == 0)
            {
                return null;
            }
            StringBuilder sb = new StringBuilder();
            int count = 0;
            foreach (KeyValuePair<string, int> kv in items)
            {
                if (count >= 4)
                {
                    sb.Append("…");
                    break;
                }
                if (count > 0)
                {
                    sb.Append("、");
                }
                sb.Append(kv.Key);
                sb.Append(" ×");
                sb.Append(kv.Value);
                count++;
            }
            return sb.ToString();
        }
    }
}
