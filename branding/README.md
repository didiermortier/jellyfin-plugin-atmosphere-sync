# Atmosphere Sync branding

The plugin mark, "Orbit": a warm planet with one ring on a night-blue rounded tile.
The two cream dots on the ring are your films, songs and books travelling round to
your account. Picked by Didier on 2026-12-09 from a round of five directions.

## Files

| File | Use |
|---|---|
| `atmosphere-sync-mark.svg` / `.png` | full colour on its tile, 1024 px. Also written as `icon.svg` (repo root, README) and `Jellyfin.Plugin.AtmosphereSync/thumb.png` (the catalog image) |
| `atmosphere-sync-mark-black.svg` / `.png` | single ink, no tile, for light backgrounds |
| `atmosphere-sync-mark-white.svg` / `.png` | single ink, no tile, for dark backgrounds |
| `generate.py` | writes all of the above, plus the inline logo in the admin page and the Connect page |
| `legacy-jellyfin2popfeed/` | the 1.x mark (Jellyfin2PopFeed), kept for the record |

Regenerate, then check nothing is stale:

```
cd branding
uv run --with resvg-py python3 generate.py
uv run --with resvg-py python3 generate.py --check
```

## Locked

- Palette: night `#1B1F48` to `#2C3A78` (tile), planet amber `#FFA45C` to rose `#F2668B`,
  ring sky `#9ED3FF`, dots cream `#FFF4E6`.
- Geometry: 240 x 240 design box, tile corner radius 54, planet radius 50, ring 98 x 30
  tilted -22 degrees, ring width 9, gap 15 where the ring passes in front of the planet.
- Change the constants at the top of `generate.py`, never the outputs.

No other brand's artwork is used. The mark keeps away from Jellyfin's triangle and
gradient, Bluesky's butterfly and the atproto "@".
