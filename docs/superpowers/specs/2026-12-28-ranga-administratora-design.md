# Ranga administratora

**Cel:** zaufana osoba zarządza serwerem ze swojego konta, a właściciel nie może przez to stracić kontroli.

**Podejścia:** (A) wszyscy administratorzy mają równe prawa, najprościej; (B) chroniony właściciel; (C) osobne uprawnienia do działów, za duża przebudowa. Wybrano **B**.

**Zasady**
- Właściciel to administrator o najniższym `id`, czyli konto z kreatora. Nie da się go zdegradować ani usunąć, więc osobna kolumna nie jest potrzebna. To samo konto odzyskuje `KINORA_ADMIN_RESET_*`.
- Rangę nadaje i odbiera tylko właściciel. Własnej zmienić nie może.
- Pozostali administratorzy zarządzają domownikami i swoim kontem. Nie zmienią, nie zablokują, nie usuną ani nie wylogują innego administratora, nie wydadzą na niego klucza API i nie zatwierdzą kodu.
- Panel wymaga administratora w tokenie i na koncie. Odebranie rangi działa od razu i unieważnia tokeny panelu; po nadaniu trzeba zalogować się ponownie. Tokeny aplikacji nigdy nie otwierają panelu.
- Nadanie rangi zdejmuje ograniczenie bibliotek. Konto czekające na pierwsze logowanie starym hasłem musi dostać nowe.

**Tylko dla właściciela, bo omija ochronę konta:** dodawanie, włączanie, aktualizacja i usuwanie pluginów (plugin ma prawa serwera); pobieranie, przywracanie i usuwanie kopii bazy; źródło, instalacja i cofanie aktualizacji. Ustawienia i strony pluginów oraz tworzenie kopii zostają dla wszystkich administratorów.

**Test:** `packaging/docker-test-ranks.py`, uruchamiany też przez `docker-test.sh`.
