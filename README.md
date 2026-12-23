# Upsert Inwentaryzacja

**Praca z Subiektem nexo wymaga zainstalowanego [Upsert API](https://upsert.com.pl/).** Tryb demonstracyjny działa samodzielnie.

<img src="wwwroot/upsert-iw.svg" width="72" alt="Logo Upsert IW">

Aplikacja do liczenia towaru na kolektorach i przygotowania spisów inwentaryzacyjnych (**IS**) w Subiekcie nexo. Magazynier skanuje produkty w przeglądarce. Kierownik porównuje wynik ze stanem ewidencyjnym, zleca ewentualne poprawki i wysyła zatwierdzone spisy do Subiekta przez **Upsert API**.

## Co rozwiązujemy

| Problem w magazynie | Jak pomaga aplikacja |
| --- | --- |
| Dodatkowe stanowiska nexo do samego liczenia | Magazynier korzysta z przeglądarki na kolektorze. Do samego liczenia nie potrzebuje osobnego stanowiska Subiekta ani logowania do nexo. Integracja korzysta z istniejącej instalacji Subiekta i Upsert API. |
| Przerwy w dostępie do Wi‑Fi między regałami | Otwarty spis ma lokalną kolejkę w IndexedDB. Magazynier może dalej skanować w otwartej karcie, a aplikacja dosyła zmiany po odzyskaniu połączenia. Wskaźnik pokazuje stan synchronizacji. |
| Wolne liczenie i ponowne przepisywanie wyników | W trybie **Automatyczny +1** każdy skan dodaje sztukę. W trybie **Ręczny** skan otwiera pole na łączną ilość w danej lokalizacji. Po otwarciu spisu katalog jest dostępny na kolektorze, więc kolejne skany nie czekają na osobny odczyt produktu z nexo. |
| Weryfikacja przed zapisem w ERP | Kierownik widzi ilości policzone, stan ewidencyjny, różnice i rozbicie na lokalizacje. Może zlecić sprawdzenie całego spisu albo konkretnego produktu w konkretnej lokalizacji. Zapis w nexo następuje po zatwierdzeniu przez kierownika. |
| Oczekiwany wynik może sugerować magazynierowi, ile wpisać | Kolektor pokazuje ilość policzoną i znacznik zgodności, gdy suma z lokalizacji zgadza się z migawką. Ilości ewidencyjne i różnice są dostępne w panelu kierownika. |

## Ekrany aplikacji

Zrzuty pokazują dane fikcyjne w trybie demonstracyjnym.

### Kolektor magazynowy

<img src="docs/screenshots/kolektor.png" width="365" alt="Widok kolektora z wyborem lokalizacji, trybami skanowania i listą policzonych pozycji">

### Panel kierownika

<img src="docs/screenshots/panel-kierownika.png" width="950" alt="Panel kierownika ze stanem inwentaryzacji, listą spisów i tabelą różnic ewidencyjnych">

## Wymagania

| Element | Wymaganie |
| --- | --- |
| Kompilacja z kodu | **.NET SDK 10**. Aplikacja używa **ASP.NET Core 10** z HTML, CSS i JavaScriptem, bez osobnego procesu budowania interfejsu. |
| Uruchomienie skompilowanego wydania na Windows | **ASP.NET Core Runtime 10** przy wydaniu korzystającym z zainstalowanego środowiska. Wariant `self-contained` zawiera środowisko .NET. |
| Kolektor lub telefon | Współczesna przeglądarka z obsługą IndexedDB. Skaner powinien wpisywać kod tak jak klawiatura i kończyć odczyt Enterem. Kody i SKU można też wpisywać ręcznie. |
| Praca na rzeczywistych danych | Działający **Subiekt nexo z Upsert API** oraz klucz biznesowy pozwalający pobierać magazyny, asortyment i konfiguracje dokumentów oraz tworzyć spisy IS. Domyślny adres adaptera to `http://localhost:15000/`. |
| Dane | **SQLite** zapisuje spisy i stan inwentaryzacji na komputerze z aplikacją. **IndexedDB** zapisuje katalog otwartego spisu i oczekujące zmiany na urządzeniu magazyniera. |

## Szybki start w trybie demonstracyjnym

Tryb demo korzysta z fikcyjnego katalogu i symuluje zapis IS. W katalogu repozytorium uruchom polecenie

```powershell
dotnet run --project Upsert.Inwentaryzacja.csproj -- --Inventory:Demo=true
```

1. Na komputerze z aplikacją otwórz [panel kierownika](http://localhost:5081) i wybierz **Rozpocznij inwentaryzację**.
2. Otwórz [widok kolektora](http://localhost:5080). Wpisz imię i nazwisko, wybierz **MAG** oraz opcjonalną lokalizację. Rozpocznij spis.
3. Zeskanuj lub wpisz przykładowy kod i zatwierdź Enterem. Wypróbuj oba tryby skanowania.
4. Przekaż spis do kierownika. W panelu odśwież listę i otwórz spis. Zleć ponowne sprawdzenie lub zatwierdź wysyłkę. Zapis w demo zwraca numer zaczynający się od `IS DEMO/`.

| Kod | Towar | Przykładowy stan MAG |
| --- | --- | ---: |
| `5900000000001` | Taśma pakowa 60 mm | 4 |
| `5900000000002` | Karton 300 × 200 mm | 8 |
| `5900000000004` | Folia stretch | 0 |

## Podłączenie Upsert API

```powershell
dotnet run --project Upsert.Inwentaryzacja.csproj
```

W [panelu kierownika](http://localhost:5081) otwórz **Połączenie z Upsert API**, podaj klucz i kliknij **Sprawdź i połącz**. Aplikacja sprawdza połączenie przez `GET /Warehouses` i przechowuje podany klucz w pamięci do restartu. Jeżeli kolektor był już otwarty i pokazał błąd pobierania magazynów, użyj przycisku **Pobierz magazyny ponownie**.

Klucz można też przekazać przez zmienną środowiskową. Przykład w PowerShell 7

```powershell
$env:Inventory__ApiKey = Read-Host 'Klucz Upsert API' -MaskInput
dotnet run --project Upsert.Inwentaryzacja.csproj
```

| Ustawienie | Działanie |
| --- | --- |
| `Inventory__AdapterUrl` | Adres Upsert API. Domyślnie `http://localhost:15000/`. |
| `Inventory__ApiKey` | Klucz biznesowy Upsert API używany przez serwer aplikacji. |
| `Inventory__CountConfigurationId` | Opcjonalny identyfikator konfiguracji spisu IS. Domyślnie aplikacja wybiera konfigurację z katalogu dokumentów adaptera. |
| `Inventory__ProductPageSize` | Rozmiar strony podczas pobierania katalogu. Domyślnie 100. Wartość musi mieścić się w limicie adaptera. |
| `Inventory__CollectorPort` | Port widoku kolektora. Domyślnie `5080`. Na urządzeniu magazyniera użyj adresu IP komputera z aplikacją i tego portu. |
| `Inventory__ManagerPort` | Port panelu kierownika. Domyślnie `5081`. Dostęp przez adres lokalny komputera. |
| `Inventory__DataPath` | Folder baz SQLite. Domyślnie `%LOCALAPPDATA%\Upsert\Inwentaryzacja` w Windows. Tryb pracy używa `inventory.db`, a demo `demo.db`. |
| `Inventory__Demo` | Przełącza tryb demonstracyjny. Domyślnie `false`. |

Aplikacja pobiera magazyny, katalog, szczegóły asortymentu oraz konfigurację dokumentów z Upsert API. Do zapisu zatwierdzonego spisu używa `POST /inventory-counts`. Upsert API instalujesz jako osobny produkt.

### Zaufana sieć magazynowa i Zapora Windows

Kolektory łączą się z aplikacją przez HTTP, domyślnie na porcie **TCP 5080**. Uruchamiaj widok kolektora w zaufanej sieci lokalnej z dostępem dla urządzeń magazynowych. HTTP nie szyfruje ruchu, a imię i nazwisko podaje sam magazynier. Oddzielny panel kierownika i jego API są dostępne na komputerze z aplikacją pod adresem `http://localhost:5081`.

Aplikacja nasłuchuje na porcie kolektora. Dopuszczenie połączeń przychodzących zależy od konfiguracji zapory na komputerze. Jeśli reguły brakuje, administrator Windows może dodać ją w PowerShellu. Poniższe polecenie dotyczy profilu **Prywatnego** i urządzeń z lokalnej podsieci.

```powershell
New-NetFirewallRule -DisplayName 'Upsert Inwentaryzacja - kolektory' `
  -Direction Inbound -Action Allow -Protocol TCP -LocalPort 5080 `
  -Profile Private -RemoteAddress LocalSubnet
```

Na kolektorze wpisz `http://ADRES-IP-KOMPUTERA:5080`. Jeśli zmienisz `Inventory__CollectorPort`, użyj tego samego portu w adresie i w regule. Port panelu kierownika `5081` służy wyłącznie do dostępu lokalnego.

## Jak przebiega inwentaryzacja

1. **Rozpoczęcie.** Kierownik uruchamia inwentaryzację z panelu. Aplikacja pobiera wtedy produkty i stany wszystkich magazynów, a panel pokazuje postęp. Kolektory czekają na zakończenie pobierania.
2. **Liczenie.** Magazynier podaje imię i nazwisko, wybiera magazyn i zaczyna spis. Może dodać kilka lokalizacji i przełączać się między nimi. Towar jest liczony osobno dla każdej lokalizacji. Przy zapisie IS aplikacja sumuje ilości tego samego produktu.
3. **Przekazanie.** Magazynier może dopisać **Uwagi dla kierownika**. Ich treść pozostaje w aplikacji. Przekazanie spisu wymaga połączenia i zsynchronizowania zmian. Spis można wznowić w tej samej przeglądarce.
4. **Sprawdzenie.** Kierownik widzi ilości ewidencyjne i policzone, różnice oraz lokalizacje. Może zlecić poprawę lub ponowne sprawdzenie całego spisu albo wybranych pozycji. Autor dostaje powiadomienie w aplikacji i ponownie przesyła spis po sprawdzeniu.
5. **Zapis IS.** Kierownik zatwierdza pojedynczy spis lub wysyła zaznaczoną grupę. Każdy spis zapisuje się jako osobny dokument IS. Uwagi dokumentu zawierają autora, identyfikator spisu i lokalizacje. Przy ponowieniu wysyłki aplikacja zachowuje treść pierwszego żądania i jego klucz idempotencji.
6. **Zakończenie.** Kierownik kończy inwentaryzację. Kolektory przechodzą w tryb odczytu, a spisy przekazane wcześniej można jeszcze rozliczyć w panelu. Usunięcie spisu w panelu dotyczy lokalnej aplikacji. W przypadku spisu wysłanego do ERP okno podaje numer dokumentu do odszukania bezpośrednio w nexo.

### Moment pobrania stanu i praca bez sieci

Produkty i stany są pobierane z Upsert API raz, przy rozpoczęciu inwentaryzacji, i zapisywane w bazie aplikacji jako wspólna migawka. Czas pobierania zależy od wielkości katalogu oraz odpowiedzi adaptera. Kolektory pobierają listę magazynów i otwierają spisy z tej migawki, więc liczba magazynierów nie zwiększa obciążenia Upsert API. Utworzenie spisu wymaga połączenia z aplikacją.

Kierownik może wybrać **Aktualizuj stany** w trakcie inwentaryzacji, na przykład po dodaniu towaru w Subiekcie. Magazynierzy mogą w tym czasie liczyć dalej. Nowe spisy korzystają z nowych danych, a spisy otwarte wcześniej zachowują katalog i stany z chwili otwarcia. Jeśli pobieranie się nie powiedzie, aplikacja zachowuje poprzednią migawkę.

Porównanie korzysta z migawki przypisanej do spisu przy jego otwieraniu. Stan ewidencyjny to suma pól `availableStock` i `reservedStock` zwracanych przez adapter.

Po otwarciu spisu można kontynuować liczenie w tej samej karcie po utracie Wi‑Fi. Zmiany oczekują w pamięci urządzenia i są wysyłane, gdy połączenie wróci. Bieżące stany w nexo mogą zmienić się po pobraniu migawki. Datę ostatniego pobrania pokazuje panel kierownika. Aplikacja przygotowuje spisy cząstkowe IS. Zbiorczą inwentaryzację IW rozlicza się w Subiekcie.

## Zbudowanie wydania Windows

Wydanie dla komputera z zainstalowanym ASP.NET Core Runtime 10

```powershell
dotnet publish Upsert.Inwentaryzacja.csproj -c Release
```

Wydanie z dołączonym środowiskiem .NET dla Windows x64

```powershell
dotnet publish Upsert.Inwentaryzacja.csproj -c Release -r win-x64 --self-contained true
```

Uruchom `Upsert.Inwentaryzacja.exe` z katalogu publikacji. Kompilacja i publikacja wymagają dostępu do pakietów NuGet lub ich kopii w lokalnej pamięci pakietów.

## Testy integracyjne

Do uruchomienia testów potrzebujesz .NET SDK 10 i Node.js 22 lub nowszego. Z katalogu repozytorium wykonaj polecenia

```powershell
dotnet build -c Release
node --test tests/inventory.test.mjs
```

Testy uruchamiają skompilowaną aplikację, tymczasową bazę SQLite i symulowany Upsert API na lokalnych portach. Obejmują rozpoczęcie i zakończenie inwentaryzacji, jednokrotny zapis ponowionego skanu, dostęp do spisu z przypisanej sesji urządzenia, korektę pozycji w konkretnej lokalizacji, ponowienie wysyłki, pominięcie uwag wewnętrznych przy zapisie IS oraz wspólną migawkę produktów i jej aktualizację.

## Licencja

Kod aplikacji udostępniono na licencji [MIT](LICENSE). Upsert API i Subiekt nexo podlegają własnym warunkom licencyjnym.
