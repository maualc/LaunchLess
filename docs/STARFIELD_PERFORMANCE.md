# Console starfield rendering

The black-stars background has a separate texture-based rendering path. Its 238
particles, 48-second motion cycle, twinkle and two meteors remain. The shared
frame cap remains 40 fps (actual updates also depend on display refresh).

The previous path recorded hundreds of translucent vector primitives every frame,
including radial glows, star flares and full-screen gradients. The new path bakes
the dark backdrop once at 1280 × 720 and uses small frozen textures for dots,
halos and flares. Their 256 opacity levels are premultiplied into the pixels,
avoiding per-star opacity groups. Shared sprite pixel storage is about 2.25 MiB;
the backdrop uses another 3.52 MiB per background instance. The fixed vignette is
baked into the backdrop and applied analytically to particle and meteor brightness.
The very faint atmospheric glow is now stationary. Wave rendering is unchanged.

## Local checks on 3 November 2026

Release compilation passed with zero warnings and errors. An isolated WPF probe
in ignored `artifacts/starfield-optimization` compared the previous source at HEAD
with the modified implementation at 1920 × 1080:

| Warm operation | Before | After |
| --- | ---: | ---: |
| Record drawing commands, mean of 400 frames | 0.096 ms | 0.061 ms |
| Managed allocation per recorded frame | 48,436 B | 29,096 B |
| Software rasterization, mean of 3 frames | 2,334.38 ms | 39.80 ms |

Software rasterization is an offscreen diagnostic, **not a GPU utilization
measurement** or an estimate of interactive frame rate. Texture initialization is
excluded from these warm measurements and happens once on first use.

Both implementations produced pixel-identical frames at 0 and 48 seconds and
different frames at 0 and 12 seconds. Before/after PNGs at 12 seconds were visually
inspected; meteor frames were also generated. The new path has small differences
in flare shape and rasterized particle edges. Actual GPU utilization must still be
measured in the running app on the user's display and GPU.
