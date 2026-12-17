---
name: earthstream-launch-sites
description: Generate, review or troubleshoot KSA EarthStream launch facilities, especially LC-39A and Starbase. Use for aerial and lidar registration, whole-site FLUX textures, PBR packing, launch structures, survey elevations, underground spawns, coastal cliffs and missing streamed height pages.
---

# EarthStream launch sites

Start with [the active handoff](references/handoff.md). It records the deployed revision, evidence, open failures and next checks. For asset generation use [the build workflow](references/workflow.md).

## Orient before editing

- On Oliver's PC the feature checkout is `C:/Users/Oliver/.codex/worktrees/lc39a/KSA-EarthStream` on `codex/lc39a`. Check `git worktree list`, `git status -sb` and `git log -3 --oneline`. The ordinary Code checkout and Claude's ci-release checkout can contain different work. Preserve other edits.
- The tracked skill source is `docs/skills/earthstream-launch-sites`. Read its current references if newer than the installed copy. Keep the handoff current after a verified change. Local assets live in `D:/KSAData`. Stay on a branch, commit and push passing non-draft work. No PR or merge unless requested.
- Read the user's AGENTS instructions and repo handoff. Obtain a fresh yes per deployment and per game or harness run. State the profile, action and approximate duration. A previous approval expires after that action. Back up and verify the main profile before any approved install. Leave a running game alone. Offline builds use `-p:DeployToMods=false`.
- Show Oliver the actual aerial, guide, output and relevant failures as work progresses. Distinguish an offline preview, a verified installation and a result seen in game.

## Preserve the site

1. Target a dated 2025-26 state. Record capture dates, resolution, coordinate systems, vertical datum, file hashes and inferred features. A map edit date or catalogue publication date cannot establish construction or survey date.
2. Keep terrain tied to measured bare earth. The separate level launch bridge supports the vehicle. Never flatten the compound, dig a rectangle under the deck, force ground down to clear geometry, or move the rocket to conceal bad terrain. Align the model to the survey. Preserve old-save ground guards.
3. Generate a full facility texture from the plan and aerial references. Oliver prefers whole-image synthesis without inpainting. Use mapped geometry for alignment. Keep structures and shadows out of ground colour. AI displacement belongs to shading only.
4. Treat buildings, the custom deck, imagery, material maps, physics and GPU terrain as separate systems. A photo or material loading successfully says nothing about the elevation provider. Verify both sides of every boundary before attributing a cliff to the network.
5. Validate from the pad, both trench mouths, approach, east works, perimeter and neighbouring coastline. Compare the same view before and after streaming and an LOD crossing. At Starbase include the factory, launch area and Pad B. Record residual discrepancies, especially if a flight was not authorised.
