/* =============================================================================
 * UI KEYING - the game's interface, over the stereo world, with the background
 * taken out.
 *
 * THE PROBLEM IT SOLVES
 *
 * Bannerlord draws its interface into its own swapchain, and the stereo path
 * never touches that image, so inside a mission none of the interface reached
 * the headset. Showing the whole image instead of the world reads the menu but
 * loses the battle, which is wrong for anything you are meant to use WHILE
 * playing - the tactics wheel above all, which exists to be used mid-fight and
 * is meaningless without the field behind it.
 *
 * What makes keying viable here is a quirk of how AFR gets the world in the
 * first place. VrAfrRenderer points the engine's own scene view at our eye
 * texture, so the game's swapchain during a mission holds the interface drawn
 * over NOTHING - no terrain, no soldiers, no sky. The background is not a busy
 * scene that a colour key would eat holes in; it is flat dark. That makes the
 * separation between "interface" and "not interface" close to exact, which is
 * the one condition under which keying is honest rather than a guess.
 *
 * So: read the game's image, keep the pixels that are lit, make the rest
 * transparent, and hand the result to the compositor as a quad it can blend
 * over the projection layer.
 * ========================================================================== */
#ifndef BVR_UI_KEY_H
#define BVR_UI_KEY_H

#include <d3d11.h>
#include <stdint.h>

namespace bvr {

/* Copies `src` into `dst` with alpha derived from brightness: dark stays
 * transparent, lit stays opaque, with a short ramp between so edges and
 * antialiased text do not crawl.
 *
 * `dst` must be the same size as `src` and carry a UAV-capable typeless format.
 * Returns false if anything was missing, in which case the caller should submit
 * no overlay rather than an unkeyed one - an unkeyed overlay is an opaque
 * rectangle across the middle of the world, which is worse than none.
 */
bool ui_key_apply(ID3D11Device* device, ID3D11DeviceContext* context,
                  ID3D11Texture2D* src, ID3D11Texture2D* dst,
                  const float (*punch)[4] = nullptr, int punchCount = 0);

/* TEST 377: crops up to four rectangles of `src` (source pixels, x y w h), keys
 * them like the head panel, stacks them top-down into `dst` (a wrist texture)
 * and multiplies alpha by `fade`. The stack is scaled to fill `dst`, at most
 * `maxScale` times. `hand` picks a cached UAV per wrist texture. */
bool ui_wrist_blit(ID3D11Device* device, ID3D11DeviceContext* context,
                   ID3D11Texture2D* src, ID3D11Texture2D* dst, int hand,
                   const float (*rects)[4], int count, float fade, float maxScale,
                   float pixelAspect = 1.0f);

/* Builds the monitor image (TEST 1300, Monitor View): the eye the headset is
 * showing, seen through the window's own camera, with the interface on top.
 *
 * WHY THE MONITOR NEEDS REBUILDING AT ALL
 *
 * Because AFR took its picture away. VrAfrRenderer points the engine's own
 * scene view at our eye texture, so the game stops drawing the world into its
 * own swapchain and only the interface lands there. So the window is assembled
 * rather than captured: `eye` is the image the headset is being handed, `ui` the
 * keyed interface, `quads` the textures of the quads in p (null = not drawn):
 * every quad the headset shows this frame, and `dst` receives the composite at the window's size.
 *
 * The window camera is described in tangent space, so the eye's non-square
 * pixels come out with the right shape. All vectors are OpenXR stage space.
 * eyeTan all 0 = no world behind the quads (a menu frame: the headset shows the
 * screen on black).
 */
/* A quad in the room the window ray can hit: centre, right / width, up /
   height, normal (n[3]: 0 off, 1 blended, 2 opaque), and the sub-rect of its texture. */
struct MonitorQuad
{
    float c[4], x[4], y[4], n[4], uv[4];
};

struct MonitorViewParams
{
    float rect[4];               /* the picture in the window, px x y w h */
    float tan[4];                /* window camera tangents l r u d */
    float eyeTan[4];             /* eye image tangents l r u d */
    float m[3][4];               /* window ray -> eye frame, rows */
    float ax[3][4];              /* window camera axes in the room */
    float eyePos[4];
    MonitorQuad quad[8];         /* the headset's quads, bottom to top (TEST 1303) */
    float uiDst[4];              /* flat interface in the window, px; w 0 = none */
    float uiUv[4];               /* its sub-rect u0 v0 du dv */
};

bool ui_mirror_compose(ID3D11Device* device, ID3D11DeviceContext* context,
                       ID3D11Texture2D* eye, ID3D11Texture2D* ui, ID3D11Texture2D* const quads[8],
                       ID3D11Texture2D* dst, const MonitorViewParams& p);

/* TEST 535: the menu screen drawn into one eye image. `src` is the menu image
 * (sampled raw), `dst` an eye-sized texture with a UAV-able format; every pixel
 * casts its ray from the eye at the screen's rectangle in the room. All vectors
 * are OpenXR stage space; size is filled in from `dst`. */
struct FlatEyeParams
{
    float eyePos[4];
    float axX[4], axY[4], axZ[4];
    float tan[4];                    /* left, right, up, down */
    float qc[4], qx[4], qy[4], qn[4];
    float size[4];
    float uv[4];                     /* TEST 635: src sub-rect (u0, v0, du, dv); 0 = whole */
};

bool ui_flat_to_eye(ID3D11Device* device, ID3D11DeviceContext* context,
                    ID3D11Texture2D* src, ID3D11Texture2D* dst, int eye, FlatEyeParams p);

/* TEST 635: the world labels' quad drawn OVER an eye image instead of beside
 * it. `ui` (mipped, premultiplied alpha) is sampled through p.uv where each
 * pixel's ray meets the quad; `base` is the eye image, `dst` receives
 * base * (1 - a) + ui. `regenMips` rebuilds ui's mips first. */
bool ui_labels_to_eye(ID3D11Device* device, ID3D11DeviceContext* context, ID3D11Texture2D* ui,
                      bool regenMips, ID3D11Texture2D* base, ID3D11Texture2D* dst, int eye,
                      FlatEyeParams p);

/* Frees the shader and cached views. Safe to call twice. */
void ui_key_release();

} // namespace bvr

#endif /* BVR_UI_KEY_H */
