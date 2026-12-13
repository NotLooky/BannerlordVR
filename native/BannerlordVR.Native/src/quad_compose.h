/* quad_compose - quad views 2.2 (TEST 1263): a focus view's finished image drawn
   into its box on the eye's staged image, feathered at the edge.

   The focus view is the eye's camera zoomed so the box fills its frame
   (stereo_view_zoom), so it is the same scene at k times the pixel density -
   drawn back into the box, it replaces those pixels with sharper ones. */
#ifndef BVR_QUAD_COMPOSE_H
#define BVR_QUAD_COMPOSE_H

#include <d3d11.h>

namespace bvr {

/* view = 2 (the engine's eye) or 3 (the other eye); source = the engine's eye
   texture, whose twin in that view holds the focus image; dst = the eye's staged
   image. Does nothing when quad views are off or the view has no image yet. */
void quad_compose(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* source,
                  ID3D11Texture2D* dst, int view);

/* TEST 1264 (quad_views = 2): src drawn over the whole of dst, bilinear - the
   half-size eye image up to the headset's size. A plain copy when they match. */
void quad_stretch(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* src,
                  ID3D11Texture2D* dst);

/* TEST 1267: focus view `view`'s target dst filled with the part of its parent
   eye's target parent that the view covers (the parent image drawn over
   NDC k*[-1,1]+o, clipped) - the sun shafts, which a zoomed view cannot make. */
void quad_crop_parent(ID3D11DeviceContext* ctx, ID3D11RenderTargetView* dst,
                      ID3D11RenderTargetView* parent, int view);

/* TEST 1320: focus view `view`'s AO (dst, bound as CS u0) from its eye's finished
   AO texture parentAo, depth-aware; the engine's camera block must be on CS b0.
   quad_ao_ready compiles the pass (false: it cannot run - keep the engine's AO). */
bool quad_ao_ready(ID3D11Device* dev);
void quad_ao_resample(ID3D11DeviceContext* ctx, ID3D11UnorderedAccessView* dst, ID3D11Resource* parentAo,
                      ID3D11ShaderResourceView* parentZ, ID3D11ShaderResourceView* boxZ,
                      float kx, float ky, float ex, float ey, int view);

/* TEST 1370: when this frame did not render the other eye's outer (three
   renders), dst = the engine eye's finished image src warped into the other
   eye with view 0's depth, stretched to dst's size. False: nothing drawn -
   the other eye's outer was rendered, use it. */
bool quad_warp(ID3D11Device* dev, ID3D11DeviceContext* ctx, ID3D11Texture2D* src, ID3D11Texture2D* dst);

void quad_compose_release();

} // namespace bvr

#endif
