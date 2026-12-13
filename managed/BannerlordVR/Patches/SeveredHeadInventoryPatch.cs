using HarmonyLib;
using Helpers;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Inventory;
using TaleWorlds.CampaignSystem.Roster;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Core;
using TaleWorlds.ObjectSystem;

namespace BannerlordVR.Patches
{
    // bvr_severed_head (ModuleData/bvr_items.xml) is a meshless helmet only a
    // beheaded agent wears. With cheat mode on, vanilla
    // InventoryScreenHelper.OpenInventoryPresentation adds EVERY registered
    // ItemObject to the left roster, and the inventory screen crashes building
    // a visual for an item with no mesh. Every inventory screen (cheat, loot,
    // trade) ends in this overload, so the item is stripped from both rosters.
    [HarmonyPatch(typeof(InventoryLogic), nameof(InventoryLogic.Initialize), new[] {
        typeof(ItemRoster), typeof(ItemRoster), typeof(TroopRoster), typeof(bool), typeof(bool),
        typeof(CharacterObject), typeof(InventoryScreenHelper.InventoryCategoryType), typeof(IMarketData),
        typeof(bool), typeof(InventoryScreenHelper.InventoryMode), typeof(TaleWorlds.Localization.TextObject),
        typeof(TroopRoster), typeof(InventoryLogic.CapacityData) })]
    internal static class SeveredHeadInventoryPatch
    {
        private static void Prefix(ItemRoster leftItemRoster, ItemRoster rightItemRoster)
        {
            ItemObject severed = MBObjectManager.Instance?.GetObject<ItemObject>("bvr_severed_head");
            if (severed == null) return;
            Strip(leftItemRoster, severed);
            Strip(rightItemRoster, severed);
        }

        private static void Strip(ItemRoster roster, ItemObject item)
        {
            int count = roster?.GetItemNumber(item) ?? 0;
            if (count != 0) roster.AddToCounts(item, -count);
        }
    }
}
