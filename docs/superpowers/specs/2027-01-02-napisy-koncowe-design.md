# Napisy końcowe i karta „Następny odcinek”

## Cel
Serial ogląda się bez sięgania po pilota i bez nagłego przeskoku do kolejnego odcinka.
Wykrywa serwer (plugin „Pomiń czołówkę”), aplikacje tylko pokazują wynik.

## Serwer
- Plugin „Pomiń czołówkę” czyta dodatkowo ostatnie minuty odcinka i szuka w nich muzyki powtarzającej się w sezonie.
  Te same zasady co dla czołówek: nocą, po jednym pliku, powoli, tylko gdy nikt nie ogląda.
- Strona pluginu ma kolumnę „Napisy końcowe”.
- Nowa metoda dla pluginów: `SetCreditsAsync(numer, początek, koniec)`. `SetIntroAsync` bez zmian.
- `/MediaSegments/{id}` podaje też typ `Outro`. Pytanie o sam `Intro` daje to co dotąd, więc starsze aplikacje działają bez zmian.
- Przerobienie filmu z 4K zachowuje czasy napisów końcowych.

## Aplikacje (Android, Windows, Switch, Samsung/LG, przeglądarka)
Karta „Następny odcinek” z przyciskami „Odtwórz teraz” i „Anuluj”:
- napisy końcowe trwają do końca pliku (zostaje po nich najwyżej 15 s): karta od ich początku, po 10 s rusza następny odcinek;
- brak znacznika albo po napisach jest jeszcze scena: karta na ostatnie 30 s, odliczanie do końca pliku, nic nie jest ucinane;
- „Anuluj” lub Wstecz chowa kartę, a następny odcinek sam już nie rusza;
- pauza zatrzymuje odliczanie; bez automatycznego włączania karta nie odlicza;
- ostatni odcinek sezonu: bez karty.

„Pomiń napisy końcowe” widać tylko wtedy, gdy po napisach jest jeszcze scena.
Ustawienie czołówek: Pytaj (domyślnie), Pomijaj same (każdą raz, można cofnąć), Nie pokazuj.

## Poza zakresem
- Streszczenia i zapowiedzi: w każdym odcinku brzmią inaczej, więc ta metoda ich nie znajdzie.
- iOS (czeka na gałęzi `odtwarzacz-ios`), filmy, przejście do kolejnego sezonu.

## Rozważone podejścia
- Jeden rozbudowany plugin (wybrane): jedna nocna kolejka i jedna strona.
- Osobny plugin: niezależne włączanie, ale powielony kod i kolejka.
- Wykrywanie w aplikacjach: odrzucone, wykrywa serwer.
