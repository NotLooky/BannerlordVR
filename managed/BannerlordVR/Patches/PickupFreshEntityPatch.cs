using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.MountAndBlade;
using BannerlordVR.VR;

namespace BannerlordVR.Patches
{
    /// <summary>
    /// TEST 1200. A weapon the player picks up off the ground gets a fresh slot
    /// entity, as a spawn equip does.
    ///
    /// Agent.EquipWeaponFromSpawnedItemEntity makes the GROUND entity the slot
    /// entity. One an enemy dropped sheathed (Mission's WithHolster drop) still
    /// carries its scabbard look and the frame it lay with (TEST 1124: the
    /// picked-up empire_sword_5_t4 at (-0.08, -0.18, 0.71), spawn swords at 0),
    /// and the engine draws it off the ANIMATED bones where neither TEST 336
    /// (masks 0 = not drawn by its meta) nor TEST 1176 reaches - the vanilla
    /// double on the hip that swam in front while diving and went away on a draw.
    /// Re-equipping the same MissionWeapon with EquipWeaponWithNewEntity removes
    /// that entity (removeOldWeaponFromScene) and builds the slot from WeaponData,
    /// which SheathPatch strips like any spawn weapon.
    ///
    /// Only for a battlefield drop (HasLifeTime: the game despawns it, nothing else
    /// holds it). A scene or script item must keep its entity: the training camp's
    /// racks hand out their own SpawnedItemEntity with OnItemPickup and reuse it at
    /// the next rack (TutorialArea.DeactivateAllWeapons / EquipWeaponsToPlayer) -
    /// removed, the next rack read a null SpawnedItemEntity and the game crashed
    /// (2026-11-26). Kept as the slot entity instead, it showed the same vanilla
    /// double on the hip (TEST 1201, below).
    ///
    /// TEST 1201, the camp's racks: the player gets a COPY on a fresh entity and the
    /// rack's own entity stays where it is, hidden, with its script - as if it had
    /// gone to the player. The camp's DropAllWeaponsOfMainAgent then takes the copies
    /// away (RackDropPatch) instead of dropping them at the player's feet, and
    /// DeactivateAllWeapons / ActivateTaggedWeapons re-rack the originals as before.
    /// </summary>
    [HarmonyPatch(typeof(Agent), nameof(Agent.EquipWeaponFromSpawnedItemEntity))]
    public static class PickupFreshEntityPatch
    {
        private static int _logs, _kept, _racked;

        /// <summary>TEST 1201: per slot, the item id of a rack copy we equipped.</summary>
        internal static readonly string[] RackCopies = new string[(int)EquipmentIndex.NumAllWeaponSlots];
        /// <summary>The camp's rack entities seen this mission: never removed.</summary>
        private static readonly HashSet<UIntPtr> RackEntities = new HashSet<UIntPtr>();
        private static Mission _rackMission;

        private static void NewMission()
        {
            if (ReferenceEquals(_rackMission, Mission.Current))
                return;
            _rackMission = Mission.Current;
            RackEntities.Clear();
            Array.Clear(RackCopies, 0, RackCopies.Length);
        }

        private static bool Prefix(Agent __instance, EquipmentIndex slotIndex, SpawnedItemEntity spawnedItemEntity,
                                   bool removeWeapon, out bool __state)
        {
            // Only the branch that takes the ground entity: removeWeapon into an empty slot.
            __state = false;
            try
            {
                bool ours = removeWeapon && spawnedItemEntity != null && VrSystem.IsActive && VrHolsterView.Enabled
                            && __instance != null && __instance.Controller == AgentControllerType.Player
                            && slotIndex >= EquipmentIndex.WeaponItemBeginSlot && slotIndex <= EquipmentIndex.Weapon3
                            && __instance.Equipment[slotIndex].IsEmpty;
                if (!ours)
                    return true;

                NewMission();
                UIntPtr id = spawnedItemEntity.GameEntity.Pointer;
                bool camp = VrTutorial.Training(Mission.Current);

                if (spawnedItemEntity.HasLifeTime && !RackEntities.Contains(id))
                {
                    __state = true;          // a battlefield drop: TEST 1200 in the postfix
                    return true;
                }
                if (camp && !spawnedItemEntity.HasLifeTime && RackCopy(__instance, slotIndex, spawnedItemEntity))
                    return false;            // the rack keeps its entity; the original must not run

                if (_kept++ < 8)
                    VrLog.Info("TEST 1200: pickup of '" + spawnedItemEntity.WeaponCopy.Item?.StringId
                               + "' keeps its own entity (a scene or script item).");
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 1200: pickup check failed; the ground entity stays the slot's.", ex);
            }
            return true;
        }

        /// <summary>TEST 1201: equip a copy of the rack's weapon on a fresh entity and
        /// hide the rack's own, which keeps its SpawnedItemEntity for the next rack.
        /// False leaves it to the game (a weapon attached to another spawned one).</summary>
        private static bool RackCopy(Agent agent, EquipmentIndex slot, SpawnedItemEntity item)
        {
            WeakGameEntity e = item.GameEntity;
            WeakGameEntity parent = e.Parent;
            if (parent.IsValid && parent.HasScriptOfType<SpawnedItemEntity>())
                return false;

            RackEntities.Add(e.Pointer);
            MissionWeapon copy = item.WeaponCopy;
            agent.EquipWeaponWithNewEntity(slot, ref copy);
            if (agent.Equipment[slot].IsEmpty)
                return false;        // nothing equipped: let the game do its own
            e.SetVisibilityExcludeParents(false);
            RackCopies[(int)slot] = copy.Item?.StringId;
            if (_racked++ < 8)
                VrLog.Info("TEST 1201: rack weapon '" + copy.Item?.StringId + "' equipped as a copy in " + slot
                           + " on a fresh entity; the rack keeps its own (hidden until it is re-racked).");
            return true;
        }

        private static void Postfix(Agent __instance, EquipmentIndex slotIndex, bool __state)
        {
            if (!__state)
                return;
            try
            {
                MissionWeapon weapon = __instance.Equipment[slotIndex];
                if (weapon.IsEmpty)
                    return;
                __instance.EquipWeaponWithNewEntity(slotIndex, ref weapon);
                if (_logs++ < 8)
                    VrLog.Info("TEST 1200: picked-up '" + weapon.Item?.StringId + "' re-equipped in " + slotIndex
                               + " on a fresh entity (the ground entity and its vanilla holster look removed).");
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 1200: re-equipping the pickup on a fresh entity failed; the ground entity stays.", ex);
            }
        }
    }

    /// <summary>
    /// TEST 1201: the training camp's next rack drops every weapon the player holds
    /// (StoryMode TrainingFieldMissionController.DropAllWeaponsOfMainAgent) and then
    /// re-racks its own entities. The copies PickupFreshEntityPatch equipped are taken
    /// away here instead - vanilla's rack weapons went back to the rack, not the
    /// ground. The player's other weapons still drop as before.
    /// </summary>
    [HarmonyPatch]
    public static class RackDropPatch
    {
        private static MethodBase TargetMethod() =>
            AccessTools.Method(AccessTools.TypeByName("StoryMode.Missions.TrainingFieldMissionController"),
                               "DropAllWeaponsOfMainAgent");

        private static bool Prepare() => TargetMethod() != null;

        private static void Prefix()
        {
            try
            {
                Agent agent = Mission.Current?.MainAgent;
                if (agent == null)
                    return;
                string[] copies = PickupFreshEntityPatch.RackCopies;
                for (int k = 0; k < copies.Length; k++)
                {
                    string id = copies[k];
                    copies[k] = null;
                    if (id == null || k > (int)EquipmentIndex.Weapon3)
                        continue;
                    MissionWeapon w = agent.Equipment[(EquipmentIndex)k];
                    if (!w.IsEmpty && w.Item?.StringId == id)
                        agent.RemoveEquippedWeapon((EquipmentIndex)k);
                }
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 1201: taking the rack copies back failed; they drop to the ground instead.", ex);
            }
        }
    }
}
