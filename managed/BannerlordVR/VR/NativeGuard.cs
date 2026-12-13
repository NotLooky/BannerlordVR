using System.Collections.Generic;
using System.Runtime.CompilerServices;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

#pragma warning disable RS0030 // the one place allowed to call the banned accessors

namespace BannerlordVR
{
    /// <summary>
    /// Bounds-checked doors to the engine accessors that index native memory with
    /// NO check of their own. Handed an index the engine does not have, each of these
    /// reads past an array, follows garbage and kills the process - an access
    /// violation no try/catch can stop. Read from TaleWorlds.Native 1.4.8 (callback
    /// id -> function, see the bl2vr-native-offset-to-managed-api note):
    ///
    ///   Skeleton  bone frame / rest frame / name / child / child count / components
    ///   GameEntity, WeakGameEntity  GetChild, GetBoneEntitialFrameWithIndex
    ///   MetaMesh  GetMeshAtIndex, GetLodMaskForMeshAtIndex
    ///   MBAgentVisuals  GetAttachedWeaponEntity (bounded by Agent.GetAttachedWeaponsCount)
    ///   Agent  GetWeaponEntityFromEquipmentSlot (an EMPTY slot null-derefs - the
    ///          2026-11-06 new-campaign crash, tutorial taking the starting weapons)
    ///
    /// Checked natively, so NOT wrapped: GetMetaMesh / GetClothSimulator /
    /// GetComponentAtIndex (bounded loop), Mission.FindAgentWithIndex.
    ///
    /// BannedSymbols.txt makes a direct call to any of the raw ones a build error.
    /// A refused index returns a harmless value and is logged once per call site.
    /// </summary>
    internal static class NativeGuard
    {
        private static readonly HashSet<string> Told = new HashSet<string>();

        private static bool Bad(int index, int count, string what, string file, int line)
        {
            if (index >= 0 && index < count)
                return false;

            string at = System.IO.Path.GetFileName(file) + ":" + line;
            lock (Told)
                if (!Told.Add(at))
                    return true;

            VR.VrLog.Warn("Native guard: refused " + what + " " + index + " of " + count + " at " + at
                          + " - the engine would have crashed on it. Logged once per call site.");
            return true;
        }

        // --- Skeleton ------------------------------------------------------------

        internal static MatrixFrame SafeGetBoneEntitialFrameWithIndex(this Skeleton s, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? MatrixFrame.Identity : s.GetBoneEntitialFrameWithIndex(bone);

        internal static MatrixFrame SafeGetBoneEntitialFrame(this Skeleton s, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? MatrixFrame.Identity : s.GetBoneEntitialFrame(bone);

        internal static MatrixFrame SafeGetBoneEntitialFrameAtChannel(this Skeleton s, int channel, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? MatrixFrame.Identity : s.GetBoneEntitialFrameAtChannel(channel, bone);

        internal static MatrixFrame SafeGetBoneEntitialRestFrame(this Skeleton s, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? MatrixFrame.Identity : s.GetBoneEntitialRestFrame(bone);

        internal static MatrixFrame SafeGetBoneEntitialRestFrame(this Skeleton s, sbyte bone, bool useBoneMapping,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? MatrixFrame.Identity : s.GetBoneEntitialRestFrame(bone, useBoneMapping);

        internal static string SafeGetBoneName(this Skeleton s, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? string.Empty : s.GetBoneName(bone);

        internal static sbyte SafeGetBoneChildCount(this Skeleton s, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? (sbyte)0 : s.GetBoneChildCount(bone);

        internal static sbyte SafeGetBoneChildAtIndex(this Skeleton s, sbyte bone, sbyte child,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line)
               || Bad(child, s.GetBoneChildCount(bone), "bone child", file, line)
                ? (sbyte)-1 : s.GetBoneChildAtIndex(bone, child);

        internal static int SafeGetBoneComponentCount(this Skeleton s, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line) ? 0 : s.GetBoneComponentCount(bone);

        internal static GameEntityComponent SafeGetBoneComponentAtIndex(this Skeleton s, sbyte bone, int index,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(bone, s.GetBoneCount(), "bone", file, line)
               || Bad(index, s.GetBoneComponentCount(bone), "bone component", file, line)
                ? null : s.GetBoneComponentAtIndex(bone, index);

        // --- entities --------------------------------------------------------------
        // The native bone frame copes with an entity that has no skeleton; its
        // GetBoneCount does not, so the count is read through the Skeleton.

        internal static MatrixFrame SafeGetBoneEntitialFrameWithIndex(this GameEntity e, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            Skeleton s = e.Skeleton;
            return s != null && Bad(bone, s.GetBoneCount(), "bone", file, line)
                ? MatrixFrame.Identity : e.GetBoneEntitialFrameWithIndex(bone);
        }

        internal static MatrixFrame SafeGetBoneEntitialFrameWithIndex(this WeakGameEntity e, sbyte bone,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
        {
            if (!e.IsValid)
                return MatrixFrame.Identity;

            Skeleton s = e.Skeleton;
            return s != null && Bad(bone, s.GetBoneCount(), "bone", file, line)
                ? MatrixFrame.Identity : e.GetBoneEntitialFrameWithIndex(bone);
        }

        internal static GameEntity SafeGetChild(this GameEntity e, int index,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(index, e.ChildCount, "child", file, line) ? null : e.GetChild(index);

        internal static WeakGameEntity SafeGetChild(this WeakGameEntity e, int index,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => !e.IsValid || Bad(index, e.ChildCount, "child", file, line) ? default(WeakGameEntity) : e.GetChild(index);

        // --- meshes ----------------------------------------------------------------

        internal static Mesh SafeGetMeshAtIndex(this MetaMesh m, int index,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(index, m.MeshCount, "mesh", file, line) ? null : m.GetMeshAtIndex(index);

        internal static int SafeGetLodMaskForMeshAtIndex(this MetaMesh m, int index,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(index, m.MeshCount, "mesh", file, line) ? 0 : m.GetLodMaskForMeshAtIndex(index);

        // --- agents ----------------------------------------------------------------

        /// <summary>Missiles stuck in the agent; MBAgentVisuals has no count of its own.</summary>
        internal static GameEntity SafeGetAttachedWeaponEntity(this Agent agent, int index,
            [CallerFilePath] string file = "", [CallerLineNumber] int line = 0)
            => Bad(index, agent.GetAttachedWeaponsCount(), "attached weapon", file, line)
                ? null : agent.AgentVisuals?.GetAttachedWeaponEntity(index);

        /// <summary>Managed Equipment empties before the native holder goes, so an
        /// empty slot is answered here with an invalid entity, silently - it is a
        /// normal state (nothing equipped), not a bad index.</summary>
        internal static WeakGameEntity SafeGetWeaponEntityFromEquipmentSlot(this Agent agent, EquipmentIndex slot)
        {
            if (agent.Equipment == null
                || slot < EquipmentIndex.WeaponItemBeginSlot || slot > EquipmentIndex.ExtraWeaponSlot
                || agent.Equipment[slot].IsEmpty)
                return default(WeakGameEntity);

            return agent.GetWeaponEntityFromEquipmentSlot(slot);
        }
    }
}
