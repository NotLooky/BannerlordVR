using System;
using System.Diagnostics;
using TaleWorlds.Engine;
using TaleWorlds.Library;
using TaleWorlds.MountAndBlade;

namespace BannerlordVR.VR
{
    /// <summary>
    /// TEST 1460: the deck under the player. War Sails ships are dynamic physics
    /// bodies that carry the agents standing on them (AgentNavalComponent finds the
    /// ship the same way: Agent.GetSteppedEntity().Root). Anything we hold still in
    /// the WORLD is left behind by a rocking deck: the 17:14 naval log stood still
    /// with the knees moving 88 mm a frame (land 1.3 mm) and 19 re-steps in 5 s,
    /// because TEST 354's planted feet stayed where the deck had been. Carry moves
    /// such a frame with the deck. A static root (a wall, a cart) never moves, so
    /// land is untouched. Updated once a frame from AfterMissionTick. deck_follow = 0
    /// turns it off.
    ///
    /// TEST 1460b (18:00 run): the carry lands before UpdateCamera (measured 0.0000 m
    /// after it), so FinishView alone puts the view on the deck exactly; the
    /// view-to-body residual went from up to 0.17 m RMS to 0.000.
    /// </summary>
    internal static class VrPlatform
    {
        private static readonly bool On = VrConfig.Bool("deck_follow", true);
        private const float MovingHoldS = 0.5f;

        private static UIntPtr _root;
        private static MatrixFrame _prev, _now;
        private static bool _moved;
        private static long _movedAt;

        /// <summary>The player stood on a deck that moved in the last half second
        /// (physics steps can skip a frame, so not just this one).</summary>
        public static bool OnMovingDeck =>
            _movedAt != 0L && Stopwatch.GetTimestamp() - _movedAt < (long)(MovingHoldS * Stopwatch.Frequency);

        /// <summary>Counts Update calls, so a consumer carries once per deck move.</summary>
        public static int Frame { get; private set; }

        public static void Update(Agent agent)
        {
            Frame++;
            _moved = false;
            UIntPtr root = UIntPtr.Zero;
            WeakGameEntity e = WeakGameEntity.Invalid;
            if (On && agent != null && agent.IsActive() && !agent.HasMount)
            {
                WeakGameEntity stepped = agent.GetSteppedEntity();
                if (stepped.IsValid)
                    e = stepped.Root;
                if (e.IsValid)
                {
                    root = e.Pointer;
                    _prev = _now;
                    _now = e.GetGlobalFrame();
                    if (root == _root)
                    {
                        Vec3 p = agent.Position;
                        Vec3 carried = _now.TransformToParent(_prev.TransformToLocalNonOrthogonal(p));
                        _moved = (carried - p).LengthSquared > 1e-8f;    // 0.1 mm
                        if (_moved)
                            _movedAt = Stopwatch.GetTimestamp();
                    }
                }
            }
            if (root != _root)
            {
                _movedAt = 0L;
                VrLog.Info(root == UIntPtr.Zero
                    ? "TEST 1460 deck: standing on no entity (ground or terrain)."
                    : "TEST 1460 deck: standing on an entity whose root is '" + e.Name + "'.");
            }
            _root = root;
        }

        /// <summary>The deck's frame at the last Update (a frame old by UpdateCamera:
        /// a few mm of heave), false when standing on no entity.</summary>
        public static bool TryDeckFrame(out MatrixFrame frame)
        {
            frame = _now;
            return _root != UIntPtr.Zero;
        }

        /// <summary>A world frame moved as the deck moved since last frame.</summary>
        public static MatrixFrame Carry(MatrixFrame world) =>
            _moved ? _now.TransformToParent(_prev.TransformToLocalNonOrthogonal(world)) : world;
    }
}
