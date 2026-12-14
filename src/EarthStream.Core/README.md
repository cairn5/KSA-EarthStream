# EarthStream.Core

The pure part of the virtual texture: cube-face addressing, pack reading, page selection, residency, the IO
workers and the indirection (page-table) encoding. It has no game types and no NuGet dependencies, so it builds
and tests offline. The mod wraps it with the Vulkan uploads and the shader splice.

On-disk formats and conventions are in `docs/format.md`, which wins any disagreement. This file documents the
runtime side.

Tests: `dotnet run --project tests/EarthStream.Core.Tests` (optionally `-- <name filter>`). The output is one
`PASS`/`FAIL` line per test, and the exit code is 0 only if every test passed.

## Map of the code

| Area | Types | Thread |
|---|---|---|
| Addressing | `CubeMap`, `PageKey`, `PageGeometry`, `PageLayout`, `Vec3d` | any (pure) |
| Packs | `LayerInfo`, `PackFormat`, `PackFile`, `PackLayer`, `LayerStack`, `PackWriter` | any (thread-safe readers) |
| IO workers | `IPageSource`, `PageLoader`, `LoadedPage`, `PagePriority` | `PageLoader` is thread-safe |
| Selection | `PageSelector`, `CameraView`, `ExternalRequest`, `SelectionSettings`, `WantedSet` | main |
| Residency | `ResidencyManager`, `PagePool`, `FrameUpdate` | main |
| Indirection | `PageTableEntry`, `PageTableWindow`, `PageTableBuilder`, `PageTableUpdater` | main |
| Heights (design 09, format.md §3c) | `HeightCodec`, `HeightSampling`, `HeightLayerSet`, `HeightPageStore`, `HeightField`, `ClipmapLayout`, `ClipmapWindows`, `ClipmapComposer`, `HeightLevelMath`, `DryLandRule` | `HeightField` any; `ClipmapComposer` one worker (or main with `pinnedOnly`); the rest pure |

## Addressing (format.md §1-2)

- `CubeMap.DirectionToFaceUv` is the game's `DirectionToCubemap` (KSAsource.cs:16419-16460), with the same
  branch order, tie-breaking and arithmetic order.
- `CubeMap.FaceUvToDirection` is the inverse, the game's `CalculateUnitNormalFromCubemapFace`. It accepts u, v
  outside [0, 1] (the extended face plane), which is how neighbours and gutters cross face edges.
- `PageKey` packs `face << 61 | L << 56 | y << 28 | x`, so numeric order is (face, level, row, column).
- `PageGeometry.Neighbour` crosses face edges by stepping just past the shared edge on the extended plane and
  re-projecting.
- Texel size is `2R / (240 · 2^L)` at the face centre, times the gnomonic stretch `CubeMap.GnomonicStretch`
  (1 at the centre, 0.47 at the corners, about 0.8-0.89 at Starbase).

## Packs (format.md §3)

- `PackLayer.Open(dir)` reads `layer.json` and opens `f<face>/L<level>.pack` lazily, reading the whole index on
  first use. Call `Preload()` on a worker at start-up so the main thread never pays for that IO.
- `layer.json` must contain `kind` (`albedo`, `night` or `water`), `minLevel` and `maxLevel`. A missing range
  would otherwise read as 0..0. Any parse problem is an `InvalidDataException`.
- **Index memory.** 16 bytes per page: the sorted keys, plus one ulong packing offset (43 bits), length (20 bits)
  and the constant flag. The index is read in 48 KiB chunks. A full face at L10 is 16 MiB, so a full-coverage
  global layer at L5..L10 (8.4M pages) is about 130 MiB, and L11 adds another 400 MiB. That is fine for Starbase and for
  regional global layers. Full global coverage at L11 would need the index memory-mapped, or the per-face
  existence bitmask from brief 01 §2.2; both are left for M5.
- **Index `offset` is an absolute byte offset from the start of the pack file.** format.md does not say so
  explicitly; this is the reading the C# reader, the writer and the tests use. The Python baker must match it.
- Blob reads go through `RandomAccess.Read` on one shared `SafeFileHandle`. That is a positional read with no
  file pointer, so concurrent workers are safe with no per-thread streams.
- A pack that fails to open fails soft: it reads as missing, and the reason is queued in `PackLayer.Errors` for
  the mod to log. Index entries are validated on open, including offset + length overflow.
- A page that fails to inflate throws. `LayerStack` then skips that layer and tries the next layer that has the
  page. Only if no layer produced it is the first error rethrown, and `PageLoader` turns it into a `Failed`
  result.
- `MayHaveData` assumes the pyramid is closed upward: every stored page above `minLevel` has its parent stored.
  Above `minLevel` it searches the `minLevel` index for any descendant, and memoises the answer.
- `LayerStack` composites same-kind layers by `priority`. Where a page's alpha (coverage) is below 255, the next
  layer that has the same page is blended underneath ("over", straight alpha). This happens on the IO worker.

## Selection

`PageSelector.SelectFromCamera` walks each face's quadtree from L0:

- Pages wholly behind the horizon are skipped. The horizon is the camera horizon plus a 9 km mountain margin.
- A page is refined while its largest texel covers more than `MaxPixelsPerTexel` pixels at the nearest point
  of its bounding cap. Distance is measured to the ground at `CameraView.GroundElevationMeters` (0 = sea level),
  so a camera 400 m above a 1600 m plateau refines as if it were 400 m up. The mod should pass the terrain
  height under the camera.
- Refinement stops at `MaxLevel` or where `MayHaveData` says there is nothing below.
- Every visited page that exists is wanted, so the set holds the leaves plus all their ancestors.

**Budget.** If the set is larger than `MaxPages`, the threshold is raised to the exact value that fits.
A node is selected at threshold t exactly when every ancestor's error exceeds t, so one traversal answers
every threshold. The method returns the threshold it used.

Always pass the settings through `residency.FitSelection(selection)`. It clamps `MaxPages` to
`CameraPageBudget`, which is the pool minus pinned pages minus referenced pages minus `ReserveSlots` (brief 01
§2.3 step 5). The selector then relaxes its threshold instead of asking for more pages than the pool holds. The
result is cached, so the call allocates nothing frame to frame.

There is no frustum culling: the selection is a disk around the camera, so turning the camera never shows
a hole. Near the ground that is about 210 pages per level at 1080p and 70°. With the default budget of 640,
the threshold ends up near 2.7 px per texel. Raise `MaxPages` (and the pool) for full sharpness.

`PageSelector.AddExternalRequest(request, settings, source, wanted, out mainPage)` is the predictor's entry
point. The request is (direction, requiredTexelMeters, secondsUntilNeeded, footprintRadius).

- **Validation.** It returns false and adds nothing if the direction is zero or non-finite, the texel size is
  non-finite or ≤ 0, or the due time or footprint is non-finite. A negative due time means now; a negative
  footprint means none.
- It picks the coarsest level whose texels at that point are at most the required size, or the finest level
  that has data.
- It adds that page and its ancestors with due time `secondsUntilNeeded`, ranked like a camera leaf that just
  meets the threshold.
- **Footprint.** A breadth-first flood over same-level neighbours, across face edges too, adds every page
  whose cap comes within the footprint radius. It goes nearest ring first and is capped at
  `SelectionSettings.MaxFootprintPages` (64). A 500 m impact ellipse at L18 is covered, not just the eight pages
  around the centre.

**Priority** (`PagePriority`, smaller is sooner) decides the **load order**:
1. Due time, in 0.5 s buckets. NaN counts as now; +∞ as never.
2. Level, coarse first.
3. Screen error, largest first.

Pinned pages have due time −∞.

`PagePriority.CompareImportance` decides **what to keep** when the pool is short: due bucket, then screen error
(largest first), then level. It is the same cut as the selector's budget, so the pages given up are the least
visible ones, never the finest pages under the camera.

## Residency

`ResidencyManager.Update(wanted)` runs once per frame on the main thread:

1. **Collect.** It touches the wanted pages that are already resident. A page the catalog lacks is
   negative-cached and never requested.
2. **Admit.** `StreamingCapacity` is the pool minus pinned pages (resident or pending) minus referenced
   unpinned pages. If the unpinned wanted pages outnumber it, they are ranked by importance and only the top
   `StreamingCapacity` are admitted. The rest are not requested; they are counted in `FrameUpdate.OverCapacity`.
   Pinned pages still missing are always candidates.
3. **Request.** It calls `PageLoader.Request` for each admitted page that is not resident, most urgent first;
   this also re-prioritises pending pages. At most `MaxOutstandingRequests` requests are in flight; this bounds
   the RAM held by decoded pages.
4. **Cancel.** A request that has not been wanted (or admitted) for more than `CancelAfterFrames` frames is
   cancelled. The delay debounces flicker at LOD boundaries.
5. **Drain.** It takes at most `UploadBudgetPerFrame` (K) loaded pages. Each one gets a slot and becomes a
   `PageUpload(slot, page)`. Missing and Failed results are negative-cached. A slot is found in this order:
   1. a free slot;
   2. the finest-first LRU victim among pages unused for `HysteresisFrames`;
   3. for an admitted page, any page not wanted this frame, inside the hysteresis window or not;
   4. for an admitted page, the least important resident page below the capacity cut (counted as an eviction).
   - A page that still finds no slot (everything else pinned, referenced or uploaded this frame) is held back
     and retried. At most K pages are held. Held pages that fall below the cut are dropped, so they never block
     newer, more urgent pages for long.

The effect: when the wanted set fits, nothing changes. When it does not, the pool converges on the most
important wanted pages. The tests check this with the old 1024-slot pool and an unclamped 640-page budget.

`PagePool` holds N slots:

- **Eviction is finest-first, then LRU.** It keeps one LRU list per level and evicts the oldest page of the
  finest level that has an evictable page.
- **What is evictable.** A page can be evicted only if it is not pinned, has a refcount of 0, was not used in
  the last `HysteresisFrames` frames, and was not uploaded this frame. `underPressure` allocations relax the
  recency rule to "not used this frame".
- **Pinned allocations** may ignore hysteresis, but they never evict another pinned page.
- **`Generation`** increases by one on every upload and eviction. `TryGetChangesSince(generation, list)` lists the
  pages changed since then. The last 4096 changes are kept; the call returns false if it cannot reach that far
  back.

**Defaults.** `SlotCount` is 2048, the array-layer limit of common desktop GPUs; the mod clamps it to
`maxImageArrayLayers`. At rgba8 that is 512 MiB of VRAM. With full coarse coverage, L0..L3 (510 pages) are
pinned, which leaves 1538 streaming slots and a camera budget of 1410, so the 640-page default fits.

`PinCoarseLevels()` registers the pinned pages. Pinned pages load first and are never evicted, which is what
guarantees no holes.

- **Which pages.** Every existing page of L0..`PinnedMaxLevel` (default 4, format.md §4).
- **Regional layers.** If that finds nothing and `PinCoarsestDataLevel` is set (the default), it pins every page
  of the coarsest level that has data instead. For Starbase (L11..L18) that is its whole coverage at L11, a
  handful of pages. The search walks down from the faces, pruned by `MayHaveData`.
- **Slot cost.** A full-coverage layer needs 6 · (1 + 4 + 16 + 64 + 256) = 2046 slots for L0..L4.
- **Pin budget.** A level that would push pinned pages past `MaxPinnedFraction` (0.5) of the pool is not
  pinned, nor is anything finer, and a warning is logged. So with full coverage and the default pool, L4 is not
  pinned. That is harmless, because L3 already covers everything.
- **Contract gap.** A global layer that starts at L5 has 6144 pages there and cannot be pinned in any pool that
  also streams. Then "nothing pinned" is logged and pages without a resident ancestor show stock. **The global
  baker should emit L0..L4** (2046 cheap pages, downsampled from L5) so that format.md §4's guarantee holds.
  format.md belongs to the plan, not this component, so that decision is flagged rather than made here.

## Indirection encoding (`PageTableEntry`)

The page table is an R32_UINT texture. It holds one entry per page of a window at the table's level T:

```
bit 31     valid      0 = no resident ancestor at all: keep the stock colour
bits 26-30 reserved   0
bits 18-25 fade       0..255, how far the page has faded in since upload (255 = fully in)
bits 13-17 Lr         level of the resident page serving this entry (Lr ≤ T)
bits  0-12 slot       pool array layer of that page (0..8191)
```

The entry for page P = (face, T, x, y) names P's finest resident ancestor or P itself: (face, Lr, x >> d, y >> d),
with d = T − Lr. The offset into that ancestor is implied by P's own coordinates, so it is not stored. The shader
computes:

```
d       = T - Lr
scale   = exp2(-d)
offset  = vec2(x & ((1 << d) - 1), y & ((1 << d) - 1)) * scale
local_r = offset + local_P * scale            // local_P = position inside P, in [0, 1)
uv_img  = (8.0 + local_r * 240.0) / 256.0     // skip the gutter; sample pool layer `slot`
```

Every term is a power of two or a small integer times one, so it is exact in fp32. The shader can compute
`local_P` with its anchored hi/lo arithmetic and keep full precision even at L18. `PageTableEntry.Transform`
is the CPU twin, and the tests check it against direct computation.

**Fade.** `fade` is `min(255, (frame − uploadFrame) · 255 / fadeFrames)`. The shader blends between this
level's sample and the next coarser table's sample. The fade is baked into the entry, so a table must keep
being rewritten while any of its pages is still fading, even when residency has stopped changing.
`PageTableUpdater` does this; a "skip while `Generation` is unchanged" rule would not.

**Windows (`PageTableWindow`).** A table covers a Width × Height window of pages starting at (OriginX, OriginY).
Its storage is toroidal: page (x, y) lives at index `(y mod H) · W + (x mod W)`. When a clip-stack window slides,
the pages that stay keep their storage cells, so only the newly exposed rows and columns need writing. The
shader must check that a page is inside the window before trusting an entry. Entries for pages off the face are
invalid.

- `FullFace(face, T)` is a plain table, sensible up to about T = 7.
- `CenteredOn(face, T, u, v, size)` gives a clip-stack level clamped inside the face.

**Building.** `PageTableBuilder.Build(view, window, dest, frame, fadeFrames)` fills a window coarse to fine over
the window's footprint at each level. That costs about 4/3 · W · H residency lookups, with no per-entry ancestor
walk. Measured in Release with 4096 resident pages, it takes about 0.19 ms per 64 × 64 window, so 2.6 ms for a
14-level clip stack. `Resolve(view, page)` is the single-entry version and the tests' oracle.

**Updating (use this per frame).** Keep one `PageTableUpdater` per table. Then
`updater.Update(pool, window, dest, frame, fadeFrames)` rewrites only the entries that can have changed:

- the descendants, within the window, of every page uploaded or evicted since the last call (from
  `Pool.TryGetChangesSince`);
- the descendants of every page that was still fading at the last call;
- the newly exposed rows and columns after the window slid (toroidal storage keeps the rest).

Each rectangle is refilled coarse to fine, like `Build`. If they add up to more than half the window, the
window changed shape, or the change log no longer reaches back, it rebuilds the whole table. It returns the
number of entries written; **0 means the table is unchanged** and its GPU copy can be skipped.

In the same Release probe (a 400-frame climb while streaming), the 14-level stack cost about 0.8 ms per frame
on average, and 13% of the updates were full rebuilds. Once streaming settles and fades finish, the cost is
zero. A test checks the updater against a full `Build` after every step of 1500 random frames.

## IO workers (`PageLoader`)

- **Threads.** N dedicated background threads at BelowNormal priority, fed by a bounded priority queue
  (`SortedSet`). When the queue is full, a more urgent request displaces the least urgent one; otherwise the
  request is rejected and the caller asks again next frame.
- **Request lifecycle.** A request goes Queued → InFlight → Completed → drained.
  - Cancelling a queued request removes it.
  - Cancelling an in-flight or completed request discards its result and recycles its buffer.
  - Requesting a cancelled key again revives it.
- **Draining.** `Drain(list, maxLoaded)` returns finished loads in priority order. At most `maxLoaded` of them
  carry pixels; Missing and Failed results are always returned.
- **Buffers.** Decoded pages are 256 KiB `ArrayPool` buffers. Call `LoadedPage.Release()` once the pixels are
  in GPU staging.
- **Errors.** Any exception from the source becomes a `Failed` result; the worker survives.
- **Shutdown.** `Dispose` waits for in-flight loads, then stops. Dispose the loader before the `PackLayer`s it
  reads from.

## Per-frame use (mod side)

```csharp
// Start-up: residency.PinCoarseLevels(); one PageTableUpdater per (clip level, face slot).
wanted.Clear();
var cam = new CameraView(camPosCcf, fovY, viewportH, GroundElevationMeters: terrainUnderCamera);
PageSelector.SelectFromCamera(cam, residency.FitSelection(selection), source, wanted);
foreach (var r in predictorRequests)
    if (!PageSelector.AddExternalRequest(r, selection, source, wanted, out _)) LogOnce("bad predictor request");
var update = residency.Update(wanted);
foreach (var u in update.Uploads) { CopyToStaging(u.Slot, u.Page.Rgba); u.Page.Release(); }
for (int i = 0; i < clipLevels.Length; i++)
{
    var window = PageTableWindow.CenteredOn(face, clipLevels[i], camU, camV, 64);
    if (updaters[i].Update(residency.Pool, window, table[i], residency.Frame, fadeFrames: 8) > 0)
        UploadTable(i); // also pass the window origin to the shader
}
```
