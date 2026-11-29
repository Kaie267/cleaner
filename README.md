# Cleaner

Darmowy program do czyszczenia i przyspieszania Windowsa, w stylu CCleanera Pro, ale bez rzeczy, które mogą coś zepsuć.

## Pobieranie

Najnowszy **Cleaner.exe** jest w zakładce **Releases** po prawej. Program nie wymaga instalacji. Windows poprosi o uprawnienia administratora, bo są potrzebne do czyszczenia plików systemowych.

Przy pierwszym uruchomieniu SmartScreen może ostrzec, że plik jest nieznany (program nie ma płatnego podpisu cyfrowego). Kliknij „Więcej informacji”, a potem „Uruchom mimo to”.

## Co robi

| Ekran | Co robi | Dlaczego jest bezpieczne |
|---|---|---|
| Kontrola stanu | ocena komputera, śmieci, autostart, aktualizacje, procesor i RAM na żywo | tylko odczyt, czyści dopiero po kliknięciu |
| Czyszczenie | pliki tymczasowe, stare pobrane aktualizacje Windows, pamięć podręczna przeglądarek i Steama, zrzuty awarii, miniatury, cache shaderów, Kosz | usuwa tylko foldery z danymi tymczasowymi, pomija pliki w użyciu, nigdy nie wchodzi w skróty ani łącza, pliki tymczasowe tylko starsze niż 1 dzień, aktualizacje tylko starsze niż 30 dni, Kosz wyłączony domyślnie |
| Dysk i duplikaty | co zajmuje miejsce (kategorie i mapa kafelkowa folderów z wchodzeniem głębiej, jak TreeSize), identyczne pliki (SHA-256) | analiza tylko czyta, duplikaty idą do Kosza i tylko z twoich folderów |
| Przyspieszenie | programy w tle, tryb gry (plan zasilania „Wysoka wydajność”) | zamykanie jak kliknięcie X, bez zabijania procesów, programy systemowe ukryte, tryb gry przywraca poprzedni plan |
| Autostart | włączanie i wyłączanie programów przy starcie | ten sam przełącznik co w Menedżerze zadań, wszystko odwracalne, sterowniki i Windows chronione |
| Aktualizacje | programy przez winget (Microsoft), sterowniki przez Windows Update | każdą uruchamiasz sam; sterowniki tylko z Windows Update, z punktem przywracania; karta graficzna i BIOS pomijane |
| Programy | odinstalowywanie | oryginalny deinstalator programu, punkt przywracania przed odinstalowaniem, sterowniki i narzędzia systemowe ukryte |
| Harmonogram | automatyczne czyszczenie przez Harmonogram zadań Windows | tylko na zasilaczu, nigdy nie opróżnia Kosza |

Czego Cleaner celowo **nie** robi: nie czyści rejestru, nie instaluje sterowników spoza Windows Update ani sterowników karty graficznej i BIOS-u, nie usuwa plików na zawsze, nie wyłącza usług Windows.

Każda zmiana jest zapisywana w `%AppData%\Cleaner\log.txt`.

## Budowanie

Plik .exe buduje się sam przez GitHub Actions po każdym wypchnięciu zmian do `main`. Lokalnie (Windows, .NET 8 SDK):

```
dotnet publish src/Cleaner/Cleaner.csproj -c Release -o out
```

Wymaga Microsoft Edge WebView2 Runtime (jest w Windows 11 i w aktualnym Windows 10).
