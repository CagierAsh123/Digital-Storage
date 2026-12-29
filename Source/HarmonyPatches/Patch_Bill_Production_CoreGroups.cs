using System;
using System.Reflection;
using DigitalStorage.Compatibility;
using DigitalStorage.Components;
using DigitalStorage.Core;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace DigitalStorage.HarmonyPatches
{
    [HarmonyPatch(typeof(Bill_Production), "SaveSlotReferencable")]
    internal static class Patch_Bill_Production_SaveCoreGroup
    {
        [HarmonyPrefix]
        private static bool Prefix(ISlotGroup slot, string key)
        {
            CoreSlotGroupAdapter adapter = (slot as SlotGroup)?.parent as CoreSlotGroupAdapter;
            if (adapter == null) return true;

            // 替身不参与深度保存, 因此引用已注册的核心身份
            ILoadReferenceable reference = adapter.Core;
            Scribe_References.Look(ref reference, key);
            return false;
        }
    }

    [HarmonyPatch(typeof(Bill_Production), "LoadSlotReferencable")]
    internal static class Patch_Bill_Production_LoadCoreGroup
    {
        [HarmonyPrefix]
        private static bool Prefix(ref ISlotGroup slot, string key)
        {
            ILoadReferenceable reference = null;
            Scribe_References.Look(ref reference, key);
            if (Scribe.mode != LoadSaveMode.ResolvingCrossRefs) return false;

            // 交叉引用解析后才有核心实例, 此时复用它的唯一组
            Building_StorageCore core = reference as Building_StorageCore;
            if (core != null)
            {
                slot = core.CompatSlotGroup.GetSlotGroup();
                return false;
            }

            ISlotGroup group = reference as ISlotGroup;
            if (group != null)
            {
                slot = group;
                return false;
            }

            ISlotGroupParent parent = reference as ISlotGroupParent;
            if (parent != null) slot = parent.GetSlotGroup();
            return false;
        }
    }

    [HarmonyPatch(typeof(Bill_Production), "ValidateGroup")]
    internal static class Patch_Bill_Production_ValidateCoreGroup
    {
        [HarmonyPrefix]
        private static bool Prefix(Bill_Production __instance, ref ISlotGroup slot)
        {
            SlotGroup group = slot as SlotGroup;
            CoreSlotGroupAdapter adapter = group?.parent as CoreSlotGroupAdapter;
            if (adapter == null) return true;

            Map map = __instance.Map;
            if (map != null && !map.haulDestinationManager.AllGroupsListForReading.Contains(group))
            {
                if (__instance != BillUtility.Clipboard)
                {
                    Messages.Message("MessageBillValidationIncludeBuildingDeleted".Translate(
                        __instance.LabelCap,
                        __instance.billStack.billGiver.LabelShort.CapitalizeFirst(),
                        adapter.Core.LabelCap),
                        __instance.billStack.billGiver as Thing, MessageTypeDefOf.NegativeEvent, true);
                }
                slot = null;
            }
            return false;
        }
    }

    /// <summary>
    /// 在原版生产清单选择「搬运至 [存储核心]」（SpecificStockpile → CoreSlotGroupAdapter）时，
    /// 因替身无格子导致 TryFindBestBetterStoreCellForIn 失败而落地；此处在 FinishRecipeAndStartStoringProduct
    /// 期间直塞进玩家指定的存储核心。
    /// </summary>
    [HarmonyPatch(typeof(Toils_Recipe), nameof(Toils_Recipe.FinishRecipeAndStartStoringProduct))]
    internal static class Patch_ToilsRecipe_SpecificCoreStore
    {
        [ThreadStatic]
        internal static Building_StorageCore ActiveTargetCore;

        private static void Postfix(Toil __result)
        {
            if (__result == null || __result.initAction == null) return;

            Action origInit = __result.initAction;
            __result.initAction = () =>
            {
                Building_StorageCore targetCore = null;
                try
                {
                    Bill bill = __result.actor != null && __result.actor.jobs != null && __result.actor.jobs.curJob != null
                        ? __result.actor.jobs.curJob.bill
                        : null;
                    if (bill != null && bill.GetStoreMode() == BillStoreModeDefOf.SpecificStockpile)
                    {
                        SlotGroup sg = bill.GetSlotGroup() as SlotGroup;
                        CoreSlotGroupAdapter adapter = sg != null ? sg.parent as CoreSlotGroupAdapter : null;
                        if (adapter != null) targetCore = adapter.Core;
                    }
                }
                catch
                {
                    targetCore = null;
                }

                Building_StorageCore prev = ActiveTargetCore;
                ActiveTargetCore = targetCore;
                try
                {
                    origInit();
                }
                finally
                {
                    ActiveTargetCore = prev;
                }
            };
        }
    }

    [HarmonyPatch]
    [HarmonyPriority(Priority.High)]
    internal static class Patch_GenPlace_SpecificCoreBillRedirect
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(GenPlace), nameof(GenPlace.TryPlaceThing), new[]
            {
                typeof(Thing),
                typeof(IntVec3),
                typeof(Map),
                typeof(ThingPlaceMode),
                typeof(Thing).MakeByRefType(),
                typeof(Action<Thing, int>),
                typeof(Predicate<IntVec3>),
                typeof(Rot4?),
                typeof(int)
            });
        }

        private static bool Prefix(Thing thing, ref Thing lastResultingThing, ref bool __result)
        {
            Building_StorageCore core = Patch_ToilsRecipe_SpecificCoreStore.ActiveTargetCore;
            if (core == null || thing == null || thing.Destroyed || thing.Spawned) return true;
            if (!UniversalStorageCore.IsCoreOwnedByPlayer(core)
                || !core.IsUsableNow
                || !core.HaulDestinationEnabled
                || !core.Accepts(thing))
            {
                return true;
            }
            int total = thing.stackCount;
            if (total <= 0) return true;

            int stored = core.TryStore(thing, total);
            if (stored >= total || thing.Destroyed || thing.stackCount <= 0 || ReferenceEquals(thing.ParentHolder, core))
            {
                lastResultingThing = thing;
                __result = true;
                return false;
            }
            return true;
        }
    }
}
