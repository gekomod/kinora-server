# Plugin „Radarr”

**Cel:** administrator klika „Dodam” przy prośbie o film, a Radarr sam go szuka i pobiera.

**Podejścia:**
- **Zdarzenie po kliknięciu (wybrane przez użytkownika):** jedno kliknięcie to jedno wysłanie.
- Cykliczne pytanie o zatwierdzone prośby: odrzucone, zbędne zapytania.
- Radarr na stałe w serwerze: obciąża tych, którzy go nie używają.

**Działanie:**
- Serwer: `OnTitleDecidedAsync(prośba, zgoda)`, raz dla tytułu i tylko przy zmianie decyzji.
- Plugin dodaje film po numerze TMDB, monitorowany, z poleceniem szukania. Film obecny w Radarrze bez pliku jest szukany ponownie.
- Gdy Radarr nie odpowiada, film czeka w folderze danych pluginu. Tylko wtedy plugin ponawia próbę co 5 minut. Odrzucenie prośby usuwa film z oczekujących.
- Zły adres, klucz, folder lub profil widać przy zapisie ustawień.

**Poza zakresem:** seriale (Sonarr), usuwanie z Radarra, postęp pobierania, zgody sprzed włączenia pluginu.
