# Napisy końcowe na serwerze – plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** plugin „Pomiń czołówkę” znajduje też napisy końcowe, a serwer podaje je aplikacjom jako `Outro`.

**Architecture:** drugi odcisk dźwięku z końca odcinka i to samo porównanie co dla czołówek. Wynik w osobnej tabeli, podawany przez istniejące `/MediaSegments`.

**Tech Stack:** .NET 10, SQLite, FFmpeg, test w Dockerze (Python).

**Spec:** docs/superpowers/specs/2027-01-02-napisy-koncowe-design.md

## Global Constraints
- Pytanie o sam `Intro` daje dokładnie to co dotąd.
- Czytanie tylko w godzinach pracy albo na życzenie i tylko gdy nikt nie ogląda.
- Wyłączony plugin niczego nie podaje.
- Commity z `Signed-off-by`.

## Review Focus
- Aktualizacja z wersji 1.0: czołówki działają dalej, a sezony sprawdzane są ponownie tylko o brakujące końcówki.
- Odcinek bez znanej długości: bez napisów końcowych, czołówka bez zmian.
- Cisza na końcu odcinków nie jest napisami końcowymi.
- Dwie kopie tego samego odcinka: brak wyniku.
- Uszkodzony koniec pliku: po drugiej próbie sezon i tak jest porównany.

### Task 1: Zapis i API
**Files:** `Plugins/Intros.cs`, `Plugins/PluginApi.cs`, `Plugins/PluginHost.cs`, `Jellyfin/JellyfinApi.cs`, `Metadata/Converter.cs`

**Produces:** `IKinora.SetCreditsAsync(long mediaId, TimeSpan? start, TimeSpan? end)`; `IntroStore.SetAsync/GetAsync(..., bool credits = false)`; `PluginHost.SegmentAsync(long mediaId, long size, bool credits)`

- [ ] Test w `packaging/docker-test-intros.py`: odcinki S01 mają wspólną muzykę końcową 25 s od 95, 100 i 110 s; S01E04 bez niej. Oczekiwane `Outro` z dokładnością 1,5 s, a dla pozostałych brak. Bez `includeSegmentTypes` przychodzą oba typy.
- [ ] Tabela `media_credits` jak `media_intros`; endpoint zwraca `Intro`, potem `Outro`; przeróbka 4K kopiuje oba.
- [ ] `dotnet build` bez błędów, commit.

### Task 2: Plugin 1.1
**Files:** `examples/plugins/czolowki/Plugin.cs`

- [ ] Odcisk `*.koniec` z ostatnich 7 minut (najwyżej 40% odcinka); najdłuższe napisy 240 s.
- [ ] `Result` dostaje `Credits = -1`: stary zapis oznacza sezon do ponownego sprawdzenia.
- [ ] Kolumna „Napisy końcowe”, sprzątanie obu rodzajów odcisków.
- [ ] Test w Dockerze przechodzi, commit.

### Task 3: Opis i wersja
**Files:** `README.md`, `README-PLUGINS.md`, `KINORA.Server.csproj` (0.6.86)
- [ ] Wpis o wersji i opis `SetCreditsAsync`, commit.

Aplikacje, także odtwarzacz w przeglądarce, mają osobny plan.
