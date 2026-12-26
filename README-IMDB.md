# KINORA Server 0.5.0 – IMDb local catalog foundation

Ta wersja dodaje lokalny katalog metadanych IMDb Datasets (bez klucza API) do projektu .NET 10.

## Co zawiera
- endpoint `POST /api/v1/metadata/imdb/import` uruchamia pobranie oficjalnych plików `title.basics.tsv.gz` i `title.ratings.tsv.gz` z `https://datasets.imdbws.com/`;
- pliki są przechowywane w `KINORA_DATA_DIR/imdb/`;
- dane są importowane do tabel `imdb_titles` i `imdb_ratings` w `kinora.db`;
- endpoint `GET /api/v1/metadata/imdb/status` pokazuje stan importu;
- endpoint `GET /api/v1/metadata/imdb/search?title=Inception&year=2010` wyszukuje dopasowania w lokalnej bazie;
- nie jest wymagany klucz API ani konto IMDb.

## Uruchomienie importu
Po uruchomieniu serwera:

```bash
curl -X POST http://127.0.0.1:8787/api/v1/metadata/imdb/import
```

Postęp:

```bash
watch -n 3 'curl -s http://127.0.0.1:8787/api/v1/metadata/imdb/status'
```

Test wyszukiwania:

```bash
curl 'http://127.0.0.1:8787/api/v1/metadata/imdb/search?title=Inception&year=2010'
```

Pierwszy import może potrwać długo i wymaga miejsca na skompresowane pliki oraz bazę SQLite. Zbiór IMDb jest duży. Import działa w tle; po restarcie serwera rozpoczęty import należy uruchomić ponownie, jeśli status nie jest `completed`.

## Ważne ograniczenia
- IMDb Datasets dostarcza tytuły, lata, gatunki, czas trwania oraz oceny. Te dwa pliki nie zawierają plakatów ani backdropów.
- Ta wersja stanowi fundament lokalnego katalogu i wyszukiwarki IMDb. Nie przypisuje jeszcze automatycznie IMDb ID do wszystkich rekordów skanera ani nie pobiera plakatów. Nie należy traktować tego etapu jako kompletnego silnika metadanych.
- Nie dołączamy plików IMDb do paczki. Serwer pobiera je bezpośrednio od IMDb.
- Przed użyciem sprawdź aktualne warunki IMDb Datasets: https://developer.imdb.com/non-commercial-datasets/
- IMDb ogranicza użycie zbiorów do celów osobistych/niekomercyjnych; nie używaj ich do usługi publicznej lub komercyjnej bez odpowiednich praw.
- Endpoint importu nie ma osobnego uwierzytelniania. Nie wystawiaj panelu/API bezpośrednio do Internetu.

## Budowanie na Debianie 13
```bash
dotnet publish -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o publish/linux-x64
```

Nie kasuj `kinora.db`, jeśli chcesz zachować aktualne biblioteki i ścieżki. Ten etap dodaje tabele IMDb, nie wykonuje resetu całej bazy.


## Poprawka 0.5.1
- Dodano brakujące `using KINORA.Server;` w `Program.cs`, aby endpointy widziały klasę `ImdbCatalog` z katalogu Metadata.
- Usunięto nieużywany parametr `IConfiguration` z konstruktora `ImdbCatalog`.
- Ostrzeżenie NU1903 pozostaje osobnym problemem zależności SQLite; nie wyciszono go automatycznie.
