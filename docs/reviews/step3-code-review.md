# Step 3 code review notes

One section per build step.

## 1. Hitches (15 Dec)

### Causes, in the order found

| Cause | Cost | Fix |
|---|---|---|
| Tile decoding ran on the shared .NET pool at normal priority and kept all 16 logical cores busy. The game's main thread waits every frame for its own job threads, one of which runs below normal. | 100-590 ms, up to 32 hitches per sweep | `BakeThreads`: 1 to 4 threads at the lowest priority. `ConfigureAwait(false)` removed from EarthStream.Bake except `RangeFetcher`, so decoding stays there. |
| Page selection, bake planning and ready events on the main thread | own p99 4-7 ms | `SelectionWorker`, a planner thread (`Post*`), at most 16 ready events a frame |
| A tree-mask update made new textures, waited for the GPU, rewrote every ecotype's buffer and regenerated all clutter | 23 ms per update | `VegetationWindowGpu`: two fixed images, copied a band a frame over 24 frames, then the directory changes in place. Only ecotypes whose range the change reaches regenerate, 6 frames apart. |
| The on-demand window (open by default) took the fetcher lock every frame. That lock is held while a new fetcher lists its block cache on disk. | 12-37 ms, 114-143 ms at boot | The window's numbers are read on a pool thread 4 times a second. Other main-thread users of the bake locks try the lock and ask again later. |

### Behaviour that changed

- Selection results are used a frame or more after the view they were made for; the coarser parent shows meanwhile.
- `ClipStack` marks a slot table invalid when it is finer than anything wanted on its face. The shader steps down to the next valid level; `ClipStack.LookupDrawn` does the same for tests and the nadir readout.
- The vegetation window holds two images: about 46 MB of video memory, plus a 23 MB reused buffer in main memory.
- `Reapply` (the window's switches and the fail-soft) still waits for the GPU, about 20 ms. Only a click or an error reaches it.

### Checks

- Build; Bake 171, Core 167, Driver 119, Predict 74; ShaderCheck self-test. pytest 232 (run before the window and lock change, which touched no Python).
- Final build in game: `hitch-vegetation` twice, 5 window updates in each, and `hitch-sweep` once, all inside the budget.
- Not checked: a cold cache after the tree-mask and lock changes (the cold runs were earlier), other hardware, and a landed craft's collision clutter while the window moves.
- No unit test covers `VegetationWindowGpu`, `TryState` or `TryContains`.

### Not explained

See "Open" in the hitch section of `docs/HANDOFF-step3.md`.
