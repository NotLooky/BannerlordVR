/* =============================================================================
 * finger_skin - TEST 870: finger joints the skeleton does not have, on the GPU.
 *
 * The player skeleton has 28 bones and no finger bones, so the finger hands were
 * pre-built mesh copies on a grid (thumb x index x middle+ring+pinky together):
 * no finger could bend on its own, and every pose stepped between keys.
 *
 * The engine skins every character in one compute shader (Shaders/Sources/
 * gpuskinning.rs) into global_skinned_position_buffer, which every vertex shader
 * reads - both eyes and the shadows. Right after each of its dispatches, with its
 * bindings still bound, our own shader runs over the same batch: a group whose
 * entry is OUR hand mesh (its vertex count, and three marker vertices nudged 3 mm
 * in our copy only - other soldiers wear the same gloves) re-skins those vertices
 * after bending them in bind space by 15 joints a hand:
 *     bind' = bind (1 - sum w) + sum_k w_k T_k bind
 * T_k from managed every frame (2 sides x 5 digits x 3 joints, row-major 3x4).
 * ========================================================================== */
#ifndef BVR_FINGER_SKIN_H
#define BVR_FINGER_SKIN_H

#include <d3d11.h>
#include <stdint.h>

namespace bvr {

using PFN_FingerDispatch = void (STDMETHODCALLTYPE*)(ID3D11DeviceContext*, UINT, UINT, UINT);

constexpr int kFingerPieces = 8;
constexpr int kFingerJoints = 240;  /* 8 pieces x 2 sides x 5 digits x 3 joints */

/* One hand mesh's rig: 8 floats a vertex (bind xyz, joint or -1,
   weights of the digit's three bones xyz, 0); joint indexes the pose
   (piece*10 + side*5 + digit). vertexCount 0 clears the piece. */
void finger_skin_set_piece(int index, int vertexCount, const float* rig, const int32_t* markIdx, const float* mark);
void finger_skin_clear();

/* TEST 910: starts the shader compile on its own thread (from bvr_init). */
void finger_skin_precompile();

/* 240 x 12 floats (piece, side, digit, joint); stale after 0.5 s (nothing is bent then). */
void finger_skin_pose(const float* joints);

/* Groups that matched each piece, cumulative (read back a frame or more late),
   and how many skinning dispatches were seen at all. */
int32_t finger_skin_hits(int32_t* perPiece, int32_t n);

/* After every Dispatch: re-skins our hands when this was the engine's skinning. */
void finger_skin_after_dispatch(ID3D11DeviceContext* c, UINT x, UINT y, UINT z, PFN_FingerDispatch raw);

} // namespace bvr

#endif
