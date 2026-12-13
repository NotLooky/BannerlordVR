using System;
using TaleWorlds.Core;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 326. A real crouch is the game's crouch too.
    ///
    /// Past crouch_on_m of head drop below the standing neutral the agent is
    /// crouched the way the crouch key does it; above crouch_off_m it stands.
    /// Only crouches this class started are ended by it, so the key keeps
    /// working on its own.
    ///
    /// TEST 326b: the crouch is the SCRIPTED flag 0x200 (Agent.SetCrouchMode),
    /// not the Crouch event. MissionMainAgentController.ControlTick re-syncs
    /// every tick: CrouchMode differing from that flag sends Stand. 326 sent
    /// only the event, so the next tick stood the agent straight back up -
    /// CrouchMode never read true in the whole run.
    ///
    /// The view must not drop twice: the headset already carries the player
    /// down, and the engine's crouch lowers the eye the anchor is built from
    /// (the animated head, or CrouchEyeHeight in the formula). Lift() hands the
    /// anchor back the height the crouch took, measured against the eye height
    /// seen while standing, until the stand-up blend has finished too.
    ///
    /// TEST 1001: next to a free chair (SandBox Chair: chairs, benches, logs,
    /// sofas) the same sit-down takes the chair the way the Use key does, and
    /// standing up for real leaves it.
    /// </summary>
    internal static class VrCrouch
    {
        internal static readonly bool Enabled = VrConfig.Bool("crouch_physical", true);
        private static readonly float OnM = VrConfig.Float("crouch_on_m", 0.35f);
        private static readonly float OffM = VrConfig.Float("crouch_off_m", 0.25f);
        private static readonly float ChairReachM = VrConfig.Float("chair_reach_m", 1.0f);

        /// <summary>We sent the Crouch and have not yet seen the stand finish.</summary>
        private static bool _ours;
        private static bool _releasing;
        private static long _releaseUntil;

        private static float _standEye = -1f;

        /// <summary>TEST 1000: the crouch KEY's drop, eased (see KeyDrop).</summary>
        private static float _keyDrop;
        private static long _keyStamp;

        /// <summary>TEST 1001: a real sit-down took the chair; a chair taken
        /// with the Use key is left with it.</summary>
        private static bool _sitOurs;
        private static float _sitLift = -1f;
        private static UsableMissionObject _seatPoint;
        private static bool _seatIsChair;

        /// <summary>From the ControlTick postfix, after the controller wrote its
        /// own flags for this tick.</summary>
        internal static void Tick(Agent agent)
        {
            if (!Enabled || agent == null || !agent.IsActive())
                return;

            try
            {
                // TEST 1001: standing up for real leaves a chair the real sit took.
                if (_sitOurs && (!Seated(agent) || -VrCameraDriver.RoomOffset.z < OffM))
                {
                    if (Seated(agent))
                    {
                        agent.HandleStopUsingAction();
                        VrLog.Info("TEST 1001 chair: head " + (-VrCameraDriver.RoomOffset.z).ToString("F2")
                                   + " m down -> get up.");
                    }
                    _sitOurs = false;
                }

                // TEST 341: not at a helm, oar, rope or siege weapon - the crouch
                // key there is the machine's business.
                if (agent.HasMount || agent.IsUsingGameObject || !VrCameraDriver.RoomCalibrated
                    || !VrMissionPhase.VrDrivesLook)
                {
                    _ours = false;
                    return;
                }

                float drop = -VrCameraDriver.RoomOffset.z;

                if (!_ours && !agent.CrouchMode && drop > OnM && TrySit(agent))
                {
                    _sitOurs = true;
                    VrLog.Info("TEST 1001 chair: head " + drop.ToString("F2") + " m down -> sit.");
                }
                else if (!_ours && !agent.CrouchMode && drop > OnM && agent.IsCrouchingAllowed())
                {
                    _ours = true;
                    _releasing = false;
                    agent.SetCrouchMode(true);
                    agent.EventControlFlags |= Agent.EventControlFlag.Crouch;
                    VrLog.Info("TEST 326 crouch: head " + drop.ToString("F2") + " m down -> game crouch.");
                }
                else if (_ours && drop < OffM)
                {
                    _ours = false;
                    _releasing = true;
                    _releaseUntil = System.Diagnostics.Stopwatch.GetTimestamp()
                                    + System.Diagnostics.Stopwatch.Frequency;
                    agent.SetCrouchMode(false);
                    if (agent.CrouchMode)
                        agent.EventControlFlags |= Agent.EventControlFlag.Stand;
                    VrLog.Info("TEST 326 crouch: head " + drop.ToString("F2") + " m down -> stand.");
                }
            }
            catch (Exception ex)
            {
                VrLog.Error("TEST 326: the physical crouch failed this tick.", ex);
            }
        }

        /// <summary>
        /// How far to raise the anchor this frame, given its height above the
        /// agent's feet. Zero unless our crouch is on or still blending back up.
        /// While standing, the height is remembered (eased) as the reference.
        /// </summary>
        internal static float Lift(Agent agent, float eyeAboveFeet)
        {
            if (agent == null || agent.HasMount)
                return 0f;

            // TEST 1001: seated, the anchor is the game's sitting eye and the
            // headset carries any real sit-down on top: give it back. Pinned while
            // the sit plays, latched once seated so the head moves freely again.
            if (Seated(agent))
            {
                float drop = Math.Max(0f, -VrCameraDriver.RoomOffset.z);
                if (_sitLift < 0f && agent.IsSitting())
                    _sitLift = drop;
                return Math.Min(0.9f, _sitLift < 0f ? drop : _sitLift);
            }
            _sitLift = -1f;

            if (!Enabled)
                return 0f;

            if (!_ours && _releasing)
            {
                float left = _standEye - eyeAboveFeet;
                if (left < 0.01f || System.Diagnostics.Stopwatch.GetTimestamp() > _releaseUntil)
                    _releasing = false;
            }

            if (!_ours && !_releasing)
            {
                if (!agent.CrouchMode)
                    _standEye = _standEye < 0f ? eyeAboveFeet : _standEye + (eyeAboveFeet - _standEye) * 0.05f;
                return 0f;
            }

            // Capped: a death or a knock-down is not a crouch to undo.
            return _standEye > 0f ? Math.Min(0.9f, Math.Max(0f, _standEye - eyeAboveFeet)) : 0f;
        }

        /// <summary>
        /// TEST 1000: how far the crouch KEY lowers an anchor no game crouch moves
        /// (the head-driven body's upright eye) - the game's own two eye heights,
        /// eased over the crouch animation, less what a real crouch already
        /// covers. Zero for a crouch this class started: the headset carries it.
        /// </summary>
        internal static float KeyDrop(Agent agent)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            float dt = _keyStamp == 0L ? 0f
                : Math.Min(0.1f, (float)((now - _keyStamp) / (double)System.Diagnostics.Stopwatch.Frequency));
            _keyStamp = now;

            float target = 0f;
            Monster monster = agent?.Monster;
            if (monster != null && agent.CrouchMode && !_ours && !_releasing && !agent.HasMount)
                target = Math.Max(0f, (monster.StandingEyeHeight - monster.CrouchEyeHeight) * agent.AgentScale
                                      - Math.Max(0f, -VrCameraDriver.RoomOffset.z));

            _keyDrop += (target - _keyDrop) * (1f - (float)Math.Exp(-dt / 0.12f));
            return _keyDrop;
        }

        /// <summary>TEST 1001: on a chair, bench, log or throne - the game's sit,
        /// which the head-driven body and the upright eye stand down for.</summary>
        internal static bool Seated(Agent agent)
        {
            UsableMissionObject point = agent != null && agent.IsUsingGameObject ? agent.CurrentlyUsedGameObject : null;
            if (point == null)
                return false;
            if (!ReferenceEquals(point, _seatPoint))
            {
                _seatPoint = point;
                _seatIsChair = IsChair(MachineOf(point));
            }
            return _seatIsChair || agent.IsSitting();
        }

        // SandBox.Objects.Usables.Chair by name: SandBox.dll is not referenced.
        private static bool IsChair(UsableMachine machine) => machine != null && machine.GetType().Name == "Chair";

        private static UsableMachine MachineOf(UsableMissionObject point)
        {
            WeakGameEntity e = point.GameEntity;
            while (e.IsValid && !e.HasScriptOfType<UsableMachine>())
                e = e.Parent;
            return e.IsValid ? e.GetFirstScriptOfType<UsableMachine>() : null;
        }

        /// <summary>The nearest free chair point within chair_reach_m, used the
        /// way the Use key does. One scan, on the sit-down edge only.</summary>
        private static bool TrySit(Agent agent)
        {
            Mission mission = Mission.Current;
            if (mission == null || ChairReachM <= 0f || !agent.IsAbleToUseMachine())
                return false;

            StandingPoint best = null;
            float bestSq = ChairReachM * ChairReachM;
            Vec2 at = agent.Position.AsVec2;
            foreach (MissionObject o in mission.ActiveMissionObjects)
            {
                if (!(o is UsableMachine machine) || !IsChair(machine))
                    continue;
                foreach (StandingPoint sp in machine.StandingPoints)
                {
                    if (sp == null || !agent.ObjectHasVacantPosition(sp) || sp.IsDisabledForAgent(agent))
                        continue;
                    float d = sp.GameEntity.GlobalPosition.AsVec2.DistanceSquared(at);
                    if (d < bestSq)
                    {
                        bestSq = d;
                        best = sp;
                    }
                }
            }

            if (best == null)
                return false;
            agent.HandleStartUsingAction(best, -1);
            return true;
        }

        internal static void Reset()
        {
            _ours = _releasing = _sitOurs = false;
            _standEye = _sitLift = -1f;
            _keyDrop = 0f;
            _keyStamp = 0L;
            _seatPoint = null;
        }
    }
}
