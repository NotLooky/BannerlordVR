using System;
using System.Collections.Generic;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1144: far soldiers' crafted weapons (swords, spears) turned bright green in
    /// a distance band. 1142: pinning whole agents to LOD 0 removed it (too slow). 1143's
    /// dump: every crafted weapon is one entity 'wpn_batched_meshes_1' - the pieces'
    /// own LODs merged (CraftedDataView.BuildWeaponMesh, batchAllMeshes) - material
    /// 'weapon_crafting' on the 'weapon_crafting_d' atlas, LOD0 'batched_meshes_1',
    /// LOD1-2 'batched_meshes_2', LOD3 'batched_meshes_4'. The low LODs land on the
    /// wrong part of the atlas; the headset's 104 deg view reaches them ~1.6x closer
    /// than vanilla's 65, big enough to see.
    ///
    /// Fix: keep only LOD 0 on crafted weapon meshes - the game's own unbatched
    /// path (ClearMeshesForOtherLods(0)). Bodies keep their LODs, so the cost is
    /// weapon triangles only. far_weapon_lod0 = 0 turns it off.
    /// TEST 1145: the VR panel toggles it (body section). The clear cannot be undone in
    /// place, so switching OFF stops new weapons being cleared and the old LODs come
    /// back with the next battle; switching ON clears everything within a second.
    /// ponytail: scans every agent's slot entities once a second; an agent-build
    /// hook if the scan ever shows in the frame time.
    /// </summary>
    internal static class VrLodProbe
    {
        private static bool _on = VrConfig.Bool("far_weapon_lod0", false);
        public static bool On => _on;

        public static void Set(bool on)
        {
            _on = on;
            _done.Clear();
        }
        private static readonly HashSet<UIntPtr> _done = new HashSet<UIntPtr>();
        private static Mission _mission;
        private static int _frame, _fixed;
        private static long _logAt;
        private static bool _broken;

        public static void Tick()
        {
            if (_broken || ++_frame % 60 != 0)
                return;
            Mission mission = Mission.Current;
            if (mission == null)
                return;
            if (!ReferenceEquals(mission, _mission))
            {
                _mission = mission;
                _done.Clear();
                _fixed = 0;
                _mountDumped = false;
            }
            if (PinMode >= 2 || DumpMount)
            {
                try { Probe(mission); }
                catch (Exception ex) { VrLog.Warn("TEST 1146 probe failed: " + ex.Message); }
            }
            if (!_on)
                return;
            try
            {
                foreach (Agent a in mission.Agents)
                {
                    if (a == null || !a.IsHuman || !a.IsActive())
                        continue;
                    for (EquipmentIndex s = EquipmentIndex.WeaponItemBeginSlot; s < EquipmentIndex.NumAllWeaponSlots; s++)
                    {
                        if (a.Equipment[s].IsEmpty)
                            continue;
                        WeakGameEntity e = a.SafeGetWeaponEntityFromEquipmentSlot(s);
                        if (e.IsValid && _done.Add(e.Pointer))
                            Fix(e);
                    }
                }
            }
            catch (Exception ex)
            {
                _broken = true;
                VrLog.Error("TEST 1144: far weapon LOD fix failed; off for this session.", ex);
                return;
            }
            long now = Environment.TickCount;
            if (_fixed > 0 && now - _logAt > 30000)
            {
                _logAt = now;
                VrLog.Info("TEST 1144: " + _fixed + " crafted weapon mesh(es) kept at LOD 0 this battle "
                           + "(the far LODs drew bright green). far_weapon_lod0 = 0 turns it off.");
            }
        }

        // TEST 1146 probe: test_agents_lod0 = 2 pins humans only, 3 mounts only, to LOD 0;
        // test_lod_dump = 1 dumps one mount's meshes per battle (30-200 m).
        private static readonly int PinMode = VrConfig.Int("test_agents_lod0", 0);
        private static readonly bool DumpMount = VrConfig.Bool("test_lod_dump", false);
        private static bool _pinLogged, _mountDumped;

        private static void Probe(Mission mission)
        {
            int n = 0;
            foreach (Agent a in mission.Agents)
            {
                if (a?.AgentVisuals == null)
                    continue;
                if (PinMode == 2 && a.IsHuman || PinMode == 3 && a.IsMount)
                {
                    a.AgentVisuals.SetAgentLodZeroOrMax(true);
                    n++;
                }
                if (DumpMount && !_mountDumped && a.IsMount && mission.MainAgent != null)
                {
                    float d = a.Position.Distance(mission.MainAgent.Position);
                    if (d >= 30f && d < 200f)
                    {
                        _mountDumped = true;
                        var sb = new System.Text.StringBuilder("TEST 1146 mount dump: '"
                            + a.Monster?.StringId + "' at " + d.ToString("F0") + " m, rider '"
                            + a.RiderAgent?.Character?.StringId + "'");
                        GameEntity root = a.AgentVisuals.GetEntity();
                        if (root != null && root.Pointer != UIntPtr.Zero)
                            DumpEntity(sb, "  ", root.WeakEntity, 0);
                        Skeleton sk = a.AgentVisuals.GetSkeleton();
                        int c = sk?.GetComponentCount(GameEntity.ComponentType.MetaMesh) ?? 0;
                        sb.Append("\n  skeleton: ").Append(c).Append(" metamesh component(s)");
                        for (int i = 0; i < c; i++)
                            DumpMeta(sb, "    ", sk.GetComponentAtIndex(GameEntity.ComponentType.MetaMesh, i) as MetaMesh);
                        VrLog.Info(sb.ToString());
                    }
                }
            }
            if (!_pinLogged && n > 0)
            {
                _pinLogged = true;
                VrLog.Info("TEST 1146: test_agents_lod0 = " + PinMode + " - " + n + " "
                           + (PinMode == 2 ? "human(s)" : "mount(s)") + " pinned to LOD 0.");
            }
        }

        private static void DumpEntity(System.Text.StringBuilder sb, string pad, WeakGameEntity e, int depth)
        {
            sb.Append("\n").Append(pad).Append("entity '").Append(e.Name).Append("'");
            for (int i = 0; i < e.MultiMeshComponentCount; i++)
                DumpMeta(sb, pad + "  ", e.GetMetaMesh(i));
            if (depth < 2)
                foreach (WeakGameEntity c in e.GetChildren())
                    if (c.IsValid)
                        DumpEntity(sb, pad + "  ", c, depth + 1);
        }

        private static void DumpMeta(System.Text.StringBuilder sb, string pad, MetaMesh mm)
        {
            if (mm == null || mm.Pointer == UIntPtr.Zero)
                return;
            sb.Append("\n").Append(pad).Append("metamesh, ").Append(mm.MeshCount).Append(" mesh(es)");
            for (int i = 0; i < mm.MeshCount && i < 24; i++)
            {
                Mesh m = mm.SafeGetMeshAtIndex(i);
                Material mat = m?.GetMaterial();
                sb.Append("\n").Append(pad).Append("  [").Append(i).Append("] lod mask 0x")
                  .Append(mm.SafeGetLodMaskForMeshAtIndex(i).ToString("X")).Append(" mesh '").Append(m?.Name)
                  .Append("' material '").Append(mat?.Name).Append("' shader '").Append(mat?.GetShader()?.Name)
                  .Append("' diffuse '").Append(mat?.GetTexture(Material.MBTextureType.DiffuseMap)?.Name).Append("'");
            }
        }

        private static void Fix(WeakGameEntity e)
        {
            int n = e.MultiMeshComponentCount;
            for (int i = 0; i < n; i++)
            {
                MetaMesh mm = e.GetMetaMesh(i);
                if (mm == null || mm.Pointer == UIntPtr.Zero || mm.MeshCount < 2)
                    continue;
                Mesh first = mm.SafeGetMeshAtIndex(0);
                if (first?.GetMaterial()?.Name != "weapon_crafting")
                    continue;
                mm.ClearMeshesForOtherLods(0);
                _fixed++;
            }
        }
    }
}
