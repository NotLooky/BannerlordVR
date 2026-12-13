#ifndef BVR_PERF_OPTIONS_H
#define BVR_PERF_OPTIONS_H
#include "bvr_config.h"

#include <string.h>

namespace bvr {
// Read once after config loading. Switches require a restart. The legacy
// switch restores previous paths without replacing the DLL.
inline bool perf_legacy()
{
    static const bool value = config_bool("perf_legacy", false);
    return value;
}
inline bool perf_diagnostics()
{
    static const bool value = perf_legacy() || config_bool("perf_diagnostics", false);
    return value;
}
inline bool perf_shader_runs()
{
    static const bool value = !perf_legacy() && config_bool("perf_shader_runs", true);
    return value;
}
inline bool perf_lazy_sharpen()
{
    static const bool value = !perf_legacy() && config_bool("perf_lazy_sharpen", true);
    return value;
}
inline bool perf_direct_submit()
{
    static const bool value = !perf_legacy() && config_bool("perf_direct_submit", true);
    return value;
}

/* TEST 1330 (2026-11-15): the outside "render-thread perf test build" (built on
   the 0.3.0 source, tested by the owner 2026-11-15 01:17-01:38) ported to the
   dev build. All four switches default OFF here, so a cfg without them runs the
   dev build exactly as before. See stereo_shadow.h. */

/* isfinite() compiles to an out-of-line ucrtbase call (_fdclass); the constant
   buffer scan makes enough of them to show. These read the exponent bits. */
inline bool finite_fast(float v)
{
    unsigned int bits;
    memcpy(&bits, &v, sizeof(bits));
    return (bits & 0x7f800000u) != 0x7f800000u;
}
inline bool finite_fast(double v)
{
    unsigned long long bits;
    memcpy(&bits, &v, sizeof(bits));
    return (bits & 0x7ff0000000000000ull) != 0x7ff0000000000000ull;
}

/* The state shadow: detours on the immediate context's Set* methods keep a copy
   of the bindings. On its own it only tracks; the three below use it. */
inline bool perf_shadow()
{
    static const bool value = !perf_legacy() && config_bool("perf_shadow", false);
    return value;
}
/* Binds to a hull/domain/geometry stage with no shader are held back until
   something could notice (the engine binds every texture to VS, DS and PS). */
inline bool perf_lazy_stage()
{
    static const bool value = perf_shadow() && config_bool("perf_lazy_stage", false);
    return value;
}
/* A texture bind that sets slots to what they already hold is trimmed or dropped. */
inline bool perf_srv_dedup()
{
    static const bool value = perf_shadow() && config_bool("perf_srv_dedup", false);
    return value;
}
/* Alternating eye order (was "ping-pong", cfg perf_pingpong): after a duplicated
   draw the second eye stays bound and the next duplicated draw into the same
   targets draws its second eye first. Only with grouping (stereo_group_draws)
   OFF - it is the other answer to the same render-target switches. */
inline bool perf_pingpong()
{
    /* Also armed whenever grouping is configured: grouping runs only with quad views,
       so quad off hands the draws to the alternating eye order. */
    static const bool value = perf_shadow() && (config_bool("stereo_alternate_eyes", false) ||
                                                config_float("stereo_group_draws", 0.0f) > 0.0f);
    return value;
}
} // namespace bvr
#endif
