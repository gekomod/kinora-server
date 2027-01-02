# Przerabianie filmów 4K na 1080p

**Cel:** film 4K przerabia się raz, z niskim priorytetem, a potem gra bez transkodowania w trakcie oglądania. Serwer na HP nie ma karty graficznej i 4K na żywo może być dla niego za ciężkie.

**Działanie** (strona „Przerabianie 4K” w panelu, tylko administrator):
- Lista filmów i odcinków 4K z przyciskiem. Nic nie rusza samo.
- Kolejka w bazie, jeden film naraz, z postępem i anulowaniem. Po restarcie serwera przerwany film zaczyna się od nowa. Praca staje, gdy serwer transkoduje komuś obraz.
- Wynik: MKV, H.264 8 bitów do 1920×1080, HDR zamieniony na zwykłe kolory, wszystkie ścieżki dźwięku i napisów bez zmian. Napisy obok pliku są kopiowane pod nową nazwę.
- Do końca plik nazywa się `.kinora-N.part`, więc nie trafia do biblioteki.
- Kontrola: cały nowy obraz jest dekodowany, sprawdzane są jego długość i liczba ścieżek.
- Opcja „przenieś 4K do kosza”, domyślnie wyłączona. Gdy kosz jest wyłączony (0 dni), 4K i tak czeka w nim dobę. Postęp oglądania przechodzi na nowy plik.

**Oryginał zostaje, gdy:** kontrola się nie uda, FFmpeg zgłosi choć jeden błąd w pliku źródłowym albo plik zmieni się w trakcie. Gdy ktoś go ogląda, zamiana czeka.

**Nieprzerabiane:** Dolby Vision bez zgodnej warstwy podstawowej (profil 5), bo kolory wyszłyby fałszywe.

**Podejścia:** H.264 bez HDR (wybrane: gra na każdym urządzeniu) albo HEVC 10 bitów z HDR (mniejszy plik, ale część urządzeń znów prosiłaby serwer o transkodowanie).

**Poza zakresem:** automatyczne przerabianie całej biblioteki, inne rozdzielczości, zmiana dźwięku.
