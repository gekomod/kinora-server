# Pluginy KINORA Server

Plugin dodaje serwerowi nowe funkcje. To kod C#, który serwer sam buduje do pliku DLL. Nie potrzebujesz .NET SDK ani restartu serwera.

> **Plugin działa z prawami serwera.** Ma dostęp do kont, kluczy i plików, których używa serwer. Dodawaj tylko pluginy, którym ufasz. Filmy przed zmianą chroni `:ro` przy folderze w `docker-compose.yml`.

## Dodawanie

Panel → **Pluginy** → **Dodaj plugin**:

- **adres na GitHubie:** `https://github.com/autor/plugin` albo folder w repozytorium: `https://github.com/autor/repo/tree/main/folder`. Przycisk „Aktualizuj” pobiera później nowszą wersję;
- **plik** `.cs`, `.zip` z kodem albo gotowy `.dll` (lub `.zip` z bibliotekami);
- **ręcznie:** folder z plikami w `plugins/` w folderze danych. Musi go móc czytać i zapisywać użytkownik kontenera (1000:1000).

Nowy plugin jest wyłączony, dopóki go nie włączysz. Jeśli serwer padnie przy uruchamianiu pluginu, następnym razem wstanie bez niego.

## Pierwszy plugin

```csharp
[Plugin("Mój plugin", "1.0", Author = "Ja", Description = "Zapisuje nowe filmy w dzienniku.")]
[Setting("prefix", "Tekst przed tytułem", Default = "Nowy film")]
public class MojPlugin : KinoraPlugin
{
    public override async Task OnMediaAddedAsync(IReadOnlyList<MediaItem> added, CancellationToken stop)
    {
        foreach (var film in added) await Kinora.LogAsync(Kinora.Setting("prefix"), film.Title);
    }
}
```

W pluginie musi być dokładnie jedna klasa, która dziedziczy po `KinoraPlugin` i ma atrybut `[Plugin]`. Nazwa pluginu jest jego identyfikatorem: ta sama nazwa oznacza aktualizację. Najczęstsze `using` (`System`, `System.Linq`, `System.Net.Http.Json`, `Kinora.Plugins` i podobne) są dodane.

Pełne przykłady: [Powiadomienia Discord](examples/plugins/discord/Plugin.cs), [Powiadomienia Telegram](examples/plugins/telegram/Plugin.cs), [Mało miejsca na dysku](examples/plugins/miejsce/Plugin.cs), [Podsumowanie tygodnia](examples/plugins/tydzien/Plugin.cs), [Brakujące odcinki](examples/plugins/odcinki/Plugin.cs), [Co obejrzeć](examples/plugins/obejrzec/Plugin.cs), [Pomiń czołówkę](examples/plugins/czolowki/Plugin.cs), [Radarr](examples/plugins/radarr/Plugin.cs), [Sonarr](examples/plugins/sonarr/Plugin.cs), [Import użytkowników z Jellyfin](examples/plugins/jellyfin/Plugin.cs). Wszystkie typy: [PluginApi.cs](Plugins/PluginApi.cs).

## Co można nadpisać

| Metoda | Kiedy |
|---|---|
| `StartAsync` | włączenie, start serwera, zapis ustawień; ma 30 sekund |
| `StopAsync` | wyłączenie; ma 5 sekund |
| `OnMediaAddedAsync` | po skanowaniu, lista nowych filmów i odcinków. Plik przeniesiony lub o zmienionej nazwie też jest nowy |
| `OnPlaybackStartedAsync`, `OnPlaybackStoppedAsync` | gdy aplikacja zgłosi początek i koniec. Nagle wyłączony telewizor może nie zgłosić końca |
| `OnTitleRequestedAsync` | domownik poprosił w aplikacji o film lub serial. Od 0.6.78 |
| `OnTitleDecidedAsync` | administrator kliknął „Dodam” (`accepted`) albo „Odrzuć”; raz dla tytułu, nawet gdy prosiło kilka osób. Od 0.6.80 |
| `OnErrorAsync` | błąd serwera w Dzienniku |
| `CheckPasswordAsync` | pierwsze logowanie na konto dodane przez ten plugin; ma 15 sekund i może działać równolegle z innymi. Od 0.6.68 |
| `OnAskedAsync` | inny plugin pyta przez `AskPluginAsync`; odpowiedź to tekst, np. JSON. Od 0.6.82 |
| `PageAsync` | nieobowiązkowa strona pluginu w panelu, opis niżej. Od 0.6.69 |
| `ChoicesAsync` | lista do pola `SettingKind.Choice`, gdy ktoś otworzy ustawienia. `Setting` zwraca wtedy to, co wpisano w formularzu, a `StartAsync` tej kopii nie działa. Od 0.6.83 |
| `OnTimerAsync` | co `Every`, najczęściej co 10 sekund |

Wywołania przychodzą po kolei. Wyjątek trafia do Dziennika, a plugin działa dalej. Długie prace przerywaj, gdy `stop` zostanie anulowany.

## Co daje `Kinora`

- `Setting("klucz")`, `IsOn("klucz")` – ustawienia z panelu. Rodzaje pól: `Text`, `Secret`, `Number`, `Switch`, a od 0.6.83 `Choice`: lista z `ChoicesAsync`, puste oznacza pierwszą pozycję.
- `GetMediaAsync()` – filmy i odcinki w bibliotece. `Added` to data pliku, a nie dodania do biblioteki.
- `GetWatchedAsync("login")` – numery obejrzanych filmów i odcinków; bez loginu: obejrzanych przez kogokolwiek. Od 0.6.65.
- `GetUsersAsync()` – konta: login, nazwa, czy czeka na pierwsze logowanie. Od 0.6.69.
- `AddUserAsync("login", "nazwa")` – nowe konto bez hasła. Pierwsze hasło sprawdza `CheckPasswordAsync`, a serwer je zapamiętuje. Od 0.6.68.
- `AddWatchedAsync("login", obejrzane, "skąd")` – dopisuje obejrzane i historię. Nowsze wpisy w Kinorze zostają. Od 0.6.68.
- `TmdbAsync("tv/1399")` – odpowiedź TMDB w języku serwera, z kluczem serwera. Od 0.6.65.
- `IsAnyoneWatchingAsync()` – czy ktoś teraz ogląda. Ciężka praca na dyskach powinna wtedy poczekać. Od 0.6.79.
- `ReadAudioAsync(numer, od, długość, próbek na sekundę)` – dźwięk pierwszej ścieżki. Serwer czyta jeden plik naraz i powoli. Od 0.6.79.
- `SetIntroAsync(numer, początek, koniec)` – czołówka odcinka; aplikacje pokażą „Pomiń czołówkę”, dopóki plugin działa. Od 0.6.79.
- `SetCreditsAsync(numer, początek, koniec)` – napisy końcowe odcinka; aplikacje pokażą na nich kartę następnego odcinka. Od 0.6.86.
- `AskPluginAsync("sonarr", pytanie)` – pyta inny plugin po jego identyfikatorze; null, gdy go nie ma lub jest wyłączony. Przykład: „Brakujące odcinki” i „Sonarr”. Od 0.6.82.
- `LogAsync(tytuł, szczegóły)` – wpis w Dzienniku.
- `Http` – klient HTTP z limitem 30 sekund.
- `DataFolder` – folder na własne pliki; zostaje po aktualizacji pluginu.
- `ServerName`, `ServerVersion`.

## Własna strona

Plugin, który nadpisze `PageAsync`, dostaje stronę w panelu: pozycję w menu i przycisk „Otwórz”. Zwróć samą treść HTML:

```csharp
public override Task<string> PageAsync(PageRequest request, CancellationToken stop)
{
    if (request.Action == "zapisz") _imie = request["imie"];
    return Task.FromResult($"""
        <form class="card pad row">
          <label class="field">Imię<input name="imie" required value="{WebUtility.HtmlEncode(_imie)}"></label>
          <button class="pill main" data-action="zapisz">Zapisz</button>
        </form>
        """);
}
```

- Kliknięcie przycisku z `data-action` wywołuje `PageAsync` ponownie, z polami formularza, w którym leży przycisk. Panel pokazuje nową treść.
- `data-refresh="5"` na dowolnym elemencie odświeża stronę co 5 sekund, na przykład podczas długiej pracy.
- Działają style panelu: `card`, `pad`, `row`, `stack`, `pill`, `pill main`, `field`, `t` (tabela), `muted`, `small`, `err`, `accent`.
- Obcy tekst (tytuły, nazwy, odpowiedzi serwerów) przepuść przez `WebUtility.HtmlEncode` z `System.Net`.
- Strona działa w osobnej ramce bez dostępu do panelu i sesji administratora. Rozmawia tylko ze swoim pluginem.

## Biblioteki

Serwer nie pobiera pakietów NuGet. Potrzebne pliki `.dll` dołącz do paczki `.zip` lub repozytorium, obok kodu. Działają tylko biblioteki .NET, bez plików natywnych.
