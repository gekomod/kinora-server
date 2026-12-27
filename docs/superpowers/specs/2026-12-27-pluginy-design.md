# Pluginy

**Cel:** inni mogą dopisywać funkcje serwera, a administrator dodaje je z panelu.

**Podejścia:** (A) osobny program połączony przez API, najbezpieczniejszy, ale trudniejszy w instalacji; (B) DLL wewnątrz serwera, jak w Jellyfin; (C) skrypty w piaskownicy. Wybrano **B**: wspólny folder `plugins/` w danych kontenera i instalacja z panelu.

**Budowanie:** kompilator Roslyn wbudowany w serwer. Pełne SDK powiększyłoby obraz o setki MB.

**Zasady**
- Nazwę, wersję i ustawienia serwer czyta z atrybutów bez uruchamiania kodu. Kod rusza dopiero po włączeniu przez administratora.
- Instalacja buduje plugin obok. Błąd zostawia poprzednią wersję bez zmian.
- Ta sama nazwa z innego źródła wyłącza plugin i wymaga ponownej zgody.
- Włączanie, aktualizacja i usuwanie działają bez restartu.
- Po zmianie wersji serwera plugin buduje się od nowa przy starcie.
- Po awarii w trakcie uruchamiania pluginu serwer wstaje bez niego.
- Włączenie i ustawienia są w bazie, więc obejmuje je kopia zapasowa. Pliki pluginów nie są w kopii.

**Świadome ograniczenia:** plugin ma prawa serwera, piaskownicy nie ma. API nie daje usuwania filmów, ale technicznie tego nie blokuje. Nie ma pobierania NuGet ani bibliotek natywnych. „Kodeki” i ustawienia transkodowania zostają na jednej stronie.
