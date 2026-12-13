/* =============================================================================
 * cascade_cache - TEST 1480: the far sun-shadow cascades are drawn every Nth
 *                 frame and reused in between.
 *
 * WHY
 * ---
 * The shadow cascades are the largest pool of draw calls in a frame - 77% of
 * the engine's draws in a town (frame map 20261110_171755), 50% in a battle
 * (20261020_001424) - and native stereo never touched them because they are
 * shared by both eyes. Every one is a draw call on the render thread.
 *
 * WHY IT IS EXACT
 * ---------------
 * The engine is a plain cascaded shadow map (Shaders/Sources shadow_functions.rsh):
 * per_framef g_dynamic_sun_view_proj_arr[4] at +368 holds each cascade's light
 * view-projection times the texture bias, and lighting samples slice i with
 * arr[i], picking the first cascade whose matrix covers the point. Measured on
 * three captures: arr is bit-identical in every per_framef upload of a frame,
 * and each cascade pass's own light matrix (+240) times the bias IS arr[i].
 * So a slice drawn last frame is sampled correctly this frame as long as this
 * frame's uploads carry last frame's arr[i]. Only casters that MOVED are a
 * frame late, and only in the reused cascades (mission c2 ~110 m, c3 ~500 m
 * wide; c0/c1, 16 m / 40 m around the player, are never reused by default).
 *
 * A clear or draw is dropped only when the cascade is planned for reuse, the
 * last per_framef upload of the player's scene set up THAT cascade's pass (its
 * light matrix matches), and the texture was drawn by a cascade pass before.
 * Anything else - another scene, a new shadow texture, a camera jump, camera-
 * relative uploads (War Sails), the matrices changing mid-frame - draws fresh.
 *
 * cascade_cache = 0 turns it off; cascade_cache_from (2) is the first cascade
 * reused; cascade_cache_every (2) redraws each one every Nth frame, staggered;
 * cascade_cache_ab_seconds (0) alternates on/off for measuring.
 * ========================================================================== */
#ifndef BVR_CASCADE_CACHE_H
#define BVR_CASCADE_CACHE_H

#include <d3d11.h>
#include <stdint.h>

namespace bvr {

/* OMSetRenderTargets(+UAVs) from the engine (not our own twin binds). */
void cascade_cache_note_om(ID3D11DeviceContext* c, UINT numRtv,
                           ID3D11RenderTargetView* const* rtvs, ID3D11DepthStencilView* dsv);

/* True = drop this draw / this depth clear. */
bool cascade_cache_skip_draw(ID3D11DeviceContext* c);
bool cascade_cache_skip_clear(ID3D11DeviceContext* c, ID3D11DepthStencilView* dsv);

/* A constant buffer's mapped bytes at Unmap, before anything copies them for
   the other eye. Writes the reused cascades' matrices into per_framef. */
void cascade_cache_on_upload(uint8_t* data, uint32_t bytes);
const char* cascade_cache_state();   /* TEST 1502: crash lines; plain reads */

/* Every Present, on the render thread, after stereo_frame_boundary. */
void cascade_cache_frame_boundary();

} // namespace bvr

#endif /* BVR_CASCADE_CACHE_H */
