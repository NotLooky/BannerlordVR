using System;
using System.Collections.Generic;
using System.Globalization;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR.Physics
{
    // A parried swing, by animation alone (no ragdoll): held still ParryStop
    // on the blade, then run backwards for RewindSeconds over up to
    // RewindProgress of its animation - the blade leaves the way it came,
    // away from the player's - then back to guard. The engine's blocked
    // recoil starts from its own pose, further along the swing, and its blend
    // carried the blade through the sword. Ticked by the physics
    // (LivingRagdollMissionLogic) or, with it off, by the solid weapons
    // (TEST 1550: the parry did nothing without the physics box).
    internal static class ParryRecoil
    {
        public const float ParryStop = .08f, RewindSeconds = .25f, RewindProgress = .35f;
        private struct Stop { public float Until; public string Attack; public int Action; public float Progress; }
        private static readonly Dictionary<Agent, Stop> Stops = new Dictionary<Agent, Stop>();
        private static readonly List<Agent> Done = new List<Agent>();
        private static Mission _mission;

        // True when the swing was stopped now or is already stopping.
        public static bool Start(Agent agent, float now)
        {
            if (agent == null || !agent.IsActive()) return false;
            if (Stops.ContainsKey(agent)) return true;
            Agent.ActionStage stage = agent.GetCurrentActionStage(1);
            if (stage != Agent.ActionStage.AttackRelease && stage != Agent.ActionStage.AttackReady &&
                stage != Agent.ActionStage.AttackQuickReady) return false;
            if (!ReferenceEquals(_mission, Mission.Current)) { Stops.Clear(); _mission = Mission.Current; }
            agent.SetCurrentActionSpeed(1, 0);
            Stops[agent] = new Stop { Until = now + ParryStop, Attack = agent.GetCurrentAction(1).GetName(),
                Action = agent.GetCurrentAction(1).Index, Progress = agent.GetCurrentActionProgress(1) };
            return true;
        }

        public static void Clear() => Stops.Clear();

        public static void Tick()
        {
            if (Stops.Count == 0) return;
            Mission mission = Mission.Current;
            if (!ReferenceEquals(_mission, mission) || mission == null) { Stops.Clear(); return; }
            float now = mission.CurrentTime;
            Done.Clear();
            foreach (KeyValuePair<Agent, Stop> pair in Stops)
            {
                Agent agent = pair.Key;
                Stop stop = pair.Value;
                if (agent == null || !agent.IsActive()) { Done.Add(agent); continue; }
                // Another action took over (hit, death, the engine's own block).
                if (agent.GetCurrentAction(1).Index != stop.Action) { agent.SetCurrentActionSpeed(1, 1); Done.Add(agent); continue; }
                if (now < stop.Until) continue;
                float back = Math.Min(1, (now - stop.Until) / RewindSeconds);
                agent.SetCurrentActionProgress(1, Math.Max(0, stop.Progress - back * RewindProgress));
                if (back < 1 && stop.Progress - back * RewindProgress > 0) continue;
                agent.SetCurrentActionSpeed(1, 1);
                bool played = agent.SetActionChannel(1, ActionIndexCache.act_none, ignorePriority: true, blendInPeriod: .2f);
                PhysicsLog.Info(string.Format(CultureInfo.InvariantCulture,
                    "PARRY agent={0} held {1:F0} ms on the blade, swung back from {2:F2} to {3:F2} of {4}, then guard{5}",
                    agent.Index, ParryStop * 1000, stop.Progress, Math.Max(0, stop.Progress - RewindProgress), stop.Attack, played ? "" : " (refused)"));
                Done.Add(agent);
            }
            foreach (Agent agent in Done) Stops.Remove(agent);
        }
    }
}
