# KINORA 0.6.46 — Admin UI redesign

- Replaced the previous home dashboard composition with an operational overview: collection KPIs, latest media, grouped quick access, and library scan status.
- Reworked the shared visual system for the admin panel: spacing, typography, surfaces, responsive grids, library cards, settings panels, and monitoring cards.
- Made the bottom-sheet navigation the primary navigation surface and removed the unused left-sidebar layout offset.
- Fixed recent-media poster sizing so poster images occupy their own 2:3 frame and cannot collapse into overlapping inline images.
- Preserved existing API endpoints, JavaScript data flows, media details modal, and SQLite behavior.
- Bumped project version and static asset cache key to 0.6.46.

Validation: JavaScript syntax checked with `node --check`; HTML parsed and IDs checked for duplicates. .NET publish/build was not run in this environment because the .NET SDK is not installed here.
