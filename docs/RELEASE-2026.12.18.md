# EarthStream 2026.12.18

Download **EarthStream-2026.12.18.zip** and extract the EarthStream folder into your KSA profile's mods folder. The GitHub source archives do not include the launch-site data. Keep the install path short on Windows. Some texture loaders cannot open paths over 259 characters.

## Included

- Starbase and LC-39A ground surfaces, terrain elevation, vegetation masks, prepared buildings and textures, pad locations and floodlight masts. Starbase includes vehicles, parking areas and fences. LC-39A includes the water tower.
- Local site surfaces and props appear at full opacity once loaded. The game can display them before the first satellite pages arrive.
- The windows start hidden. Press Ctrl+Shift+E to open them.

## Streaming and updates

Satellite and aerial imagery, surrounding terrain, roads, city buildings and vegetation stream as you fly. A clean-cache Starbase descent from 50 km to 1 km reached the requested aerial detail at all five views. Network coverage varies by region.

Profiles share %LOCALAPPDATA%\EarthStream\cache by default. The baked page budget is 30 GB and retains the coarse global imagery. Only one process can use a cache at a time. Existing caches stay in place. To reuse an old cache, set cacheRoot to its full path in the [EarthStream] section of mod.local.toml, or copy it into the empty shared location while KSA is closed.
