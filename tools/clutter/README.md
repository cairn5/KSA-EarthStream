# tools/clutter: clutter density masks

Bakes one RG8 mask per imagery layer (format.md §3b, research 05) that the mod uses to thin the game's
stock trees, shrubs and grass where the photo covers the ground. Everything is local: raw sources from
`D:\KSAData\raw` (found through the baker's `tools\baker\config\layers.toml`) and the layer's own baked
pages for the coverage.

```powershell
# Bake every layer in config\clutter.toml into every pyramid listed there (D:\KSAData\pyramid, pyramid_blend)
D:\KSAData\venv\Scripts\python.exe tools\clutter\clutter.py bake
D:\KSAData\venv\Scripts\python.exe tools\clutter\clutter.py bake --layers gulf_landsat202507 --pyramid D:\KSAData\pyramid

# Map NAIP's NDVI onto NOAA's scale (quantile match over the overlap); copy gain/offset into config\clutter.toml
D:\KSAData\venv\Scripts\python.exe tools\clutter\clutter.py calibrate --layer starbase_naip2024 --reference starbase_noaa2022

# Previews in D:\KSAData\previews\clutter: imagery | density (red) with partial coverage (blue) | keep for
# the Grass-like (0.15..0.45) and Tree-like (0.6..0.9) thresholds (white = stock clutter kept)
D:\KSAData\venv\Scripts\python.exe tools\clutter\clutter.py preview --max-side 900

D:\KSAData\venv\Scripts\python.exe -m pytest -q tools\clutter\tests
```

How a texel's density is made:
1. Each source file is read once at full resolution in strips; every pixel gets `veg = smoothstep(lo, hi,
   gain·index + offset)` and a validity bit; k×k blocks are averaged into an intermediate raster
   (cached as .npz under `D:\KSAData\work\clutter`).
2. Each mask texel takes 3×3 sample points, mapped exactly to each source's pixel grid every 8 texels
   (bilinear between), and taps the intermediate rasters bilinearly; sources are composited "over".
3. R = vegetated fraction, G = albedo alpha at the mask level × source coverage.

Sizes with the defaults: Starbase NOAA and NAIP at L14 (~2.8 m texels, 1-2.3 MB each deflated),
Gulf Landsat at L7 (~350 m texels, ~5 MB). Baking all three into both pyramids takes about 8 minutes
the first time (mostly reading the 72 Landsat tiles); a Landsat-only re-bake of both pyramids took
about 6.5 minutes on 2026-12-13 even with the cache.

Per-layer strength (`strength` in config\clutter.toml, written to clutter.json; mod.toml
`clutterLayerStrength` overrides it): under full coverage the mod keeps `1 - s·(1 - cap·smoothstep(lo,
hi, R))` of the stock clutter. The aerials use s = 1. Gulf Landsat uses s = 0.4, because at s = 1 the
shipped Tree policy kept only ~7 % of the trees over the whole 800 km footprint (mean R 0.36 where
coverage > 0.9). Measured with s = 0.4 (ShaderCheck selftest prints it): trees keep 0.63 and grass 0.78
on average under Landsat. Under NOAA and NAIP at s = 1, trees keep 0.06 and grass 0.25-0.28.
The previews' last two panels show the mod's actual keep for the Grass and Tree policies at the
layer's strength.

**Two-tier density and the Starbase window (2026-12-13, after the 08:30 in-game runs).** The stock "Tree"
ecotype is pine forest; around Starbase the real ground is tidal flat, lagoon, grass and thornscrub.
- `green_cap` (NOAA, NAIP and the window: 0.6) makes R two-tier: `min(green, cap) + (1 - cap)·tall`. Green
  ground without tall vegetation tops out at R = 0.6, so Grass and Shrub keep their full density (their
  policies saturate by 0.45 / 0.6), SmallTree keeps at most 13 % and Tree about 1 % (it was 30 % on green
  lomas). The aerials have no "tall" index, so under them only the cap applies.
- `[[layers.gulf_landsat202507.windows]]` "starbase" is a second Landsat mask at L10 (~44 m) over the Rio
  Grande delta coast (25.84-26.45 N, 97.75-97.02 W), strength 1, read by the mod before the L7 regional mask
  (finer level first). Its "tall" tier is the "woody" index (GRNDI 0.02-0.06 times darkness on (R + G) / 2
  reflectance 0.055-0.08: closed canopy such as the resaca woods). Its coverage is the box feathered over
  4 km inside its edge, so the regional mask (strength 0.4) takes over smoothly outside; and with
  `water = "bare"` Landsat nodata (sea, Laguna Madre, Bahia Grande) counts as covered bare ground, which
  also clears the stock clutter from the 3-5 km of KSA land east of the real beach (datum A).
- Each window's strength is written into its `masks` entry in clutter.json (format.md §3b); mod.toml
  `clutterLayerStrength` still overrides every mask of a layer.

