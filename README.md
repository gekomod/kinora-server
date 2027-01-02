# KINORA Server

<a href="https://homeserver.page"><img src="https://homeserver.page/badges/dark.png" alt="Featured on homeserver.page" height="54"></a>

Domowy serwer filmów i seriali z panelem w przeglądarce. Łączą się z nim aplikacje [Kinora](https://github.com/gekomod/kinora) (Android, Samsung, LG, Windows, Switch). .NET 10, baza SQLite, opisy i okładki z TMDB.

## Docker

Gotowy obraz (z własnym, najnowszym FFmpeg i kompletem kodeków, niezależnym od systemu na serwerze): `ghcr.io/gekomod/kinora-server:latest`, dla amd64 i arm64.

```bash
curl -O https://raw.githubusercontent.com/gekomod/kinora-server/main/docker-compose.yml
# popraw w nim ścieżki do filmów
docker compose up -d
```

Panel: `http://IP_SERWERA:8787`. Pierwsze wejście uruchamia kreator konta administratora.

Filmy w przeglądarce: `http://IP_SERWERA:8787/app`. Zobacz [Oglądanie w przeglądarce](#oglądanie-w-przeglądarce).

- **Dane** (baza, okładki, miniatury) są w wolumenie `/var/lib/kinora`. Filmy montuj tylko do odczytu (`:ro`). Jeśli chcesz usuwać je z dysku w panelu, usuń `:ro` i daj użytkownikowi kontenera prawo zapisu.
- **Pluginy** są w folderze `plugins` obok bazy. Zobacz [README-PLUGINS.md](README-PLUGINS.md).
- **NFS/SMB** podłącz na komputerze z Dockerem i dopiero ten folder zamontuj w kontenerze. Dla NFS użyj opcji `actimeo=5`, żeby nowe filmy było widać od razu.
- **Uprawnienia:** kontener działa jako użytkownik 1000:1000. Musi on mieć prawo odczytu filmów; inny numer ustawisz przez `user:` w pliku compose (wtedy zmień też właściciela danych).
- **Aktualizacja:** `docker compose pull && docker compose up -d`. W kontenerze panel ukrywa aktualizacje, podłączanie udziałów i wyłączanie serwera.
- **Własny obraz:** `docker build -t kinora-server .`

Obraz buduje GitHub Actions po każdej zmianie w gałęzi `main` i co tydzień, żeby FFmpeg był aktualny (znaczniki `latest` i numer wersji).

## Debian i Ubuntu (pakiet .deb)

Pobierz pakiet z [wydań](https://github.com/gekomod/kinora-server/releases/latest): `Kinora-server-WERSJA.deb`, a dla ARM `Kinora-server-WERSJA-arm64.deb`. Potem w folderze z pobranym plikiem:

```bash
sudo apt install ./Kinora-server-WERSJA.deb
```

Serwer uruchamia się sam, także po restarcie komputera. Panel: `http://IP_SERWERA:8787`.

- **Aktualizacja:** zainstaluj nowszy pakiet albo użyj panelu (Aktualizacje). Po aktualizacji z panelu `apt` nadal pokazuje numer zainstalowanego pakietu.
- **Filmy** musi móc czytać użytkownik `kinora`.
- **Ustawienia** (np. `KINORA_LISTEN`) wpisz w `/etc/kinora/kinora.env`.
- **Usunięcie:** `sudo apt remove kinora-server`. Baza zostaje w `/var/lib/kinora`, także po `purge`.
- Pakiet można zainstalować na serwerze postawionym przez `install-debian.sh`; dane zostają.

## Bez Dockera, z kodu

```bash
dotnet publish -c Release -r linux-x64 -o publish/linux-x64
./install-debian.sh publish/linux-x64/kinora-server
```

Gotowe paczki są w [wydaniach](https://github.com/gekomod/kinora-server/releases). Panel (Aktualizacje) sam sprawdza nowe wersje pod adresem `https://github.com/gekomod/kinora-server/releases/latest/download/latest.json` (arm64: `latest-arm64.json`).

## Licencja

[GPL-3.0](LICENSE)

# Historia zmian

## Oglądanie w przeglądarce

Otwórz `http://IP_SERWERA:8787/app` na iPhonie, iPadzie, telefonie z Androidem lub komputerze i zaloguj się kontem z panelu.

- Na iPhonie wybierz w Safari „Udostępnij” → „Do ekranu początkowego”. Kinora otworzy się wtedy na całym ekranie, jak aplikacja.
- Pliku, którego przeglądarka nie zagra (np. dźwięk DTS, a w wielu przeglądarkach też HEVC), nie trzeba zmieniać: serwer przetworzy go w trakcie oglądania. Musi mieć FFmpeg.
- Strona jest pomyślana do sieci domowej. Poza domem użyj VPN, np. WireGuard lub Tailscale. Nie wystawiaj portu 8787 wprost do internetu.
- Kod strony jest w `wwwroot/app`. To osobna kopia kodu z aplikacji telewizyjnej: zmiany tutaj nie dotykają telewizorów. Sprawdza ją `node tests/web/run.js film.mp4`.

## KINORA Server 0.6.87 — płynniejsze oglądanie

- Napisy z wnętrza pliku serwer wyjmuje po kawałku, wokół oglądanego miejsca. Wcześniej przy pierwszym włączeniu czytał cały film, a przy 4K zabierało to dysk oglądającemu. Potrzebna jest też nowa wersja aplikacji na Samsunga i LG.
- „Przerabianie 4K”, miniatury i czytanie dźwięku przez pluginy czekają, gdy ktoś ogląda film. Na pauzie ruszają dalej.

## KINORA Server 0.6.86 — następny odcinek na napisach końcowych

- Plugin „Pomiń czołówkę” 1.1 znajduje też napisy końcowe, po muzyce powtarzającej się na końcu odcinków jednego sezonu. Zaktualizuj go na stronie Pluginy. Sezony sprawdzone wcześniej przeczyta jeszcze raz, ale tylko końcówki.
- W odtwarzaczu w przeglądarce na napisach końcowych pojawia się karta „Następny odcinek” z odliczaniem oraz przyciskami „Odtwórz teraz” i „Anuluj”. Gdy serwer nie zna napisów końcowych, karta jest na ostatnie 30 sekund.
- Jeśli każdy odcinek kończy się inną piosenką, napisów końcowych nie da się tak znaleźć.
- W ustawieniach odtwarzacza wybierzesz, czy czołówki mają się pomijać same.
- Własny plugin: `SetCreditsAsync`.

## KINORA Server 0.6.85 — przerabianie 4K na 1080p

- Nowa strona „Przerabianie 4K”: wybrany film lub odcinek serwer przerabia raz na 1080p (MKV, H.264). Potem nie musi go transkodować w trakcie oglądania, chyba że urządzenie nie zna jego dźwięku.
- Jeden film naraz, z niskim priorytetem. Praca staje, gdy serwer transkoduje komuś film. Widać postęp i można ją anulować.
- Ścieżki dźwięku i napisy zostają bez zmian. HDR zamienia się na zwykłe kolory. Dolby Vision bez zwykłej warstwy obrazu (profil 5) nie jest przerabiane.
- Opcja „Po udanym przerobieniu przenieś 4K do kosza”, domyślnie wyłączona. Przedtem serwer odczytuje cały nowy obraz. Gdy coś się nie zgadza, 4K zostaje. Postęp oglądania przechodzi na nowy plik.
- Serwer musi mieć prawo zapisu w folderze z filmem (w Dockerze bez `:ro`).

## KINORA Server 0.6.84 — pakiet .deb

- Do każdego wydania dochodzi pakiet dla Debiana i Ubuntu: `Kinora-server-WERSJA.deb` (amd64) i `Kinora-server-WERSJA-arm64.deb`. Instaluje serwer, usługę systemd i potrzebne programy.

## KINORA Server 0.6.83 — folder i jakość z listy

- W ustawieniach pluginów „Radarr” i „Sonarr” folder i profil jakości wybierasz z listy, zamiast przepisywać nazwę. Lista pojawia się po włączeniu pluginu i wpisaniu adresu oraz klucza API, jeszcze przed zapisaniem.
- Własny plugin też może mieć takie pole: `SettingKind.Choice`, `ChoicesAsync`.

## KINORA Server 0.6.82 — strona „Brakujące odcinki”

- Plugin „Brakujące odcinki” ma własną stronę z listą braków i przyciskiem „Sprawdź teraz”.
- Gdy działa plugin „Sonarr”, przy odcinku, sezonie i całym serialu jest „Dodaj do pobrania”. Jeśli Sonarr już szuka albo pobiera, zamiast przycisku widać postęp. Bez pluginu „Sonarr” strona pokazuje samą listę i informację, co wgrać.
- Serial, którego nie ma w Sonarrze, zostanie dodany, ale pobiorą się tylko wybrane odcinki.
- Własny plugin może pytać inne pluginy: `AskPluginAsync`, `OnAskedAsync`.
- Gdy pod wpisanym adresem nic nie odpowiada, plugin pisze o tym wprost zamiast „TaskCanceledException”.
- Jeśli Radarr lub Sonarr działał wcześniej, a przy starcie Kinory nie odpowiada, plugin czeka na niego, zamiast się wyłączyć.

## KINORA Server 0.6.81 — plugin „Sonarr”

- Nowy plugin „Sonarr” (Pluginy → Dodaj plugin, domyślnie wyłączony) robi dla seriali to samo, co „Radarr” dla filmów: klikasz „Dodam” przy prośbie, a Sonarr szuka odcinków i je pobiera. Oba pluginy mogą działać razem.
- Sonarr pobiera wszystkie sezony, więc sprawdź, czy masz dość miejsca. Zakres zmienisz potem w Sonarrze.
- Wymaga Sonarra 4 i klucza TMDB. Sonarr musi zapisywać do folderu, który Kinora ma w bibliotece. Prośba zamyka się po pierwszym odcinku.

## KINORA Server 0.6.80 — plugin „Radarr”

- Nowy plugin „Radarr” (Pluginy → Dodaj plugin, domyślnie wyłączony): klikasz „Dodam” przy prośbie, a film od razu trafia do Radarra, który go szuka i pobiera. Wpisz adres i klucz API; folder i profil jakości są nieobowiązkowe.
- Gdy Radarr nie odpowiada, film czeka i plugin ponawia próbę co 5 minut. Wynik widać w Dzienniku.
- Radarr musi zapisywać filmy do folderu, który Kinora ma w bibliotece. Wtedy prośba zamyka się sama.
- Radarr obsługuje tylko filmy, więc prośby o seriale działają jak dotąd. „Odrzuć” nie usuwa z Radarra filmu, który już tam trafił. Zgody sprzed włączenia pluginu nie są wysyłane.
- „Pomiń czołówkę” ma na liście pluginów nazwę i opis.
- Własny plugin: `OnTitleDecidedAsync`.

## KINORA Server 0.6.79 — „Pomiń czołówkę”

- Nowy plugin „Pomiń czołówkę” (Pluginy → Dodaj plugin, domyślnie wyłączony) znajduje czołówki po muzyce, która powtarza się w odcinkach jednego sezonu. W odtwarzaczu pojawia się wtedy przycisk „Pomiń czołówkę”.
- Pracuje w nocy (domyślnie od 1:00 do 6:00), po jednym pliku, powoli i tylko gdy nikt niczego nie ogląda. Na swojej stronie pokazuje postęp i ma przycisk „Sprawdź teraz” dla wybranego sezonu.
- Sezon musi mieć co najmniej dwa odcinki, a czołówka od 15 sekund do 2,5 minuty w pierwszych 10 minutach. Wyłączenie pluginu ukrywa przycisk.
- Aplikacje pytają o czołówkę tak jak w Jellyfinie (`/MediaSegments`). Własny plugin: `ReadAudioAsync`, `SetIntroAsync`, `IsAnyoneWatchingAsync`.

## KINORA Server 0.6.78 — prośby o filmy

- Domownik szuka tytułu w aplikacji. Gdy nie ma go w bibliotece, może kliknąć „Poproś”. Swoje prośby widzi na ekranie „Szukaj” i może je wycofać. Limit to 10 otwartych próśb na osobę. Działa w przeglądarce; w pozostałych aplikacjach po ich aktualizacji.
- W panelu, na stronie Prośby o filmy, wybierasz „Dodam” albo „Odrzuć”. Prośba zamyka się sama, gdy film pojawi się w bibliotece. Tam też można prośby wyłączyć.
- Pluginy Discord i Telegram piszą o nowej prośbie. Własny plugin: `OnTitleRequestedAsync`.
- Prośby potrzebują klucza TMDB.
- Kopia na drugim komputerze: inna partycja tego samego dysku też jest odrzucana.

## KINORA Server 0.6.77 — blokada zgadywania haseł i kopia na drugim komputerze

- Po 5 błędnych hasłach do jednego konta (albo 20 do różnych) adres czeka 15 minut. Konto nie jest blokowane, a zalogowane urządzenia działają dalej. Wpis trafia do Dziennika oraz na Discord lub Telegram, jeśli plugin wysyła błędy serwera.
- Za pośrednikiem (Nginx Proxy Manager itp.) dodaj go w Ogólne → Adresy osób spoza domu. Bez tego wszyscy mają jeden adres i wspólną blokadę.
- Wygląd i kopia → „Kopia na drugim komputerze”: każda kopia bazy trafia też do wskazanego folderu. Zostaje tam 30 ostatnich automatycznych. Serwer ostrzega, gdy folder leży na tym samym dysku co baza albo nie jest podłączony.
- Automatyczna kopia powstaje dobę po poprzedniej, także gdy serwer był w tym czasie uruchamiany ponownie.

Folder z drugiego komputera dodaj w `docker-compose.yml` w `volumes`, np. `- /mnt/kopie-kinora:/kopie`, i nadaj mu właściciela `1000:1000`. W panelu wpisz `/kopie`. Aby przywrócić taką kopię na nowym serwerze, wgraj plik do folderu `backups` w danych serwera i wybierz „Przywróć”.

## KINORA Server 0.6.76 — porządek w sesjach i historii

- Urządzenia → Zalogowane: widać, kiedy sesji ostatnio użyto. Nieużywane znikają same: przeglądarka po dobie, aplikacja po 90 dniach. Klucze API zostają.
- Przy aplikacji widać nazwę urządzenia, np. „Kinora (Samsung TV)”.
- Ponowne logowanie z tego samego urządzenia zastępuje poprzednią sesję, zamiast dodawać następną.
- Użytkownicy → Ostatnio oglądane: podział na strony.
- Pulpit → Teraz oglądają: czas i procent, np. „0:24 z 1:50 h · 22%”.

## KINORA Server 0.6.75 — ranga administratora

- Użytkownicy → „Edytuj” → „Ranga”: właściciel serwera może dać komuś rangę administratora i ją odebrać. Ta osoba loguje się ponownie na stronie serwera i widzi panel.
- Właściciel to konto z kreatora pierwszego uruchomienia. Inny administrator go nie zmieni, nie zablokuje, nie usunie ani nie wyloguje. To samo dotyczy pozostałych administratorów.
- Tylko właściciel dodaje, włącza, aktualizuje i usuwa pluginy, pobiera, przywraca i usuwa kopie bazy oraz instaluje aktualizacje.
- Administrator widzi wszystkie biblioteki. Po odebraniu rangi ustaw ograniczenia na nowo.

## KINORA Server 0.6.74 — prawdziwy adres IP za pośrednikiem

- Przy domenie z pośrednikiem (Nginx Proxy Manager, Caddy, Traefik) panel pokazuje prawdziwy adres osoby, a nie pośrednika. Włącz to w Ogólne → Adresy osób spoza domu; KINORA sama podpowie wykryty adres.
- Pośrednik musi wysyłać nagłówek `X-Forwarded-For` (wymienione robią to same). Serwer wierzy tylko pośrednikom z listy.
- Wcześniejsze wpisy zachowują stary adres. Urządzenie pokaże nowy po ponownym zalogowaniu.
- Jeśli ktoś łączy się wprost przez port przekierowany na routerze, a router podmienia adres, serwer nie może poznać prawdziwego. Taka osoba powinna używać adresu domeny z `https://`.

## KINORA Server 0.6.73 — filmy w przeglądarce

- Filmy i seriale obejrzysz w przeglądarce na telefonie i komputerze, pod adresem `IP:8787/app`. Link jest też w panelu i na stronie logowania.

## KINORA Server 0.6.72 — edycja i usuwanie kont, mniej pamięci

- Użytkownicy: nowe ikony „Edytuj” (nazwa, login, hasło) i „Usuń”. Usunięcie konta kasuje też jego historię i ulubione. Filmy zostają.
- Import z Jellyfin nie zakłada od nowa konta, które usunięto lub któremu zmieniono login.
- Serwer oddaje pamięć kilka sekund po zbudowaniu pluginów. Wcześniej potrafił ją trzymać bardzo długo.

## KINORA Server 0.6.71 — logo filmów

- Serwer pobiera z TMDB logo filmów i seriali i podaje je aplikacjom. Dla filmów, które już są w bibliotece, robi to sam w tle.

## KINORA Server 0.6.70 — podmenu pluginów

- Strony pluginów są w podmenu, które rozwija się po kliknięciu „Pluginy”.
- Poprawka: strona pluginu bywała pusta po ponownym wejściu.

## KINORA Server 0.6.69 — własne strony pluginów

- Plugin może mieć własną stronę w panelu. Otworzysz ją z menu albo przyciskiem „Otwórz” na stronie Pluginy.
- „Import użytkowników z Jellyfin” ma już swoją: kto się zalogował, co przeniesiono, czego brakuje i przycisk „Importuj teraz”.
- Gdy Jellyfin nie odpowiada, plugin podaje powód i podpowiedź dla Dockera.
- Użytkownicy: małe ikony z podpisem po najechaniu zamiast dużych przycisków.

## KINORA Server 0.6.68 — przenosiny z Jellyfin

- Plugin „Import użytkowników z Jellyfin”: przenosi konta, obejrzane filmy i odcinki oraz miejsca, w których ktoś przerwał.
- Domownicy logują się starym hasłem. Przy pierwszym logowaniu Kinora sprawdza je na starym serwerze i zapamiętuje.
- Użytkownicy → „Hasło”: administrator może ustawić nowe hasło. Konto zostaje wtedy wylogowane z urządzeń.
- Dla autorów pluginów: `AddUserAsync`, `AddWatchedAsync` i `CheckPasswordAsync`.

## KINORA Server 0.6.67 — rozpoznawanie filmów, które się tną

- Serwer sprawdza filmy DivX/Xvid (MPEG-4) i zapamiętuje, które mają nierówny zapis klatek.
- Nowa aplikacja na Samsunga od razu prosi serwer o przygotowanie takiego filmu. Pozostałe grają bezpośrednio, jak dotąd.

## KINORA Server 0.6.66 — poprawka pluginu „Co obejrzeć”

- „Co obejrzeć” działa też bez Discorda i Telegrama: propozycje trafiają do Dziennika zamiast błędu.
- Gotowe pluginy aktualizują się razem z serwerem. Nie trzeba ich usuwać i dodawać od nowa.

## KINORA Server 0.6.65 — brakujące odcinki i propozycje filmów

- Plugin „Brakujące odcinki”: raz dziennie porównuje seriale z TMDB. Pełna lista jest w Dzienniku, a nowe braki może wysyłać na Discord lub Telegram.
- Plugin „Co obejrzeć”: raz w tygodniu proponuje kilka nieobejrzanych filmów. Wybierzesz dzień, najniższą ocenę, długość i konto.
- Dla autorów pluginów: `GetWatchedAsync` (co obejrzano) i `TmdbAsync` (pytania do TMDB bez własnego klucza).

## KINORA Server 0.6.64 — trzy nowe pluginy

- „Powiadomienia Telegram”: nowe filmy, oglądanie i błędy serwera.
- „Mało miejsca na dysku”: wpis w Dzienniku, gdy na dysku z filmami (także sieciowym) lub danymi serwera zostaje mniej miejsca, niż ustawisz.
- „Podsumowanie tygodnia”: co doszło i co oglądano, na Discord lub Telegram, w wybrany dzień i o wybranej godzinie.
- Dodasz je w panelu: Pluginy → Dodaj plugin.

## KINORA Server 0.6.63 — pluginy

- Nowa strona „Pluginy”: dodawanie z GitHuba lub z pliku. Serwer sam buduje DLL z kodu C#, bez restartu i bez .NET SDK.
- Gotowy plugin „Powiadomienia Discord”: nowe filmy, oglądanie i błędy serwera.
- Opis dla autorów: [README-PLUGINS.md](README-PLUGINS.md).
- Zakładka „Kodeki” nazywa się teraz „Kodeki / Transkodowanie”.

## KINORA Server 0.6.62 — szybsze miniatury

- Miniatury do przewijania powstają dużo szybciej: serwer skacze od razu do potrzebnych miejsc filmu, zamiast czytać cały plik. Mniej obciąża przy tym dysk i sieć.
- Miniatury → „Szybkość”: ile miejsc filmu czytać naraz (domyślnie zależnie od procesora, najwyżej 4). Panel pokazuje postęp w procentach.
- Plik bez indeksu, w którym nie da się skakać, jest czytany w całości, jak dotąd.

## KINORA Server 0.6.61 — szybkie logowanie dla każdego

- Zwykły użytkownik loguje się swoim kontem na stronie serwera (`IP:8787`) i wpisuje kod, który pokazuje aplikacja na telewizorze, telefonie, komputerze lub konsoli. Urządzenie loguje się na jego konto, bez udziału administratora.
- Do panelu administratora takie konto nadal nie wejdzie.

## KINORA Server 0.6.60 — napisy z sieci, dostęp do bibliotek, kosz

- Napisy z OpenSubtitles: wpisz klucz w „Ogólne”, a potem pobieraj po jednym (film → „Napisy”) albo hurtem („Do poprawy → Brak napisów”). Najwyżej są te, które pasują dokładnie do pliku. Szukać mogą też aplikacje Kinora.
- Napisy zapisują się obok filmu. Gdy folder jest tylko do odczytu („:ro”), trafiają do folderu danych serwera, a aplikacje widzą je tak samo.
- Dostęp do bibliotek: w „Użytkownicy → Biblioteki” wybierz, co widzi dane konto. Pozostałych filmów nie otworzy żadna aplikacja.
- Kosz: film usunięty z dysku czeka 7 dni w folderze `.kinora-kosz` tej samej biblioteki. Przywrócisz go w „Do poprawy → Kosz”; tam też zmienisz liczbę dni. Usuwać i przywracać może tylko administrator w panelu.
- **Zmiana w API:** `/api/v1/media`, `/api/v1/series`, `/api/v1/libraries` i `/api/v1/client` wymagają teraz zalogowania.
- Odcinki leżące prosto w folderze serialu (bez folderu sezonu) są w aplikacjach jednym serialem, a nie osobnymi filmami.

## KINORA Server 0.6.59 — IMDb i szybkie logowanie

- **Szybkie logowanie (Quick Connect):** aplikacja pokazuje 6 cyfr, a Ty wpisujesz je w panelu (Urządzenia → „Szybkie logowanie”) i wybierasz konto. Kod działa 10 minut i tylko raz. Protokół jest taki sam jak w Jellyfin.
- **Oceny IMDb** przy filmach i serialach, w panelu i w aplikacjach, odświeżane co tydzień.
- **Numer IMDb** w nazwie folderu (`Film (2020) [imdbid-tt1234567]`) albo w pliku `.nfo` (`tvshow.nfo` dla serialu) wskazuje dokładny tytuł. W „Wskaż tytuł” można wkleić link z imdb.com.
- **Katalog tytułów IMDb** (Zadania) pomaga, gdy TMDB nie zna tytułu albo nie ma klucza TMDB. Jest w osobnym pliku i nie powiększa kopii zapasowych.
- **Usuwanie filmów** (tylko administrator): z samej biblioteki albo także z dysku razem z napisami. Panel najpierw pokazuje, które pliki znikną i które kopie zostaną.
- **Duplikaty** (Do poprawy): te same filmy i odcinki w kilku plikach, z rozmiarem, rozdzielczością i językami.
- **Edycja danych:** tytuł, rok, opis, gatunki i obsada albo pobranie wszystkiego po numerze `tt0000000`. Skanowanie nie zmienia danych wpisanych ręcznie.
- Pliki nazwane tylko `S02E01.mkv` mają numer odcinka.

Dane IMDb: [IMDb Non-Commercial Datasets](https://developer.imdb.com/non-commercial-datasets/), tylko do użytku osobistego. Information courtesy of IMDb (https://www.imdb.com). Used with permission.

## KINORA Server 0.6.58 — seriale

- „Do poprawy” pokazuje serial jako jedną pozycję, a nie każdy odcinek osobno. „Pobierz metadane” i „Wskaż tytuł” działają na cały serial.
- Nazwa serialu pochodzi z folderu nad „Season 01”, a nie z nazwy pliku. Gdy TMDB jej nie zna, serwer próbuje nazwy z pliku. Po aktualizacji pliki bez opisu są sprawdzane jeszcze raz.
- Skanowanie nie zmienia już tytułu wskazanego ręcznie, a nowe odcinki dostają te same dane co reszta serialu.

## KINORA Server 0.6.57 — nowe filmy same w bibliotece

- Serwer wykrywa nowe, zmienione i usunięte pliki na żywo (Biblioteki → „Wykrywaj nowe filmy na żywo”). Działa też na udziałach NFS i SMB. Plik w trakcie kopiowania czeka, aż przestanie rosnąć.
- Przy NFS dodaj opcję montowania `actimeo=5`; bez niej system pokazuje nowe pliki z opóźnieniem do minuty.
- Gdy dysk lub udział się odłączy i folder jest pusty, biblioteka i historia oglądania zostają. Dotyczy to także ręcznego skanowania.

## KINORA Server 0.6.56 — przetwarzanie wideo

- Gdy telewizor lub Switch nie odtworzy pliku, serwer przerabia go w trakcie oglądania (HLS, H.264, AAC lub Dolby Digital, HDR na SDR). Jeśli problemem jest tylko dźwięk, obraz zostaje bez zmian. Działa przewijanie.
- Zakładka „Kodeki”: włącznik, limit filmów naraz, najwyższa jakość i podgląd trwającego przetwarzania.
- Kontener ma własny, najnowszy FFmpeg.
- Miniatury: powstają także z filmów HDR, nie są przesunięte o 10 s i działają z FFmpeg 9.
- LG: dźwięk Opus i Vorbis idzie przez serwer (potrzebna nowa wersja aplikacji Kinora).
- Wydania na GitHubie z manifestem; panel zna ich adres bez wpisywania.

## KINORA Server 0.6.53 — Kodeki

- Zakładka „Kodeki”: formaty w bibliotece, pliki, których nie odtworzy Samsung, LG lub Switch, wersja i kodeki FFmpeg, karta do obróbki wideo.
- Serwer rozpoznaje prawdziwy format pliku, a nie końcówkę nazwy, i taki typ podaje aplikacjom.
- Uszkodzone pliki są widoczne w panelu.

## KINORA Server 0.6.52 — Docker

- Obraz Dockera, `docker-compose.yml` i automatyczne budowanie pakietu na GitHubie.
- W kontenerze serwer odrzuca operacje należące do komputera z Dockerem, a panel je ukrywa.

## KINORA Server 0.6.51 — obsługa aplikacji Kinora

- Aplikacje Kinora (Android, Samsung, LG, Windows, Switch) łączą się z serwerem tak samo jak z Jellyfin: adres `IP:8787`, login i hasło z panelu. Kod: `Jellyfin/`.
- Działa: biblioteki, seriale z nazwami i opisami odcinków, wyszukiwanie, osoby, okładki, odtwarzanie i pobieranie oryginału, napisy (obok pliku i zaszyte w pliku), „Oglądaj dalej”, następny odcinek, obejrzane, ulubione. Każdy użytkownik ma własny postęp.
- Nie ma: telewizji na żywo.
- Aplikacja dostaje token zwykłego użytkownika; nie da się nim wejść do panelu.
- Miniatury: jeden plik naraz, dwa wątki, niski priorytet i ograniczona szybkość czytania.
- Napisy w kodowaniu Windows-1250 pokazują polskie znaki. Tokeny nie trafiają do dziennika systemowego.

## KINORA Server 0.6.50 — panel w stylu Kinory

- Panel napisany od nowa według wzorca `Panel w stylu Kinory` (układ, kolory, czcionki, 7 motywów), wyłącznie na danych z API.
- Nowe w panelu: Urządzenia (wylogowanie), Do poprawy (braki okładek i opisów), Zadania, usuwanie bibliotek, zakończenie sesji, restart i wyłączenie serwera, zmiana nazwy serwera.
- **Zmiana w API:** ustawienia, dyski, metadane, skanowanie, metryki i każda zmiana bibliotek wymagają teraz tokenu administratora. Odczyt katalogu, odtwarzanie i postęp działają jak wcześniej.
- TMDB: odpowiedzi pobierane z kompresją (bez niej część przychodziła ucięta), rok pliku nie filtruje już seriali, nazwy seriali są czyszczone z tagów wydań.
- Skanowanie nie kończy się błędem, gdy zniknie plik mający historię oglądania. Najwyżej dwa procesy FFmpeg przy miniaturach.
- Numer wersji pochodzi z pliku projektu.

## KINORA Server 0.6.45 – Complete App UI Rebuild

- Replaced the accumulated UI patch stack with a consolidated application stylesheet.
- Rebuilt the dashboard structure as a clean collection + server-status workspace; removed the promotional hero.
- Applied one consistent visual system to navigation, page headers, library cards, settings, forms, monitoring and responsive layouts.
- Preserved the existing bottom-sheet navigation and original movie-detail dialog/player component styles.
- Preserved all existing HTML control IDs and JavaScript interactions.
- No backend, API, or SQLite schema changes.

Validation: JavaScript syntax, HTML ID uniqueness and ZIP integrity checked. Browser visual test and .NET compilation were not completed.
## KINORA Server 0.6.45 – Complete App UI Rebuild

- Replaced the accumulated legacy stylesheet with one coherent application design system.
- Rebuilt the dashboard markup into a compact collection + server-status workspace; no oversized promotional hero/banner.
- Unified the page headers, cards, forms, settings layout, library grid, monitoring cards and mobile layouts.
- Kept the bottom-sheet navigation pattern and preserved existing page IDs, controls, API calls and media-details dialog.
- No SQLite schema or backend/API changes.

Validation: JavaScript syntax, HTML ID uniqueness and ZIP integrity checked. Browser rendering smoke test performed; .NET compilation not run.
## KINORA Server 0.6.44 – App UI Structural Redesign

- Reworked the shared application chrome and page-header structure across all admin screens.
- Replaced promotional/landing-page language with a compact server overview.
- Standardized screen headings, spacing, content widths, cards, forms and responsive behavior.
- Preserved the bottom-sheet navigation and existing media-details interaction.
- No API or SQLite schema changes.

## KINORA Server 0.6.43 – Simplified Admin UI

- Removed the oversized promotional hero/banner from the administration dashboard.
- Replaced it with a compact server overview heading and status indicator.
- Removed redundant dashboard shortcuts and placeholder activity block.
- Simplified settings page presentation; system diagnostics remain in the dedicated monitoring area.
- Unified spacing, typography, cards, forms and bottom-sheet navigation with the KINORA purple cinema-app visual language.
- Existing media detail dialog and navigation/page IDs retained. No SQLite schema or API changes.

## KINORA Server 0.6.42 – Premium Cinema UI

- Complete visual pass aligned with the KINORA mobile cinema app reference: purple/violet cinematic palette, immersive hero, category rail, poster carousel, unified cards and responsive mobile layouts.
- Preserved the bottom-sheet navigation and existing media details dialog/interaction.
- No database schema, API, or server behavior changes.

## 0.6.39 – Skanuj całą bibliotekę
- Dodano przycisk „Skanuj całą bibliotekę” w zarządzaniu bibliotekami.
- Dodano endpoint zbiorczy uruchamiający skanowanie wszystkich bibliotek posiadających przypisane ścieżki.
- Biblioteki bez ścieżek są pomijane i raportowane; postęp widoczny na pulpicie głównym.

# KINORA Server 0.6.32

## 0.6.32 – poprawa identyfikacji filmów i metadanych
- Skaner preferuje nazwę folderu filmu wraz z rokiem, np. `The Accountant 2 (2025)`, zamiast błędnych tytułów z kontenera/strumienia.
- Jeśli folder nie daje sensownego tytułu, używana jest oczyszczona nazwa pliku; tytuł z MediaProbe jest dopiero ostatnim fallbackiem.
- Rok jest pobierany z nawiasów folderu, a następnie z nazwy pliku lub metadanych pliku.
- Pomijane są katalogi ogólne (Filmy, Movies, Media itp.) i foldery sezonów.
- Pozostałe dane i baza SQLite pozostają zachowane.

# KINORA Server 0.6.31

## 0.6.31 – Dashboard scan monitoring
- Dashboard shows active library scans, processed file count, found media, metadata count, current path, and live progress indicator.
- Added active scan status API for the dashboard.
- Total indexed media count is shown on the home page.

# KINORA Server 0.6.31 – poprawka błędu ładowania bibliotek

## 0.6.31
- Naprawiono zakres zmiennej `icons` w `loadLibraries()`. Ikony są teraz definiowane przed warunkowym renderowaniem paska kategorii, dzięki czemu widok kolekcji i karty bibliotek nie kończą się błędem `icons is not defined`.

## 0.6.29
- Uporządkowano nawigację boczną: przewijanie menu przy krótszych ekranach i widoczne pozycje administracyjne.
- Dodano dynamiczną listę kategorii/bibliotek w menu.
- Przebudowano widok zarządzania bibliotekami: jasny przycisk dodawania kategorii, czytelna lista przypisanych ścieżek oraz osobna akcja dodawania katalogów.
- Dodano automatyczne przewinięcie do formularza kategorii i formularza ścieżek.

# KINORA Server 0.6.28 – poprawki konfiguracji i logowania

- Kreator pierwszego uruchomienia zbiera login i hasło administratora.
- Usunięto automatyczne tworzenie konta `admin` z nieznanym użytkownikowi hasłem.
- Po instalacji panel zawsze pokazuje ekran logowania; panel administracyjny nie jest wyświetlany bez ważnej sesji.
- Po poprawnym zakończeniu kreatora administrator zostaje zalogowany i otrzymuje sesję.
- Kategorie na pulpicie są budowane z rzeczywistych bibliotek zapisanych w SQLite, a nie ze statycznych kafelków.
- Zachowano SQLite; konfiguracja i konta pozostają w `kinora.db`.

# KINORA Server 0.6.0

Serwer KINORA dla Debian 13 / .NET 10. Aktualizacja zachowuje istniejące biblioteki, ścieżki i indeks plików.

## 0.5.3 — metadane i ustawienia
- Nowa zakładka **Ustawienia** z podziałem na Metadane i dostawców, Serwer i biblioteki oraz Informacje.
- Klucz TMDB API i język metadanych są zapisywane w lokalnej bazie SQLite (`app_settings`). Puste pole klucza przy zapisie nie nadpisuje wcześniej zapisanego klucza.
- Test połączenia TMDB z czytelnym komunikatem błędu zamiast cichego ignorowania wyjątków.
- Wyszukiwanie TMDB dla filmów i seriali, pobieranie szczegółów, plakatów, teł, opisów, gatunków, obsady, ocen i czasu trwania.
- Skanowanie bibliotek typu `series` używa endpointu serialowego TMDB; rozpoznawane są także nazwy plików z oznaczeniami SxxExx, Season N i NxN.
- Wyniki metadanych są buforowane w obrębie skanowania, aby nie pytać TMDB ponownie dla każdego odcinka tego samego serialu.
- Biblioteka bez klucza TMDB nadal skanuje pliki, ale zgłasza brak konfiguracji zamiast udawać, że pobrała metadane.
- Dodane pola SQLite `genres`, `cast`, `original_title`; migracja dodaje brakujące kolumny bez kasowania danych.

## Konfiguracja
1. Uruchom serwer i otwórz **Ustawienia → Metadane i dostawcy**.
2. Wklej klucz API v3 TMDB, wybierz język (domyślnie polski) i zapisz.
3. Kliknij **Testuj połączenie**. Komunikat pokaże konkretny błąd HTTP/API lub potwierdzi działanie.
4. Wybierz bibliotekę i uruchom skanowanie ponownie, aby uzupełnić już zaindeksowane pliki.

Można też ustawić `KINORA_TMDB_API_KEY` w środowisku usługi. Klucz z bazy ma pierwszeństwo. Nie udostępniaj panelu administracyjnego publicznie bez uwierzytelniania i HTTPS — ustawienia zawierają klucz API.

TMDB API: https://developer.themoviedb.org/docs

## Budowanie na Debianie 13
```bash
dotnet restore
dotnet build -c Release
dotnet publish -c Release -r linux-x64 --self-contained true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -o publish/linux-x64
```

Dane domyślnie trafiają do `/var/lib/kinora`; można zmienić katalog przez `KINORA_DATA_DIR`.

**Uwaga:** paczka została przygotowana bez .NET SDK w środowisku roboczym, więc nie deklaruję potwierdzonej kompilacji. Należy wykonać `dotnet build` na Debianie przed wdrożeniem. Nie wyciszam ostrzeżenia NU1903 dotyczącego zależności SQLite.

## Inteligentna identyfikacja mediów (0.5.7)

KINORA odczytuje teraz osadzone tagi plików przez `ffprobe` (FFmpeg), jeśli narzędzie jest zainstalowane. Wykorzystuje tytuł i rok z metadanych kontenera jako pierwszy wybór do wyszukiwania TMDB, a gdy ich brakuje — oczyszczoną nazwę pliku. Zapisuje osobno tytuł źródłowy, rok źródłowy, języki ścieżek audio i napisów oraz rozpoznane flagi wydania (np. MULTI, REMASTERED, HDR).

Na Debianie zalecana instalacja narzędzia:

```bash
sudo apt update
sudo apt install -y ffmpeg
ffprobe -version
```

Brak `ffprobe` nie zatrzymuje skanowania — KINORA przechodzi wtedy do analizy nazwy pliku. Ścieżkę do programu można ustawić zmienną `KINORA_FFPROBE_PATH`.


## Biblioteka 0.5.7
Lista mediów korzysta z paginacji serwerowej (48 pozycji na stronę), wyszukiwania po tytule źródłowym i oryginalnym oraz sortowania po tytule, roku, ocenie i dacie modyfikacji pliku.

## 0.5.9 — szczegóły i podział biblioteki

- Karty biblioteki otwierają szczegółowy widok pozycji z plakatem, tłem, opisem, gatunkami, obsadą i informacjami o pliku.
- Dodano osobne filtry: Wszystko, Filmy i Seriale.
- Typ pozycji (film/serial) jest zapisywany w SQLite podczas przypisywania metadanych TMDB.
- Dodano endpoint `GET /api/v1/media/{id}` do pobierania szczegółów pojedynczej pozycji.
- Odświeżanie metadanych uwzględnia zapisany typ pozycji.
- Dotychczasowa baza jest migrowana automatycznie przez dodanie kolumny `media_type`; istniejące rekordy otrzymują domyślnie typ `movie`.

## Wersja 0.5.9 – odtwarzanie i postęp

- Odtwarzanie pliku z biblioteki przez `/api/v1/media/{id}/stream` z obsługą żądań HTTP Range (przewijanie w odtwarzaczu).
- `/api/v1/media/{id}/playback` zwraca adres strumienia, zapisany punkt wznowienia i znalezione napisy zewnętrzne.
- Napisy `.srt` są konwertowane do WebVTT podczas udostępniania; `.vtt` są serwowane bezpośrednio.
- Postęp oglądania jest zapisywany w SQLite (`playback_progress`) i automatycznie wznawiany przy następnym uruchomieniu.
- Odtwarzacz korzysta z natywnego elementu HTML5 Video. Rzeczywista obsługa kontenera i kodeków zależy od przeglądarki; pliki MKV i nieobsługiwane kodeki będą wymagały kolejnego etapu z transkodowaniem FFmpeg.

Nowe API:
- `GET /api/v1/media/{id}/playback`
- `GET /api/v1/media/{id}/stream`
- `GET /api/v1/media/{id}/subtitles/{index}`
- `GET /api/v1/media/{id}/progress`
- `PUT /api/v1/media/{id}/progress` z JSON: `{ "positionSeconds": 120, "durationSeconds": 5400 }`


## 0.6.0 — rozdzielenie serwera i klientów

KINORA jest serwerem multimediów. Panel WWW służy wyłącznie do administracji serwerem, bibliotekami, metadanymi i diagnostyką. Nie zawiera odtwarzacza w przeglądarce ani funkcji oglądania treści.

Aplikacje klienckie (TV, telefon, Nintendo Switch i inne) komunikują się bezpośrednio z API serwera. Zachowane zostały endpointy przeznaczone dla klientów:
- `GET /api/v1/media/{id}/playback` — informacje potrzebne klientowi do rozpoczęcia odtwarzania i wznowienia;
- `GET /api/v1/media/{id}/stream` — strumień pliku z obsługą HTTP Range;
- `GET /api/v1/media/{id}/subtitles/{index}` — napisy zewnętrzne;
- `GET /api/v1/media/{id}/progress` oraz `PUT .../progress` — postęp oglądania.
- `GET /api/v1/server/capabilities` — deklaracja funkcji serwera i kontraktu API.

Panel administracyjny nie wywołuje tych endpointów do odtwarzania. Usunięcie odtwarzacza WWW nie usuwa możliwości odtwarzania w aplikacjach klienckich.

**Bezpieczeństwo:** przed udostępnieniem serwera poza zaufaną siecią należy wdrożyć uwierzytelnianie użytkowników/klientów, autoryzację bibliotek i sesji oraz HTTPS. Nie wystawiaj obecnej wersji API bezpośrednio do Internetu.


## Użytkownicy, logowanie i aktywność (0.6.4)

KINORA 0.6.4 dodaje konta użytkowników, logowanie i tokeny Bearer. Hasła są przechowywane jako PBKDF2-HMAC-SHA256 (310 000 iteracji); tokeny są losowe i w SQLite zapisywany jest wyłącznie ich SHA-256.

### Pierwsze konto administratora

Przed pierwszym uruchomieniem ustaw silny sekret bootstrap, np. w systemd override: `KINORA_BOOTSTRAP_KEY=<długi-losowy-sekret>`. Następnie wykonaj jednorazowo:

```bash
curl -X POST http://127.0.0.1:8787/api/v1/auth/bootstrap \
  -H 'Content-Type: application/json' \
  -d '{"bootstrapKey":"TWÓJ_SEKRET_BOOTSTRAP","username":"admin","password":"TU_MOCNE_HASŁO_MIN_12_ZNAKÓW","displayName":"Administrator"}'
```

Zapisz `accessToken` z odpowiedzi. Panel → Użytkownicy i aktywność → wklej token administratora. Token jest ważny 30 dni; endpoint logout go unieważnia. Po utworzeniu administratora endpoint bootstrap odmawia kolejnego utworzenia konta.

### Aplikacje klienckie

1. `POST /api/v1/auth/login` z `{ "username": "...", "password": "..." }` i zachowaj token Bearer.
2. Przy starcie oglądania wyślij `POST /api/v1/client/sessions/start` z `mediaId`, `deviceName`, `deviceType`, `platform`, `appVersion`, `clientName`.
3. Co ok. 30 sekund wysyłaj `POST /api/v1/client/sessions/{sessionId}/heartbeat` z `positionSeconds`, `durationSeconds`, `state`, opcjonalnie `bitrateKbps`, `videoCodec`, `audioCodec`, `transcodeMode`.
4. Przy zakończeniu wyślij `POST /api/v1/client/sessions/{sessionId}/stop` z pozycją, czasem trwania i `completed`.
5. Każde żądanie klienta zawiera `Authorization: Bearer <accessToken>`.

### API administracyjne

- `GET /api/v1/admin/users` / `POST /api/v1/admin/users` / `PUT /api/v1/admin/users/{id}/enabled`
- `GET /api/v1/admin/activity/live`
- `GET /api/v1/admin/activity/history?limit=100&userId=...`

Endpointy administracyjne wymagają tokenu administratora. Sesje uznawane są za aktywne, jeśli heartbeat dotarł w ciągu ostatnich 2 minut. Historia oglądania powstaje po wywołaniu endpointu stop. Aplikacje klienckie muszą implementować opisane wywołania, aby raportować rzeczywistą aktywność.

**Uwaga dotycząca migracji:** tabele użytkowników, tokenów, sesji i historii są tworzone automatycznie w istniejącej bazie SQLite; istniejąca biblioteka mediów pozostaje bez zmian. W tej wersji dotychczasowe endpointy biblioteki i ustawień nie są jeszcze globalnie objęte autoryzacją — nie wystawiaj panelu/API bezpośrednio do Internetu.


## Automatyczne pierwsze uruchomienie i API (0.6.5)

Konto administratora tworzysz samodzielnie w kreatorze pierwszego uruchomienia. Ustawiasz własny login i hasło (minimum 12 znaków); nie ma domyślnego konta ani losowego hasła. Po zakończeniu kreatora panel otwiera się na formularzu logowania. Dostęp do panelu jest blokowany do czasu poprawnego zalogowania.

Panel zawiera zakładkę **API i integracje**. Administrator może generować osobne klucze Bearer dla aplikacji, przypisywać je do użytkowników, przeglądać listę i unieważniać klucze. Surowy klucz jest pokazywany tylko w chwili generowania; w bazie przechowywany jest jego hash. Dokumentacja endpointów jest dostępna pod `GET /api/v1/openapi`.

Nie wystawiaj serwera bez HTTPS i odpowiedniej zapory sieciowej.


## Kreator pierwszego uruchomienia (0.6.7)

Przy nowej instalacji panel uruchamia kreator konfiguracji przed pokazaniem pulpitu. Kreator pozwala ustawić nazwę serwera, utworzyć biblioteki (filmy, seriale, muzyka, zdjęcia lub mieszane), przypisać do nich wiele istniejących katalogów, skonfigurować klucz TMDB i język metadanych oraz zdecydować, czy skanowanie ma ruszyć automatycznie po zapisaniu konfiguracji. Konfiguracja jest przechowywana w SQLite. Istniejące instalacje z bibliotekami nie są ponownie kierowane do kreatora.

Ścieżki katalogów muszą istnieć i być dostępne dla użytkownika systemowego uruchamiającego KINORA. Skanowanie odbywa się w tle; jego postęp można sprawdzić w panelu. Ustawienia i biblioteki można później modyfikować w zwykłych zakładkach panelu.

Endpointy kreatora: `GET /api/v1/setup/status` oraz `POST /api/v1/setup/complete`. Endpoint zakończenia konfiguracji jest dostępny tylko do czasu ustawienia `setup_completed` lub wykrycia istniejących bibliotek.


## Udziały sieciowe SMB / NFS (0.6.7)

Instalator Debiana doinstalowuje `cifs-utils`, `nfs-common` i ograniczonego pomocnika `/usr/lib/kinora/kinora-storage-helper`. Panel Zarządzanie bibliotekami pozwala administratorowi podłączać i odmontowywać udziały SMB/CIFS oraz NFS. Operacje montowania wymagają zalogowania kontem administratora. Hasło SMB jest przekazywane pomocnikowi przez stdin i zapisywane chwilowo w pliku z prawami 0600 w `/run`, po czym plik jest usuwany. Montowania KINORA trafiają do `/mnt/kinora/<nazwa>`.

Aktualizacja istniejącej instalacji: uruchom ponownie `sudo bash install-debian.sh ./kinora-server` z katalogu projektu, aby doinstalować pomocnika i regułę sudoers. Zmiana `NoNewPrivileges` jest wymagana, ponieważ systemd inaczej blokuje kontrolowane wywołanie pomocnika przez sudo.

## 0.6.9 – rozpoznawanie odcinków

- Skaner rozpoznaje nazwy odcinków w formatach `Serial.S01E02`, `Serial.1x02` oraz `Serial.S01.02`.
- Zapisuje nazwę serialu, sezon, numer odcinka, opcjonalny tytuł odcinka i oznaczenie odcinków specjalnych w SQLite.
- Dodano `GET /api/v1/series` do pobierania katalogu sezonów i liczby odcinków.
- Dodano `GET /api/v1/media/{id}/episode` do pobierania informacji o odcinku.
- Migracja dodaje kolumny bez usuwania istniejących danych. Pliki multimedialne nie są modyfikowane.


## 0.6.11 – napisy zewnętrzne

- Wykrywanie napisów obok pliku w formatach SRT, VTT, ASS i SSA.
- Dopasowanie po pełnej nazwie pliku bazowego z separatorem (kropka, spacja, podkreślenie lub myślnik), aby uniknąć fałszywych dopasowań.
- Rozpoznawanie kodów językowych m.in. PL/POL, EN/ENG, DE, FR, ES, IT, JA/JPN, UKR, RUS, PT i NL.
- Konwersja SRT oraz ASS/SSA do WebVTT na potrzeby klientów odtwarzających.
- Oznaczenie napisów forced w etykiecie, jeśli taki sufiks występuje w nazwie.

Przykłady: `Film.pl.srt`, `Film.en.forced.srt`, `Film.ass`, `Film.spa.vtt`.

## Trickplay (0.6.13)

KINORA can generate seek-preview sprite sheets using FFmpeg/ffprobe. Install `ffmpeg` on Debian (`sudo apt install ffmpeg`). Optional executable overrides: `KINORA_FFMPEG_PATH` and `KINORA_FFPROBE_PATH`.

- `POST /api/v1/media/{id}/trickplay/generate` queues generation.
- `GET /api/v1/media/{id}/trickplay/status` returns generation state.
- `GET /api/v1/media/{id}/trickplay/index.vtt` returns WebVTT cues.
- `GET /api/v1/media/{id}/trickplay/{000}.jpg` serves a sprite sheet.

Thumbnails are sampled every 10 seconds at 160x90 and packed into 10x10 JPEG sprite sheets under `$KINORA_DATA_DIR/trickplay/{mediaId}`. Source media is read-only. Generation runs in the background. The initial implementation creates one sprite sheet sequence per media item and does not alter playback files.


## v0.6.14 – Trickplay administration
- Added administrator-only Trickplay overview, cache size and per-item state in the server management panel.
- Added per-media generation retry and cache deletion controls; source media is never deleted.
- Protected administrative Trickplay generation and cache management endpoints with admin Bearer authentication.
- No client applications or playback UI were changed.


## 0.6.15 – monitoring hosta
- Dodano widok administracyjny monitoringu serwera: CPU, load average, uptime, RAM, dyski, temperatury (jeśli host udostępnia czujniki), procesy FFmpeg/FFprobe oraz pamięć i wątki procesu KINORA.
- Szczegółowy endpoint `GET /api/v1/admin/system/metrics` wymaga tokenu administratora.
- Widok odświeża dane co 5 sekund, tylko gdy jest otwarty.
- Monitoring jest tylko do odczytu; nie zatrzymuje ani nie zmienia procesów systemowych.


## 0.6.16 – diagnostyka administracyjna

Panel Monitoring serwera udostępnia teraz diagnostykę administratora: kontrolę integralności SQLite (`PRAGMA integrity_check`), możliwość zapisu w katalogu danych, dostępność FFmpeg/FFprobe, dostępność ścieżek bibliotek oraz progi zajętości dysków (ostrzeżenie od 85%, krytyczny od 95%). Endpoint `GET /api/v1/admin/system/diagnostics` wymaga tokenu administratora. Diagnostyka jest tylko odczytowa poza krótkim plikiem testowym tworzonym i usuwanym w katalogu danych.


## 0.6.17 — historia monitoringu i alerty

- Monitoring hosta zapisuje próbki CPU i RAM w SQLite co 5 minut.
- Panel administracyjny pokazuje historię z ostatnich 24 godzin lub 7 dni.
- Próbki są przechowywane przez 30 dni; zamknięte alerty przez 90 dni.
- Alerty wysokiego użycia CPU/RAM tworzone są po przekroczeniu 85% (ostrzeżenie) lub 95% (krytyczny) i zamykane po powrocie poniżej progu.
- Nowe endpointy administratora: `GET /api/v1/admin/system/history?hours=24|168` oraz `GET /api/v1/admin/system/alerts?limit=50`.
- Zbieranie działa w tle, niezależnie od otwarcia panelu. Pierwsze próbki pojawią się po uruchomieniu procesu i pierwszym cyklu monitoringu.


## 0.6.19 – Centrum zdarzeń

Panel administracyjny zawiera dziennik zdarzeń z filtrowaniem po poziomie, kategorii i wyszukiwaniu. Wpisy są przechowywane w SQLite (`event_log`). Zdarzenia obejmują uruchomienie serwera i wykonanie diagnostyki; retencja może być czyszczona ręcznie z poziomu panelu (domyślnie usuwa wpisy starsze niż 90 dni). Endpointy wymagają roli administratora: `GET /api/v1/admin/events`, `GET /api/v1/admin/events/summary`, `POST /api/v1/admin/events/cleanup`.


## 0.6.20 — Kopie zapasowe i odtwarzanie

- Panel administracyjny otrzymuje zakładkę **Kopie zapasowe**.
- Kopie wykonywane są przez SQLite Online Backup API, więc uwzględniają dane z WAL.
- Kopia obejmuje bazę `kinora.db`: ustawienia, użytkowników, tokeny, biblioteki, indeks multimediów, postęp, historię aktywności, monitoring i dziennik zdarzeń. Nie kopiuje źródłowych filmów, seriali, udziałów sieciowych ani cache Trickplay.
- Można ręcznie utworzyć kopię, pobrać ją, przywrócić lub usunąć. Każda kopia przechodzi `PRAGMA integrity_check` przed udostępnieniem.
- Przy przywracaniu KINORA automatycznie tworzy kopię `pre-restore` bieżącej bazy. Po przywróceniu zalecany jest restart usługi.
- Automatyczna kopia jest wykonywana co 24 godziny po uruchomieniu procesu; zachowywanych jest maksymalnie 14 automatycznych kopii.
- Pliki znajdują się w `${KINORA_DATA_DIR}/backups` (domyślnie `/var/lib/kinora/backups`).

API administratora (Bearer token roli admin):
- `GET /api/v1/admin/backups` — lista kopii.
- `POST /api/v1/admin/backups` — utworzenie kopii ręcznej.
- `GET /api/v1/admin/backups/{fileName}/download` — pobranie kopii.
- `POST /api/v1/admin/backups/{fileName}/restore` — przywrócenie kopii.
- `DELETE /api/v1/admin/backups/{fileName}` — usunięcie kopii.

Kopie zawierają dane uwierzytelniające i klucze API zapisane w bazie. Katalog kopii powinien mieć dostęp wyłącznie dla użytkownika usługi KINORA i administratorów systemu; nie należy udostępniać go przez WWW poza kontrolowanym endpointem administratora.


## 0.6.21 – centrum aktualizacji (etap bezpiecznego stagingu)
- Panel administracyjny pozwala skonfigurować adres manifestu HTTPS, sprawdzić wersję i pobrać paczkę wydania.
- Manifest JSON: `version`, `downloadUrl`, `sha256` (64 znaki hex), opcjonalnie `notes`.
- Pobranie ograniczone do 500 MiB; manifest do 1 MiB; przekierowania poza HTTPS są odrzucane.
- SHA-256 jest sprawdzany przed przeniesieniem paczki do `$KINORA_DATA_DIR/updates`.
- Paczka nie jest automatycznie instalowana. Ten etap nie podmienia binarki ani nie restartuje usługi; automatyczna instalacja/rollback wymagają ustalenia docelowego formatu artefaktu wydania i ścieżki instalacyjnej.
- Endpointy administratora: `GET/POST /api/v1/admin/updates/config`, `GET /api/v1/admin/updates/check`, `POST /api/v1/admin/updates/stage`, `GET /api/v1/admin/updates/staged`.


## 0.6.22 — instalacja aktualizacji i rollback

- Dodano root-owned `kinora-update-helper` do instalacji zweryfikowanych paczek ZIP.
- Paczka musi zawierać dokładnie `kinora-server` oraz `version.txt` w katalogu głównym.
- Instalator ponownie weryfikuje SHA-256, wersję i typ ELF przed podmianą.
- Poprzednia binarka jest zachowywana w `/opt/kinora/rollback`.
- Po restarcie usługi wykonywany jest test `/health`; niepowodzenie powoduje automatyczny rollback.
- Panel Aktualizacje udostępnia przycisk instalacji dla przygotowanych paczek.
- Szczegóły formatu paczki i manifestu: `UPDATE-MANIFEST.md`.

Uwaga: instalacja wymaga ponownego uruchomienia `install-debian.sh`, aby wdrożyć uprzywilejowany helper i regułę sudoers.


## 0.6.25 – Update history, manual rollback and SQLite schema baseline

- Added administrator-only update history API and rollback-point inventory.
- Added administrator-triggered manual rollback with binary validation, safety copy of the currently installed executable, service restart and `/health` verification.
- Failed rollback attempts restore the executable that was active before the rollback attempt.
- Added SQLite `schema_migrations` baseline and `PRAGMA user_version` marker (schema version 1); existing column additions remain idempotent.
- Added update/rollback history panel and schema version display.
- Rollback points created by this release use `/opt/kinora/rollback/kinora-server-<UTC timestamp>.rollback`.


## 0.6.25 – SQLite native dependency security and compile fix

- Fixed `Path.GetDirectoryName` call in season-folder parsing (the previous `Directory.GetDirectoryName` did not compile).
- Kept SQLite as the only database engine and retained `Microsoft.Data.Sqlite`.
- Added `SQLitePCLRaw.bundle_e_sqlite3` 3.0.5 as a direct dependency to override the vulnerable transitive 2.1.11 native bundle and use SQLite 3.53.4+.
- Guarded `File.SetUnixFileMode` on non-Windows platforms to avoid CA1416 platform analyzer warning.


## 0.6.28 – Trickplay queue and progress fix
- Trickplay generation requests are idempotent: already-running and already-generated jobs return their real state instead of HTTP 409 Conflict.
- Admin summary includes progress and FFmpeg error details.
- Trickplay panel automatically refreshes while jobs are active and displays progress bars and actionable error messages.


## Odzyskiwanie konta administratora (aktualizacja istniejącej instalacji)

Jeśli starsza wersja utworzyła konto z losowym hasłem, a plik `first-run-admin.txt` nie istnieje, można jednorazowo ustawić nowe dane przez zmienne środowiskowe usługi systemd. Wykonaj `sudo systemctl edit kinora` i dodaj:

```ini
[Service]
Environment=KINORA_ADMIN_RESET_USERNAME=administrator
Environment=KINORA_ADMIN_RESET_PASSWORD=TU_WSTAW_SILNE_HASLO_MIN_12_ZNAKOW
```

Następnie `sudo systemctl daemon-reload && sudo systemctl restart kinora`. Po komunikacie o zmianie danych usuń te dwie linie z override i ponownie wykonaj `daemon-reload` oraz `restart`. Operacja nie usuwa użytkowników, bibliotek ani danych SQLite; unieważnia dotychczasowe tokeny administratora.

## 0.6.28 – SQLite credentials and mandatory login
- Administrator username and PBKDF2 password hash are stored in the SQLite `users` table.
- First-run setup no longer creates an authenticated session or returns a bearer token.
- After setup completes, the browser displays the login form and requires explicit administrator authentication.
- On page load, setup status is checked before showing the login form, so a fresh installation starts in the setup wizard.
- No administrator password is written to a text file or systemd environment variable by the setup flow.


## 0.6.39
- Naprawiono błąd `total is not defined` w monitorze skanowania bibliotek.
- Dodano przycisk „Skanuj całą bibliotekę” na stronie głównej.
- Uruchamianie skanowania z pulpitu i z zarządzania bibliotekami korzysta ze wspólnej obsługi i pokazuje liczbę uruchomionych/pominiętych bibliotek.


## 0.6.39
- Przebudowano nawigację panelu na trzy czytelne grupy: Najważniejsze, Serwer i Administracja.
- Skrócono i uporządkowano etykiety, dodano przewijanie menu niezależne od stopki.
- Skróty na pulpicie prowadzą bezpośrednio do najczęstszych zadań.
- Lista zasobów ukrywa systemowe i kontenerowe punkty montowania; pokazuje tylko zasoby multimedialne, NFS/SMB oraz wskazane katalogi danych.


## 0.6.39
- Przebudowano widok mobilny na wzór aplikacji Android: dolna nawigacja, kompaktowy pasek górny, kafelki i układ responsywny.
- Dodano menu „Więcej” dla pozostałych funkcji administracyjnych, bez usuwania dostępu do modułów.
- Widok desktopowy zachowuje boczną nawigację.


## 0.6.39
- Rzeczywista przebudowa mobilnego interfejsu w kierunku aplikacji Android: pełnoekranowy hero, dolny dock z centralnym logo, kafelki kategorii i poziomy carousel plakatów.
- Dodano sekcję „Ostatnio dodane” pobieraną z API biblioteki.
- Ukryto klasyczny sidebar na małych ekranach i dopracowano karty, statystyki, skanowanie oraz widok biblioteki.


## 0.6.39
- Przebudowano cały shell aplikacji na wszystkich szerokościach ekranu, nie tylko w mobilnym media query.
- Ukryto klasyczny sidebar i przeniesiono główną nawigację do stałego dolnego docka.
- Przeprojektowano topbar, hero, kategorie, karty statystyk, skanowanie, plakaty i bibliotekę.


## 0.6.39
- Zastąpiono mały, pływający dolny dock pełnoszerokim paskiem nawigacji przy dolnej krawędzi.
- Dodano wszystkie główne sekcje panelu jako bezpośrednie linki: Start, Biblioteka, Biblioteki, Użytkownicy, Trickplay, Monitoring, API, Zdarzenia, Kopie, Aktualizacje i Ustawienia.
- Umieszczono centralne logo KINORA; na telefonach pasek przewija się poziomo, aby wszystkie pozycje pozostały dostępne.
- Zachowano routing istniejących stron.


## 0.6.41 — Bottom-sheet navigation and unified cinema UI
- Replaced the full-width bottom navigation with a left-side administration menu modeled on Emby Server sections.
- Grouped existing KINORA pages into Server, Content, Devices and Advanced.
- Added a slide-out drawer for smaller screens and a persistent sidebar on desktop.
- Preserved the existing movie/series details dialog and its open/close behavior.
- No database schema, API, media detail modal, or GitHub repository changes.
