# Plugin „Sonarr”

**Cel:** to samo co plugin „Radarr” (zob. `2026-12-29-radarr-design.md`), ale dla próśb o seriale.

**Różnice:**
- Sonarr rozpoznaje serial po numerze TVDB. Plugin odczytuje go z TMDB (`tv/{id}/external_ids`). Gdy go nie ma, pisze o tym w Dzienniku.
- Monitorowane i szukane są wszystkie sezony.
- Serial obecny w Sonarrze jest szukany ponownie. Wybór sezonów w Sonarrze zostaje bez zmian.

**Podejścia:** osobny plugin (wybrany: „taki sam plugin do Sonarr”) albo jeden wspólny dla obu programów (więcej ustawień, a wielu ma tylko jeden z nich).

**Poza zakresem:** wybór sezonów przy prośbie, typ „anime”, Sonarr 3.
