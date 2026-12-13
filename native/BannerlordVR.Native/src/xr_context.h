/* =============================================================================
 * OpenXR session lifetime and frame loop.
 *
 * Threading contract, which everything here depends on:
 *   - xr_create_instance() runs on the managed thread (SubModule load).
 *   - EVERYTHING else runs on the render thread, inside the Present hook.
 *     Session creation is deferred there too, because the engine's D3D11 device
 *     only becomes known on the first Present. That also means no OpenXR call is
 *     ever made from two threads, so no locking is needed around the runtime.
 *   - Poses cross back to the managed thread through a seqlock-free double
 *     buffer (single writer, single reader, atomic index swap).
 * ========================================================================== */
#ifndef BVR_XR_CONTEXT_H
#define BVR_XR_CONTEXT_H

#include "bvr_api.h"

#include <d3d11.h>
#include <dxgi.h>
#include <stdint.h>

namespace bvr {

/* Managed thread. Creates XrInstance + queries the system.
   Returns BVR_OK, BVR_NO_RUNTIME (nothing registered / no D3D11 support) or
   BVR_NO_HEADSET (runtime is there, HMD is not). */
int32_t xr_create_instance();

/* Managed thread. Marks the session as wanted; the render thread creates it on
   the next Present, once the device is available. */
int32_t xr_request_session();

/* Render thread. Drives the whole per-frame cycle. Never throws. */
void xr_tick(IDXGISwapChain* swapChain, ID3D11Device* device, ID3D11DeviceContext* context);

/* Whether a VR mission is rendering. False puts the headset on the flat screen
   layer instead - the main menu, the campaign map, loading, and every menu that
   is not a mission. See flat_screen_submit(). */
int32_t xr_set_mission_active(int32_t active);

/* What xr_set_mission_active last set. Any thread. */
bool xr_mission_active();

/* --- the live resolution rescale ------------------------------------------
 *
 * Rebuilds the eye swapchains at a new render scale without restarting the
 * game. A handshake rather than a call, because the eye TEXTURES belong to the
 * engine and only the managed half can release and re-ask for them; see the
 * long note above rescale_step in xr_context.cpp.
 *
 * Stages: 0 idle, 1 draining the frames in flight, 2 let go of the old pair and
 * re-sized - managed is re-capturing, 3 rebuilding the swapchains, 4 failed.
 *
 * THE SWAPCHAINS SURVIVE STAGE 2, which is what makes failure survivable. They
 * are still sized for the pair managed just released, so a managed half that
 * cannot get new textures calls abort(previousScale) and re-allocates at the old
 * size, landing back on something that works. Only when managed reports success
 * does swap() destroy anything that currently functions. */
int32_t xr_request_rescale(float scale);
int32_t xr_rescale_swap();
int32_t xr_rescale_abort(float previousScale);
int32_t xr_rescale_stage();
int32_t xr_rescale_finish();

/* Whether a menu should be composited OVER the world rather than replacing it.
   The tactics wheel and anything else meant to be used mid-fight. */
int32_t xr_set_ui_overlay(int32_t active);
int32_t xr_set_ui_projection(int32_t eye, float px, float py, float pz,
                             float qx, float qy, float qz, float qw);

/* TEST 377e: the wrist panels' width in metres, live, from the VR panel. */
void wrist_hud_set_width(float metres);

/* TEST 527: the campaign map palette's width (placement mode 3), live. */
void map_hand_ui_set_width(float metres);

/* TEST 531: the map bar's own render target is live (see bvr_set_hand_source),
   and what the content check has seen of it. */
int32_t xr_set_hand_source(int32_t live);
int32_t xr_hand_source_state();

/* TEST 377: where the wrist HUDs' widgets are in the interface. */
int32_t xr_set_wrist_regions(const BvrWristRegions* regions);
int32_t xr_set_ui_split(const BvrUiSplit* split);

/* TEST 620: vp_publish, game thread - a camera publication follows the newest
   interface layout in the same frame (the OnFrameTick postfix, after the views
   ticked) and names it to the late latch. */
void xr_note_vp_published(const float eyeCameraPos[3]);
int32_t xr_set_wrist_pose(int32_t hand, int32_t valid, float px, float py, float pz,
                          float qx, float qy, float qz, float qw);

/* TEST 378: the laser pointer and the pinned menu. TEST 379: runtime eye lag. */
int32_t xr_set_laser(int32_t enabled, int32_t hand, int32_t beamToUi, int32_t click,
                     float groundDistance);
int32_t xr_get_laser(BvrLaser* out);
int32_t xr_get_laser_ray(int32_t hand, BvrVec3* origin, BvrVec3* dir);
int32_t xr_set_ui_pin(int32_t pinned);
int32_t xr_set_ui_eye_lag(int32_t lag);
float xr_get_periods_per_frame();

/* Whether a mission exists, as distinct from whether the stereo path is live.
   Drives the window mirror and the backbuffer clear. */
int32_t xr_set_in_mission(int32_t active);
int32_t xr_set_flat_game(int32_t active);

/* Size and distance of the keyed interface layer, in metres. */
int32_t xr_set_ui_geometry(float width, float distance);

/* TEST 299: whether the interface is coming from our own dense render target
   (1) or from the game's backbuffer (0). Raised by C# only while the Gauntlet
   views are swapped onto it. */
int32_t xr_set_ui_source(int32_t fromTarget);

/* Size and distance of the flat screen, in metres. */
int32_t xr_set_screen_geometry(float width, float distance);

/* Forgets where the flat screen was pinned, so the next frame that shows it
   places it in front of the head again. Wired to recentre. */
int32_t xr_repin_flat_screen();

/* TEST 710: the same, but only if the head is turned more than `degrees` away. */
int32_t xr_repin_flat_screen_if_turned(float degrees);

/* fov_true_vertical, live from the VR panel. */
void xr_set_fov_true_vertical(bool on);

/* TEST 770: fov crop tangent multipliers (0.5-1.0), live from the VR panel.
   The eye targets follow at the next rescale. */
void xr_set_fov_crop(float left, float right, float up, float down, bool outerOnly);   /* TEST 785: per edge */

bool    xr_recommended_size(uint32_t* width, uint32_t* height);

/* TEST 1266: quad views outer resolution (fraction of the eye), taken at the next
   rescale; xr_quad_running = quad views 2 was on at launch. */
void    xr_set_quad_scale(float scale);
bool    xr_quad_running();
float   xr_quad_outer_scale();   /* TEST 1290 */
bool    xr_depth_layer_ready();  /* TEST 1502: crash lines */
/* TEST 1284: quad views on/off without a restart. True = taken by the next
   rescale (the caller requests it); false = no session, applied now. */
bool    xr_set_quad_on(bool on);

/* TEST 1300: Monitor View - eye 0 left / 1 right, aspect 0 16:9 / 1 square,
   zoom >= 1, smooth = follow time constant in s (0 locked), screens = menu screens
   as in VR (1) or flat (0, TEST 1304). Live. fromPanel marks the change for
   managed to save; poll returns true once per such change. */
void    xr_get_monitor_view(int32_t* eye, int32_t* aspect, float* zoom, float* smooth, int32_t* screens);
void    xr_set_monitor_view(int32_t eye, int32_t aspect, float zoom, float smooth, int32_t screens,
                            bool fromPanel);
bool    xr_poll_monitor_view(int32_t* eye, int32_t* aspect, float* zoom, float* smooth, int32_t* screens);

/* The per-eye size a render scale and fov crop would build, by the rebuild's
   own rule - for the VR panel's readout. False before the first enumeration. */
bool    xr_eye_size_at(float scale, float left, float right, float up, float down, uint32_t* width, uint32_t* height);

int32_t xr_session_state();
int32_t xr_reference_space_changes();
bool    xr_instance_ready();

/* Managed thread. Names the eye the engine is about to render, for AFR.
   -1 leaves AFR mode. */
int32_t xr_set_afr_eye(int32_t eye);

/* 1 when the eye index last published was actually consumed by a scene capture,
   0 when it was not. See XrState::afrEyeUsed. */
int32_t xr_afr_eye_consumed();

/* The eye the engine should draw next, owned by the capture path so it cannot
   drift from the frames actually captured. */
int32_t xr_next_afr_eye();

/* Hold the sequence on one eye (>= 0) or release it back to the capture path
   (-1). Used by dr_pin_source_eye. */
int32_t xr_pin_afr_eye(int32_t eye);

/* Which eye the engine is drawing right now, or -1. Read by the NGX hook to
   decide which of the two DLSS features an evaluation belongs to. */
int32_t xr_current_afr_eye();

/* The yaw of the anchor the eye frames are built on - the rotation the OpenXR
   runtime cannot see. Feeds the AFR turn correction; see turn_corrected_pose. */
int32_t xr_set_body_yaw(float yawRadians);

/* Where the anchor - the game camera - is this frame, in the same space the eye
   poses are submitted in. Pairs with the yaw above: that one corrects a held eye
   for the game camera TURNING between the two eyes of an AFR pair, this one for
   it MOVING, which on a horse is much the larger error. See
   move_corrected_pose. */
int32_t xr_set_body_position(float x, float y, float z);

/* Where the camera is NOW, as opposed to where the frame was drawn from. With
   the pair camera latched the two differ, and only their difference can smooth a
   45 Hz camera back to display rate. See XrState::targetYaw. */
int32_t xr_set_body_target(float yawRadians, float x, float y, float z);

/* The poses the frame was actually RENDERED from. See XrState::usedPose. */
int32_t xr_set_used_views(const BvrEyeView* views, int64_t displayTime);

/* Which simulation tick the world is on. Lets the AFR capture path hold a
   fresh eye back until its partner comes from the same tick; negative
   disables the pairing entirely. See afr_capture. */
int32_t xr_set_sim_generation(int32_t generation);

/* Selects DR and hands it the stereo geometry the warp needs. Lengths are in
   game world units. See depth_reproject.h. */
int32_t xr_set_depth_reproject(int32_t mode, float focalPx, float baseline,
                   float zNear, float zFar);

/* Managed thread. Latest poses published by the render thread. */
bool xr_get_predicted_views(BvrEyeView* outViews, int64_t* outDisplayTime);

/* LATE LATCH (TEST 168). Any thread, no OpenXR call.
 *
   xr_get_used_views: the stage poses managed last reported rendering with
   (XrState::usedPose), orientation and position only. False until one exists.
 *
   xr_set_latched_orientation: the engine is about to build this eye's frame
   from THIS stage orientation instead of the used one - the late latch wrote it
   into the camera. afr_capture labels the next capture of that eye with it, so
   the compositor is told the pose the pixels were really drawn from.
 *
   xr_latched_captures: how many captures carried a latched orientation. */
bool     xr_get_used_views(BvrEyeView* outViews);
void     xr_set_latched_orientation(uint32_t eye, const BvrQuat& orientation);
uint64_t xr_latched_captures();

/* Begins the OpenXR frame BEFORE the engine renders it: waits on the
   compositor, begins the frame, locates the views for the display time of the
   frame about to be drawn, and publishes that pose. Called from the game thread
   at the top of the camera build. False when the session is not running, a
   frame is already in flight, or pre_render_frame is off - in which case the
   Present hook does Wait/Begin/Locate itself, as it always did. */
bool xr_prepare_render_frame();

void xr_shutdown();

} // namespace bvr

#endif /* BVR_XR_CONTEXT_H */
