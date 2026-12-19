# RELAY 16.4 — raport audytu

**Decyzja: NOT READY FOR RELEASE.** Audyt i pakiet mają charakter lokalny;
nie wydano RELAY 17.0 ani nie opublikowano instalatora.

## Aktualne podsumowanie — 18 grudnia 2026

- **6K:** w Debug i Release po 5B.6a uzyskano po **738 PASS, 0 FAIL i 1 SKIP**
  (`IsolatedReleaseMemoryStabilityAudit`). EICAR i realny skan zostały
  wyłączone; pełna regresja nie zastępuje czystego środowiska.
- **6S:** jeden celowany test partial-migration `DatabaseInitializer_RerunsPartialMigrationIdempotentlyAndPreservesRows`
  przeszedł **1 PASS, 0 FAIL**. Potwierdza dwa starty inicjalizatora,
  zachowanie Games/Bags, `PRAGMA user_version=1` i backup pre-migration.
  Jest oddzielny od historycznych 738 PASS w 6K.
- **6P:** przegląd źródeł deinstalatora 6L potwierdza per-user `{app}`,
  rollback AppData instalacji i brak custom uninstall deleting user data;
  nie potwierdza faktycznego deinstalowania na czystej VM.
- **6Q:** migracja 16.3→16.4 uruchamia się w startupie 16.4 przez
  `SqliteDatabaseInitializer`; istnieje backup przed migracją.
  Dla 16.3 brakuje potwierdzonego AppId/`.iss`, więc ten krok
  nie potwierdza aktualizacji tego dokładnego instalatora.
- **6T:** AppId 16.3 nie został potwierdzony; git nie ma tagu 16.3,
  a lokalny 16.3 EXE nie ma widocznego AppId. Same 16.3 smoke testy
  nie dowodzą współdzielonego AppId z 6L.
- **6M:** ZIP 6L ma zgodne 235 plików aplikacji i manifest 236 pozycji
  z zerem rozbieżności SHA-256. Wnętrzna zawartość EXE nie została
  niezależnie zweryfikowana, bo zapisane artefakty nie zawierają listy
  jego wnętrza.
- **5A:** export i import osobnej kopii CLEAN WINDOWS zostały wykonane.
  VM-kopia `CLEAN WINDOWS` ma nowe ID
  `50ba17c6-ecc5-407d-a7af-4a2fc98381cc`, własny VHDX bez parenta i
  odłączoną sieć. Oryginał pozostał bez zmian.
  **BLOCKED jest na starcie kopii:** Worker 12080 odnotował
  `0xC000A002` przy odzyskiwaniu stanu urządzenia Microsoft Virtual TPM,
  nie w eksporcie ani imporcie.
- **5B.9–5B.10 — zaliczone warstwy usług:** normalny import z testowym CLEAN SHIELD, restart zestawu
  serwisów i aktywację BAG oraz świeżą inicjalizację ViewModelu potwierdzono
  w testach usług. Pełnego restartu okna i wiązania rzeczywistego widoku AXAML
  nie potwierdzono.
- **5B — symulowane vs rzeczywiste:** testy ze stubbami/fake skanerem i
  synthetic CLEAN potwierdzają ograniczone przepływy rekordu, BAG i
  ViewModelu, lecz nie dowodzą realnego Microsoft Defendera,
  kwarantanny ani recovery po zagrożeniu.
- **Kontrole BLOCKED wymagające odizolowanego środowiska:** czysta kopia 16.3
  → 6L z zachowaniem danych, realny Defender/kwarantanna, Safe Scan/recovery,
  pełny restart UI i dostęp testów vTPM/clean VM. Wymagają zweryfikowanej
  czystej kopii, działającej izolacji sieci i osobnej zgody.
- **CPU i ziarno:** pozostają odłożone bez zmian w produkcie. Nie potwierdzono
  przyczyny wysokiego CPU ani visual PASS na pełnym RELAY/G9.
- **Główne braki przed wydaniem:** czysta VM i instalacja/aktualizacja 6L
  z zachowaniem danych, realny Defender/kwarantanna/recovery, pełny restart UI,
  niezależna weryfikacja wnętrza EXE, pełny test CPU i zgodność ziarna w G9.
- **Najważniejszy następny test:** instalacja i aktualizacja kandydat 6L na
  czystym Windowsie z zachowaniem danych 16.3→16.4 i odinstalowaniem.
  Rozpocząć dopiero po osobnej zgodzie; w tej rundzie nie uruchamiano VM ani
  instalatora.
- **Oddzielne blokady 5A/6P/6M:** instalacja, aktualizacja i deinstalacja 6L
  na czystej VM są **BLOCKED** przez nieuruchomioną kopię i konflikt vTPM.
  Rzeczywiste EICAR, Defender i kwarantanna są **BLOCKED/NOT EXECUTED**.
  Wnętrze instalatora 6L pozostaje **NOT VERIFIED**.
- **Jedyny docelowy scenariusz 5A:** po osobnej zgodzie uruchomić 16.3,
  utworzyć syntetyczną bibliotekę, zainstalować 16.3 jako per-user, zaktualizować
  do 6L z tym samym AppData i zachować testowy Backup/original, następnie
  odinstalować 6L i potwierdzić dane gry/mod/BAG. Zakończenie wymaga
  czystego Windowsa, startu VHD bez błędu vTPM, potwierdzonego AppId 16.3,
  realnego SHIELD/Defendera i zapisania ścieżek oraz SHA-256 przed/po.

## 5A — próba czystej kopii VM 18 grudnia 2026

- **Werdykt:** **BLOCKED przed exportem/importem i przed jakimkolwiek
  instalatorem**.
- Oryginał `RELAY TEST LAB` był uruchomiony (Id
  `8cbe59f9-15d3-4472-befe-d84fb5266bc7`) i pozostał bez zmian.
- Istniał checkpoint `CLEAN WINDOWS` (Id
  `9c61e70e-dce2-40cf-813b-f9c80c8f1041`, utworzony
  13 grudnia 2026 11:51:50) oraz wystarczające miejsce na osobną kopię.
- Dysk oryginału był różnicowy
  `RELAY TEST LAB_25CA6BBC-0DF8-4643-BFA4-40C36D8B14D7.avhdx`
  z potwierdzonym łańcuchem parentów. Natywny dostawca nie potwierdził
  odłączonego switcha dla kopii.
- Z dostępnego `Export-VM` nie odczytano parametru wyboru snapshotu.
  Eksport działającego VM byłby bieżącym stanem, nie dowodem
  eksportu CLEAN WINDOWS. Nie wykonano więc exportu ani importu.
- Nie uruchomiono 16.3 ani 6L, nie uruchomiono kopii VM, nie przywrócono
  checkpointu, nie zmieniono oryginału i nie użyto Bridge'a ani obejścia
  zabezpieczeń.
- Hashe testowe:
  16.3 `02EDEB06C6DEAD6C626D38777E5A598FAC96016BA6334F35899EBD64D9102185`,
  6L `EF39CBB463296040E0D7BD0A11C8C584553A4D85A9F8ACE02758EFB7D2C69DC2`.
- Artefakt: [5A-BLOCKED.json](../artifacts/audit-evidence/RELAY-16.4-5A-clean-vm-copy-20261218/5A-BLOCKED.json).
- Decyzja pozostaje NOT READY FOR RELEASE; dalszy test czystej VM wymaga
  potwierdzonego mechanizmu exportu snapshotu i odłączonego switcha.

## 5A — korekta exportu snapshotu i blokada importu — 18 grudnia 2026

- Zgodnie z bezpiecznym Export-VMSnapshot potwierdzono unikatowy snapshot
  `CLEAN WINDOWS` o Id
  `9c61e70e-dce2-40cf-813b-f9c80c8f1041` na VM
  `RELAY TEST LAB`.
- Export wykonano natywnie jako snapshot, bez zatrzymywania/zmiany oryginału:
  `D:\RelayTestLab-5A-20261218`.
  Pojawił się VHDX 27 485 274 112 bajtów i plik VMCX snapshotu.
  Oryginał pozostał uruchomiony i zachował poprzedni Id/dysk.
- Próba importu jako kopii z `-Copy -GenerateNewId` i osobnymi katalogami
  zwróciła dokładny błąd hosta:
  `Importing virtual machine failed; invalid parameter`.
  Nie zarejestrowano nowej VM i nie potwierdzono nowego Id ani niezależnego
  łańcucha dysków.
- Nie potwierdzono bez sieci nowej kopii, więc nie uruchomiono żadnej kopii,
  ani instalatora 16.3, ani 6L. Nie wykonano danych testowych, aktualizacji,
  odinstalowania ani pełnego restartu.
- Eksport i scratch nie zostały automatycznie usunięte. Oryginalna sieć i
  konfiguracja VM pozostały bez zmian.
- Artefakt:
  [5A-BLOCKED-EXPORT-IMPORT.json](../artifacts/audit-evidence/RELAY-16.4-5A-clean-vm-copy-20261218/5A-BLOCKED-EXPORT-IMPORT.json).

## 5A — blokada startu kopii po udanym imporcie — 18 grudnia 2026

- W wyniku korekty zaimportowano kopię `CLEAN WINDOWS` z nowym Id
  `50ba17c6-ecc5-407d-a7af-4a2fc98381cc`, własnym dynamicznym VHDX
  `D:\RelayTestLab-5A-Copy-20261218-VHD\RELAY TEST LAB.vhdx`
  i `ParentPath` pustym. Oryginał pozostał uruchomiony i zachował Id
  `8cbe59f9-15d3-4472-befe-d84fb5266bc7`.
- Switch sieciowy kopii został potwierdzony jako pusty/odłączony.
  Switch oryginału pozostał bez zmian.
- Próba startu kopii zatrzymała się na błędzie uprawnień VMMS:
  `0x80070005`, brak dostępu do
  `C:\Users\mateu\Downloads\Windows11_Client_x64_pl-pl_26300_9457.iso`
  podpiętego jako DVD.
- Nie pominięto tego błędu ani nie usuwano/zmieniano ISO, DVD, VM, dysków
  ani ustawień. Kopia pozostała w stanie Saved i nie została uruchomiona
  przez guest; instalatory 16.3/6L i dane testowe nie zostały wykonane.
- Artefakt:
  [5A-BLOCKED-START.json](../artifacts/audit-evidence/RELAY-16.4-5A-clean-vm-copy-20261218/5A-BLOCKED-START.json).
- Werdykt pozostaje NOT READY FOR RELEASE.

## 5A — blokada startu kopii po Virtual TPM — 18 grudnia 2026

- Kopia `CLEAN WINDOWS` została poprawnie zaimportowana z nowym ID
  `50ba17c6-ecc5-407d-a7af-4a2fc98381cc`, własnym dynamicznym VHDX bez
  parenta i odłączoną siecią.
- Próba startu kopii zatrzymała się na `Virtual TPM Device`:
  `0xC000A002 — Obliczony znacznik uwierzytelniania jest niezgodny ze
  znacznikiem uwierzytelniania w danych wejściowych`.
- Po błędzie kopia pozostawała w stanie `Saved`; ISO było wcześniej
  odmontowane z DVD bez pobrania/odmontowania oryginalnego.
- Nie wykonano instalatorów 16.3/6L, danych testowych, aktualizacji,
  odinstalowania ani ponownego startu kopii. Oryginał pozostał
  uruchomiony i niezmieniony.
- Artefakt: [5A-BLOCKED-TPM-START.json](../artifacts/audit-evidence/RELAY-16.4-5A-clean-vm-copy-20261218/5A-BLOCKED-TPM-START.json).

## 5A — diagnostyka odczytowa vTPM 0xC000A002 — 18 grudnia 2026

- Worker log z 18 grudnia 18:12:08 potwierdził dwa rekordy:
  Id 12050 — ogólna nieudana restauracja `CLEAN WINDOWS`;
  Id 12080 — komponent `Microsoft Virtual TPM Device` zgłosił
  `Obliczony znacznik uwierzytelniania jest niezgodny ze znacznikiem
  uwierzytelniania w danych wejściowych` kod `0xC000A002`.
- Łańcuch eventów nie wskazał błędu DVD ani sieci jako przyczyny ostatniego
  startu; przy wcześniejszym 18:04 była osobna odmowa DVD 0x80070005,
  ale ostatni start 18:12 osiągnął restore Virtual TPM i zakończył się
  authentication-tag mismatch. Weryfikacja wskazuje na Saved-state restore
  vTPM/key protector, nie na VHDX, switch ani konfigurację GPU/CPU jako
  bezpośredni komponent błędu.
- Microsoft Learn dokumentuje ten sam 0xC000A002 jako błąd
  authentication tag dla vTPM/migracji/exportu/importu i wskazuje jako
  przyczyny certyfikatów/key protectora oraz opcje regeneracji protectora,
  aktualizacji certyfikatów lub utworzenia nowej VM z oryginalnego VHDX
  i nowej konfiguracji vTPM.
- Żadna z tych ścieżek nie zachowuje bez zmian bieżącego stanu Saved,
  private/protected key material i jego powiązania z kopią. Microsoft
  zaleca backup i test; nie udokumentowano bezpiecznego lokalnego restartu,
  który odbudowałby ten Saved state bez zmiany ACL/kluczy/certyfikatów
  lub bez utworzenia nowej konfiguracji.
- **Jedno zalecenie:** pozostawić kopię Saved bez startu, resetu TPM,
  zmiany key protectora i kasowania stanu; przekazać logi Microsoft
  VMMS/Worker do administratora/licencjonowanej recovery ścieżki vTPM
  przed jakąkolwiek zmianą kluczy lub konfiguracji.
- **Werdykt:** **BLOCKED**. Brak potwierdzonej bezpiecznej drogi odzyskania
  kopii bez zmiany TPM/Saved-state. Nie uruchamiano ponownie kopii,
  nie zmieniano kluczy, ACL, TPM, stanu, sieci ani oryginału.
- Artefakt: [5A-VTPM-BLOCKED.json](../artifacts/audit-evidence/RELAY-16.4-5A-clean-vm-copy-20261218/5A-VTPM-BLOCKED.json).

## Uzgodniona tabela dowodów i luk — kandydat 6L, 18 grudnia 2026

| Kontrola | Wynik | Dowód | Czego nadal brakuje |
|---|---|---|---|
| Startowe dane testowe 5B.4 | **PASS w zawężonym zakresie** | `relay.db` i `Shield\shield.db` powstały w `RELAY_TEST_DATA_ROOT`; w atrapach `APPDATA` i `LOCALAPPDATA` nie powstał folder `Relay`, a sentinele nie zmieniły hasha. | Pełna izolacja wszystkich folderów Windows, cache/logów i prywatnych ścieżek startowych nie została potwierdzona tym testem. |
| Pomocnicze zapisy 5B.6a | **PASS dla cache/logów detektora i parserów** | Celowy test 5B.6a 1/1 PASS; cache i log detektora przechodzą pod `RELAY_TEST_DATA_ROOT`, a parser inspekcji ma gałąź testową. | Nie potwierdza pełnego przepływu UI, SHIELD, importu, restartu ani plików z gałęzi ZIP/7Z/RAR poza kontrolowanym testem. |
| Pełny restart BAG-u/moda w UI | **BLOCKED / NOT TESTED** | 5B.5b zatrzymał się przed detektorem, SHIELD i importem, gdy UI Automation nie znalazło przycisku „Dodaj grę”. | Dodanie gry, aktywacja moda i BAG-u, restart, zgodność UI/SQLite, dezaktywacja i hash oryginalnego pliku gry. |
| Regresja 6K | **PASS — 738/0/1 w Debug i Release** | Dwa TRX 6K; celowy test 5B.6a ma wynik Passed w obu. EICAR i pełny realny skan były wykluczone. | Nie zastępuje realnego Defendera, UI, czystego Windowsa ani pełnego scenariusza VM. |
| Paczka i ZIP 6L/6M | **Zgodność statyczna PASS** | 235 plików `app` w ZIP odpowiada katalogowi 6L i manifestowi: zero app-only/ZIP-only i zero rozbieżności SHA-256. | Nie uruchomiono setupu ani nie potwierdzono bezpośrednio wnętrza EXE przez niezależną listę plików setupu. |
| Wnętrze EXE 6L | **NOT VERIFIED** | Zapisane są manifest kompilacji, EXE SHA-256 i lista payload 236 pozycji. | Brak niezależnej ekstrakcji/listy wnętrza EXE potwierdzającej, co setup faktycznie zapisze. |
| Zawartość Inno 6O | **NOT VERIFIED** | 7-Zip listował tylko gzip/PE i tail poza archiwum; nie zwrócono plików Inno ani ich SHA-256. | Nieporównywalne wnętrze do czasu kompatybilnej statycznej ekstrakcji Inno. |
| Instalacja na czystym Windowsie/VM | **NOT EXECUTED — blokada wydania** | 6I i 6L są zbudowane i zhashowane, ale nie wykonano instalacji ani aktualizacji. | Czysta VM, checkpoint, instalacja 16.3→16.4, aktualizacja, odinstalowanie, reinstall i brak `.NET` w PATH. |
| Realny Defender i kwarantanna | **NOT EXECUTED — blokada wydania** | Istnieją syntetyczne/testowe wyniki i model UI zagrożenia, ale bez realnego EICAR/AMTSO na czystym Windowsie. | Rzeczywisty skan, kwarantanna, Safe Scan, recovery i diagnostyka na czystej VM. |
| CPU na pełnym RELAY/G9 | **NIEZWERYFIKOWANE — blokada wydania** | 737 PASS i ograniczone pomiary sceny testowej/osobnego pulpitu są zapisane. | Wyniki nie potwierdzają przyczyny CPU pełnego RELAY na G9 ani progu wydania. |
| Ziarno tła 4A | **NIEPOTWIERDZONE** | Zachowano buildy A/B i ograniczone klatki/headless, ale brak zgodnej fazy całego UI. | Potwierdzenie 1:1 na G9 z ustaloną fazą animacji i identycznymi ustawieniami. |
| Ziarno 4A.8 — identyczna faza | **BLOCKED** | Manifest 4A.6d ma `PhaseInstrumentation: Not present`; buildy używają osobnych zegarów animacji o okresach 5–8 s. | Nowa para jest niewykonalna bez deterministycznego wspólnego znacznika fazy i bez ponownego uruchomienia. |
| Ziarno 4A.10 — stary build 4A.9 | **BLOCKED przed naprawą** | Pierwsza DLL/EXE headless nie miała skompilowanego XAML i nie utworzyła capture. | Naprawione i ponownie ocenione dopiero jako 4A.11. |
| Ziarno 4A.11 — naprawiona jedna para | **PASS sceny testowej** | Dwie klatki 5120×1392, 96 DPI, identyczne wartości fazy i ten sam ciemny crop; RMSE 0.8362. | Nie potwierdza wyglądu całego RELAY ani G9 poza testową sceną. |
| Ziarno 4A.12 — redukcja drobnego szumu | **PASS lokalnej analizy sceny** | Cztery ciemne ROI: B redukuje energię high-pass o 41.34% do 48.48%; luminancja zmienia się do -2.73%, bez wdrożenia tekstury. | Nie zastępuje porównania całego RELAY/G9 ani oceny animacji w pełnym UI. |
| Ziarno 4A.13 — wariant C | **CZĘŚCIOWY / BEZ DALSZEGO TUNINGU** | C redukuje energię high-pass o 5.97–8.06%; luminancja smug zmienia się tylko -0.108– -0.261%, mniej niż B. | Mniejsza redukcja ziarna nie spełnia w pełni celu „wyraźniej mniej ziarna niż A”; brak wdrożenia i pełnego porównania G9. |
| Widok AXAML 5B.11 | **BLOCKED** | Avalonia Headless i zasoby 11.3.8 dostępne lokalnie, ale pojedynczy test rzeczywistych `MainWindow`/`ModLibraryView` przekroczył 300 s i został zatrzymany. | Nie ma TRX PASS ani potwierdzenia wiązania widoku; brak pełnego restartu okna Windows. |

**Blokady wydania:** czysta VM z instalacją i aktualizacją; rzeczywisty Defender/kwarantanna i recovery; pełny restart UI/BAG; niezależna weryfikacja wnętrza EXE; CPU i ziarno nie są certyfikowane. Paczka 6L jest gotowa tylko do kolejnego testu.

## Aktualny status po 6A i 6B — bez VM, 17 grudnia 2026

- **6A — bieżący stan źródeł:** oba standardowe przebiegi w Debug i Release
  zakończyły się **737 PASS, 0 FAIL i 1 opt-in SKIP**.
  Pojedynczym SKIP TRX był
  `IsolatedReleaseMemoryStabilityAudit` z powodu braku zmiennej
  `RELAY_MEMORY_AUDIT_RESULTS`. Trzy testy o nazwach `Eicar` oraz
  warunkowy `RelayShield_RealArchiveScanReturnsRecordedResult` zostały
  wyłączone filtrem. Nie są one pominięciem w TRX ani nie są zaliczane jako PASS.
- **6B — paczka tego samego stanu źródeł:** nowa lokalna paczka audytowa
  powiązano z commitem i wejściami 6A oraz oboma TRX, bez rerunu testów i
  bez uruchomienia instalatora. Różnica między DLL testową a publikowaną
  DLL nie jest dowodem zmiany kodu: tryby buildów mogą mieć inną binarną
  tożsamość mimo wspólnego stanu źródeł.
- **Weryfikacja pakietu — bez uruchamiania:** 244 wpisy ZIP-a porównano z
  plikami pakietu i nie stwierdzono rozbieżności. To potwierdza integralność
  manifestu/paczki, nie instalacji, startu aplikacji ani działania UI.
- **Potwierdzony zakres:** syntetyczne i hostowe testy obejmowały diagnostykę,
  recovery/usługi, SQLite i ograniczone cykle, ale nie zastępują aplikacji w
  czystej VM. Nie wykonano instalacji, aktualizacji, deinstalacji, pełnego
  restartu UI ani realnego Defendera/kwarantanny w czystej VM.
- **Otwarte bramki:** rzeczywisty Defender i kwarantanna, cofanie aktualizacji
  w VM, wysokie CPU, ziarno tła i podwyższone DPI pozostają
  BLOKOWANE/NIEROZSTRZYGNIĘTE. Mateusz zdecydował, że nie należy ruszać ani
  kopiować/odtwarzać checkpointu ani uruchamiać tego VM.
- **Werdykt:** **NOT READY FOR RELEASE**. Audyt nie jest zaliczony.
  Nie ma obecnie bezpiecznego następnego kroku spoza VM; dalsze próby w tej
  turze nie są rekomendowane.

## Etap 5B.1 — ochrona danych przy starcie Release 6B, 17 grudnia 2026

- **Odnalezione ścieżki:** `AppDataPaths` honoruje
  `RELAY_TEST_DATA_ROOT` i ustawia `RootDirectory` bezpośrednio na ten katalog:
  [AppDataPaths.cs](/Relay.Infrastructure/Storage/AppDataPaths.cs:7).
  Zmienna `RELAY_TEST_APPDATA_ROOT` istnieje tylko w gałęzi `#if DEBUG`
  w `Program.cs`, więc Release package 6B jej nie wykorzystuje:
  [Program.cs](/Relay.App/Program.cs:22).
- **Niezależna ścieżka zwykłego AppData:** `InitializeRelayAsync` zawsze
  tworzy `%LOCALAPPDATA%\Relay` przez
  `Directory.CreateDirectory`, niezależnie od `RELAY_TEST_DATA_ROOT`, przed
  inicjalizacją infrastruktury:
  [App.axaml.cs](/Relay.App/App.axaml.cs:48).
  Nie jest to zapis do istniejącej bazy Relay ani do istniejącego pliku
  użytkownika w tym miejscu: to utworzenie katalogu, gdy katalogu nie ma.
  Jednak fakt wystąpienia tego katalogu i ewentualna istniejąca zawartość
  pozostają poza katalogiem testowym.
- **Co jest realnie izolowane:** `SqliteDatabaseInitializer.InitializeAsync`
  używa `AppDataPaths.RootDirectory` i tworzy baza/Shield/Backups/Logs w
  katalogu z `RELAY_TEST_DATA_ROOT`; przy istnieniu bazy może wykonywać
  backup migracyjny i migrację, więc zmiana danych testowych jest możliwa
  w innym katalogu niż zwykłe AppData:
  [SqliteDatabaseInitializer.cs](/Relay.Infrastructure/Database/SqliteDatabaseInitializer.cs:13).
  Settings Load jest też odczytem/ewentualnym Save korzystającym z tych
  samych ścieżek, ale standardowy startup 6B z pustym rootem nie odczytuje
  ani nie zapisuje rzeczywistych settings ani `relay.db` użytkownika
  w tym niezmienionym scenariuszu.
- **Pozostałe potencjalne ścieżki:** implementacje `EngineDetectionCache`
  i logów mogą pisać bezpośrednio pod `%LOCALAPPDATA%\Relay`, ale tylko
  gdy rzeczywiście uruchamiający się startup wykona ich write’ową ścieżkę
  dla istniejących gier; pusty testowy root i brak stored games nie wykazują
  takiego zapisu:
  [GameEngineDetector.cs](/Relay.Infrastructure/Storage/GameEngineDetector.cs:1869),
  [GameEngineDetector.cs](/Relay.Infrastructure/Storage/GameEngineDetector.cs:1893).
- **Wniosek i minimalna poprawka:** statyczne startupowe ryzyko nie polega
  na migracji lub nadpisaniu realnego `relay.db`, lecz na niewłaściwie
  rozdzielonym katalogu `%LOCALAPPDATA%\Relay` w Release. Najmniejsza
  poprawka to usunąć własny `Directory.CreateDirectory` z
  `InitializeRelayAsync` i polegać na `AppDataPaths.EnsureDirectories`
  wywołanym przez inicjalizator DB. Wariant z rozpoznaniem testowego rootu
  przed DI byłby większy i mniej bezpieczny. Ta zmiana nie jest potrzebna do
  testu użytkownika/ataków i nie została wykonana; etap 5B.1 pozostaje
  **PASS — brak realnej edycji istniejących danych starterowych; ograniczenie
  data-root pozostaje potwierdzonym ryzykiem izolacji**.

## Etap 5B.3 — pokrycie testowe poprawki startowej, 17 grudnia 2026

- **Istniejące testy, niepokrywające nowej gałęzi:**
  `NormalStartupKeepsInterruptedInstallUntouchedWhileSafeScanRecoveryIsPending`
  i `NormalAppStartupAttemptsMutatingUpdateRecovery` uruchamiają appstartup
  z izolowanym `RELAY_TEST_DATA_ROOT`, a następnie tylko sprawdzają obecność
  katalogu zwykłego `%LOCALAPPDATA%\Relay`:
  [ModUpdateApplyTests.cs](/Relay.Tests/Infrastructure/ModUpdateApplyTests.cs:432),
  [ModUpdateApplyTests.cs](/Relay.Tests/Infrastructure/ModUpdateApplyTests.cs:1106).
  Nie rejestrują stanu tego katalogu przed startem i po starcie, nie rozróżniają
  gałęzi z `RELAY_TEST_DATA_ROOT` od zwykłego startu i nie mogą wykazać
  braku utworzenia ani modyfikacji plików użytkownika.
- `NormalAppStartupRollsBackInterruptedInstallOnSyntheticData` wykonuje normalny
  startup na syntetycznych danych, ale nie sprawdza zwykłego katalogu
  LocalAppData i nie asercjonuje zmian względem stanu:
  [ModUpdateApplyTests.cs](/Relay.Tests/Infrastructure/ModUpdateApplyTests.cs:230).
- **Mechanizm izolacji testowej:** `TestEnvironment` globalnie ustawia
  `RELAY_TEST_DATA_ROOT` i tym samym objawia gałąź testową, lecz nie testuje
  gałęzi bez tej zmiennej ani zwykłego toku:
  [TestEnvironment.cs](/Relay.Tests/TestEnvironment.cs:14).
- **Decyzja:** nie znaleziono testu rzeczywiście pokrywającego nowy warunek
  w `App.axaml.cs`, dlatego nie przygotowano atrapowego testu źródłowego.
  Bezpieczny następny mechanizm musi najpierw rozdzielić logikę startupowego
  tworzenia katalogu w niewidocznej kodzie produkcyjnym albo uruchamiać
  dokładną app startup w izolowanym procesie z tempowym `LOCALAPPDATA`,
  `APPDATA` i bez realnego użytkownika. To wymaga osobnego, późniejszego
  kroku testowego i nie należy go wykonywać w tej turze.
- Status 5B.3: **BLOCKED — brak testu gałęzi po poprawce**. Nie uruchamiano
  testów ani aplikacji, nie modyfikowano paczki i nie zmieniano kodu produktu
  w tym kroku.

## Etap 6D — regresja po poprawce startu 5B.2, 17 grudnia 2026

- **Zakres i oddzielenie od paczki:** Vro uruchomił raz standardowy Debug i raz
  standardowy Release na tymczasowych danych po 5B.2. Każdy przebieg zakończył
  się **737 PASS, 0 FAIL, 1 opt-in SKIP pomiaru pamięci**, 738 łącznie.
  Są to wyniki stanu po poprawce startowej i nie są wynikiem starszej paczki 6B.
- **Raporty źródłowe:** oba TRX pozostały w katalogu
  `C:\Users\mateu\AppData\Local\Temp\Relay164-5B2-fbf7a4a4202c42caa30e8ca6db658435`.
  Debug:
  `C:\Users\mateu\AppData\Local\Temp\Relay164-5B2-fbf7a4a4202c42caa30e8ca6db658435\Relay164-5B2-Debug.trx`
  i Release:
  `C:\Users\mateu\AppData\Local\Temp\Relay164-5B2-fbf7a4a4202c42caa30e8ca6db658435\Relay164-5B2-Release.trx`.
- **Integralność raportów:** SHA-256 Debug
  `B94874B02DFB3CD555F0720B8984F68EAB350796D7AC282EDABA6BA29FA83AFA`;
  SHA-256 Release
  `DB4CCC364CBD5D378EF6E631D762D3C75867C0667BF9E134356F92474D72E23E`.
- **Wykluczenia:** EICAR i rzeczywisty Defender były wyłączone filtrem.
  Nie są one pominięciami TRX ani PASS. Skips są wyłącznie opt-in testem
  `IsolatedReleaseMemoryStabilityAudit`.
- **Trwała kopia i weryfikacja:** oba TRX zostały zachowane w
  `artifacts/audit-evidence/RELAY-16.4-5B2-20261217` pod nazwami
  `Relay164-5B2-Debug.trx` i `Relay164-5B2-Release.trx`.
  Ich historycznie podane SHA-256 pozostają wiążące z tymi raportami.
- **Test gałęzi startowej:** nie zmienia to faktu, że direct test nowej gałęzi
  w `App.axaml.cs` nadal nie został wykonany. Jest to oddzielny, niewykonany
  punkt bezpiecznej weryfikacji, nie wynik tej regresji.
- Nie wykonano zmian produktu, paczki, kompilacji, regresji, startu aplikacji,
  pakowania, pracy nad VM ani 16.5/17.0.

## Etap 4A.5 — Release buildy izolowanych kopii bez startu, 18 grudnia 2026

- **Warunek wejść:** kopie A i B pochodziły z tego samego commitu
  `cd4b389fbfe68e409954377faeb928fbec2e7031`. Odczyt przed buildem wykazał
  jedyną różnicę źródłową: `Relay.App/Assets/Backgrounds/storm.png`.
  Dla ścieżki wejściowej zachowano dwa hashe:
  A `0BBABE19D3064EBF66AAF1A575F2168AC0901F8261D5D44D70B851B128B08E6D`,
  B `608AC8780B643BF4B1EE1C3F030F05BAAF62DDF50CB5D5AFB62A1BAA93301BAA`.
  .NET 10.0.404 i lokalne cache Avalonia 11.3.8/11.3.8 Desktop były dostępne.
- **Buildy:** wykonano dwa Release self-contained win-x64 publish do
  odrębnych katalogów:
  [build-A-original](/C:/Users/mateu/Documents/VScode/Relay/artifacts/audit-evidence/RELAY-16.4-4A4-isolated-relay-copies-20261218/build-A-original)
  i
  [build-B-filtered](/C:/Users/mateu/Documents/VScode/Relay/artifacts/audit-evidence/RELAY-16.4-4A4-isolated-relay-copies-20261218/build-B-filtered).
  Nie uruchamiano EXE ani testów, nie użyto VM ani instalatora.
- **Wyniki kluczowych plików:** `Relay.App.exe` był identyczny A/B:
  SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`,
  rozmiar 275 456 bajtów. `Relay.Core.dll`,
  `Relay.App.deps.json` i `Relay.App.runtimeconfig.json` były identyczne.
  `Relay.App.dll` różnił się:
  A `019E973ED4F8E2FE2B826C248C556DE733230132526CAE6FD4B45AC2152D5A0B`,
  B `D4FAEFAAC4FF6BBD9F8FD75F10D8187259975F62A3F8D93D459DE6801EFFF3E4`.
  `Relay.Infrastructure.dll` również różnił się:
  A `EFFE90334CC392F569E9A1E0481CD1FC4608A79878CA45BD76BC766B9FCE1167`,
  B `79E063D2579EBE24ACAD58CF3008E3CDA5858CE7547EF0A0167D63D23D208D7C`.
- **Interpretacja:** różnica `Relay.Infrastructure.dll` powinna zostać
  potraktowana jako wynik buildu/identyfikacji, nie jako dowód osobnej zmiany
  źródła. Nie wykazano, że binaria różnią się z powodu funkcji produktu,
  a tylko, że publish A/B nie był pełnym identycznym artifactem poza App.dll.
  Nie uruchamiano aplikacji i nie potwierdzono działania ani obrazu UI.
- **Manifest:** zapisano
  [4A5-BUILD-MANIFEST.json](/C:/Users/mateu/Documents/VScode/Relay/artifacts/audit-evidence/RELAY-16.4-4A4-isolated-relay-copies-20261218/4A5-BUILD-MANIFEST.json),
  SHA-256 `A06DE238A8B67CD36919A200C0754523A21DA4989F25D8A6A874BA40E172CE`.

## Etap 6E — ocena aktualnej paczki po 5B.2, 17 grudnia 2026

1. **Czy da się ją przygotować:** TAK, jako nową lokalną paczkę audytową,
   bez rerunu testów i bez zastępowania 6B. Pełny
   `eng/Build-Distribution.ps1` nie jest tu właściwym trybem: uruchamia dwa
   przebiegi testów, buildy Debug/Release i publish, a przy tym celu powtarza
   regresję i może nadpisywać identyczny katalog. Minimalny wariant to użyć
   tylko istniejących kroków package-only poza skryptem: build/publish
   `Relay.App` Release win-x64, istniejące manifesty/licencje/dokumenty,
   Inno Setup i ZIP, zachowując nową nazwę katalogu i nie podając certyfikatu
   podpisu:
   [Build-Distribution.ps1](/eng/Build-Distribution.ps1:300),
   [Build-Distribution.ps1](/eng/Build-Distribution.ps1:509).
2. **Warunek stanu wejść:** przed pakowaniem zarejestrować commit oraz
   manifest SHA-256 wszystkich wejść źródłowych i zasobów po 5B.2, łącznie
   z nieśledzonymi plikami użytymi przez build/publish i zmianą
   `Relay.App/App.axaml.cs`. Odrębnie SHA-256 treści 6A/6B i nowej paczki.
   Bez tego nie można przypisać TRX 5B.2 do binariów nowej paczki.
3. **Powiązanie TRX z buildem:** przed buildem wykonać porównanie manifestu,
   po buildzie odczytać hashe DLL/EXE i zapisać je obok Debug/Release TRX.
   Dowód tożsamości musi łączyć: commit/staged working-tree + manifest wejść +
   hashe wynikowych binariów + hashe obu TRX + nazwę i czas katalogu paczki.
   Względnie stare TRX mają SHA-256, ale bez identycznych wynikowych
   binariów nie przypisywać ich do nowych EXE/DLL.
4. **Punkt decyzji i zabezpieczenie:** użyć nowego labelu katalogu,
   nie `-ReplaceExisting`, bez podpisywania i bez rerunu testów. Pakiet jest
   audytowy, nie certyfikujący instalatora. Stara paczka 6B pozostaje nietknięta.
   Status 6E: **POSSIBLE LATER — no execution now**; do wykonania potrzebna
   jest odseparowana paczka entry-state i hash buildu, nie nowa regresja ani
   zmiana produktu.

## Etap 6F — wejście WindowsConnectCredentialProvider do buildów, 17 grudnia 2026

- **Dowód włączenia do projektu:** projekt
  [Relay.Infrastructure.csproj](/Relay.Infrastructure/Relay.Infrastructure.csproj:1)
  używa SDK `Microsoft.NET.Sdk` i nie ma jawnego wykluczenia ani
  `Compile Remove/Exclude`. W SDK-style project wszystkie pliki `*.cs` pod
  katalogiem projektu są domyślnie uwzględniane.
  [Relay.Tests.csproj](/Relay.Tests/Relay.Tests.csproj:18) referencjonuje
  Relay.Infrastructure, a [Relay.App.csproj](/Relay.App/Relay.App.csproj:23)
  także referencjonuje ten projekt.
  Plik [WindowsConnectCredentialProvider.cs](/Relay.Infrastructure/Connect/WindowsConnectCredentialProvider.cs:1)
  jest zatem wejściem do bazy komponentów Debug i Release.
- **Dowód konkretnej regresji 5B.2:** istnieją TRX Debug i Release, ale nie
  zawierają logu kompilatora, listy wejść CSC ani hashy wynikowego
  `Relay.Infrastructure.dll` przypisanego do przebiegu. Nie ma zatem
  bezpośredniego dowodu, że ten plik był przekompilowany w 5B.2, a nie tylko
  był obecny w źródłach i wczytany ze stalej/już zbudowanej binarki.
- **Warunek dalszego pakowania:** dopiero nowy build Release z zapisanym
  manifestem wejść i hashami `Relay.Infrastructure.dll`/aplikacji może formalnie
  powiązać ten plik z aktualną paczką. Bez tego dowodu nie przypisywać
  potwierdzenia kompilacji 5B.2 do konkretnego pliku. Status:
  **SOURCE INCLUDED; 5B.2 COMPILATION LINK BLOCKED**.

## Etap 4A.6d — capture buildów 4A.5b na osobnym pulpicie, 18 grudnia 2026

- Wykonano jeden A/B capture buildów 4A.5b na osobnych pulpitach.
  Obie klatki mają 5120×1392 i 96 DPI; PID A 34372, PID B 4160.
  Pliki: [A-5120x1392.png](../artifacts/audit-evidence/RELAY-16.4-4A6c-capture-20261218/run-4A6d/A-5120x1392.png),
  [B-5120x1392.png](../artifacts/audit-evidence/RELAY-16.4-4A6c-capture-20261218/run-4A6d/B-5120x1392.png),
  [manifest](../artifacts/audit-evidence/RELAY-16.4-4A6c-capture-20261218/run-4A6d/4A6d-MANIFEST.json).
- Ciemny wycinek 1800,400–3000,1100: średnia różnica RGB 1.3413,
  p95 3.0, maksimum 122. High-pass 3: A 3.2892, B 3.1972.
  RMSE szerokich plam 0.7466.
- Capture potwierdza rozmiar, DPI i brak przełączenia aktywnego pulpitu,
  ale nie instrumentuje dokładnej fazy animacji obu procesów. Nie użyto
  CPU w tej próbie i nie potwierdzono tej różnicy jako przyczyny tekstury.
- Nie wykonano zmian zasobu, produktu, ustawień, VM ani instalatora.

## Etap 3R.6a — wynik CPU ukrytej panoramy na osobnym pulpicie, 18 grudnia 2026

- **Zakres:** projekt pomiarowy 3R.3 na osobnym pulpicie, nie pełny RELAY
  i nie G9 pełnego UI. A zachowuje ukrytą panoramę
  (`PANORAMA_PRESENT=True`, host 5120×400, panorama 5120×1392,
  host opacity 0); B ma pusty host panoramy
  (`PANORAMA_PRESENT=False`, host 0×0). Oba okna miały 5120×1392 i 96 DPI.
- **Ruch:** potwierdzono >0,10% różnicy 5-sekundowych capture:
  A 3,48%, B 3,46%.
- **CPU:** A **35,72% jednego rdzenia**, B **37,12%**.
  Różnica A minus B wynosi **-1,40 punktu procentowego**.
- **Ograniczenie:** wynik dotyczy tylko testowej sceny; nie dowodzi przyczyny
  wysokiego CPU pełnego RELAY ani G9 i nie potwierdza identycznej fazy pełnego
  UI. Ruch i przejście obu wariantów są potwierdzone, ale brak uogólnienia
  i wiele powtórzeń.
- Wynik i capture:
  [3r6-summary.json](../artifacts/audit-evidence/RELAY-16.4-3R6-hidden-panorama-cpu-20261218/run-3R6a/3r6-summary.json),
  A [before](../artifacts/audit-evidence/RELAY-16.4-3R6-hidden-panorama-cpu-20261218/run-3R6a/run-A/before.png),
  [after](../artifacts/audit-evidence/RELAY-16.4-3R6-hidden-panorama-cpu-20261218/run-3R6a/run-A/after.png),
  B [before](../artifacts/audit-evidence/RELAY-16.4-3R6-hidden-panorama-cpu-20261218/run-3R6a/run-B/before.png),
  [after](../artifacts/audit-evidence/RELAY-16.4-3R6-hidden-panorama-cpu-20261218/run-3R6a/run-B/after.png).

## Dostępne prace i regresje — rozliczenie

- **Debug/Release:** standardowe przebiegi po bieżącym stanie potwierdzają
  737 PASS, 0 FAIL i 1 opt-in SKIP `IsolatedReleaseMemoryStabilityAudit`
  w obu konfiguracjach. EICAR i warunkowy realny skan archiwum były wyłączone
  filtrem i nie są zaliczone jako SKIP/PASS.
- **Paczka i buildy:** paczka 6B, buildy 4A.5 i para 4A.5b potwierdzają
  lokalną identyfikację paczki i różne binaria zależnie od builda. Nie są
  dowodem instalacji, uruchomienia UI ani działania w czystej VM.
- **Lokalny installer:** istniejące kontrole potwierdzają niektóre etapy
  hostowe/unikalnego katalogu, rejestrację i odinstalowanie. Nie zastępują
  pełnego clean-VM install/update/deinstall/rollback.
- **SHIELD i recovery:** istnieją ograniczone syntetyczne/hostowe PASS dla
  importu i recovery; nie dowodzą realnego Defendera, realnej kwarantanny ani
  pełnego update recovery.

## Osobne blokady

- Czysta VM i pełny cykl instalatora, aktualizacji i odinstalowania.
- Rzeczywisty Defender, kwarantanna i recovery po zagrożeniu.
- Wysokie CPU/gpu pełnego RELAY, 125%/150% DPI i długotrwała stabilność.
- 4A ziarna i fazy animacji: niepotwierdzone do użycia w finalnym wyglądzie.
- Podpis Authenticode i prawa/licencje publikacyjne.

**Werdykt końcowy: NOT READY FOR RELEASE.** Wynik 3R.6a jest pomiarem
testowego scenariusza na osobnym pulpicie, nie potwierdzeniem przyczyny CPU
pełnego produktu. Nie wykonano nowych testów, buildów, zmian produktu ani
startu 16.5/17.0 w tej turze.

## Tabela rozliczenia SHIELD i odzyskiwania — stan dowodów, 17 grudnia 2026

| Kontrola | Zakres dowodu | Źródło i identyfikacja | Build / środowisko | Rzeczywiste zachowanie vs symulacja | Status |
|---|---|---|---|---|---|
| Defender i import bezpiecznego moda | Test archiwum ZIP oraz wypakowanej zawartości syntetycznej instalacji UE5; brak wykryć i kwarantanny. | Raport: połączony cykl moda na tym początku pliku. Hostowy Defender z sygnaturami 1.467.26.0; `RelayShieldService.ScanArchiveAsync` i blokada importu w `RelayShieldService.cs:220-296` / `ModLibraryService.cs:372-440`. | Debug, 1/1 w połączonym harnessie; host Windows, nie VM. | Rzeczywisty Defender: wynik `CLEAN`, kod 0 i zero wykryć dla bezpiecznego fixture. Import, BAG, CHECK, SQLite i usuwanie wykonywały rzeczywiste usługi na danych syntetycznych. | **PASS — wąski zakres** |
| Defender i reakcja na realne zagrożenie/EICAR | Potwierdzenie blokady, wykrycia, działania i kwarantanny prawdziwego Defendera. | Brak rzeczywistego przejścia threat-response w zachowanych dowodach; bramki opisane w powyższym zestawieniu. | Brak zmierzonego buildu VM; istniejące świadectwo dotyczy innego bezpiecznego fixture. | Brak rzeczywistego zagrożenia i brak wykonania EICAR; żadna atrapa nie zastępuje Defendera. | **NOT TESTED / BLOCKED** |
| Symulowana blokada SHIELD | Wynik `THREAT_FOUND`, wyjątek importu, brak rekordu moda i wdrożenia, pusty magazyn, hash i historię po ponownym otwarciu SQLite. | Zestaw 5 — sekcja „import zablokowany przez symulowany wynik SHIELD”; DLL-e końcowego Release: `Relay.Infrastructure.dll` i `Relay.Core.dll` oraz nieszkodliwy ZIP SHA-256 `02C2B27A8DF69C4313E5EFC048F1E662873FB69530384BD2250546A00659760D`. | Finalny Release DLL, host + izolowane dane, nie VM. | Atrapa w harnessie zwróciła zagrożenie i uruchomiła rzeczywisty writer/reader historii oraz produkcyjną ścieżkę wyjątku; import nie stworzył rekordu ani wdrożenia. | **PASS — symulacja, ograniczony zakres** |
| Kwarantanna i odtworzenie stanu | Ruch zagrożonych plików do kwarantanny, historia wykrycia i odczyt po ponownym otwarciu. | Ten sam zestaw 5; dodatkowo polimorfizm i zapis modelu w `RelayShieldModels.cs:31-40`, baza `RelayShieldService.cs:378-400` i faktyczne odczyty ekranu zdarzeń Defendera `RelayShieldService.cs:1088-1212`. | Finalny Release DLL, host/syntetyczne; żadna VM. | Ruch do `HarnessQuarantine` wykonała atrapa, nie Defender. Historia była trwała i odczytana ponownie; brak realnego potwierdzenia kwarantanny/odzyskania pliku. | **PASS — trwałość syntetycznej historii; BLOCKED — realna kwarantanna** |
| Przerwana zwykła instalacja | Przywrócenie zweryfikowanego preimage, registry i SQLite po pośrednim stanie mutacji. | Sekcje „Odzyskiwanie zwykłej instalacji” i „Werdykt odzyskiwania”; realny start `Relay.App.exe` z `RELAY_TEST_DATA_ROOT`; implementacje `ModLibraryService.cs:3269-3373` i startup w `MainWindowViewModel.cs:2545-2567`. | Debug i Release wąskie testy 2/2 oraz normalny start aplikacji na izolowanym host-pulpicie. | Rzeczywista implementacja recovery na syntetycznych plikach i SQLite; żadnego zabicia hostowego procesu, SHIELD/Defendera ani gry/moda. | **PASS — host/syntetyczny; BLOCKED — realny crash/VM** |
| Przerwana aktualizacja | Przywrócenie starego archiwum i work/deployment, wersji moda, BAG i dziennika po częściowej mutacji oraz rzeczywistym zakończeniu procesu potomnego. | Sekcje „Pozytywne odzyskiwanie aktualizacji” i „Odzyskiwanie po rzeczywistym zatrzymaniu procesu”; implementacja `ModUpdateApplyService.cs:807-809,1129-1137` i dziennik transakcji `SqliteModUpdateTransactionRepository.cs:57-61`. | Debug i Release 1/1 dla crash-recovery; pełna rozdzielczość SHIELD/CHECK/WALKI była atrapą. Host/syntetyczne, nie VM. | Rzeczywista ścieżka publicznego recovery i nowy proces testowy; brak śmierci procesu `Relay.App.exe`, Defendera, gry/moda i awarii zasilania. | **PASS — wąska recovery; BLOCKED — pełna aktualizacja/VM** |
| Bezpieczna odmowa recovery aktualizacji | Zachowanie wycofanych plików i dziennika, brak ponownego wdrożenia starego moda bez potwierdzonego CLEAN SHIELD. | Sekcja „Aktualizacja — odrębna ścieżka” i normalny start po przerwanej aktualizacji; stany `RecoveryFailed/Recovered` w `ModUpdateTransaction.cs:6-10` i kod `ModUpdateApplyService.cs:727-732`. | Host, syntetyczne dane; normalny start aplikacji. | Rzeczywistego CLEAN Defendera nie było; kontrolowana odmowa i część stanu zweryfikowano. Nie było pełnego rollbacku ani realnej instalacji/aktualizacji. | **PASS — safe-denial; BLOCKED — realny rollback** |
| Safe Scan / spójność startu | Przy oczekującym Safe Scan nie zmieniać instalacji ani statusów, utrzymać bramkę i UI blokady. | Sekcja „Spójność startu: oczekujący Safe Scan i przerwana instalacja”; `ModLibraryService.cs:3269-3373`, kod startup `MainWindowViewModel.cs:2545-2567`, stan sesji Safe Scan. | Debug i Release 1/1; wcześniejszy zestaw Safe Scan 25/25 w obu konfiguracjach. Host/syntetyczne, nie VM. | Rzeczywista aplikacja i syntetyczne `RECOVERY_REQUIRED` potwierdziły wstrzymanie i brak mutacji po dwóch startach; treść/odświeżenie wszystkich kart nie było odczytane z procesu UI. | **PASS — stan i bramka; PARTIAL/BLOCKED — pełne UI/Defender/VM** |
| Spójność plików, SQLite i UI | Oryginalne pliki gry, `DeploymentRegistry`, dzienniki, BAG i integralność bazy po syntetycznych cyklach i rollbackach. | Połączony cykl moda: SHA-256 oryginalnego pliku `CFC05AF6C38744EB6ABAD2CD93C9727EAF40E30DFB913F44F2DB2D4DE6D1AF80` i `integrity_check=ok`; recovery instalacji: preimage, registry i dziennik `ROLLED_BACK`; recovery aktualizacji: dzienniki `Recovered/RecoveryFailed`. | Debug/Release oraz host/syntetyczne; nie VM. | Rzeczywiste repozytoria i pliki testowe potwierdzają spójność w zakresie; nie ma pełnego restartu procesu UI ani weryfikacji prawdziwej gry/moda. | **PASS — syntetyczna spójność; BLOCKED — pełna aplikacja/VM** |

**Ryzyka otwarte:** największa luka dotyczy Defendera i realnej kwarantanny: rzeczywiste zagrożenie,
bezpieczna czysta baza VM, EICAR/AMTSO i pełna aktualizacja po SHIELD nie mają dowodu
gotowego do wydania. Recovery aktualizacji i Safe Scan są syntetycznie potwierdzonymi ścieżkami,
ale pełny bootstrap, zabicie rzeczywistego procesu, awaria zasilania, UI i migracja stanu między
sesją skanowania a instalacją pozostają niezweryfikowane. 4A nie zmienia tego rozliczenia:
ziarnistość i koszt rozmycia mają osobne statusy BLOCKED, bez dalszych prób w tej turze.

## Etap 6A — regresja bieżącego kandydata, 17 grudnia 2026

- **Identyfikator stanu wejść:** commit Git
  `cd4b389fbfe68e409954377faeb928fbec2e7031`; 1226 śledzonych i nieśledzonych
  plików źródeł/zasobów objętych manifestem, bez katalogów wynikowych i plików
  sekretów. Hash pełnego zestawu manifestu wejść:
  `164D5BA46D82824185B31B05E9C2D6F2A84A9602930BF47B60D1BB6BFADE57BD`.
  Poniższy identyfikator stanu: `relay164-6a-3dde1f0d5c21450ba9d31023035cedf5`.
  Po obu przebiegach commit, liczba wejść i hash manifestu pozostały identyczne.
- **Debug:** 737 PASS, 0 FAIL, 1 NotExecuted opt-in.
  Czas 3 m 1 s. TRX SHA-256
  `09CC17430FE85B85A0DC658F2C5BFD813481260AD3587C5E1E5C9D7326E12E60`,
  rozmiar 1 050 909 bajtów.
- **Release:** 737 PASS, 0 FAIL, 1 NotExecuted opt-in.
  Czas 3 m 9 s. TRX SHA-256
  `530B908F5D51794858B3C4DD09AFDF4855FC0BE40024C5F93C9D6CA9EDA63340`,
  rozmiar 1 053 860 bajtów.
- **Pojedynczy SKIP opt-in:** nazwa
  `Relay.Tests.Infrastructure.ModUpdateApplyTests.IsolatedReleaseMemoryStabilityAudit`.
  Pominięto go, ponieważ `RELAY_MEMORY_AUDIT_RESULTS` nie było ustawione.
  Nie był to test EICAR.
- **Wykluczenia spod tego filtrowania:** nie wykonano czterech testów:
  `Relay.Tests.Infrastructure.InfrastructureTests.RelayShield_DetectsKnownEicarArchive`,
  `Relay.Tests.Infrastructure.InfrastructureTests.RelayShield_FullScanDetectsKnownEicarArchive`,
  `Relay.Tests.Infrastructure.InfrastructureTests.RelayShield_EicarThreatBlocksImport`
  oraz
  `Relay.Tests.Infrastructure.InfrastructureTests.RelayShield_RealArchiveScanReturnsRecordedResult`.
  Trzy pierwsze są nazwane Eicar; czwarty jest warunkowym rzeczywistym skanem
  archiwum wykluczonym istniejącym filtrem. Nie uruchamiano testów exploitów,
  instalatora, VM ani narzędzi testlab.
- **Izolacja:** osobne katalogi danych Debug i Release w katalogu sesji,
  bez rzeczywistego AppData użytkownika. Program nie uruchamiał VM ani
  procesu aktualizacyjnego; standardowe testy użyły własnych fixture.
- **Release build files:** `Relay.App.exe`
  SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`,
  rozmiar 275 456 bajtów; `Relay.App.dll`
  SHA-256 `958F2B6870053FD9717C23AF2A782EB4967C78F437CD36C490BFA2BA80F392F5`,
  rozmiar 8 768 000 bajtów; `Relay.Tests.dll`
  SHA-256 `461D3417DDAEE3772D1BD100B7BC77E36B7FC0A489F4CB07AB78B315A91B4392`,
  rozmiar 1 770 496 bajtów. Te pliki pochodzą z przebiegów testów i nie są
  publikowanym artefaktem ani nowym installerem.
- **Porównanie z wcześniejszą paczką:** potwierdzono ten sam commit wejścia
  i samą strukturę wyniku 737/737, ale nie zachowano raw TRX wcześniejszego
  przebiegu ani niezależnego manifestu całego drzewa, więc nie można udowodnić
  zgodności wcześniejszej paczki z tym biegiem. Nie zbudowano nowego instalatora
  ani nie publikowano.
- **Wniosek 6A:** bieżący stan źródeł i zasobów jest zweryfikowany dla dwóch
  wykonanych standardowych przebiegów, z surowymi TRX i niezmiennym manifestem.
  Pozostałe bramki 4A, podwyższonego DPI, czystej VM, Defendera, kwarantanny
  i pełnego rollbacku aktualizacji nie zostały zamknięte.

## Etap 3R — nowa hipoteza VisualBrush panoramy, 17 grudnia 2026

- **Kod i warunek widoczności:** warstwa kopii tła jest w
  [MainWindow.axaml](/Relay.App/Views/MainWindow.axaml:103) jako
  `Grid Height="400"` z `Opacity="{Binding GameArtworkOpacity}"`,
  maską `panorama-blur-mask.png` i `VisualBrush` odczytującym
  `#AmbientBackground` z dodatkowym `BlurEffect Radius="20"`:
  [MainWindow.axaml](/Relay.App/Views/MainWindow.axaml:108).
- **Fakt — pusty stan:** `GameArtworkOpacity` zwraca zero poza
  `RelayPage.ModLibrary` i zero, gdy `GameArtworkImage` nie ma obrazu:
  [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:2202).
  Domyślna GameLibrary ma więc wartość opacity 0. `SelectedGame` nie ładuje
  artworku poza ModLibrary, a przejście na GameLibrary i czyszczenie
  artworku są obsłużone przez `RefreshGameArtwork`,
  `StopGameArtwork` i `OnCurrentPageChanged`:
  [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:3921),
  [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:9098).
- **Fakt — przejścia:** w ModLibrary artwork jest czyszczony przy zmianie
  strony, braku gry lub nie-Steam/bez SourceAppId, a wczytywany tylko dla
  bieżącej gry i `IsModLibraryVisible`
  [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:3931).
  Gdy `GameArtworkImage` jest niepusty, GameArtworkOpacity rośnie od 0 do 1
  wraz z wysokością paska i może być większy od zera.
- **Hipoteza:** `VisualBrush` może tworzyć kosztowny redraw drugiego renderu
  tylko w stanie ModLibrary z dodatnią GameArtworkOpacity, ponieważ jego źródło
  `AmbientBackground` jest animowane i renderuje blur. Nie udowodniono, że
  Avalonia aktualizuje tę kopię na każdej klatce, ani że kopia jest rasterowana
  gdy efekt wynikowy jest niewidoczny.
- **Wniosek:** warstwa `VisualBrush` nie może być przyczyną bezczynnego CPU
  pustej GameLibrary, ponieważ jej opacity jest 0 dla tego widoku i nie ma
  GameArtworkImage. Nie przypisuje jej się również całego kosztu CPU.
  Kierunek pozostaje hipotezą tylko dla ModLibrary z wybranym Steam i
  dodatnią widocznością artworku.
- **Minimalny mierzalny warunek poprawki:** w istniejącym narzędziu runtime
  porównać tylko stan ModLibrary z Steam artworkem w dwóch chwilach:
  karta z GameArtworkOpacity > 0 i karta po kontrolnym opuszczeniu tej
  warstwy. Poprawa byłaby uznana, gdyby proces i
  `DwmRenderTimerLoop` spadły wyraźnie przy tym samym PID, położeniu,
  5120×1440/96 DPI i identycznej fazie animacji. Brak takiego pomiaru nie
  uzasadnia zmiany kodu. Nie uruchamiano go w tej turze; dawnych prób
  blur/CPU nie powtarzano.

## Etap 3R.1 — ukryta panorama i invalidacja resize/clip, 17 grudnia 2026

- **Potwierdzona ścieżka AXAML:** warstwa opiera się na
  `GameArtworkOpacity`; w pustej GameLibrary właściwość zwraca 0:
  [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:2202).
  Warstwa nadal deklaratywnie istnieje w drzewie, bo nie ma `IsVisible=false`;
  zewnętrzny `Grid` ma stałą wysokość 400, `ClipToBounds=True` i maskę:
  [MainWindow.axaml](/Relay.App/Views/MainWindow.axaml:103).
- **Połączenie ze źródłem aktualizacji:** Border panoramiczny ma wysokość
  wiązaną z `#AmbientBackground.Bounds.Height`, a jego `VisualBrush` wskazuje
  bezpośrednio ten sam obiekt `AmbientBackground`:
  [MainWindow.axaml](/Relay.App/Views/MainWindow.axaml:108).
  `AmbientBackground` zawiera animowane `TranslateTransform` i `Opacity`
  na obrazach/chmurach:
  [MainWindow.axaml](/Relay.App/Views/MainWindow.axaml:24),
  [Theme.axaml](/Relay.App/Styles/Theme.axaml:352).
- **Co potwierdza kod:** warstwa o opacity 0 nie jest usuwana z drzewa,
  źródło VisualBrush jest animowane i wysokość panoramiczna jest powiązana
  z Bounds aktywnego źródła. Zmiana rozmiaru okna może więc zmienić
  `AmbientBackground.Bounds.Height`, prędkość layoutu i docelowy Border
  panoramiczny; animowane właściwości źródła mogą też invalidować kompozycję
  wizualną, z którą VisualBrush jest powiązany.
- **Czego kod nie potwierdza:** nie potwierdzono, że Avalonia rasteruje
  ukrytą warstwę przy opacity 0, że VisualBrush jest re-renderowany podczas
  każdego tłumienia/resize ani że ta ścieżka zużywa CPU w pustej GameLibrary.
  Brak w produkcie bezpośredniej logiki `IsEffectivelyVisible`,
  `LayoutUpdated` lub ręcznego `InvalidateVisual` dla tej warstwy.
- **Hipoteza — niepotwierdzona bez pomiaru:** przy zmianie rozmiaru okna
  ukryta panorama może być źródłem drobnej invalidacji layoutu/renderowania,
  nawet bez interakcji użytkownika. Nie należy jednak przypisywać jej
  bezczynnego CPU GameLibrary bez próby.
- **Jedna krótka propozycja A/B:** w późniejszej, izolowanej kopii testowej
  porównać ten sam pusty widok przy niezmienionej animacji, rozmiarze
  5120×1440 i fazie; wariant A pozostawia ten blok VisualBrush,
  wariant B usuwa wyłącznie ten blok podczas pomiaru. Zmierzyć proces i
  `DwmRenderTimerLoop` przez 30 s. Jeśli CPU nie spada wyraźnie, hipoteza
  jest obalona dla tego zakresu. Nie wykonano tej próby ani nie zmieniono
  produktu.

## Etap 6B — lokalna paczka powiązana z regresją 6A, 17 grudnia 2026

- **Stan wejść i identyczność źródeł:** commit
  `cd4b389fbfe68e409954377faeb928fbec2e7031`; manifest 259 wejść
  źródeł i zasobów packagingowych ma SHA-256
  `776E4F49364B1AA476776B077ACE3DD055E21BBF6B9EEDC9E84549F9A761DE4C`.
  Poniżej identyfikator stanu:
  `relay164-6a-3dde1f0d5c21450ba9d31023035cedf5`.
- Po 6A jedyną zmianą w szerszym maniście 1226 plików był
  `.github/hooks/relay-answer-notification.log`; nie był to kod, projekt,
  zasób ani wejście kompilacji. Po odfiltrowaniu hooka, wyników i katalogów
  narzędziowych wszystkie 259 wejść źródłowych/zasobów pozostały zgodne
  z stanem 6A.
- **Tryb packaging:** bezpośredni Release win-x64 build/publish bez rerunu
  testów, bez podpisania, bez uruchamiania instalatora i bez publikacji.
  Użyto istniejącego `dotnet.exe` i Inno Setup 6 `ISCC.exe`.
  Zbudowano nową paczkę w
  `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261217-6a`,
  nie nadpisując starego katalogu finalnego.
- **Kluczowe pliki paczki:** `Relay.App.exe`
  SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`,
  rozmiar 275 456 bajtów; `Relay.App.dll`
  SHA-256 `ABF0DD800781C0C3B4AADDFDD6FA3F0B1109728D5750FA1EE4C4C51A5BF82366`,
  rozmiar 8 767 488 bajtów; `Relay.Core.dll`
  SHA-256 `0CCF262B2037125F481DF2EB0F0E7CBFF381F953A3853CA06BB282D3DBD00E9C`;
  `Relay.Infrastructure.dll`
  SHA-256 `2DF4AEAA4D0D4639BC7F2F763C68B7A8EC39BD2DD11011B53B224D0D39B74CA5`.
- **Rozdzielenie identyczności:** package `Relay.App.dll`
  `ABF0DD800781C0C3B4AADDFDD6FA3F0B1109728D5750FA1EE4C4C51A5BF82366`
  różni się od Release DLL testów 6A
  `958F2B6870053FD9717C23AF2A782EB4967C78F437CD36C490BFA2BA80F392F5`.
  To nie dowodzi zmiany źródła: kod i zasoby odpowiadają temu samemu stanowi,
  ale zwykły build testów i self-contained publish mają inną tożsamość
  binarną. Nie potraktowano różnicy jako dowodu poprzedniej paczki.
  `Relay.App.exe`, Core i Infrastructure są zgodne z zachowaną dystrybucją.
- **Installer i ZIP:** niepodpisany installer ma 45 477 351 bajtów i
  SHA-256 `8DD24855BDD694BA3751FA917EDC7A312BE9EB2A2C7086B90CB6F88E4FC570D2`.
  ZIP ma 103 320 324 bajty i SHA-256
  `34FFD2A80BE75DF64848A8E218CB2B6DA9AF8423DE97BEE70BF1F158AB008C57`.
  Stary installer zachował SHA-256
  `124477A97E0DB371D0C1FA8B15885CF12419B5A49BE249A97709A1C485BCD47E`
  i nie został nadpisany.
- **Powiązanie TRX:** manifest paczki identyfikuje Debug TRX
  `09CC17430FE85B85A0DC658F2C5BFD813481260AD3587C5E1E5C9D7326E12E60`,
  737 PASS/0 FAIL/1 opt-in SKIP, oraz Release TRX
  `530B908F5D51794858B3C4DD09AFDF4855FC0BE40024C5F93C9D6CA9EDA63340`,
  737 PASS/0 FAIL/1 opt-in SKIP. Nie powtarzano regresji podczas 6B.
- **Manifesty:** [6A-REGRESSION-MANIFEST.json](</C:/Users/mateu/Documents/VScode/Relay/artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261217-6a/6A-REGRESSION-MANIFEST.json>)
  identyfikuje stan i binaria,
  [6B-SOURCE-INPUT-MANIFEST.json](</C:/Users/mateu/Documents/VScode/Relay/artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261217-6a/6B-SOURCE-INPUT-MANIFEST.json>)
  zapisuje 259 wejść, a
  [SHA256SUMS.txt](</C:/Users/mateu/Documents/VScode/Relay/artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261217-6a/SHA256SUMS.txt>)
  zawiera sumy paczki.
- **Granice i decyzja:** etap 6B potwierdził wspólny stan źródłowy i
  możliwość odtworzenia lokalnej self-contained paczki bez rerunu testów,
  bez podpisu i bez nadpisania starego katalogu. Nie potwierdzono testu
  instalatora, aktualizacji, deinstalacji ani uruchomienia wynikowego EXE.
  Nie wykonano VM, publikacji ani nowej regresji. Etap 6B:
  **PASS — lokalna paczka i identyfikacja; BLOCKED — runtime instalatora i
  czysta VM**.

## Etap 5A.1 — właściwa migawka CLEAN WINDOWS, 17 grudnia 2026

1. **Potwierdzony kontekst — nie to samo co przywrócenie:** właściciel
   Mateusz potwierdził osobiście utworzenie migawki `CLEAN WINDOWS` po
   konfiguracji Hyper-V i czystego Windowsa, przed instalacją RELAY.
   Hyper-V potwierdza VM `RELAY TEST LAB`
   `8cbe59f9-15d3-4472-befe-d84fb5266bc7` i checkpoint
   `CLEAN WINDOWS` `9c61e70e-dce2-40cf-813b-f9c80c8f1041`.
   `RELAY LAB READY` ma odrębne ID
   `a4aa988d-47b6-4657-93fe-dbcd75440ffb` i pozostaje inną migawką.
   Samo potwierdzenie istnienia CLEAN WINDOWS nie dowodzi jego przywrócenia.
2. **Wybrana przez Bridge migawka:** Bridge pinuje dokładnie VM
   `RELAY TEST LAB` i pobiera wyłącznie jedną snapshot nazwą
   `RELAY LAB READY`; zapisuje ją jako checkpoint/status operacyjny i jawnie
   nie przywraca jej:
   [TestLabBridge.ps1](/C:/Users/mateu/Documents/VScode/Relay/eng/TestLabBridge.ps1:82).
   `TestLab.ps1` także wymaga jednej migawki `RELAY LAB READY` i tylko
   odczytuje istniejącą `CLEAN WINDOWS`, bez wyboru lub Restore:
   [TestLab.ps1](/C:/Users/mateu/Documents/VScode/Relay/eng/TestLab.ps1:205).
3. **Czy CLEAN WINDOWS przewidziano do wyboru:** istnieje obsługa tworzenia
   i weryfikowania transakcyjnego czystego baseline'u o nazwie
   `RELAY LAB READY`, a nie bezpośrednie wybieranie podanego ID
   9c61e70e-dce2-40cf-813b-f9c80c8f1041 jako checkpointu testowego.
   Oddzielny bootstrap tworzy nowy dysk VHDX i może przywrócić własny
   nowo zweryfikowany checkpoint:
   [Install-TestLabBaseline.ps1](/C:/Users/mateu/Documents/VScode/Relay/eng/Install-TestLabBaseline.ps1:1142),
   [Install-TestLabBaseline.ps1](/C:/Users/mateu/Documents/VScode/Relay/eng/Install-TestLabBaseline.ps1:1555).
   Istniejący brakujący wspierany wybór oznacza, że bieżąca CLEAN WINDOWS
   nie jest formalnie rozszyfrowana jako brama `Confirmed clean checkpoint`
   do testu installer/update bez dodatkowej decyzji i operacji.
4. **Najkrótsza decyzja i skutek:** skrypty nie przewidują osobnego eksportu,
   klona ani tworzenia nowej VM. Właściciel musi autoryzować bootstrap
   na istniejącej VM z nowym niezależnym VHDX; poprzedni łańcuch dysków i
   checkpointy mają być zachowane i odtworzone przez rollback:
   [Install-TestLabBaseline.ps1](/C:/Users/mateu/Documents/VScode/Relay/eng/Install-TestLabBaseline.ps1:1778),
   [Install-TestLabBaseline.ps1](/C:/Users/mateu/Documents/VScode/Relay/eng/Install-TestLabBaseline.ps1:1928).
   Bez decyzji właściciela i formalnego wyboru/manifestu clean baseline
   test 6B installer/update pozostaje **BLOCKED**; powtórzenie bieżącego
   stanu VM bez przywrócenia czystej migawki nie spełnia bramki.

## Etap 6 — końcowy kandydat i werdykt, 17 grudnia 2026

### Zgodność i zakres kandydatów

- Istniejący końcowy pakiet `RELAY-16.4.0-win-x64-audit-20261216-final`
  został ponownie odczytany bez uruchamiania. Instalator ma
  45 473 857 bajtów i SHA-256
  `124477A97E0DB371D0C1FA8B15885CF12419B5A49BE249A97709A1C485BCD47E`;
  ZIP ma 103 317 684 bajty i SHA-256
  `48881F5DFD71A92E7116439363C8AE91F956958F9D84D69E8818D337511DF2E0`.
  Oba klucze zgodne są z `SHA256SUMS.txt`.
- Kluczowe DLL i executable w pakiecie mają:
  `Relay.App.exe` A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833,
  `Relay.App.dll` ABF0DD800781C0C3B4AADDFDD6FA3F0B1109728D5750FA1EE4C4C51A5BF82366,
  `Relay.Core.dll` 0CCF262B2037125F481DF2EB0F0E7CBFF381F953A3853CA06BB282D3DBD00E9C
  i `Relay.Infrastructure.dll`
  2DF4AEAA4D0D4639BC7F2F763C68B7A8EC39BD2DD11011B53B224D0D39B74CA5.
  Te hashe są zgodne z istniejącym manifestem i zachowanymi odwołaniami do
  końcowego kandydata.
- Zgodność bajtów pakietu z manifestem jest potwierdzona. Nie potwierdzono
  jednak, że bieżący checkout, wszystkie pliki źródłowe i zasoby są
  identyczne z tym stanem, na którym wykonano przebiegi 737/737. Brak
  zachowanego surowego `.trx` i niezależnego manifestu drzewa poprzedniej paczki,
  niezależnego podpisanego przypięcia commitu
  i materializowanego podpisu całego drzewa źródłowego blokuje tą pewność.
  Etap 6A nie budował instalatora ani pakietu; wykonano świeże przebiegi testów
  Debug i Release nad bieżącym stanem wejść.
- Rozliczenie 737 PASS dotyczy historycznego przebiegu: Debug i Release po
  737 PASS, 0 FAIL i 1 opt-in SKIP. Nie należy traktować go jako potwierdzenia
  bieżącego worktree ani instalatora w VM. Jedynym SKIP był
  `IsolatedReleaseMemoryStabilityAudit` (opt-in); testy EICAR i warunkowy
  realny skan archiwum były wykluczone filtrem, a nie tym SKIP.

### Krótkie rozliczenie etapów 0–6

| Etap | Wynik | Zakres |
|---|---|---|
| 0. Dowody i klasyfikacja | PASS — zakres rozliczeniowy | Rozdzielono build, host, VM, dane syntetyczne i rzeczywiste oraz dowody historyczne/finalne. |
| 1. Analiza kodu | PASS — zakres ukierunkowany | Przegląd STORAGE, SAFE SCAN, recovery, BAG, CHECK i update nie wykazał nowego niezablokowanego błędu produkcyjnego. |
| 2. Potwierdzone poprawki | PASS — zakres celowany | Celowe testy i syntetyczne regresje potwierdzają istniejące poprawki; nie dowodzą pełnego runtime lub VM. |
| 3. Wydajność | FAIL / BLOCKED — przyczyna CPU nierozstrzygnięta | Widoczne GameLibrary miało wysokie CPU; koszt blur i renderer został częściowo izolowany, ale przyczyna niepełna. Wąskie odczyty i hipoteza compositorowe nie zastępują proces-only profilera on-CPU. |
| 4. UI i DPI | BLOCKED — ograniczony PASS przy 96 DPI | Przy 96 DPI nie wykryto oczywistych obcięć części widoków; 125%/120 DPI i niektóre dialogi/fokus nie zostały potwierdzone. |
| 4A. Ziarno tła | BLOCKED | Kontrolka Headless/Skia nie wygenerowała klatek A/B. Nie zmieniono zasobu ani produktu; źródło ziarna i poprawa nie zostały potwierdzone. |
| 5. SHIELD i odzyskiwanie | PARTIAL / BLOCKED | Czysty fixture i symulowana blokada SHIELD mają wąskie PASS; realne zagrożenie, kwarantanna i odzyskiwanie aktualizacji w pełnym VM pozostają BLOCKED/NOT TESTED. |
| 5B. Spójność SHIELD/SQLite/UI | PASS — syntetyczne; BLOCKED — runtime | Dzienniki, rejestry, pliki i SQLite mają ograniczone potwierdzenie. Pełny restart UI, realny Defender i recovery w czystej VM pozostają niezweryfikowane. |
| 6. Końcowy kandydat | PASS — zgodność bajtów; BLOCKED — pełne źródło i instalacja | Pakiet i klucze DLL są zgodne z manifestem. Nie dowodzi to równoważności źródeł ani działań instalatora w czystej VM. |
| 6A. Regresja bieżącego stanu | PASS — oba przebiegi standardowe | Ten sam commit i manifest wejść 1226 plików: Debug i Release po 737 PASS, 0 FAIL, 1 opt-in SKIP. Nie wykonano instalatora, VM ani testów EICAR/realnego Defendera. |
| 6B. Lokalna paczka audytowa | PASS — identyfikacja; BLOCKED — runtime | Powiązano commit, 259 wejść źródłowych/zasobów i oba TRX z nową niepodpisaną paczką. Nie uruchamiano instalatora, VM ani nie publikowano. |

### Otwarty zakres SKIP/BLOCKED i blokady wydania

- SKIP: `IsolatedReleaseMemoryStabilityAudit` bez zmiennej
  `RELAY_MEMORY_AUDIT_RESULTS`; wykluczone EICAR i warunkowy realny skan
  archiwum nie tworzyły tego SKIP. Brak realnego threat-response i
  niezależnej detekcji.
- BLOCKED: brak potwierdzonego fresh CLEAN/clean baseline z czystej VM i
  brak zaufanego checkpointu Bridge. Nie wykonano instalacji, aktualizacji,
  odinstalowania ani rollbacku instalatora w tej czystej VM.
- BLOCKED: pełna reakcja Microsoft Defendera i realna kwarantanna; atrapa
  potwierdza tylko zapis historii i ścieżkę wyjątku.
- BLOCKED: pełne odzyskiwanie aktualizacji i realny rollback po pośrednim
  stanie mutacji; syntetyczne recovery i kill-process testy nie zastępują
  reakcji aplikacji w VM.
- FAIL/BLOCKED: wysokie CPU przy widocznym oknie pozostaje bez atrybucji
  on-CPU. Koszt rozmycia nie został wiarygodnie rozdzielony, a ziarno
  `4A` nie ma potwierdzonego źródła ani weryfikacji obrazu.
- BLOCKED: podwyższone DPI 125%/120 DPI nie zostało potwierdzone; bieżące
  kontrole zachowały 96 DPI.
- BLOCKED: brak niezależnego podpisu/Authenticode i brak potwierdzenia
  praw licencyjnych/praw platform; smoke/inny wynik historyczny nie zastępuje
  testu aktualnego instalatora w czystej VM.

**Werdykt końcowy: NOT READY FOR RELEASE.** Zgodność bajtów tego pakietu
i zachowanych kluczy jest potwierdzona, ale nie spełniono bramki czystej VM,
pełnego instalatora/aktualizacji/Defendera, DPI, wydajności i niepodpisanego
artefaktu. Nie uruchomiono instalatora ani VM, nie wykonano publishu ani
nowego pakietu. 6A wykonał świeże przebiegi testów i buildy projektów;
bez publikacji i bez 16.5/17.0.

## Połączony cykl moda na syntetycznej grze — PASS w ograniczonym zakresie, 16 grudnia 2026

- Jednorazowy harness xUnit użył tymczasowej, odizolowanej biblioteki i
  syntetycznej instalacji UE5. Archiwum ZIP zawierało README oraz tekstowy,
  celowo niepoprawny pakiet `Fixture.pak`; nie uruchamiano gry ani kodu moda.
  Hostowy Defender był aktywny (sygnatury `1.467.26.0` w odczycie przed
  próbą). Rzeczywisty SHIELD/Defender zwrócił dla archiwum i wypakowanej
  zawartości `CLEAN`, kod wyjścia 0, zero wykryć i brak kwarantanny. To nie
  jest test EICAR, niezależnej detekcji zagrożenia ani kompatybilności gry.
- CHECK zapisał i po ponownym otwarciu odczytał jeden wynik `Unknown`.
  Fixture nie deklaruje zależności, a statyczny pakiet UE jest niepoprawny;
  wynik potwierdza wykonanie/persistencję CHECK, nie pozytywną weryfikację.
- Rzeczywiste usługi konfiguracji, wdrożenia, SQLite, BAG i chronionego
  usuwania wykonały aktywację przez BAG A, przełączenie A→B→A, ponowne
  utworzenie usług nad tą samą bazą, dezaktywację i usunięcie moda przez
  komendę aplikacji z potwierdzeniem. Po usunięciu BAG A zachował wpis ze
  stanem `Removed`, BAG B pozostał pusty, rekord moda zniknął. Oryginalny
  syntetyczny plik gry zachował SHA-256
  `CFC05AF6C38744EB6ABAD2CD93C9727EAF40E30DFB913F44F2DB2D4DE6D1AF80`;
  wdrożony plik testowy został wycofany. `PRAGMA integrity_check` zwróciło
  `ok`, a `foreign_key_check` nie zwróciło wierszy.
- **Wynik: PASS wyłącznie dla tego połączonego scenariusza syntetycznego.**
  Test filtrowany: Debug, 1/1. Pierwsze wykonanie zakończyło operacje, lecz
  trafiło na błędne oczekiwanie harnessu, że pusty BAG B ma wpis moda;
  skorygowano tylko asercję harnessu i potwierdzono ponownie 1/1. Nie zmieniano
  kodu produktu, instalatora, ustawień Windows ani VM. To restart instancji
  usług/repozytoriów, nie pełny restart procesu UI ani test Release. Pełny
  scenariusz COTL, aktualizacja instalatorem, test VM/Bridge, DPI i pozostałe
  bramki wydania pozostają **NOT TESTED/BLOCKED**; decyzja nie ulega zmianie.

## Safe Scan: trwały postęp przywracania — poprawka P2

- **Przyczyna:** sesja wracała do `SCAN_COMPLETE` po pomyślnym wdrożeniu moda,
  ale nie zapisywała, który mod został już przywrócony. Ponowne uruchomienie
  mogło więc próbować wdrożyć go ponownie.
- **Zmiana:** `SafeScanSessions` otrzymało addytywną kolumnę
  `RestoredModIdsJson` z domyślnym `[]`; istniejące rekordy i ich stan są
  zachowywane. Każdy pomyślny restore zapisuje identyfikator moda razem ze
  stanem sesji. Przy wznowieniu pominięcie wdrożenia wymaga statusu aktywnego,
  nadal potwierdzonego wyniku SHIELD oraz pozytywnej weryfikacji bieżącego
  pliku, źródła, hashy i FILE REGISTRY. Starsza sesja bez znacznika może zostać
  uznana za już przywróconą tylko po tej samej weryfikacji. Brak gry, rozbieżna
  ścieżka, nieaktualny wynik skanu lub jakakolwiek niejednoznaczność pozostawia
  sesję `RECOVERY_REQUIRED`; plików nie zmieniamy.
- **Dowód hostowy, dane syntetyczne:** nowy test z tabelą starego schematu
  potwierdził migrację bez utraty identyfikatorów ani stanu
  `RESTORE_IN_PROGRESS`. Ukierunkowany zestaw testów Safe Scan: **25/25 Debug**
  i **25/25 Release**. Build Release: **0 błędów, 0 ostrzeżeń**; testy Debug
  skompilowały zmienione projekty i przeszły. Nie uruchamiano pełnej regresji.
- **Granice:** nie wykonano cyklu ani awarii w VM, nie testowano rzeczywistego
  Defendera ani rzeczywistych modów. Test migracji jest syntetyczny; wyniki
  nie potwierdzają odzyskania po rzeczywistym zaniku procesu/hosta. VM/Bridge
  pozostają poza zakresem tej poprawki. **Werdykt wydania pozostaje NOT READY.**

## Startup Safe Scan: widoczność stanu i odświeżenie karty — UX

- **Potwierdzona rozbieżność:** `IsStartupRecoveryComplete` blokował operacje,
  ale nie był widoczny w interfejsie. W trakcie odzyskiwania nadal pokazywał
  się domyślny opis bezczynnego Relay Engine; po błędzie pojawiało się tylko
  powiadomienie. Jeśli bibliotekę modów otwarto przed końcem udanego
  odzyskiwania, jej karty nie były ponownie pobierane.
- **Zmiana prezentacji:** widżet Engine pokazuje teraz stan sprawdzania albo
  wymóg uwagi i ukrywa opis bezczynności do rozstrzygnięcia odzyskiwania.
  Po sukcesie otwarte karty dostają modele ponownie pobrane z repozytorium;
  status informacyjny jest czyszczony dopiero po odświeżeniu.
- **Bramka operacji:** centralne `TryBeginGameOperation` nadal odrzuca
  operacje plikowe przed zakończeniem odzyskiwania. Test ViewModel próbował
  wykonać instalację przy oczekującym odzyskiwaniu; licznik instalacji
  pozostał 0. Po pomyślnym rozstrzygnięciu karta odzwierciedliła aktualny
  status repozytorium.
- **Dowód:** syntetyczne testy ViewModel **2/2 Debug** i **2/2 Release**.
  To test prezentacji/stanu aplikacji, nie kontrola rzeczywistego okna.
  **Kontrola wizualna: NOT TESTED**; nie uruchamiano widocznego okna ani VM.
  Wcześniejszy wynik poprawki P2 **25/25 w obu konfiguracjach** zachowano;
  nie powtarzano go.

## Wizualna kontrola statusu odzyskiwania — BLOCKED

- **Zakres sprawdzenia narzędzi:** tylko odczyt istniejącego
  `eng/TransientBlurCpuAudit.ps1` i harnessu scenariuszy. Skrypt izoluje
  pulpit i zapisuje zrzuty, ale wymusza okno **1280×800**, wymaga przycisku
  fixture wydajności i uruchamia sześć przebiegów. Nie ma trybu pojedynczego
  zrzutu ani wstrzyknięcia stanu odzyskiwania przez testowy model.
- **5120×1440 / 32:9 — BLOCKED:** istniejący harness nie może wiarygodnie
  ustawić tej geometrii bez zmiany narzędzia. **Podwyższone DPI — BLOCKED:**
  skrypt wyłącznie odczytuje DPI okna; nie ustawia per-window DPI. Nie
  zmieniano ustawień Windows.
- **Faktyczny rozmiar i DPI:** nie uruchomiono okna, więc dla tej próby
  brak pomiaru. **Dowód wizualny:** brak zrzutów; nie zastępuję ich testem
  ViewModel 2/2. Próba zakończona bez uruchamiania skryptu, aplikacji,
  SHIELD/Defendera ani ponawiania konfiguracji.

## Nowe dowody odzyskiwania i UI — 15 grudnia 2026

Szacunki: **wersja 16.4 około 72%**, **audyt około 68%**. Podstawą są
nowe testy publicznego odzyskiwania, rzeczywistego UI, wydłużone pomiary i
aktualny pakiet oraz nowe przypisanie kosztu CPU do renderera opisane poniżej.
Poprzednie szacunki 71%/66% podniesiono po naprawie powrotu fokusu do trzech
otwierających przycisków i weryfikacji na poprawionym Release. To nadal ocena zakresu,
nie formalny procent zaliczonych bramek. W tabeli 16 obszarów nadal jest
13 PARTIAL, 2 FAIL i 1 NOT TESTED; częściowe dowody nie zamykają całych obszarów.

### Nowe wyniki hosta, nie VM

- **Odzyskiwanie aktualizacji — PASS w ograniczonym zakresie:** sześć nowych
  przypadków wywołuje publiczne `RecoverInterruptedUpdatesAsync` po ponownym
  utworzeniu repozytoriów i usług nad zapisanym dziennikiem SQLite `Mutating`.
  Sprawdzono działającą grę, pending Safe Scan, uszkodzoną kopię SHA-256,
  niespójne ID źródła, zajętą bramkę operacji i anulowanie. Pliki gry, archiwum
  oraz kopia pozostają niezmienione, rekord moda zachowuje nową wersję,
  transakcja pozostaje pending i nie pojawia się wynik Completed/Recovered.
  Błędy są zachowane w `RecoveryFailed`, busy i anulowanie pozostawiają
  `Mutating`; operacja zwalnia własną bramkę, nie cudzą. Debug **6/6** i
  Release **6/6**. Użyto rzeczywistego SQLite i plików syntetycznych oraz atrap
  statusu gry/Safe Scan. Nie zabijano procesu aplikacji i nie zaliczono
  pomyślnego pełnego rollbacku po rzeczywistej awarii na tej podstawie.
- **Ustawienia — PASS częściowy w działającym kandydacie `pck-ue`:**
  Windows UI Automation przełączył i przywrócił Soft Shadow, Dynamic Push,
  Dynamic Halo i animacje tylko na nowej kopii syntetycznej bazy. Trzy
  przełączniki kategorii Animacje miały widoczne, nieobcięte granice w oknie
  1080x720 i 760x560. Nie porównywano ponownie wydajności tych ustawień.
  Pierwsze próby runnera wskazywały tekst etykiety zamiast przełącznika lub
  niewłaściwą kategorię; skorygowano selektory, bez zmiany produktu.
- **Potwierdzenie usunięcia gry — odtworzony FAIL i naprawiony PASS:**
  przed zmianą fokus nie zaczynał na Anuluj, a osiem kroków Tab odwiedziło
  m.in. Bibliotekę gier, Dodaj grę, Ustawienia, Wstecz i Minimalizuj.
  Dodano cykl Tab w tym dialogu i początkowy fokus Anuluj, zgodnie z wzorcem
  istniejących formularzy. Po zmianie działający Release zaczynał na Anuluj,
  a osiem kolejnych Tab przełączało wyłącznie Anuluj/Usuń z biblioteki.
  Anulowanie zachowało rekord gry, co sprawdzono odczytem SQLite. Nie zmieniono
  wyglądu ani semantyki usuwania. Nowa regresja deklaracji AXAML przechodzi
  w Debug i Release; właściwe działanie potwierdzono osobnym testem runtime.
- Testy UI działały na nowym, nieaktywnym pulpicie Windows, bez jego
  przełączania, bez `SendInput`, fizycznej klawiatury ani otwierania plików
  użytkownika. Końcowy odczyt potwierdził niezmienny pulpit wejściowy i
  rzeczywiste **96 DPI**. Późniejszy osobny test anulowania dialogów wykazał
  powrót fokusu dla Dodaj grę/mod/BAG, opisany w sekcji „Fokus po anulowaniu
  dialogów”. Nadal nie dowodzi 125%/150%, Shift+Tab, zachowania fizycznej
  klawiatury ani czytnika ekranu.
- **Panel powiadomień — PASS częściowy:** po wejściu do biblioteki modów
  Windows UI Automation otworzył i zamknął panel aktualnego kandydata,
  znalazł nazwany przycisk czyszczenia i odczytał jego enabled=true.
  Nie wywołano czyszczenia ani operacji naprawy/ignorowania. Wcześniejsze
  nieudane próby szukały dzwonka na stronie gier/ustawień, gdzie jest celowo
  niewidoczny; nie była to usterka produktu. Wszystkie sprawdzenia zachowały
  nieaktywny pulpit testowy.
- **Dłuższy pomiar — bez awarii, wydajność nadal FAIL:** w tym samym
  kandydacie, domyślnych ustawieniach i rozmiarze 1080x720, na tym samym
  współdzielonym hoście z priorytetem BelowNormal, wykonano kolejno dwa
  przebiegi: 0 oraz 1000 nieaktywnych modów, osobne bazy i procesy, po 30 s
  rozgrzewki i około 180 s obserwacji co 5 s. Przed pomiarem potwierdzono
  pole wyszukiwania biblioteki. Kopia fixture zachowała syntetyczny `game.pck`;
  pierwsza niekompletna kopia bez niego nie otworzyła biblioteki i nie dała
  żadnych wyników pomiaru. Nie użyto danych użytkownika ani archiwów modów.

  | Syntetyczne mody | Pomiar s | CPU % jednego rdzenia | Sampled peak working set B | Sampled peak private B | Private na początku / końcu B |
  |---:|---:|---:|---:|---:|---:|
  | 0 | 180,57 | 70,78 | 384 397 312 | 413 380 608 | 408 350 720 / 413 310 976 |
  | 1000 | 180,53 | 78,28 | 419 254 272 | 462 733 312 | 451 346 432 / 459 034 624 |

  To tylko po jednym wydłużonym przebiegu, bez kontrolowanego obciążenia
  innych aplikacji i cache OS; brak podstaw do twierdzenia o regresji,
  wycieku lub dokładnej przyczynie CPU. Nie jest to test wielogodzinny,
  GPU ani profil rzeczywistych stosów CPU. Liczniki procesu nie mierzą
  wyłącznie renderowania. Okna miały 96 DPI, pulpit wejściowy pozostał ten
  sam, procesy zamknięto po pomiarze. Zachowano surowe próbki w sesji:
  `files/ui-completion-255f6a3b0110470b81418bbdf19d1133/extended-performance.json`
  i `files/ui-completion-aa8c0c6c831c48aebf7f4660feb8a6bd/extended-performance.json`.
- **Aktualna regresja i pakiet:** po zmianie UI pełna dostępna regresja
  **724/724 Debug i 724/724 Release**, 0 błędów/ostrzeżeń kompilacji,
  0 niepowodzeń i 0 pominięć w przefiltrowanych przebiegach. Dokładny filtr:
  `FullyQualifiedName!~Eicar&FullyQualifiedName!~RelayShield_RealArchiveScanReturnsRecordedResult`.
  Wyłączone testy nie są zaliczone. Nie jest to niezależna detekcja Defendera.
  Regresję ponowiono z powodu rzeczywistej poprawki UI, nie dla odświeżenia
  starego wyniku. Kod Godot nie był zmieniony w poprzedniej kontynuacji:
  dodano testy zachowania Unknown, a poprawka produktu dotyczyła UE.
- **Nowy osobny kandydat:** `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261215-recovery-focus`.
  Niezależnie potwierdzono 243/243 wpisów SHA-256 i 242/242 pliki ZIP, ich
  zawartość względem pakietu oraz zgodność DLL aplikacji/infrastruktury z
  buildem win-x64 Release. Instalator ma 45 464 563 B i `NotSigned`; jego
  SHA-256: `0ACC3735295C23A3E9515AAC63E08EA520BA2F9E9DDE1189F96DCDA8CBBC0943`.
  ZIP SHA-256: `8456BFBB0481BA98717367361799CDC1FB1B11188683388BA4E36744D784A5E3`.
  Uruchomiono aplikację z pakietu na osobnym pulpicie i potwierdzono fokus,
  osiem Tab, anulowanie zachowujące grę i panel powiadomień. Nie uruchomiono
  instalatora, nie instalowano go w VM i niczego nie opublikowano.
  Kandydaci `pck-ue` i wcześniejsze są historyczni względem poprawki dialogu.

### Cache ruchomej tekstury tła — 15 grudnia 2026

- Hipoteza dotyczyła pełnoszerokiej bitmapy `ambient-cloud-texture`:
  statyczne źródło PNG było przeskalowywane pod widok, mimo że animacja
  przesuwała jedynie jego transformację X. Próba tworzy w pamięci
  `RenderTargetBitmap` o rozmiarze widoku i bieżącym DPI, ponownie używa go
  podczas ruchu i odtwarza po zmianie rozmiaru/skali. Nie zapisuje cache'u
  ani indeksu na dysku; zwalnia bitmapę przy zamknięciu. Globalnych animacji
  nie wyłączano.
- Pomiar wykonano na ukrytym pulpicie, przy domyślnych animacjach, widoku
  biblioteki 1080x720, 96 DPI, syntetycznej bazie 1 gra / 0 modów, tym samym
  PCK, 30 s rozgrzewki, 90 s pomiaru i próbkach co 5 s. Każdy przebieg miał
  osobny proces; warianty uruchamiano sekwencyjnie. W dokładnej parze
  `Relay.App` różnił się tylko kodem aplikacji (DLL/PDB); pozostałe wyjściowe
  pliki były identyczne:

  | Para (kolejność) | Baza bez cache CPU % 1 rdzenia | Cache CPU % 1 rdzenia | Zmiana |
  |---|---:|---:|---:|
  | 1 (baza → cache) | 70,48 | 63,25 | -7,23 p.p. |
  | 2 (cache → baza) | 67,19 | 62,92 | -4,27 p.p. |
  | Średnia dwóch par | 68,83 | 63,08 | -5,75 p.p. (-8,4% względem bazy) |

  Wcześniejsza para `70,19% / 70,36%` użyła historycznego pakietu jako bazy,
  a nie tego samego drzewa kodu; nie jest porównywalna i nie została włączona
  do średniej. Dwa pomiary kontrolne bieżącego drzewa, w odwrotnej kolejności,
  wykazały niższy koszt cache'u. To lokalny wynik jednego hosta i jednego
  widoku, nie dowód wydajności GPU ani wielu godzin działania.
- Dwa zrzuty z ukrytego pulpitu około 2 s od siebie zachowały wygląd tła;
  zmieniło się 119 830 z 124 200 pikseli wycinka samych chmur, więc ruch
  pozostał. Nieaktywnego pulpitu użytkownika nie przełączano. To potwierdza
  widoczną zmianę klatek, nie ocenę dostępności ani skal 125%/150%.
- **Decyzja: zachowano cache w bieżącym kodzie** ze względu na zgodny zysk w
  dwóch porównywalnych parach i zachowany wygląd/ruch. Ukierunkowane
  `PanoramaMaskTests`: **32/32 Debug, 32/32 Release**. Końcowy Release
  uruchomił się na ukrytym pulpicie, otworzył bibliotekę modów i nie zmienił
  pulpitu wejściowego. Nie powtarzano pełnej regresji.
- Wysokie bezczynne CPU nadal ma status **FAIL**: nawet wariant cache'u
  mierzył około 63% jednego rdzenia, nie ma stosów przypisujących resztę
  kosztu ani pomiarów GPU, a wyłączanie animacji nie jest ustawieniem
  domyślnym.

### Nadal otwarte lub BLOCKED

| Punkt | Status | Dokładny brak / następny bezpieczny krok |
|---|---|---|
| Aktualny pakiet w VM, EICAR, niezależny Defender, rzeczywisty Safe Scan/kwarantanna | BLOCKED | Bramka nadal zgłasza `VerifiedCheckpointAvailable=false`, `CheckpointRestored=false`, `CleanBaseline=Unknown` i brak zaufanego weryfikatora. Nie ponawiano startu. |
| Dowody `CLEAN WINDOWS` | BLOCKED | Oświadczenie użytkownika potwierdza pochodzenie, nie weryfikację. Potrzebny odrębnie upoważniony odczyt chronionych dowodów i niezależne powiązanie ich z ID checkpointu; sam odczyt metadanych nie wystarczy. Ewentualna konfiguracja weryfikatora lub restore wymaga osobnej zgody. |
| 125%/150% DPI, Shift+Tab, czytnik ekranu i pozostałe widoki | PARTIAL / BLOCKED w obecnym sposobie testowania | Nieaktywny pulpit raportował 96 DPI; nie zmieniano skali hosta. UIA potwierdziło powrót fokusu po anulowaniu Dodaj grę/mod/BAG, ale Shift+Tab nie ma wiarygodnej ścieżki wejścia na ukryty pulpit. Dla usuwania anulowanie przywróciło fokus do przycisku opcji gry, nie do zamkniętego elementu menu. Fizyczna klawiatura/czytnik i 125%/150% pozostają niesprawdzone. |
| Wysokie bezczynne CPU, GPU i wielogodzinne obciążenie | FAIL / NOT TESTED | Cache ruchomej bitmapy obniżył wynik dwóch porównywalnych przebiegów z 68,83% do 63,08% jednego rdzenia; nadal brakuje stosów CPU, atrybucji pozostałego kosztu, pomiarów GPU i długiego obciążenia. |
| Pełne zasoby WALKI/preflight i aktualizacje platform | FAIL / PARTIAL | Obsługiwane fizyczne ścieżki UE i Unity mają ograniczone dowody; finalna nazwa Godot PCK i złożone zasoby pozostają Unknown. Brak rzeczywistych aktualizacji platform i pełnych mapowań. |
| Pomyślne odzyskanie po zabiciu procesów, migracja/upgrade bieżącego instalatora | PARTIAL / BLOCKED dla VM | Nowe testy pokrywają odmowę i zachowanie dziennika po odtworzeniu usług, nie pełną awarię procesu ani instalację nowego kandydata w VM. |
| COTL 1–20 i grywalność, AMTSO | NOT TESTED / BLOCKED | Wymagane wcześniejsze bramki oraz osobna zgoda na uruchomienie gry/modów lub sieć. Nie uruchamiano gry, kodu modów ani AMTSO. |
| Podpis, prawa do zasobów i zgody platform | PARTIAL | Brak potwierdzenia podpisu i wymaganych praw/zgód; testy lokalne nie zastępują autoryzacji wydawców i użytkownika. |

Nie zmieniono Bridge, VM, checkpointów, dysków ani uprawnień; nie rozpoczynano
16.5/17.0 i nie opublikowano pakietu. **NOT READY FOR RELEASE** pozostaje.

## Godot PCK: ścieżka wdrożenia — 15 grudnia 2026

Szacunki zakresu: **wersja 16.4 około 70%**, **audyt około 60%**.

- Na hoście użyto wyłącznie izolowanych plików tekstowych z rozszerzeniem
  `.pck`, nie prawdziwych pakietów Godot. Dwa mody wdrożono rzeczywistą
  usługą do syntetycznej gry. Gdy docelowa nazwa była zajęta, instalacja
  dla różnych oraz identycznych bajtów wybrała inną nazwę z losowym
  sufiksem i nie zmieniła istniejącego pliku. Zgodność samej nazwy źródła
  nie potwierdza więc kolizji rzeczywistej ścieżki.
- Preflight nie potwierdza tej docelowej nazwy: zależy ona od stanu plików
  po wycofaniu poprzedniej wersji i losowego sufiksu. Dla różnych bajtów,
  identycznych bajtów i brakującego wdrożenia zwraca ostrzeżenie i nie
  potwierdza konfliktu; nie zapisuje przy tym indeksu WALKI. Trzy warianty
  testu przeszły w Debug i Release. Nie było podstaw, by wymuszać blokadę różnego
  pliku lub uznać całość za bezkonfliktową; analiza prawdziwych zasobów PCK
  i ich zgodności pozostaje niepełna. Nie zmieniano logiki instalacji.
- **Dostępna regresja:** Debug **717/717**, Release **717/717**, buildy
  bez ostrzeżeń i błędów. Proces uruchamiający miał priorytet `BelowNormal`;
  wyłączono współdzielenie serwerów budowania. Ze względu na współdzielony
  host wyłączono trzy testy z `Eicar` w nazwie oraz
  `RelayShield_RealArchiveScanReturnsRecordedResult`. Nie zaliczono testów
  Defendera w VM na podstawie tych wyników.
- **Nowy lokalny kandydat:** `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261215-pck-ue`.
  Zweryfikowano 243/243 wpisów SHA-256, zawartość wszystkich 242 plików ZIP
  względem plików pakietu oraz zgodność `Relay.App.dll` i
  `Relay.Infrastructure.dll` z buildem Release win-x64 zawierającym poprawkę
  UE. Instalator jest niepodpisany (`NotSigned`), nie został zainstalowany
  ani przetestowany w VM i nie został opublikowany. SHA-256 instalatora:
  `0C891E5D5461338C6E60440C1CE9ACF84BABAAFAB8BD4AD67E0FCB2CFE424AD1`;
  ZIP: `8668C1790217F893952387B0AA7DD819F9AC36BC1B0C9B48A8C7E32008060DF1`.
  VM, EICAR, wyższe DPI i wcześniejszy FAIL bezczynnego CPU pozostają otwarte
  zgodnie z dalszą częścią raportu.

## CONNECT/WALKI: syntetyczne ścieżki wdrożenia UE — 15 grudnia 2026

Szacunki zakresu pozostają orientacyjne: **wersja 16.4 około 70%**,
**audyt około 60%**. Poniższe wyniki pochodzą z hosta i nie są wynikiem VM.

- **Odtworzono i naprawiono ograniczony przypadek.** Dwa syntetyczne mody
  z nieszkodliwymi plikami tekstowymi o rozszerzeniu `.pak` wdrożono
  rzeczywistą usługą do tymczasowego katalogu gry UE. Stara wersja pierwszego
  moda nie zajmowała ścieżki drugiego, a nowa trafiała pod tę samą nazwę
  z inną zawartością. Poprzedni preflight dawał ogólne ostrzeżenie o braku
  planu, lecz nie potwierdzał kolizji; test przed poprawką miał FAIL.
- **Po poprawce:** preflight korzysta z wyboru katalogu i zestawu rozszerzeń
  używanych przez wdrożenie UE. Współdzieloną ścieżkę porównuje przy użyciu
  aktualnych tożsamości i zweryfikowanych rekordów, rozmiarów oraz SHA-256
  plików źródłowych i wdrożonych. Dla aktywnych modów nowa potwierdzona
  kolizja blokuje aktualizację; identyczna zawartość nie jest kolizją.
  Wybrany katalog jest ponownie sprawdzany przed decyzją, przed mutacją i
  przed instalacją oraz przekazywany instalatorowi. Brak pliku wdrożenia,
  zagnieżdżone archiwa, niejednoznaczne powtarzające się nazwy i przyszłe
  ścieżki nieaktywnych modów w hipotetycznych BAG-ach pozostają niepewne i
  dają ostrzeżenie, a nie potwierdzony konflikt.
- **Walidacja:** rzeczywiste lokalne wdrożenia testowych plików, pięć
  wariantów UE oraz dotychczasowe selektywne testy planowania Unity:
  **25/25 Debug i 25/25 Release**. Sprawdzono też odrzucenie zmienionego
  katalogu oraz niezmienność tabel indeksu i konfliktów. `dotnet build
  --no-restore`: 0 błędów i ostrzeżeń. Nie ponawiano pełnych 709/709 ani
  kontroli instalatora.
- To nie jest pełne pokrycie UE ani GE: nierozpoznane lub złożone struktury
  i zagnieżdżone archiwa nie mają potwierdzonego planu plików; analiza
  zasobów wewnątrz kontenerów i skutków rzeczywistych modów pozostaje
  częściowa. Nadal obowiązują ogólne ostrzeżenia preflightu i status FAIL
  CONNECT/WALKI. Przyczyna wysokiego CPU została przypisana animacjom i
  renderowaniu, ale domyślne CPU pozostaje FAIL bez korekty zachowującej
  wygląd; aktualne testy VM,
  EICAR i niezależna weryfikacja Defendera pozostają BLOCKED z powodu braku
  niezależnie zweryfikowanej bazy; rzeczywiste 125%/150% DPI pozostaje
  niesprawdzone. Nie używano sieci, danych użytkownika ani VM.
- Kandydat `audit-20261215-keyboard` opisany niżej powstał **przed tą
  poprawką** i nie zawiera jej. Późniejszy pakiet `pck-ue`, opisany powyżej,
  zawiera UE; najnowsza poprawka dialogu jest w osobnym `recovery-focus`.
  Poprzednie 709/709 dotyczą wcześniejszego stanu kodu.

## Bieżące wyniki hosta i kandydata — 15 grudnia 2026

Szacunki nie są formalną miarą ukończenia: **wersja 16.4 około 70%**,
**audyt około 60%**. W poniższej tabeli 13/16 obszarów ma status PARTIAL,
2/16 FAIL, a 1/16 NOT TESTED. Piętnaście obszarów ma pewne dowody,
ale żaden nie jest tym samym w pełni zaliczony.

- **Regresja po poprawkach dialogów — PASS z wyłączeniami.** Debug i Release
  zbudowano bez błędów i ostrzeżeń; w każdej konfiguracji przeszło
  **709/709** dostępnych testów. Wyłączono testy z `Eicar` w nazwie oraz
  `RelayShield_RealArchiveScanReturnsRecordedResult`. Nie jest to dowód
  działania Defendera ani wyniku w VM.
- **Ówczesny lokalny kandydat — częściowo PASS.** Osobny katalog
  `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261215-keyboard`:
  sprawdzono 243/243 wpisów manifestu, odczytano 242 pliki ZIP i porównano
  biblioteki aplikacji i infrastruktury z Release. Instalator jest
  niepodpisany (`NotSigned`), nie został zainstalowany w tej kontynuacji ani
  przetestowany w VM. SHA-256 instalatora:
  `10A31E5E949ACF0E1D4C4C1716EE488537DAD317B17D9940199CAC2FD3C2AA08`;
  ZIP: `B98839712920C3A66954D8601C1E4EC8636BF9AA73434E03D7F4DABFC7171960`.
  Oba skróty ponownie sprawdzono. `audit-20261215-uia-cache` jest historyczny.
  Również kandydat `keyboard` jest już nieaktualny po późniejszej poprawce UE.
- **UI na osobnym pulpicie hosta — częściowo PASS.** Release uruchomiono
  na syntetycznej bibliotece na utworzonym osobnym pulpicie Windows, bez
  jego przełączania; potwierdzono brak zmiany aktywnego pulpitu. W UI
  Automation otwarto opcje gry i sprawdzono dostępność trzech nazwanych
  akcji, następnie otwarto dialog gry lub BAG. Przy rzeczywistych 96 DPI
  i rozmiarach okna 1080×720 oraz 760×560 sprawdzone pola i przyciski
  mieściły się w oknie; zrzuty samego okna pokazują te dialogi bez obciętych
  etykiet. To host, nie VM ani osobna maszyna lub izolacja bezpieczeństwa.
  Wizualizacja nie dowodzi pełnej dostępności, poprawności wszystkich widoków
  ani działania 125% i 150% DPI. Wyniki testów Tab podano niżej.
- **Bezczynne CPU — FAIL, przyczyna niepotwierdzona.** W poprzednim pomiarze
  na hoście dla kolejnych stanów widoczne/zminimalizowane/widoczne proces
  zużył odpowiednio 69,4%/7,9%/68,7% jednego rdzenia, a wątek okna
  1,9%/2,7%/1,0%. Pozostałe wątki obejmują jednak compositor, GC i pracę w
  tle; same liczniki nie rozdzielają ich kosztów ani nie wskazują metody.
  Dostępne próbkowanie .NET na Windows mierzy czas wątków także podczas
  oczekiwania, nie rzeczywiste stosy CPU. Nie uruchamiano wymagającego
  szerszych uprawnień systemowego śledzenia i nie zmieniono wyglądu ani kodu
  na podstawie hipotezy. Osobny nieaktywny pulpit może zachowywać się inaczej
  niż widoczne okno. Przed/po naprawie nie można wiarygodnie podać, ponieważ
  konkretna przyczyna i naprawa nie zostały potwierdzone.
- **Nadal BLOCKED:** aktualny kandydat, czysta instalacja i cztery testy
  EICAR/Defender w VM wymagające niezależnie zweryfikowanej bazy; rzeczywiste
  125%/150% DPI wymagają odpowiedniego izolowanego ekranu lub sesji. Zgoda
  użytkownika co do pochodzenia `CLEAN WINDOWS` nie zastępuje niezależnego
  dowodu ani weryfikatora Bridge. Minimalny następny krok dla VM to
  upoważniony odczyt chronionych dowodów i niezależna weryfikacja ich
  powiązania z konkretnym checkpointem; ewentualna konfiguracja weryfikatora
  lub przywrócenie wymaga osobnej zgody. Nie ponawiano blokowanego startu.

## Kontynuacja UI, wydajności i dowodów odzyskiwania — 15 grudnia 2026

Szacunek orientacyjny całej wersji 16.4: **około 70%**; audytu: **około
60%**. To ocena zakresu, nie odsetek zaliczonych testów ani wynik formalnie
ważonego harmonogramu. Pełny audyt i decyzja wydania pozostają otwarte.

### Host — odizolowane dane, nie wynik VM

- **Spoczynek biblioteki — przyczyna przypisana do animacji/renderera,
  produktowy FAIL pozostaje.** Użyto lokalnego `dotnet-dump` bez podnoszenia
  uprawnień, dwóch zrzutów Mini i liczników `ProcessThread.TotalProcessorTime`;
  `dotnet-trace` nie jest zainstalowany. Test działał na nieaktywnym pulpicie,
  przy 1080×720 i 96 DPI, z tą samą syntetyczną bazą (1 gra, 0 modów) i tym
  samym PCK (SHA-256 `5E8AE1714A2813BBE9A8258BC88C58528EA652F47AB100426F8DBE73C79AB984`).
  Użyto tego samego lokalnego Release: `Relay.App.exe`
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`,
  `Relay.App.dll`
  `40F40ED152242B029D99252EA638744629AD0985D9DD0E95ED9011F079E35EDC`.
- **Animacje włączone:** po 30 s rozgrzewki, 180,49 s w widoku biblioteki
  modów dało średnio **70,78% jednego rdzenia**. W osobnym 30,03-sekundowym
  pomiarze proces zużył 73,9%; wątek OS **41524 (`0xA234`)** sam zużył
  18,578 s CPU, czyli **61,9% jednego rdzenia**. `clrstack -all` na tym
  wątku wskazał aktywną ścieżkę `WinUiCompositorConnection.RunLoop` →
  `RenderLoop.TimerTick` → `ServerCompositor.RenderCore` →
  `ServerCompositionTarget.Render` / `ServerCompositionVisual.Render` →
  `DrawingContextImpl.DrawRectangle` → `SkiaApi.sk_canvas_draw_rrect`.
  To wątek renderujący, nie wątek biblioteki ani oczekujący wątek UI.
- **Animacje wyłączone — jedna zmiana:** identyczny fixture i ten sam
  binarny Release, a wyłącznie `AnimationsEnabled=false` w izolowanym
  `settings.json`. Runner potwierdził stan `Off` przez UI Automation w
  Ustawienia → Animacje; pozostawiono tę samą bibliotekę, rozmiar i DPI.
  Średnia z 90,26 s wyniosła **5,64%**; niezależne 30,03 s dało **5,3%**.
  Najgorętsze wątki zużyły 3,0% i 2,2%; zrzut compositor thread
  `WinUiCompositorConnection.RunLoop` pokazał oczekiwanie w `GetMessage`,
  bez aktywnej ścieżki Skia/renderowania. Spadek średniego CPU wyniósł
  około **92%**. Wczesne uruchomienia z wcześniejszego raportu pozostają
  zmienne i nie rozstrzygają tej różnicy; nowy test jawnie zweryfikował
  stan ustawienia w runtime.
- **Praca w tle oddzielona:** oba pomiary miały tę samą inicjalizację
  i syntetyczną bazę; pomiar zaczynał się dopiero po 30 s rozgrzewki.
  Zrzuty bazowe z ok. 31 s i późniejszego spoczynku pokazywały compositor,
  ale nie stos `MainWindowViewModel`/Background Verification. Drugorzędny
  wątek w bazowym 30-sekundowym przedziale zużył 7,4%; w wariancie bez
  animacji nie pozostał żaden gorący wątek. To przypisuje dominujący koszt
  ciągłemu renderowaniu podczas animacji tła; nie dowodzi, który z pięciu
  indywidualnych elementów animowanych wnosi największy udział.
- **Decyzja:** istniejący przełącznik „Animacje interfejsu” jest
  zweryfikowaną redukcją CPU. Nie zmieniono domyślnego wyglądu ani kodu:
  wymuszenie `AnimationsEnabled=false` usunęłoby ruch tła, a dokładna
  optymalizacja zachowująca ten sam obraz i animację nie została udowodniona.
  CPU pozostaje **FAIL dla domyślnej konfiguracji**; nie uruchamiano testów
  Debug/Release ani nie tworzono pakietu, bo kod aplikacji się nie zmienił.
- **UI / klawiatura — częściowo PASS po poprawce.** Przed zmianą otwarcie
  dodawania gry lub moda klawiszem Enter pozostawiało fokus pod dialogiem,
  a Tab mógł wrócić do kontrolek w tle. Dla dialogów gry, moda i BAG-u
  ustawiono fokus początkowy oraz cykl Tab. W uruchomionym Release
  sprawdzono wejście przez Enter i po 12 przejść Tab na dialog:
  odpowiednio 8, 7 i 3 różnych nazwanych kontrolek, bez wyjścia poza
  dialog. Wykorzystano Windows UI Automation i komunikaty klawiszy
  kierowane do okna procesu testowego; to nie jest test fizycznej klawiatury
  ani czytnika ekranu. W tamtym przebiegu po anulowaniu BAG-u fokus wrócił
  do okna, nie do przycisku otwierającego. Późniejsza poprawka i niezależny
  test runtime potwierdziły powrót do przycisku otwierającego po anulowaniu
  Dodaj grę, Dodaj moda i BAG. Dla Usuń grę fokus wraca do widocznego
  przycisku opcji gry; dokładny powrót do zamykanego elementu menu nie jest
  potwierdzony. Wiarygodne przekazanie Shift+Tab nadal jest zablokowane.
- **DPI — częściowo PASS.** Dwa dostępne monitory i okno testowe zgłosiły
  96 DPI, czyli rzeczywiste 100%. Nie zmieniano systemowych ustawień
  współdzielonego hosta; rzeczywiste 125% i 150% oraz przejście między
  monitorami o różnych DPI pozostają niesprawdzone.
- **Wydajność — FAIL / wymaga dalszej analizy.** Release poprzedniego
  kandydata, 1 syntetyczna gra i odpowiednio 0 lub 1 000 nieaktywnych
  rekordów modów bez rzeczywistych archiwów. Osobne bazy, ten sam host i
  rozmiar okna, domyślne animacje, otwarta biblioteka modów; po osobnym
  rozgrzaniu każdego wariantu wykonano naprzemiennie po dwa przebiegi,
  z 10 s rozgrzewki i około 60 s pomiaru na przebieg:

  | Rekordy | Przebieg | Czas otwarcia widoku ms | CPU % jednego rdzenia | Peak working set B | Peak private B | Odczyt / zapis licznika procesu B |
  |---:|---:|---:|---:|---:|---:|---:|
  | 0 | 1 | 274 | 76,0 | 377 520 128 | 468 119 552 | 0 / 0 |
  | 1 000 | 1 | 880 | 70,2 | 412 327 936 | 510 771 200 | 16 / 0 |
  | 0 | 2 | 273 | 75,8 | 378 634 240 | 471 068 672 | 16 / 0 |
  | 1 000 | 2 | 848 | 76,0 | 418 054 144 | 522 944 512 | 665 446 / 1 113 389 |

  Czasy kończą się pojawieniem pola wyszukiwania, nie dowodzą ukończenia
  wszystkich prac w tle. Próbki pamięci co sekundę mogą pominąć szczyty;
  liczniki procesu nie są pomiarem fizycznego I/O. To cztery krótkie pomiary,
  nie test wielogodzinny, GPU ani reprezentatywna biblioteka z archiwami.
  W tamtym przebiegu nie wyłączono animacji produktu ani nie ustalono
  przyczyny CPU; późniejsza kontrolowana atrybucja znajduje się w sekcji
  „Spoczynek biblioteki”.
- **Regresje zmian UI — częściowo PASS.** Debug i Release zbudowano bez
  błędów i ostrzeżeń; po **153/153** wybranych testów interfejsu w każdej
  konfiguracji. Trzy nowe przypadki sprawdzają deklarację cyklu Tab;
  uruchomiony interfejs sprawdzono osobno jak wyżej. Pełne wcześniejsze
  706/706 w obu konfiguracjach dotyczyły kodu sprzed tej poprawki. Pakiet
  `audit-20261215-uia-cache` również jej nie zawiera i nie jest bieżącym
  kandydatem.

### Istniejące dowody VM i aktualna bramka

- Bieżący odczyt Hyper-V bez podniesienia uprawnień potwierdził
  `CLEAN WINDOWS` o ID `9c61e70e-dce2-40cf-813b-f9c80c8f1041`, utworzony
  13 grudnia 2026 o 11:51:50, typu Standard i w stanie Saved. Checkpoint
  `RELAY LAB READY` ma go jako rodzica. Metadane potwierdzają tożsamość i
  relację checkpointów, ale nie czystość zawartości ani odtworzenie.
  Bieżące konto nie ma dostępu do chronionego katalogu dowodów transakcji;
  komunikatu „nie znaleziono” w niedostępnym katalogu nie należy traktować
  jako potwierdzenia nieistnienia manifestu.
- Poprzedni raport partii `Recovery` zawiera PASS syntetycznych scenariuszy
  przerwanej instalacji, ochrony nieznanej zawartości, rollbacku aktualizacji
  i blokady operacji do weryfikacji odzyskania. Partia `ShieldFlow` zawiera
  PASS anulowania Safe Scan oraz zachowania niepewnego lub uszkodzonego
  stanu. To istniejące testy ze sztucznymi danymi/atrapami, nie dowód
  rzeczywistego przerwania każdego procesu lub niezależnej detekcji
  Defendera; nie zostały ponowione w tej kontynuacji.
- Użytkownik potwierdził, że utworzył `CLEAN WINDOWS` po instalacji i
  konfiguracji Windows oraz Hyper-V. To potwierdzenie pochodzenia, nie
  niezależna weryfikacja czystości ani dowód odtworzenia. Odczyt statusu
  nadal wskazuje `RELAY LAB READY`, `VerifiedCheckpointAvailable=false`,
  `CheckpointRestored=false`, `CleanBaseline=Unknown` oraz brak
  skonfigurowanego zaufanego weryfikatora. Bridge jawnie odmawia
  przywracania bez uwierzytelnionych dowodów. Nie powtarzano zablokowanego
  startu, nie zmieniano VM, dysków, checkpointów ani konfiguracji Bridge.
- **BLOCKED:** testy bieżącego wydania w VM objęte bramką, czysta instalacja,
  EICAR i niezależna detekcja Defendera. Minimalny następny krok to
  upoważniona, odczytowa weryfikacja tożsamości `CLEAN WINDOWS` i dostępnych
  niezależnych dowodów jego pochodzenia oraz niezmienności, a następnie
  uzgodnienie zaufanego sposobu powiązania tych dowodów z konkretnym
  checkpointem i bramką. Obecny Bridge nie ma skonfigurowanego weryfikatora;
  samo oświadczenie ani nazwa nie otwierają bramki. Żadne przywrócenie
  checkpointu ani zmiana konfiguracji nie jest objęta tym krokiem i wymaga
  osobnej zgody.

## Dalszy audyt cache, dostępności i wydajności — 15 grudnia 2026

| Obszar | Status | Dowód i ograniczenie |
|---|---|---|
| Cache modów | PASS częściowy | Odtworzono błąd: nieaktualny cache mógł pominąć żądany zapis. Nieizmieniony zapis jest teraz sprawdzany w transakcji SQLite; cache jest inwalidowany także po commit, a generacja uniemożliwia późniejszą publikację odczytu rozpoczętego przed zmianą. Test obejmuje również odczyt podczas oczekującego zapisu i zachowanie zapisanego CHECK przy rzeczywiście niezmienionym modzie. Nie jest to dowód braku wszystkich wyścigów. |
| Dostępność UI | PASS częściowy | Na hoście w izolowanym oknie Windows UI Automation potwierdził trzy nazwane pola formularza gry, trzy przyciski formularza oraz nazwy i dostępność trzech pozycji menu syntetycznej gry. Przed poprawką menu zgłaszało `Avalonia.Controls.StackPanel`. Dodano nazwy także innym złożonym przyciskom; ich wszystkich nie zweryfikowano w działającym UI. Resize przez UI Automation nie był obsługiwany; po zmianie rozmiaru przez Win32 trzy pola mieściły się w oknie 1080×720 i 760×560. Nie jest to ocena wizualna ani test różnych skal DPI lub czytnika ekranu. |
| Wydajność | FAIL / diagnoza przypisana | Starszy, krótki przebieg na jednej grze/0 modów wskazywał 72,8% z animacjami, 2,7% po wyłączeniu i 5,1% po minimalizacji; nie zawierał liczników per-thread ani stosów. Nowszy, kontrolowany test runtime i per-thread w sekcji „Spoczynek biblioteki” przypisuje koszt do compositor/renderera: przy animacjach wątek jest gorący, a istniejący przełącznik redukuje CPU. Domyślna konfiguracja nadal FAIL; nie wykazano poprawki zachowującej ruch i wygląd. |
| Regresje | PASS częściowy | Po powyższych zmianach Debug i Release: po **706/706** testów, z wyłączeniem testów z `Eicar` w nazwie i warunkowego `RelayShield_RealArchiveScanReturnsRecordedResult`. Oba buildy bez błędów i ostrzeżeń. |
| Nowy pakiet | PASS częściowy | Osobny `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261215-uia-cache`: 243/243 wpisów manifestu zgodnych, 242 pliki ZIP odczytano do końca, biblioteki aplikacji zgodne z aktualnym buildem. Instalator jest niepodpisany i nie był uruchamiany w tej kontynuacji. |
| EICAR i zależne testy | BLOCKED | Brak niezależnie potwierdzonej czystej bazy. |

- Pierwszy test zapisu po zewnętrznej zmianie bazy zakończył się FAIL przed
  poprawką i PASS po niej. Scenariusz współbieżności blokuje transakcję zapisu,
  odczytuje poprzedni stan i sprawdza nowy po jej zatwierdzeniu.
- Trzy uruchomienia Release na tej samej syntetycznej bibliotece dały
  1 534–2 975 ms do uzyskania uchwytu okna, 370 413 568–373 858 304 B
  próbkowanego peak working set i 462 020 608–464 781 312 B peak private
  bytes. Nie jest to czas ukończenia inicjalizacji, pomiar GPU ani test
  rzeczywistej biblioteki. Host ma 32 logiczne procesory; wartość 72,8%
  odnosi się do jednego rdzenia, nie do całego procesora. W opisanym
  interwale bezczynności liczniki odczytu i zapisu procesu nie wzrosły.
- Próbkowanie wątków .NET przez 15 s na hoście wskazało m.in. oczekiwania,
  pętle dispatcher/compositor, finalizatory COM i renderowanie powierzchni
  Avalonia. To pomiar czasu wątków, nie profil zużycia CPU; nie pozwala
  przypisać wysokiego CPU do konkretnej metody ani dowodzić przyczyny.
- Bridge zgłosił otwarte sesje i uruchomioną istniejącą VM, ale stan czystości
  pozostał `Unknown`. Próba ograniczonego smoke testu aktualnego pakietu w VM
  została przez Bridge odrzucona, ponieważ wymaga on potwierdzonego czystego
  checkpointu; test nie został uruchomiony. Nie obchodzono tej bramki.
- Nowy instalator SHA-256:
  `33FD68172FA9D242F6CDC82091FD6685115905EB8375EE7F450CF07529C4B256`;
  ZIP SHA-256:
  `C3C485D0ED5BA6858F8912862E59EAF522F3E0DB01BF1D317B88EC8ACDE4C136`.
  Wcześniejszy pakiet `audit-20261215-cachefix` nie zawiera tych późniejszych
  poprawek. Wynik historycznego smoke testu instalatora nie potwierdza nowego.
- Pełne UI/DPI, wydajność animacji, długie obciążenie, instalacja i aktualizacja
  bieżącego kandydata, podpis i kwestie licencyjne pozostają nieukończone.
  Decyzja **NOT READY FOR RELEASE** nie ulega zmianie.

## Wcześniejsza kontynuacja audytu UI, wydajności i dystrybucji — 15 grudnia 2026

| Obszar | Status | Aktualny dowód i ograniczenie |
|---|---|---|
| UI/UX | PARTIAL | Naprawiono obszar przeciągania moda: przycisk otwiera teraz wybór plików, zachowując przeciąganie. Dodano nazwy dostępności dla pól gry, folderu moda i BAGU. Test powiązania przycisku i build AXAML PASS; nie sprawdzono wszystkich ekranów, czytnika ekranu ani skal DPI. |
| SQLite i wydajność | PARTIAL | Nowy test rzeczywistej bazy WAL potwierdza odczyt starego stanu podczas niezakończonego zapisu i nowego po commit. Sześć testów `CoreOptimizationTests` Release przeszło; nie zastępują one obciążenia ani pomiarów aplikacji z dużą biblioteką. |
| Historyczny pakiet | PASS częściowy | W istniejącym katalogu brakowało instalatora zapisanego w manifeście. Odzyskano go z historycznego ZIP-a po weryfikacji SHA-256 ZIP-a i instalatora, bez nadpisywania. Wszystkie 243 wpisy manifestu są obecnie zgodne. Ten stary pakiet nie zawiera ostatniej poprawki SHIELD ani zmian UI. |
| Nowy pakiet audytowy | PASS częściowy | Po poprawce limitu cache zbudowano osobny katalog `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261215-cachefix`; 243/243 wpisów manifestu zgodnych, 242 pliki ZIP odczytano do końca. Instalator jest niepodpisany i nie był uruchamiany w tym przebiegu. |
| Regresje | PASS częściowy | Debug i Release: po 701/701 testów; nazwy zawierające `Eicar` oraz warunkowy `RelayShield_RealArchiveScanReturnsRecordedResult` wyłączone. Obie kompilacje bez błędów i ostrzeżeń. |
| EICAR i zależne testy | BLOCKED | Brak niezależnie potwierdzonej czystej bazy; zabezpieczeń i bramek nie zmieniano. |

- SHA-256 nowego instalatora:
  `037978BDE1562AE71DB61C7B1278F665C28962E56DC7D14C007B11FDD2BF96AE`;
  ZIP: `7365555E848B3ECE7CA99DC24487E39455CF849BE4E83B57AAB75AC50BBB35CF`.
  Biblioteki `Relay.App.dll` i `Relay.Infrastructure.dll` w pakiecie są
  zgodne z odpowiednimi wynikami aktualnej kompilacji. Wcześniejszy pakiet
  `audit-20261215` powstał przed poprawką cache i nie jest bieżącym kandydatem.
- Generator pozwala nadać osobną etykietę katalogowi bez zastępowania
  istniejącego pakietu; testy odrzuciły niedozwoloną etykietę i ponowny zapis
  do istniejącego katalogu. Pierwsze automatyczne sprawdzenie walidatora
  błędnie oczekiwało tekstu `ValidatePattern`; ręczna kontrola wykazała
  oczekiwane odrzucenie etykiety, bez zapisu pakietu. Skorygowano filtr EICAR oraz wyraźnie
  oznaczono wcześniejsze testy instalatora jako historyczne, a nie dowód dla
  nowej kompilacji.
- Jednorazowy pomiar drzewa procesów `dotnet test` dla sześciu testów SQLite
  i optymalizacji: 2 452 ms czasu całkowitego, szczytowa suma próbkowanych
  working set 286 953 472 B, około 1 891 ms próbkowanego CPU oraz odpowiednio
  3 943 992 B i 4 556 856 B liczników odczytu i zapisu. Sześć próbek obejmuje
  też uruchomienie runnera i biblioteki testowe; współdzielone strony mogą być
  policzone wielokrotnie, a krótkotrwałe procesy pominięte. To nie jest pomiar
  produkcyjnej aplikacji, szczytu pojedynczego procesu ani fizycznego I/O.
  Pierwsza próba pomiaru miała błąd skryptu próbkowania; testy zgłosiły 6/6
  PASS, lecz dla tej próby brak poprawnego pomiaru.
- Przegląd pamięci list modów wykazał, że próg 128 wpisów usuwał wyłącznie
  przeterminowane pozycje. Dodano serializację wstawiania i usuwanie
  najstarszego wpisu przy pełnym cache. Test 160 różnych odczytów, test
  istniejącej inwalidacji i test WAL przeszły w Release 3/3. Nie jest to
  długotrwały test obciążenia ani pełna weryfikacja wszystkich wyścigów.
  Ówczesna inwalidacja przed commit pozwalała ponownie zapełnić cache starszym
  stanem; późniejszą poprawkę i test opisano w nowszej sekcji powyżej.
- Nie wykonano pełnego audytu wizualnego, dostępności, wydajności, instalacji,
  aktualizacji ani deinstalacji nowego pakietu. Nierozstrzygnięte pozostają
  m.in. wymagania licencyjne, zgody platform, podpis oraz wcześniejsze
  blokujące luki aktualizacji opisane poniżej. Audyt 16.4 pozostaje
  **nieukończony**, decyzja wydania bez zmian.

## Ponowne testy RELAY w istniejącej VM — 15 grudnia 2026

Po poprawce wyszukiwania Defendera ponowiono dostępne partie na aktualnym
buildzie. Raporty każdej z 20 partii odebrano przez Bridge; wszystkie zawierają
wyłącznie kroki PASS: łącznie **320/320 kroków**, w tym powtarzane kontrole
manifestów i konfiguracji. Nie jest to liczba niezależnych testów produktu.
Opublikowany `Relay.Infrastructure.dll` miał SHA-256 zgodny z aktualnym
buildem Release:
`C73BE281F51F2A3721F7706613B7AF781DE6FEBE8A18E2EAA314D6E67D8FCBEE`.

| Partia | Kroki | Identyfikator raportu `artifacts/testlab/<id>/collected/offline-suite-report.json` |
|---|---:|---|
| Resources | 28/28 | `Relay1640-20261215-124501-557c0123` |
| Operations | 19/19 | `Relay1640-20261215-124619-79aea40f` |
| Safety | 18/18 | `Relay1640-20261215-124709-e057fdcb` |
| ShieldFlow | 14/14 | `Relay1640-20261215-124800-58259d5a` |
| Analysis | 22/22 | `Relay1640-20261215-124850-0bfca24d` |
| ConnectOffline | 20/20 | `Relay1640-20261215-125006-bac2739a` |
| UpdateSafety | 33/33 | `Relay1640-20261215-125056-2cbdd0c3` |
| Engines | 15/15 | `Relay1640-20261215-125147-f3135d99` |
| Integrity | 32/32 | `Relay1640-20261215-125236-0138cfe7` |
| Presentation | 19/19 | `Relay1640-20261215-125328-9b41011e` |
| Recovery | 19/19 | `Relay1640-20261215-125418-132ec44b` |
| Storage | 15/15 | `Relay1640-20261215-125508-94001919` |
| CotlStatic | 7/7 | `Relay1640-20261215-125622-3cd3b2c3` |
| CotlImport | 11/11 | `Relay1640-20261215-125751-04609e8b` |
| CotlCheck | 9/9 | `Relay1640-20261215-125930-71e54f3a` |
| CotlResolve | 9/9 | `Relay1640-20261215-130033-214bfcbf` |
| CotlUpdate | 8/8 | `Relay1640-20261215-130135-29b45337` |
| CotlPlan | 8/8 | `Relay1640-20261215-130235-dddf89c5` |
| CotlLoader | 9/9 | `Relay1640-20261215-130325-ee15ccf9` |
| LaunchPreparation | 5/5 | `Relay1640-20261215-130429-2ae76285` |

- Resources obejmuje skan nieszkodliwego archiwum przez SHIELD; CLEAN nie
  potwierdza wykrywania zagrożeń. Safe Scan i niektóre inne scenariusze używają
  atrap; prezentacja nie jest wizualnym przeglądem wszystkich widoków i DPI.
- COTL używa izolowanej bazy i kopii materiałów. Cztery nieaktywne mody
  zaimportowano po skanowaniu Defenderem. CHECK wykrył brak wymaganej paczki;
  po imporcie Configuration Manager wynik nadal był `Missing`, ponieważ nie
  potwierdzono tożsamości pakietu. Aktualizację i loader tylko przygotowano,
  nie zastosowano. Planowanie ujawniło również brakujące lub niejednoznaczne
  zależności; nie potwierdza zgodności ani działania w grze.
- `LaunchPreparation` sprawdził obecność pakietu, a nie uruchomienie aplikacji.
  W tych partiach nie uruchamiano gry ani kodu modów.
- Pierwsza kompilacja runnera wykazała nieaktualną nazwę testu SQLite.
  Zmieniono odwołanie na istniejący test
  `SQLiteConnectionsUseWalBoundedTimeoutAndCache`, po czym zbudowano runner
  i wykonano powyższe partie.
- **BLOCKED:** cztery bieżące testy EICAR, niezależne potwierdzenie detekcji
  Defendera oraz zależne rzeczywiste scenariusze Safe Scan i kwarantanny:
  brak niezależnie potwierdzonej czystej bazy. Historyczne trzy regresje
  EICAR z 13 grudnia nie dowodzą aktualnej detekcji. AMTSO i wykonywanie gry
  lub modów wymagają dodatkowych warunków oraz osobnej autoryzacji.
- **FAIL, nadal otwarte:** wcześniejsze usterki bootstrapu `Stop-VM -Shutdown`
  i ACL logów; zgodnie z bieżącym poleceniem nie rozbudowywano ani nie
  naprawiano infrastruktury. Pełny audyt kodu, UI, wydajności i dystrybucji
  oraz wymienione poniżej rzeczywiste scenariusze nie mają kompletnych
  dowodów. Wyniki częściowe nie stanowią pełnego audytu ani zgody na wydanie.

## Ponowna weryfikacja bez reinstalacji — 15 grudnia 2026

- VM `RELAY TEST LAB` pozostaje uruchomiona, odłączona od przełącznika
  sieciowego, z Secure Boot `On` i TPM. Poprzedni dysk AVHDX nadal jest
  podłączony. Bridge zgłasza obie sesje `Opened`, ale jego obserwacja
  Defendera z 11:24:50 UTC dotyczy tylko izolacji i bieżącego stanu usług,
  nie jest świeżym testem detekcji ani dowodem czystości systemu.
- Odczytano mapowania wszystkich trzech istniejących checkpointów. Ich
  metadane nie stanowią dowodu czystej instalacji: `CLEAN WINDOWS` i
  `RELAY LAB READY` mają stan `Saved`, a checkpoint automatyczny `Off`.
  Wcześniejsza inspekcja historycznych dowodów nie wykazała niezależnego
  poświadczenia czystości. Żaden checkpoint nie został przywrócony;
  Bridge nadal zwraca `VerifiedCheckpointAvailable=false`.
- Dostęp do `BaselineBootstrap\transaction.json` jest odmówiony dla bieżącego
  procesu bez podniesienia. Wynik `nie znaleziono` dla manifestu pod tym
  chronionym katalogiem nie dowodzi jego nieistnienia. Dokładny etap
  transakcji i stan nowego VHDX wymagały odczytu administracyjnego.
- Użytkownik przekazał wynik żądanego odczytu z UAC: transakcja przypisana do
  właściwej VM ma etap `Prepared`, zapisano `SupervisorTaskWasRunning=True`;
  nowy VHDX istnieje jako niezależny dysk `Dynamic`, bez rodzica, o pojemności
  274 877 906 944 B. Chroniony manifest czystej bazy nie istnieje. Jest to
  wynik przekazany przez użytkownika, nie bezpośredni odczyt tego procesu;
  przy poprzednim błędzie nie rozpoczęto uruchamiania instalacji z nowego
  dysku, a oryginalny AVHDX nadal jest podłączony. Nie wznowiono ani nie
  cofnięto transakcji i nie usunięto żadnego dysku.
- Użytkownik potwierdził, że nie posiada niezależnego dowodu czystości
  checkpointu. Uprawnienia administracyjne ani samo istnienie VHDX nie
  zastępują takiego dowodu.
- **BLOCKED:** czystość obecnego systemu i checkpointów, cztery żądane testy
  EICAR, niezależna detekcja Defendera oraz zależne testy Safe Scan i
  kwarantanny. W tej kontynuacji nie instalowano Windows, nie modyfikowano
  dysków ani nie uruchamiano tych testów. Trzy historyczne regresje aplikacji
  z 13 grudnia pozostają odrębnymi dowodami, nie zastępują bieżącej bramki.

## Istniejący Windows po nieudanym bootstrapie — 15 grudnia 2026

- Użytkownik wycofał zgodę na ponowną instalację Windows i polecił wykorzystać
  istniejącą VM. Bootstrap nie został wznowiony ani uruchomiony ponownie.
- Zdarzenie PowerShell z 12:21:49 potwierdza błąd `Stop-VM -Shutdown`;
  zainstalowany Hyper-V 2.0 nie ma tego parametru. Nieudana próba doszła do
  etapu po zapisaniu transakcji i utworzeniu lub sprawdzeniu nowego VHDX, przed
  odłączeniem oryginalnego dysku. Chroniony katalog transakcji pozostaje
  niedostępny bez UAC, więc jego dokładny stan i stan nowego dysku nie zostały
  niezależnie odczytane.
- Drugie zdarzenie wskazuje błąd właściciela lub niezabezpieczonych ACL plików
  `BootstrapLogs`. Obie usterki nie zostały jeszcze naprawione; bootstrap nie
  jest obecnie wymagany do korzystania z dotychczasowego systemu i nie wolno
  traktować starszych komend uruchomienia jako gotowych do ponowienia.
- VM jest `Running`, podłączony pozostaje wcześniejszy AVHDX, napęd DVD jest
  pusty, sieć odłączona, a trzy dotychczasowe checkpointy są widoczne.
  Po sprawdzeniu tego stanu uruchomiono istniejące zadanie nadzorcy. Bridge
  potwierdził obie sesje PowerShell Direct `Opened`, nieadministracyjnego
  runnera i włączone usługi Defendera. `CleanBaseline=Unknown`,
  `CleanInstallationVerified=false` oraz brak zaufanego weryfikatora
  checkpointu nadal blokują zależne od czystej bazy testy EICAR i instalacji.
- Parser Windows PowerShell 5.1 przyjął 13 skryptów i modułów Test Lab.
  Statyczne porównanie 124 wywołań Hyper-V w 11 skryptach produkcyjnych z
  parametrami zainstalowanego modułu znalazło jedną niezgodność:
  `Stop-VM -Shutdown`. Nie dowodzi to poprawności zestawów parametrów ani
  wykonania wywołań zmieniających VM.
- Korekta wcześniejszych opisów regresji „bez EICAR”: filtr wykluczający nazwy
  zawierające `Eicar` **nie wykluczał**
  `RelayShield_RealArchiveScanReturnsRecordedResult`. Ten test może utworzyć
  rzeczywiste archiwum EICAR, jeśli Defender jest dostępny. Wyników tamtych
  przebiegów nie można więc opisywać jako dowodu, że żadna próba EICAR na
  hoście nie była możliwa; brak dowodu, czy warunkowa część tego testu faktycznie
  się wykonała. Nie świadczą one o niezależnej detekcji w VM.

### Wyniki tej kontynuacji

| Obszar | Status | Dowód lub ograniczenie |
|---|---|---|
| VM i Bridge | PASS częściowy | Dotychczasowy łańcuch dysku, Secure Boot, TPM i izolacja odczytane; obie sesje Bridge otwarte. Czystość systemu niepotwierdzona. |
| Bootstrap | FAIL | Niezgodny parametr `-Shutdown` i błędne ACL plików logów; uruchomienia instalacji nie ponawiano. |
| SHIELD: odnajdywanie Defendera | PASS | Pierwsza regresja Debug: 2 FAIL z `UnauthorizedAccessException` na `Platform\Temp`. Poprawka ogranicza wyszukiwanie do katalogów wersji/`CurrentVersion` i zgłasza błędy dostępu; dwa testy integracyjne i nowa regresja: 3/3 PASS. |
| Kompilacja | PASS | Debug i Release, zero błędów i ostrzeżeń. |
| Lokalna regresja | PASS częściowy | Debug 698/698 i Release 698/698 po poprawce. Wyłączono trzy testy z `Eicar` w nazwie oraz `RelayShield_RealArchiveScanReturnsRecordedResult`; nie jest to pełna regresja. |
| Transakcja bootstrapu | PASS częściowy | Przekazany przez użytkownika wynik odczytu UAC: `Prepared`, nowy niezależny VHDX istnieje. Oryginalny dysk nadal podłączony; transakcji nie wznowiono ani nie wycofano. |
| Defender/EICAR, Safe Scan, kwarantanna i odtwarzanie w VM | BLOCKED | Brak zweryfikowanej czystej bazy; obserwacja aktywnego Defendera nie jest testem detekcji. |
| Pełny scenariusz COTL, AMTSO, gra i kod modów | BLOCKED | Wymagane wcześniejsze bramki bezpieczeństwa i odrębna autoryzacja dla AMTSO oraz uruchamiania gry/modów. |
| Pełny audyt 16.4 | BLOCKED | Pozostają również niewykonane testy UI, instalatora, wydajności i scenariusze rzeczywiste; wcześniejsze częściowe wyniki pozostają w dalszej części raportu. |

## Błąd StageAndInstall — 15 grudnia 2026

- Dziennik PowerShell Operational, zdarzenie 4100 z 14 grudnia 20:55:19,
  potwierdza odmowę kontroli ACL `C:\ProgramData\RelayTestLab`. Maska praw
  zapisu zawierała złożone `FullControl`, a więc również prawa odczytu:
  prawidłowy dostęp `ReadAndExecute` konta nadzorcy został błędnie odrzucony.
  Usunięto z maski złożone wartości `Modify` i `FullControl`, zachowując
  kontrole wszystkich pojedynczych praw zapisu, usuwania i zmiany uprawnień.
- Błąd wystąpił w walidacji katalogu przed stagingiem i preflightem, przed
  rozpoczęciem instalacji przez to uruchomienie. Odczyt Hyper-V pokazuje
  poprzedni dysk AVHDX, brak obrazu w napędzie DVD, odłączoną sieć i trzy
  istniejące checkpointy. Bez UAC nie można odczytać ani wykluczyć istnienia
  chronionego katalogu transakcji; nowy preflight nadal odmawia instalacji,
  jeżeli transakcja istnieje.
- Dodano dziennik błędów w `C:\ProgramData\RelayTestLab\BootstrapLogs`, tylko
  po weryfikacji chronionych ACL katalogów; zawiera szczegóły wyjątku i miejsca
  wystąpienia. Jeżeli nie można bezpiecznie zapisać logu, instalator zgłasza
  również tę awarię zamiast obchodzić zabezpieczenia. Testy loggera używają
  atrap ACL; rzeczywisty zapis z uprawnieniami administratora nie był jeszcze
  wykonywany.
- Testy `TestLabBaselineBootstrap.Tests.ps1` i
  `TestLabIntegration.Tests.ps1`: PASS. Sprawdzono odczyt, wszystkie
  pojedyncze niebezpieczne prawa, `Modify`, `FullControl`, logowanie błędu,
  odrzucenie niezaufanego katalogu logów oraz odmowę uruchomienia bez UAC.
  Parser Windows PowerShell 5.1, `git diff --check` i kompilacja Release
  (`dotnet build Relay.sln --no-restore -c Release`): PASS.
- Aktualny SHA-256 instalatora po poprawce:
  `5593839EDBAB3198C5E25AD4431BB8D72835FF92252350A92835A8314E13FE98`.
- Poniższa starsza komenda UAC i hash `0BE14...` mają charakter historyczny;
  nie należy ich używać po aktualizacji instalatora. Czysta baza i wszystkie
  zależne od niej testy VM pozostają BLOCKED, a status wydania nie zmienia się.

**Postęp poprzedniej kontynuacji: 3/4 grup zadań zakończone; 1 BLOCKED (75% wg
liczby grup).** Nie jest to procent ukończenia całego 16.4: zadania mają różny
zakres, a obowiązkowe bramki środowiskowe pozostają otwarte. Cały audyt nadal
nie jest ukończony.

## Wznowienie regresji i bramek środowiskowych — 14 grudnia 2026, 20:35 CET

- `SmartRepairTests`: **9/9 PASS** w Debug i **9/9 PASS** w Release.
- Pełna lokalna regresja z filtrem `FullyQualifiedName!~Eicar`: **698/698
  PASS** w Debug i **698/698 PASS** w Release, bez niepowodzeń i pominięć.
  Lista testów potwierdziła trzy metody z `Eicar` w nazwie; zostały wyłączone
  z obu przebiegów, więc nie są w nich zaliczone. Wcześniejszy wynik trzech
  testów Relay Shield w VM pozostaje dowodem działania testów aplikacji, nie
  niezależnej detekcji Defendera.
- `git diff --check` zakończył się kodem 0 i nie zgłosił błędów whitespace.
  Git wypisał ostrzeżenia o normalizacji LF/CRLF dla istniejących zmienionych
  plików; nie są to błędy diffu. Testy zbudowały projekty rozwiązania dla obu
  konfiguracji.
- Odczyt hosta i Bridge'a potwierdził istniejącą VM `RELAY TEST LAB` jako
  `Running`, kartę sieciową bez podłączonego przełącznika, brak podłączonego
  ISO/DVD, uruchomione zadanie nadzorcy i otwartą sesję Bridge'a. Gość działa
  jako nieadministracyjny `RelayTestRunner`. Obserwacja Defendera w Bridge
  (`AMServiceEnabled`, `AntivirusEnabled` i `RealTimeProtectionEnabled` =
  `true`; sygnatury `1.465.72.0`) ma znacznik 14 grudnia 19:02 CET i nie jest
  nowym testem detekcji.
- Bridge nadal raportuje `CleanBaseline=Unknown`,
  `CleanInstallationVerified=false`, `VerifiedCheckpointAvailable=false` i
  `CheckpointRestored=false`, z blokadą `No trusted checkpoint verifier is
  configured`. `BaselineObservation=PASS` dotyczy wyłącznie izolacji i
  bieżącego odczytu Defendera, nie czystości systemu.
- Nie znaleziono chronionego `BootstrapCode` ani dziennika/manifestu
  `BaselineBootstrap`; obraz ISO jest obecny, ale zaufany bootstrap nie został
  wystawiony w chronionej lokalizacji; instalator prawidłowo odrzuca
  bezpośrednie uruchomienie z repozytorium. Dodano tryb `StageAndInstall`:
  wymaga jawnego UAC i zgodności SHA-256, weryfikuje chronioną konfigurację,
  kopiuje wyłącznie instalator, moduł bootstrapu i weryfikator izolacji do
  katalogu z ACL tylko dla SYSTEM/Administrators, sprawdza hashe i wykonuje
  read-only preflight przed instalacją. Helper nadal ma przypięty hash
  `5DD6E761E079887CC6ABE776EFBD0BE16E7B24DCD688F11C5FF6CDC7EF2C5788`;
  SHA-256 instalatora po zmianie to
  `0BE14F04587137ADBC3115B314B059A7F854CDDC014B8E34A9043A32D375C3CF`.
  Testy `TestLabBaselineBootstrap.Tests.ps1` i
  `TestLabIntegration.Tests.ps1` zakończyły się kodem 0; parser PowerShell 5.1
  i `git diff --check` również PASS. Testy potwierdzają fail-closed odmowę
  stagingu bez podniesienia, ale nie wykonują chronionego stagingu ani
  instalacji VM.
- Nie uruchomiono `StageAndInstall`, nie przywrócono checkpointu ani nie
  zmieniono VM, dysków, sieci, usług ani zadań. Zweryfikowana pojedyncza
  komenda z normalnego PowerShell otwiera standardowy prompt UAC, czeka na
  wynik i zwraca błąd przy niezerowym kodzie:

  ```powershell
  $p = Start-Process -FilePath 'C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe' -Verb RunAs -Wait -PassThru -ArgumentList '-NoProfile -File "C:\Users\mateu\Documents\VScode\Relay\eng\Install-TestLabBaseline.ps1" -Mode StageAndInstall -RepositoryRoot "C:\Users\mateu\Documents\VScode\Relay" -WindowsIsoPath "C:\Users\mateu\Downloads\Windows11_Client_x64_pl-pl_26300_9457.iso" -ExpectedInstallerSha256 0BE14F04587137ADBC3115B314B059A7F854CDDC014B8E34A9043A32D375C3CF'; if ($p.ExitCode -ne 0) { throw "StageAndInstall failed with exit code $($p.ExitCode)." }
  ```

- Poza instalacją wymagającą UAC, EICAR/Defender, SHIELD/Safe Scan,
  kwarantanna, blokowanie instalacji zagrożeń i odtwarzanie pozostają
  **BLOCKED** do czasu powstania i weryfikacji czystej bazy. Nie obchodzono
  bramki ani nie uznano wyników aplikacyjnych EICAR za PASS Defendera.
  **NOT READY FOR RELEASE**.

## Dalszy audyt UI i dystrybucji — 14 grudnia 2026

- Statyczny przegląd wskaźnika RELAY wykazał, że dwuklik uruchamiał
  demonstrację postępu bez wcześniejszego czytelnego wskazania tej czynności.
  Opis stanu bezczynności i metadane dostępności przycisku informują teraz, że
  demonstracja jest symulowana, a nie rzeczywistą operacją. Regresja
  `EngineIdleDescriptionIdentifiesDoubleClickAsDemonstration`: **1/1 PASS**.
- Zamknięcie głównego okna zatrzymywało monitor gry, ale pozostawiało
  działające sprawdzenie katalogu/procesów bez anulowania. `StopRunningGameMonitor`
  anuluje teraz również aktywne sprawdzenie; kontrolowany test potwierdza
  przekazanie anulowania do detektora i zakończenie zadania.
- Import rozpakowywał wcześniej każde archiwum zagnieżdżone z osobnym limitem,
  bez limitu sumy. W jednym przebiegu obowiązuje teraz wspólny limit 4 GiB
  zadeklarowanych oraz faktycznie zapisanych danych i 100 000 wpisów;
  przekroczenie przerywa operację oraz usuwa częściowe wyniki rozpakowywania.
- Zestaw regresji UI, anulowania monitora, obu wariantów budżetu zagnieżdżonych
  archiwów oraz dotychczasowego importu ZIP: **5/5 PASS** w Debug i Release.
- Manifest kopii zapasowej wiąże ją z pełną ścieżką instalacji. Relay wcześniej
  nie sprawdzał tej więzi przy zmianie lokalizacji tej samej gry i mógł ponownie
  użyć oryginału z innej instalacji. Weryfikacja zgłasza teraz
  `BackupInstallPathChanged`, a operacja backupu odmawia użycia lub nadpisania
  kopii; test potwierdza zachowanie obu zestawów plików.
- Po tej zmianie `dotnet build Relay.sln --no-restore -c Release` zakończył
  się **PASS**, z 0 ostrzeżeń i błędów. Pełny filtrowany przebieg
  `dotnet test Relay.Tests\Relay.Tests.csproj -c Release --no-restore
  --filter "FullyQualifiedName!~Eicar"`: **697/697 PASS**, 0 niepowodzeń i
  0 pominięć. Filtr wyłączył cztery testy o nazwach zawierających `Eicar`;
  żaden z nich nie jest zaliczany w tym przebiegu. Ograniczenie dystrybucyjne
  wymienia trzy testy tworzące próbkę do skanowania; czwarty test o nazwie
  `Eicar` używa atrapy SHIELD i również został pominięty przez szerszy filtr.
- Odczyt instalatora i skryptu dystrybucji potwierdził instalację per-user
  (`PrivilegesRequired=lowest`), walidację hashy kopii rollbacku, odrzucanie
  reparse points oraz zakres zastępowania ograniczony do wygenerowanego
  katalogu dystrybucji i jawnego `-ReplaceExisting`. Skrypty `eng\*.ps1`
  parsują się w Windows PowerShell bez błędów. Nie budowano nowego pakietu,
  ponieważ katalog docelowy już istnieje; nie testowano czystego Windows,
  aktualizacji ani pełnej dystrybucji.
- UI oceniono statycznie; nie wykonano bieżącej wizualnej walidacji na
  różnych DPI ani testów czytnika ekranu. Nie uruchamiano EICAR, AMTSO,
  Bridge'a, VM, gry ani kodu modów. Integracja bootstrapu, testy zależne od
  zaufanej czystej bazy i pełny audyt nadal pozostają otwarte. **NOT READY
  FOR RELEASE**.

## Kontynuacja audytu aplikacji

- Aktualizacja CONNECT mogła rozpocząć rollback po zapisaniu stanu `Completed`,
  gdy usunięcie starego katalogu roboczego zakończyło się błędem. Po poprawce
  zatwierdzona transakcja nie uruchamia z tego powodu rollbacku; błąd sprzątania
  jest zgłaszany jako ostrzeżenie. Przed przeniesieniem katalogu sprawdzany jest
  manifest poprzedniej wersji, a przed sprzątaniem jego fingerprint plików i
  katalogów. Zawartość zmienioną przed tą kontrolą zachowuje się do sprawdzenia;
  sama kontrola nie wyklucza równoczesnej zmiany po sprawdzeniu. Testy obejmują
  sprzątanie bez zmian oraz zmieniony plik, nowy pusty katalog i brak katalogu;
  nie są pełnym testem aktualizacji ani awarii w VM.
- Redakcja diagnostyki pomijała sekret w nazwanym polu JSON oraz część wartości
  ujętej w cudzysłów ze spacjami. Poprawiono te przypadki i nagłówek Basic;
  testy obejmują również cytowanie, niezamknięty cudzysłów, Bearer w JSON
  oraz rzeczywisty zapis do pliku logu. To nie jest dowód wykrywania wszystkich
  możliwych formatów sekretów.
- `dotnet build Relay.sln --no-restore -c Release`: **PASS**, 0 ostrzeżeń i
  błędów. Testy `ModUpdateApplyTests` i `DiagnosticsTests`: **102/102 PASS**.
  Nie powtarzano testów EICAR, nie modyfikowano VM ani nie wykonywano testu
  instalatora RELAY na czystej bazie. Pełny audyt bezpieczeństwa, wydajności,
  UI, rzeczywistej aktualizacji i instalatora pozostaje otwarty.

## Kontynuacja audytu WALKI

- Rozwiązanie konfliktu w UI przepuszczało operację, gdy `IGameOperationState`
  nie zostało dostarczone. Produkcyjne DI rejestruje gate, ale opcjonalny
  parametr ViewModelu tworzył fail-open w niepełnej konfiguracji. Zmieniono
  zachowanie na fail-closed: bez gate decyzja pozostaje otwarta, a mody nie są
  wyłączane.
- Regresje dotyczące brakującego gate, zajętej gry i poprawnego zastosowania
  planu: **3/3 PASS** w Release. `dotnet build Relay.sln --no-restore -c
  Release`: **PASS**, 0 ostrzeżeń i błędów. Nie uruchamiano VM ani testów EICAR.
- Pozostały audyt mechanizmów, współbieżności w rzeczywistym środowisku,
  wydajności, UI i dystrybucji jest otwarty; decyzja pozostaje
  **NOT READY FOR RELEASE**.

## Kontynuacja audytu SHIELD / Safe Scan

- Safe Scan wcześniej rozpoczynał operację przez `BeginOperation`, które
  dopuszcza zagnieżdżone operacje, zamiast uzyskać wyłączny per-game gate.
  Aktywny CHECK lub inna operacja mogły więc współbiec ze skanowaniem.
  Dodatkowo brak `IGameOperationState` nie zatrzymywał Safe Scan. Zmieniono
  start na wymagany `TryBeginOperation`; brak gate lub zajęta gra blokują skan
  przed odczytem stanu recovery i przed utworzeniem sesji/zmianą wdrożeń.
- Dodano regresje dla zajętego i niedostępnego gate; dopasowano fikstury,
  aby współdzielić ten sam stan operacji. Safe Scan i powiązane testy WALKI:
  **25/25 PASS** w Debug oraz Release. Dalsza kontrola wykazała, że
  `RecoverInterruptedSessionsAsync` także używał nieekskluzywnego gate;
  odzyskiwanie odmawia teraz mutacji, gdy brakuje gate lub gra jest zajęta.
  Test sprawdza, że stan sesji pozostaje wtedy bez zmian.
- `dotnet build Relay.sln --no-restore -c Release`: **PASS**, 0 ostrzeżeń i
  błędów. Pełna filtrowana regresja Release: **684/684 PASS**; wykluczono
  cztery testy EICAR, których nie uznaje się za zaliczone. Nie uruchamiano
  testów EICAR ani VM.
- Nadal otwarte są testy rzeczywistego Defendera/Safe Scan, recovery po
  przerwaniu na czystej VM oraz dalszy audyt mechanizmów i wydajności.
  Decyzja pozostaje **NOT READY FOR RELEASE**.

## Kontynuacja audytu SQLite

- Test wydajnościowy fałszywie potwierdzał `busy_timeout=5000`, ponieważ sam
  ustawiał PRAGMA tuż przed asercją. Pomiar nowego zwykłego połączenia wykazał
  wartość PRAGMA `0`; ustawienie inicjalizatora dotyczyło tylko jego własnego
  połączenia. Dodano wspólną fabrykę i przepięto przez nią wszystkie **47**
  produkcyjnych konstrukcji `SqliteConnection`. Fabryka wymusza
  `SqliteConnection.DefaultTimeout=5` sekund dla poleceń, zachowując istniejący
  tryb i ścieżkę bazy.
- Test WAL/timeout sprawdza teraz właściwość używaną przez provider
  (`DefaultTimeout`), bez ustawiania wartości w teście. Test WAL/timeout i test
  kopii przed migracją: **2/2 PASS**. Build Release: **PASS**, 0 ostrzeżeń i
  błędów; filtrowana pełna regresja Release po poprawkach gate i SQLite:
  **686/686 PASS**.
- Dodatkowy test potwierdza w używanym providerze `PRAGMA cache_size` w
  granicy 2000 stron, a pomiar repozytorium z 1000 modami potwierdza ciepły
  odczyt poniżej 100 ms i poprawną invalidację cache po zapisie: **2/2 PASS**.
- Nie uruchamiano EICAR ani VM. To potwierdza pięciosekundowy timeout poleceń,
  domyślną granicę page-cache oraz szybki cache hit dla 1000 rekordów, ale nie
  pomiar szczytowej pamięci ani blokad w obciążeniu wielowątkowym; te pomiary
  pozostają otwarte. Decyzja
  pozostaje **NOT READY FOR RELEASE**.

## Kontynuacja audytu STORAGE — usuwanie i odzyskiwanie

- `RemoveArchiveAsync` przywracał wpis manifestu po każdym błędzie w bloku
  obejmującym również sprzątanie kopii odzyskiwania. Jeśli sprzątanie zawiodło
  już po usunięciu pliku, manifest wskazywał nieistniejące archiwum. Rollback
  manifestu ograniczono do błędu samego usunięcia; problem późniejszego
  sprzątania nie przywraca już nieprawdziwego wpisu.
- Test blokady pliku odtworzył częściowe usunięcie katalogu przez
  `Directory.Delete(..., recursive: true)`: archiwum i manifest mogły zniknąć,
  zanim blokada innego pliku przerwała kasowanie. Dotychczasowy rollback
  przywracał wpis moda i przenosił z powrotem tylko częściowy katalog.
  Zatwierdzenie usunięcia zwraca teraz jawne `CleanupWarning`; operacja nie
  udaje pełnego rollbacku, UI pokazuje ostrzeżenie, a katalog `.relay-delete-*`
  nie jest rozpoznawany jako drugi mod. Sprzątanie kopii odzyskiwania odbywa
  się przed nieodwracalnym usunięciem; w przypadku jego błędu etap pozostaje
  dostępny do rollbacku. Zweryfikowana kopia odzyskiwania pozostaje nietknięta
  przy częściowym usuwaniu.
- Dodano regresje dla błędu sprzątania po usunięciu archiwum, błędu sprzątania
  przed zatwierdzeniem katalogu i blokady pliku powodującej częściowe kasowanie.
  Zestaw `ModWarehouse_`: **19/19 PASS** w Release i Debug. Pełna filtrowana
  regresja Release po tych zmianach: **690/690 PASS**, 0 niepowodzeń i 0 pominięć;
  cztery testy EICAR wyłączono i nie oznacza się ich jako zaliczonych.
  Kompilacja Release zakończyła się bez ostrzeżeń i błędów.
- Jeśli kasowanie katalogu pozostaje zablokowane, ukryty katalog oczekujący na
  sprzątanie może pozostać na dysku; UI informuje o tym, ale automatyczne
  ponawianie takiego sprzątania nie jest jeszcze zaimplementowane. Nie
  weryfikowano instalacji RELAY ani rzeczywistych operacji na VM. Audyt STORAGE
  oraz decyzja wydania pozostają otwarte: **NOT READY FOR RELEASE**.

## Kontynuacja audytu CONNECT — identyfikacja i pobieranie

- Nexusowy MD5 z oficjalnych metadanych pliku był przekazywany do pobierania
  jako oczekiwana suma, a rozbieżność blokowała plik. To używało MD5 jako
  dowodu integralności, choć w Relay MD5 Nexus służy wyłącznie do identyfikacji
  źródła. Nexus nadal weryfikuje dokładną platformę, grę, mod, plik, wersję i
  deklarowany rozmiar; pobranie wylicza lokalny SHA-256, a test SHIELD i
  weryfikacja wdrożenia pozostają osobnymi wymaganymi bramkami. Nie używa
  Nexusowego MD5 do odrzucania pobrania ani nie zwraca MD5 wyniku pobierania.
  Walidacja oficjalnych sum pozostałych adapterów nie została zmieniona.
- Regresja przekazuje celowo rozbieżny MD5 Nexus i potwierdza, że adapter nie
 traktuje go jako integralności; istniejące testy sumy Thunderstore pozostają
 aktywne. `ConnectTests`: **69/69 PASS** w Release i Debug. Pełna filtrowana
 regresja Release po zmianie: **690/690 PASS**, 0 niepowodzeń i 0 pominięć;
 cztery testy EICAR są wyłączone. Nie wykonywano połączeń z usługami
 zewnętrznymi, nie pobierano modów i nie uzyskiwano prawdziwych poświadczeń.
 CONNECT i aktualizacja w VM pozostają niezweryfikowane.

## Kontynuacja audytu DIAGNOSTICS — ograniczony kursor logów

- Skaner przetwarza najwyżej 50 nowych zdarzeń na przebieg, lecz wcześniej
 zapisywał kursor na końcu całego odczytanego bloku nawet po zatrzymaniu
 analizy w połowie. Odtworzono utratę wpisu następującego po 50. zdarzeniu.
 Skaner iteruje teraz po granicach bajtowych linii, zapisuje kursor wyłącznie
 do końca przetworzonej linii, poprawnie wznawia po granicy oraz nie czyta
 kolejnych logów po wyczerpaniu limitu.
- Regresja 60 różnych brakujących bibliotek potwierdza 50 zdarzeń w pierwszym
 i pozostałe 10 w drugim przebiegu, bez pominięć. `DiagnosticsTests`:
 **23/23 PASS** w Debug i Release. Nie wykonano testów na logach z hosta ani
 VM; ręczna weryfikacja UI i długotrwałego obciążenia pozostaje otwarta.

## Kontynuacja audytu SMART REPAIR — unikalne przypisanie

- `PlanAsync` i `ApplyAsync` mogły wybrać pierwszy mod o dokładnej nazwie z
 logu nawet wtedy, gdy kilka rekordów miało tę samą nazwę. Odtworzono
 przypadek, w którym `ApplyAsync` kończył naprawę zamiast blokować ją po
 dodaniu drugiego rekordu. Planowanie wymaga teraz jednego wskazanego Mod.Id
 albo dokładnie jednej nazwy i unikalnego bieżącego rekordu; Apply ponownie
 sprawdza tę unikalność przed operacją.
- Dwie regresje potwierdzają ręczny plan dla niejednoznacznej nazwy i blokadę
 Apply po zmianie biblioteki. `SmartRepairTests`: **9/9 PASS** w Debug i
 Release. Nie uruchamiano naprawy systemowej ani VM; SMART REPAIR pozostaje
 ograniczony do potwierdzonych, jednoznacznych dowodów.

## Kontynuacja audytu aplikacji — 14 grudnia 2026, 19:04 CET

- SHIELD nie używa już wcześniejszego wyniku CLEAN jako wyniku nowego skanu;
  każdy przebieg zapisuje własne ID i przypisanie GameId/ModId. Wersja sygnatur
  Defendera jest pobierana przy każdym skanie. Test regresyjny sprawdza dwa
  skany tego samego pliku dla różnych modów. Nie potwierdza to niezależnego
  wykrycia Defendera ani testu na czystej VM.
- Safe Scan zapisuje `RESTORE_IN_PROGRESS` przed przywracaniem i nie uznaje
  przywrócenia za udane bez statusu `AKTYWNY` i braku błędu. Niejednoznaczny
  rollback pozostawia `RECOVERY_REQUIRED`; błędy są zwracane i nie są ukrywane
  jako zakończone powodzenie. Testy regresyjne obejmują awarię, przerwanie,
  niepewny rollback i odzyskiwanie. Operacje na rzeczywistym wdrożeniu gry
  pozostają niezweryfikowane.
- W SMART REPAIR znaleziono lukę ponownej walidacji: `ApplyAsync` wymagał
  aktywnego zdarzenia, ale nie potwierdzał, że jego bieżąca pewność nadal wynosi
  `Confirmed`. Identyfikator diagnostyki nie zmienia się przy samej zmianie
  pola Confidence, więc wcześniej przygotowany plan mógł przejść po
  obniżeniu dowodów do `Unknown`. Naprawa sprawdza teraz bieżącą pewność,
  niezmienioną przyczynę, typ problemu, odpowiadający mu rodzaj operacji, grę
  i przypisanie moda przed naprawą; DIAGNOSTICS jest wymaganym zależnym
  komponentem, a nie opcjonalnym obejściem. Regresja odtwarza zmianę Confidence
  i późniejszą zmianę przyczyny przy zachowaniu ID oraz potwierdza blokadę
  bez wdrażania moda.
- Po tej poprawce `dotnet build Relay.sln --no-restore -c Release`: **PASS**,
  0 ostrzeżeń i błędów; `SmartRepairTests`: **7/7 PASS** osobno w Release
  i Debug. Pełne filtrowane przebiegi 680/680 obu konfiguracji powyżej
  poprzedzają tę poprawkę; po niej ponowiono zestaw SMART REPAIR, nie całą
  regresję.
- Bieżące `dotnet test Relay.sln --no-restore -c Release` z wykluczeniem
  czterech testów o nazwach EICAR: **680/680 PASS**, bez niepowodzeń i pominięć.
  Ten sam filtrowany zestaw Debug: **680/680 PASS**, bez niepowodzeń i pominięć.
  Wykluczone przypadki nie są wynikiem PASS. Równoległy audyt zależności
  `dotnet list Relay.sln package --vulnerable --include-transitive --no-restore`
  zgłosił zero podatnych pakietów w pięciu projektach; nie jest to audyt
  licencji ani dowód braku podatności w kodzie własnym.
- Próba pełnego testu bez filtra została zatrzymana po 120 sekundach, zanim
  powstało podsumowanie testów. Nie można stwierdzić, które testy zdążyły się
  rozpocząć; ten przebieg nie jest dowodem wyniku EICAR ani pełnej regresji.
  Bieżący zestaw Debug z tym samym wykluczeniem jest nadal uruchomiony.
- Przegląd instalatora potwierdził per-user `PrivilegesRequired=lowest`,
  hash-verified kopię aplikacji przed aktualizacją, jawne odrzucanie reparse
  points i warunkowe odzyskiwanie niezatwierdzonej transakcji. Nie wykonano
  nowej kompilacji pakietu ani scenariusza przerwania: docelowy katalog
  `artifacts\distribution\RELAY-16.4.0-win-x64` już istnieje, a zastąpienie go
  wymagałoby jawnego przełącznika `-ReplaceExisting`. Istniejące artefakty
  zachowano. Izolowany `eng\Test-InstallerRollback.ps1` zakończył się
  **PASS** dla aktualnych źródeł: zweryfikowane fikstury manifestu,
  przerwanego instalatora i odzyskania. Cztery badane skrypty PowerShell
  parsują się bez błędów. Test nie jest instalacją na czystym Windows ani
  pełnym testem nowego pakietu; bieżąca instalacja/aktualizacja na czystym
  Windows pozostaje niezweryfikowana.

## Kontynuacja 16.4 — 14 grudnia 2026 po 15:08 CET

- `dotnet build Relay.sln --no-restore`: **PASS**, 0 błędów i 0 ostrzeżeń.
  Nie ponawiano zaliczonych testów COTL ani EICAR.
- Podczas przeglądu bootstrapu wykryto i poprawiono: niezgodne z Bridge'em
  ścieżki dwóch plików poświadczeń; limit 20 GiB błędnie stosowany do
  łańcucha AVHDX; wywołanie DISM na ISO zamiast na `sources\install.wim`
  lub `install.esd`; parametr `-Name` zamiast `-SnapshotName` dla checkpointu;
  tworzenie checkpointu przy włączonej VM pomimo wymagania stanu `Off` przy
  przywracaniu; oraz ciche ignorowanie błędu usuwania jawnego hasła Winlogon.
  Testy PowerShell 5.1 przeszły, w tym test zgodności ścieżek, pozorowanego
  dysku 23 GiB i własności montowania ISO na atrapach. Nie jest to dowód
  poprawnego działania operacji Hyper-V, instalacji Windows ani rollbacku.
- **Bootstrap nadal nie jest gotowy do wdrożenia:** nie wykonano pełnego
  testu z uprawnieniami administratora na istniejącej VM. Dodatkowo obecny
  Bridge uruchamia się wyłącznie w trybie `UseCurrentTestBaseline` i
  bezwarunkowo zgłasza `VerifiedCheckpointAvailable=false`; sam zapis manifestu
  bootstrapu nie znosi jego bramki EICAR/instalatora. Nie wolno obchodzić tej
  bramki ani używać wcześniej podanej komendy lub starego SHA-256. Konieczna
  jest kompletna, bezpieczna weryfikacja integracji i odtwarzania przed UAC.
- VM, checkpointów i dysków nie zmieniono. Wszystkie niewykonane testy i
  blokady wydania pozostają aktualne; decyzja to nadal **NOT READY FOR RELEASE**.

## Dalsza kontrola bootstrapu i instalatora

- `dotnet build Relay.sln --no-restore -c Release`: **PASS**, bez błędów
  i ostrzeżeń. Zestaw `TestLabBaselineBootstrap.Tests.ps1` w Windows
  PowerShell 5.1 przeszedł po ostatnich zmianach: obejmuje testy kodowania
  haseł, odpowiedzi Windows Setup i atrap rollbacku. Nie uruchomiono instalacji
  Windows ani operacji Hyper-V; testy z atrapami tego nie potwierdzają.
- Dodatkowo poprawiono kolizję nazw zmiennych PowerShell podczas odtwarzania
  poświadczeń, brak pola `AnswerIsoSha256` w transakcji, format kodowania haseł
  odpowiedzi Setup oraz niedozwolony pusty klucz produktu. Manifest bootstrapu
  wiąże teraz obserwację z identyfikatorem checkpointu, zatwierdzonym obrazem
  i pierwotnym dyskiem checkpointu; testy atrap odrzucają m.in. nieodtworzoną
  bazę i niezgodną VM, dysk, checkpoint lub obraz. Sam manifest nie potwierdza
  świeżego odtworzenia podczas późniejszej sesji Bridge'a. Testy nie dowodzą
  poprawnego ukończenia Windows Setup ani aktywacji na rzeczywistej VM.
- Bootstrap zapisuje zamiar rotacji poświadczeń przed zmianą kont i przed
  rozpoczęciem rotacji nie próbuje nieaktywnego jeszcze hasła końcowego.
  Po restarcie gościa kontrola bazy ponawia połączenie PowerShell Direct
  najwyżej trzy razy, przerywa przy rozpoznanym błędzie uwierzytelnienia i
  oczekuje w ograniczonym czasie na pulpit konta testowego. Testy z atrapami:
  **PASS**; rzeczywisty restart VM nie został wykonany. Początkowa pętla
  Windows Setup ma teraz trwały limit trzech kolejnych niepotwierdzonych prób
  dla konta (z zapisem przed próbą, zerowany po udanym logowaniu) i ponownie
  sprawdza sieć, Secure Boot, TPM, dysk oraz nośniki.
  Odstęp prób wynosi 30 minut; wyczerpanie limitu zatrzymuje bootstrap i może
  wymagać interwencji, jeśli system nie zdąży się uruchomić. Testy tych
  warunków używają atrap, nie rzeczywistej instalacji Windows.
- **Naprawiono błąd odzyskiwania instalatora RELAY:** brak pliku kopii nie
  dowodził wcześniej, że plik nie istniał przed instalacją, i mógł prowadzić
  do usunięcia pliku docelowego. Instalator zapisuje teraz dla każdego pliku
  jego pierwotną nieobecność albo SHA-256 kopii, porównuje kopię ze źródłem
  przed zapisaniem wykazu i sprawdza cały wykaz przed zmianą plików. Bieżące
  pliki muszą odpowiadać oryginałowi lub zapisanemu hashowi payloadu; pliki
  zmienione przez użytkownika nie są automatycznie nadpisywane ani usuwane.
  Brak lub zmiana kopii oraz stare transakcje bez wymaganych wykazów
  przerywają odzyskiwanie i zachowują dane do sprawdzenia. Wygenerowane pliki
  deinstalatora bez możliwego do potwierdzenia hasha również mogą zablokować
  automatyczny rollback i wymagać ręcznej weryfikacji.
  Lista plików i hashy jest osadzana w instalatorze zamiast odwoływać się do
  niedostępnego na komputerze docelowym katalogu kompilacji; obejmuje także
  instalowane informacje licencyjne. Wykazy transakcji zapisują BOM UTF-8,
  aby ścieżki Unicode nie zostały błędnie odczytane jako kodowanie ANSI.
  Kompilacja rzeczywistego skryptu Inno Setup bez tworzenia pakietu: **PASS**.
  Skompilowane izolowane testy rzeczywistych funkcji instalatora i przygotowania
  transakcji: **PASS** dla brakującej kopii, zmienionej kopii, starej
  transakcji, zmienionego lub niezweryfikowanego pliku docelowego, osadzonego
  wykazu i prawidłowego rollbacku testowych plików, także ze znakami Unicode
  w nazwach i katalogu instalacji.
  Test integracyjny zmienia tylko ścieżkę katalogu rollbacku na tymczasową.
  Dodatkowy test przerwał zidentyfikowany proces instalatora atrap po skopiowaniu
  plików, przed zatwierdzeniem, i potwierdził odzyskanie przy kolejnym
  uruchomieniu: **PASS**. Testy wykorzystują atrapy i nie instalują RELAY;
  nie zastępują walidacji pełnego instalatora w czystej VM ani testów
  przerwania na każdym etapie instalacji.
- Nadal brak chronionego, powiązanego z rzeczywistym odtworzeniem dowodu
  zweryfikowanego checkpointu przekazywanego przez reconnect Bridge'a.
  Rzeczywista gotowość gościa i odzyskiwanie połączenia wymagają weryfikacji
  na VM. W związku z tym nie przygotowano nowej komendy UAC; poprzednia
  pozostaje nieaktualna. Nie wykonano pozostałych testów VM.

## Niezależna weryfikacja checkpointu CLEAN WINDOWS — 14 grudnia 2026

- Odczyt Hyper-V potwierdził istniejącą VM `RELAY TEST LAB`
  (`8cbe59f9-15d3-4472-befe-d84fb5266bc7`) w stanie Running, Gen 2, bez
  podłączonego przełącznika sieciowego. Secure Boot pozostaje `On` z szablonem
  `MicrosoftWindows`; napędy DVD nie mają podłączonego obrazu.
- Checkpoint `CLEAN WINDOWS`
  (`9c61e70e-dce2-40cf-813b-f9c80c8f1041`) istnieje jako checkpoint Standard,
  `State=Saved`, utworzony 13 grudnia o 11:51:50 CET. Jego dysk AVHDX
  `RELAY TEST LAB_9E95D6EC-4A0A-4B63-B90D-B1939AB79524.avhdx` wskazuje na bazowy
  `RELAY TEST LAB.vhdx`. Bieżący podłączony łańcuch przechodzi przez ten AVHDX,
  a następnie przez dwa nowsze AVHDX; checkpoint jest więc przodkiem bieżącej
  gałęzi i jego przywrócenie cofnęłoby VM do stanu z chwili checkpointu.
  Potwierdza to techniczną możliwość rollbacku, nie czystość zawartości.
- Dzienniki Hyper-V Worker/VMMS/Config z okna tworzenia nie dostarczyły
  niezależnego raportu o czystości systemu gościa. Historyczne raporty testów
  w repozytorium zaczynają się po utworzeniu checkpointu; brak wcześniejszych
  zapisanych testów nie jest dowodem, że checkpoint zawiera czysty, zweryfikowany
  obraz Windows.
- Odczyt Bridge'a zwrócił `SessionState=Opened`, `VmState=Running` i
  `VerifiedCheckpointAvailable=false`, z blokadą
  `No trusted checkpoint verifier is configured`. Zawarty w statusie odczyt
  gościa `Windows 11 Pro`, build 26300, Defender aktywny, ma znacznik czasu
  14 grudnia 12:01:28Z i zakres `CurrentIsolationAndDefenderOnly`; nie
  poświadcza stanu checkpointu. Bieżący odczyt KVP podaje `OSVersion=10.0.26300`,
  lecz `OSName=Windows 10 Pro`, więc sam KVP nie rozstrzyga etykiety edycji.
- Nie znaleziono `BaselineBootstrap\clean-baseline-manifest.json` ani
  `BaselineBootstrap\transaction.json`. Czysta baza nie została zatem
  potwierdzona wcześniejszym wykonaniem bootstrapu. Nie przywrócono checkpointu,
  nie zamontowano dysków i nie zmieniono VM.
- **Werdykt:** reinstalacja nie jest potrzebna do uzyskania działającego
  Windows 11 — VM już go ma według odczytu gościa z Bridge'a. Natomiast
  `CLEAN WINDOWS` nie może zastąpić zweryfikowanej czystej bazy dla testów
  wydaniowych na podstawie dostępnych dowodów. Bridge prawidłowo blokuje jego
  przywrócenie. Jeżeli nie pojawi się niezależny, uwierzytelniony dowód
  czystości, wymagany będzie przygotowany bootstrap na nowym dysku istniejącej
  VM; **nie uruchomiono go**, ponieważ instalacja Windows wymaga ponownego
  zatwierdzenia.

## Kontynuacja testów — 14 grudnia 2026, 14:58 CET

- Nie powtórzono już zaliczonych przebiegów. Ponownie odczytane raporty
  potwierdzają `PASS` dla świeżych partii `CotlStatic` 7/7,
  `CotlImport` 11/11, `CotlCheck` 9/9, `CotlResolve` 9/9, `CotlUpdate` 8/8,
  `CotlPlan` 8/8, `CotlLoader` 9/9 oraz `LaunchPreparation` 5/5 z 14 grudnia.
  Nie uruchomiono gry ani kodu modów.
- Wcześniejszy izolowany smoke test instalatora RELAY i widocznego okna
  aplikacji zakończył się PASS (raport z 13 grudnia); nie powtarzano go.
  Wcześniejsze trzy regresje EICAR Relay również pozostają zaliczone jako testy
  aplikacji, nie jako niezależne wykrycie przez Defender.
- W tej kontynuacji nie rozpoczęto nowych testów modyfikujących gościa.
  Niezależny EICAR Defender, SHIELD/Safe Scan, kwarantanna, blokowanie
  zagrożonych instalacji oraz przywracanie plików pozostają **BLOCKED**:
  brakuje zweryfikowanej czystej bazy, a tryb bieżącej niezweryfikowanej bazy
  zabrania operacji instalatora i EICAR.
- Pełne COTL 1–20 z interakcją gry oraz uruchamianie gry/modów pozostają
  niewykonane i wymagają osobnej autoryzacji. AMTSO pozostaje niewykonane;
  środowisko jest odłączone od sieci.
- Nie znaleziono nowego błędu RELAY wymagającego poprawki w tej kontynuacji.
  Bramka `NOT READY FOR RELEASE` pozostaje bez zmian.

## Dodatkowa walidacja RELAY TEST LAB — 14 grudnia 2026

- Po testach `Status` zwrócił `SessionState=Opened` i `VmState=Running`.
  Ostatni zapisany `BaselineObservation` pochodzi z 12:01:28Z, przed
  przebiegami; raporty hosta z przebiegów i świeżego stagingu potwierdzają
  izolację oraz aktywnego Defendera w trakcie tych operacji. Obserwacja bazowa obejmuje wyłącznie
  izolację i Defender;
  czystość bieżącego systemu pozostaje `Unknown`, a zaufany checkpoint nie jest
  dostępny. Nie przywracano checkpointu ani nie zmieniano sieci. Naprawa ACL
  została wykonana osobno, w ograniczonym zakresie opisanym niżej.
- `Resources`, RunId `Relay1640-20261214-130428-2b60e035`: **28/28 PASS**.
  Obejmuje syntetyczny SHIELD clean-archive, WALKI oraz UPDATES; nie dowodzi
  niezależnej reakcji Defendera. [Raport testów](../artifacts/testlab/Relay1640-20261214-130428-2b60e035/collected/offline-suite-report.json)
  i [raport hosta](../artifacts/testlab/Relay1640-20261214-130428-2b60e035/collected/host-report.json).
- `LaunchPreparation`, RunId `Relay1640-20261214-131319-1bebc5fe`:
  **5/5 PASS** — walidacja partii i manifestów SHIELD/WALKI/UPDATES oraz
  obecność plików payloadu RELAY. Aplikacji nie uruchamiano.
  [Raport testów](../artifacts/testlab/Relay1640-20261214-131319-1bebc5fe/collected/offline-suite-report.json)
  i [raport hosta](../artifacts/testlab/Relay1640-20261214-131319-1bebc5fe/collected/host-report.json).
- Oba przebiegi działały w odizolowanym gościu jako nieadministracyjny
  `RelayTestRunner`; zweryfikowano 330 plików runnera, nie uruchomiono kodu gry
  ani modów. Pozostałe partie offline opisane niżej mają wcześniejsze wyniki z
  13 grudnia — nie są ponownym potwierdzeniem w tych przebiegach.
- Próba świeżego stagingu SHIELD (`Relay1640-20261214-130302-4a1ce3f6`)
  zakończyła się `UnauthorizedAccessException` przed utworzeniem hostowego
  `asset-manifest.json`; transfer do gościa nie rozpoczął się. Przyczyną była
  niezgodność ACL: staging sprawdza metadane repozytorium i `artifacts`, a
  `RelayTestLabSvc` miał tylko `Traverse` na repozytorium i nie miał praw do
  metadanych `artifacts`. Dodano w instalatorze idempotentną naprawę
  `-RepairStagingAccess`, ograniczoną do nieinherowanych `ReadAttributes` i
  `Traverse` na tych dwóch katalogach; test integracyjny potwierdził brak praw
  listowania/zapisu. Użytkownik zastosował naprawę: `STAGING_SOURCE_ACCESS_READY`,
  obie ACL zaktualizowane, zadanie nadal działało, `VmChanged=false` i
  `BridgeRestarted=false`.
  [Raport nieudanego stagingu](../artifacts/testlab/Relay1640-20261214-130302-4a1ce3f6/collected/host-report.json).
- Po naprawie świeży `StageAssets SHIELD`, RunId
  `Relay1640-20261214-133423-8ce061e2`, zakończył się **PASS**: 4 pliki,
  1 138 bajtów, manifest SHA-256
  `D15331DE4EEB81FDE30BDC053731021221F471823C66B84C8A02030336ECC82C`.
  [Manifest](../artifacts/testlab/Relay1640-20261214-133423-8ce061e2/collected/asset-manifest.json)
  i [raport hosta](../artifacts/testlab/Relay1640-20261214-133423-8ce061e2/collected/host-report.json).
- Świeży `StageAssets COTL`, RunId `Relay1640-20261214-133451-a6a1d8d1`,
  zakończył się **PASS**: 3 791 plików, 3 699 166 801 bajtów, manifest
  SHA-256 `FD3E632A70CCDEB9D3EB29B6A2E6429EBDDAC7E8FB8FC1B2C40AEEAB4603BAB4`.
  Zestaw COTL jest dokładnie zgodny po ścieżkach, rozmiarach i SHA-256 z
  wcześniej testowanym stagingiem `Relay1640-20261213-180348-3f4270a9`.
  Nie uruchomiono gry ani modów.
  [Manifest](../artifacts/testlab/Relay1640-20261214-133451-a6a1d8d1/collected/asset-manifest.json)
  i [raport hosta](../artifacts/testlab/Relay1640-20261214-133451-a6a1d8d1/collected/host-report.json).
- Po naprawie ACL świeży staging `WALKI`, RunId
  `Relay1640-20261214-141204-be6a5527`, zakończył się **PASS**: 6 plików,
  2 249 bajtów, manifest SHA-256
  `66A9429FB254A3AFAD4EB0F58D0B7CACC56AF34ACECA5BAB650F2C6807CC7A8B`.
- Świeży staging `UPDATES`, RunId `Relay1640-20261214-141207-37b350ed`,
  zakończył się **PASS**: 11 plików, 708 240 bajtów, manifest SHA-256
  `B6608B9F403CB84D156D2C1A37D81F409A7B546F6D4291A7CDA2583EE230E3D2`.
- Po ponownym zbudowaniu self-contained runnera .NET 10 win-x64 (bez
  ostrzeżeń/błędów, SHA-256 `E1CCEF6BCC683F0D9E12D86838268E2E4B26299DDBD325F143EE2AB7F3553620`)
  wykonano na tych stagingach partie COTL bez uruchamiania gry/modów:
  `CotlStatic` 7/7 (`Relay1640-20261214-141224-8a27d8e9`),
  `CotlImport` 11/11 (`Relay1640-20261214-141332-a197b0b9`),
  `CotlCheck` 9/9 (`Relay1640-20261214-141458-7b4a2111`),
  `CotlResolve` 9/9 (`Relay1640-20261214-141600-3b52c525`),
  `CotlUpdate` 8/8 (`Relay1640-20261214-141701-6f0884c6`),
  `CotlPlan` 8/8 (`Relay1640-20261214-141809-5bc7d179`) i
  `CotlLoader` 9/9 (`Relay1640-20261214-141904-f585f00c`). Importy użyły
  odizolowanej bazy i magazynu; żaden mod nie został aktywowany, aktualizacja
  nie została zastosowana, a oficjalny BepInEx został jedynie sprawdzony i
  zarejestrowany jako nieaktywny.
- Świeży `LaunchPreparation`, RunId `Relay1640-20261214-142157-032b690f`,
  zakończył się **5/5 PASS**; potwierdził obecność nowo zbudowanego payloadu
  RELAY, nie uruchamiał aplikacji.
- Pierwsze odpytanie statusu `CotlLoader` chwilowo trafiło na ponowne użycie
  PID i odrzuciło proces o niezgodnej ścieżce. Nie zatrzymano ani nie
  uruchomiono żadnego procesu ponownie. Po 10 sekundach status potwierdził
  `PASS`, zakończenie runnera i raport 9/9; końcowe pliki zebrano i
  zweryfikowano SHA-256. To był wyścig odpytywania statusu, nie wynik FAIL
  testu RELAY.
- Bieżący `Status` Bridge'a: `SessionState=Opened`, VM `Running`,
  `IsolationVerified=true`, Defender aktywny, `BaselineObservation=PASS`
  wyłącznie w zakresie izolacji/Defendera. `CleanInstallationVerified=false`,
  `CleanBaseline=Unknown`, `VerifiedCheckpointAvailable=false`; nie
  przywracano checkpointu, nie zmieniono VM/dysków/sieci ani nie wykonano
  bootstrapu Windows.

`eng/TestLabIntegration.Tests.ps1` przeszedł, w tym test helpera ACL na
tymczasowym katalogu; rzeczywiste ACL zmieniono wyłącznie przez autoryzowaną
naprawę o minimalnym zakresie. `dotnet build` Debug
zakończył się bez ostrzeżeń/błędów, a filtrowany przebieg Release zwrócił
661/661 PASS bez uruchamiania EICAR. Nie uruchomiono testów zależnych od
zaufanej czystej bazy: użytkownik potwierdził brak wcześniejszego
uwierzytelnionego dowodu; checkpoint `CLEAN WINDOWS`/`RELAY LAB READY` nie ma
zaufanego weryfikatora, a jego odtworzenie pozostaje zablokowane. **NOT READY
FOR RELEASE**.

## Weryfikacja obrazu i preflight baseline — 14 grudnia 2026

- Obraz `Windows11_Client_x64_pl-pl_26300_9457.iso` ma rozmiar 8 925 270 016
  bajtów, a ponownie obliczony SHA-256
  `0EADDDD47A6D6D4524DF40CBD9B779C32DF222F7D2000DE2B82A000CA9C5470F`
  zgadza się z wartością podaną przez użytkownika i zestawieniem hashy
  Windows 11 26H2 build 26300.9457 opublikowanym przez Microsoft i
  odtworzonym przez
  [Winhelponline](https://www.winhelponline.com/blog/26h2-26300-9457-sha256-checksum/).
  Metadane pobrania wskazują `software.download.prss.microsoft.com` oraz
  odsyłacz `microsoft.com`. Nie traktowano samej nazwy pliku ani metadanych
  strefy jako dowodu kryptograficznego.
- ISO zamontowano wyłącznie read-only i odmontowano po sprawdzeniu. DISM
  potwierdził indeks 5: **Windows 11 Pro x64**, wersja `10.0.26300`,
  kompilacja `9457`, język `pl-PL`. Podpisy `setup.exe` oraz
  `sources\setup.exe` są prawidłowe i należą do Microsoft.
- Read-only preflight Hyper-V potwierdził istniejącą VM
  `RELAY TEST LAB`, ID `8cbe59f9-15d3-4472-befe-d84fb5266bc7`, Gen 2,
  działającą bez podłączonego przełącznika sieciowego. Wykryto trzy checkpointy:
  `CLEAN WINDOWS`, automatyczny checkpoint i `RELAY LAB READY`; automatyczne
  checkpointy są włączone. Aktywny dysk ma łańcuch trzech AVHDX oraz
  `RELAY TEST LAB.vhdx`, każdy o pojemności wirtualnej 136 365 211 648 bajtów.
  Na woluminie hosta było 408 551 727 104 bajtów wolnego miejsca. Nie zmieniono
  VM, checkpointów, dysków, Bridge'a ani izolacji.
- W chwili tego wcześniejszego preflightu instalacji nie rozpoczęto, a kod
  bootstrapu nie był jeszcze zaimplementowany. Od tego czasu przygotowano
  transakcyjny bootstrap z losowymi hasłami jednorazowymi, rotacją, DPAPI,
  zabezpieczeniem ACL i rollbackiem. Testy helperów oraz parsera Windows
  PowerShell 5.1 przeszły; bootstrap nadal nie został uruchomiony. Ponowna
  instalacja wymagałaby odtworzenia kont PowerShell Direct. Stary łańcuch
  i checkpointy pozostają nietknięte.

## Kompilacja i testy

- Debug i Release: kompilacja bez ostrzeżeń i błędów.
- Pełny przebieg z filtrem wyłączającym trzy testy EICAR: 661/661 testów
  zaliczonych w Debug i Release, bez niepowodzeń. Testów EICAR nie uruchomiono,
  ponieważ wymagają izolowanego środowiska; wynik nie dowodzi niezależnego
  wykrycia przez Defender.
- Wcześniejszy przebieg innej rewizji zgłosił 556/556 testów w obu konfiguracjach;
  nie jest to wynik dla aktualnego kodu.
- Po dodaniu integracji Test Lab ponownie uruchomiono bieżące Release build i
  regresję: build bez ostrzeżeń/błędów, 661/661 testów; Debug build i testy
  również 0/0 oraz 661/661. Ponowny audyt NuGet zgłosił zero podatnych pakietów
  w pięciu projektach. Testy izolowały Relay data i `%TEMP%` w unikalnym
  katalogu testowym; trzy przypadki EICAR nadal pominięto.
- Późniejszy hostowy `dotnet test Relay.sln --no-restore` uruchomiono bez
  filtra EICAR i zwrócił 664/664 PASS. Kod potwierdza, że w tym zestawie są
  trzy rzeczywiste regresje EICAR tworzące testowe archiwa i wywołujące
  `RelayShieldService.ScanAsync`; ten przebieg nie był w RELAY TEST LAB,
  dlatego nie jest dowodem izolowanego testu SHIELD i nie został zaliczony.
  Testy używają unikalnych katalogów tymczasowych i sprzątają je w `finally`;
  nie zmieniano ustawień Defendera ani plików biblioteki gry. Nie powtarzać
  nieprzefiltrowanego przebiegu na hoście.
- Aktualny Release `dotnet test Relay.sln --no-restore --configuration Release
  --filter 'FullyQualifiedName!~Eicar'` zakończył się 661/661 PASS, bez
  pominiętych testów. To hostowa regresja bez testów EICAR, nie wynik VM.
- Dodano [eng/TestLab.ps1](../eng/TestLab.ps1) do automatyzacji Hyper-V:
  kontrola VM/dysków/sieci, sprawdzenie tożsamości gościa, manifest SHA-256,
  transfer PowerShell Direct, uruchomienie GUI w aktywnej sesji i odbiór logów
  oraz bazy. Usunięto błąd PowerShell 5.1 StrictMode dla skalarnego wyniku
  `Get-VM`, normalizując go do tablicy przed sprawdzeniem 0/1/wielu VM.
  Testy z atrapami w Windows PowerShell 5.1 / StrictMode potwierdziły obsługę
  pustych i pojedynczych wyników oraz fail-closed dla wielu VM, braku dysku,
  współdzielonego vSwitch i hostowego ISO. Parser przechodzi. Następnie
  autoryzowana sesja wykonała rzeczywisty przebieg Hyper-V
  `Relay1640-20261213-133034-139a40e6` z wynikiem PASS: isolation verified,
  gość `RELAY-TEST-LAB` / Windows 11 Pro x64 build 26300, bez podłączonego
  vSwitcha, a pakiet instalatora przeszedł manifest SHA-256. Widoczne okno
  Relay, kody instalacji/deinstalacji 0, usunięcie rejestracji i skrótu oraz
  baza utworzona przez aplikację zostały zweryfikowane. Baza zwróciła
  `integrity_check=ok`, zero FK errors i 35 tabel. Test EICAR nie był żądany
  (`EicarTestsRequested=false`, parametr nieprzekazany); ten przebieg nie
  stanowi dowodu testu SHIELD ani reakcji Defendera.
- Próba EICAR `Relay1640-20261213-134213-861415c7` zatrzymała się przed
  uruchomieniem testów: hostowy manifest zawierał wyłącznie
  `TestLabEicarRunner.exe`, a jego framework-dependent konfiguracja nie miała
  runtimeconfig ani bibliotek .NET. Gość zgłosił brak wymaganego runtime;
  raport nie zawiera wyników testów, więc nie jest to ani PASS, ani FAIL
  regresji SHIELD. `TestLab.ps1` został poprawiony: buduje i publikuje runner
  jako self-contained win-x64, waliduje runtimeconfig/deps i zależności
  projektów, przesyła kompletny katalog oraz weryfikuje manifest SHA-256.
  Lokalna walidacja potwierdziła 324 pliki, runtimeconfig z .NET 10,
  zależności Relay.Tests/Relay.App/Core/Infrastructure/GameProfiles i start
  apphost; nie uruchamiano testów EICAR na hoście. Rzeczywisty przebieg w VM
  był nadal wymagany w chwili tej próby; późniejszy dowód z 13:51 CET znajduje
  się w sekcji „Dowód z RELAY TEST LAB”.
- Przygotowano jednorazowy most do już autoryzowanej sesji PowerShell Direct,
  bez dodawania konta do `Hyper-V Administrators` i bez zapisywania poświadczeń.
  Most ma ograniczony protokół, używa chronionej kopii `TestLab.ps1`, nie
  buduje kodu ani nie uruchamia Pythona w podniesionym procesie. 13 grudnia
  o 14:05 CET `TestLabBridgeClient.ps1 -Status` zwrócił `Success=true`,
  otwartą sesję oraz gościa `RELAY-TEST-LAB`; hash chronionej kopii zgadzał
  się z bieżącym `TestLab.ps1`. Sam status potwierdza kanał i tożsamość
  gościa, nie stan izolacji ani wynik testu.
- Rozszerzono kod mostu o zamknięte `StageAssets` dla COTL, SHIELD, WALKI
  i UPDATES. Operacja przyjmuje wyłącznie nazwę zestawu, czyta pliki tylko
  z `artifacts\testlab-inputs\<set>`, odrzuca reparse points i niepoprawne
  ścieżki/metadane, ogranicza transfer do 30 GiB/50 000 plików/16 GiB na plik
  oraz weryfikuje manifest SHA-256 po stronie gościa. Cel jest stały:
  `C:\RelayTestLab\TestInputs\<set>\<RunId>`; transfer nie rozpakowuje ani
  nie uruchamia zawartości. Parser PS 5.1 i lokalne testy manifestu/metadanych
  przeszły. Przygotowano jawnie syntetyczne, nieszkodliwe archiwum do smoke
  testu samego transferu. Przebieg `Relay1640-20261213-151107-c7fbcbbd`
  zakończył się FAIL przed rozpoczęciem transferu: błędne rzutowanie rozmiaru
  manifestu w `-ArgumentList`; raport izolacji potwierdza, że gość nie otrzymał
  plików. Przyczynę poprawiono i ponownie zweryfikowano parser oraz fixture,
  ale broker chroni poprzednią kopię skryptu, więc potrzebny jest restart
  i ponowna próba. To nie jest wynik SHIELD. W `artifacts` nie znaleziono
  kopii COTL ani archiwów modów. 15:18 CET bieżące
- Po restarcie Bridge status potwierdził otwartą sesję `RELAY-TEST-LAB` i hash
  chronionego skryptu `D8F03CA7B4447447481F725537E54BFE23CF73BEBD8106D00E1FDE36FDF3CE0F`.
  Przygotowano lokalnie wyłącznie syntetyczne, nieuruchamialne zestawy SHIELD,
  WALKI i UPDATES: czyste/uszkodzone ZIP-y, inertny Godot PCK, Unity resource
  fixture, duplikaty ścieżek, parę wersji oraz błędne archiwa. Każdy zestaw
  przeszedł lokalną walidację limitów, metadanych i ścieżek.
- Rzeczywisty staging w VM zakończył się PASS dla trzech zestawów:
  `Relay1640-20261213-152834-760c62ec` (SHIELD, 4 pliki/1 138 B,
  manifest SHA-256 `FEAA31872FC89CC1EED9C8CD4BB58793AF5476BEF6A4F12F4D340CC8A4B17B24`),
  `Relay1640-20261213-152835-e859a5b4` (WALKI, 6 plików/2 249 B,
  `4A97BF71EC203ED211C0806C8BF607629D686B65B4DBB65DE9980388720BC6E1`) oraz
  `Relay1640-20261213-152836-c7e5dd92` (UPDATES, 9 plików/2 242 B,
  `8A1897FDB3168352A0E7DF8A5D60CB63800C241C1A916D802189CF076C1BF345`).
  Wszystkie raporty stwierdzają `IsolationVerified=true` i
  `ExecutedGameOrModCode=false`. Zalicza to transfer i integralność fixture’ów,
  nie funkcjonalny test SHIELD/WALKI/aktualizacji.
- Przygotowano rozdzielenie Bridge na chroniony, stały Protected Core i
  niepodniesiony `TestLabRunner.ps1`. Core udostępnia wyłącznie stałe operacje
  `StartOfflineSuite`, `GetRunStatus`, `StopRun` i `CollectRun`, kluczowane
  poprawnym RunId; nie przyjmuje poleceń ani tekstu skryptów. Operacja `Run`
  przyjmuje jedynie ścieżki artefaktów w dopuszczonych katalogach.
  Start weryfikuje manifest oraz SHA-256 pełnego self-contained publish i
  uruchamia wyłącznie `TestLabScenarioRunner.exe` z osobnej, nieadministracyjnej
  sesji PowerShell Direct. Runner tworzy katalog przebiegu używając swoich
  istniejących uprawnień; skrypt nie nadaje dodatkowych uprawnień ani nie
  zmienia ACL. Status jest trwały, anulowanie używa znacznika RunId, a
  raporty/logi mają limity rozmiaru.
- Lokalna weryfikacja nowej ścieżki: wszystkie cztery skrypty PowerShell 5.1
  parsują się poprawnie; `TestLabScenarioRunner` Release win-x64 zbudował się
  z 0 ostrzeżeń i 0 błędów; niepodniesiony `TestLabRunner.ps1 -Action Build`
  opublikował 329 plików (133 061 531 B), self-contained
  `.NETCoreApp,Version=v10.0/win-x64`, EXE SHA-256
  `E1CCEF6BCC683F0D9E12D86838268E2E4B26299DDBD325F143EE2AB7F3553620`,
  assembly DLL SHA-256
  `D15DF1FA4F148CF787911729912E82DB1BCC45866BCDFCE80C42AA7B428985A9`.
  Runner odrzucił nieobsługiwane argumenty kodem 2 przed uruchomieniem
  scenariuszy. To potwierdza kompilację/publish i ograniczenie argumentów na
  hoście, nie wykonanie w VM.
- Wciąż brak wykonania nowego asynchronicznego runnera w VM. Do startu wymagana
  jest osobna sesja do zwykłego (nieadministracyjnego) konta gościa; istniejąca
  `$s` może pozostać sesją transferową Core. Zmiany Core/protokołu wymagają
  jednego przygotowanego restartu. Do czasu potwierdzenia nowego hasha przez
  `Status`, izolacji, tożsamości runnera i odebrania raportu testy funkcjonalne
  SHIELD/WALKI/UPDATES pozostają niewykonane i niezaliczone. Ostatnie
  read-only `TestLabBridgeClient.ps1 -Status` z VS Code zakończyło się timeoutem
  Named Pipe; nie potwierdza to stanu VM ani aktywnego Protected Core.
- Odczyt punktu `RELAY LAB READY` przez Hyper-V z bieżącego procesu został
  odrzucony z powodu braku uprawnień. Jego istnienie nie zostało potwierdzone;
  zmieniony Bridge sprawdzi je przy starcie autoryzowanym administracyjnie i
  nie przywraca checkpointu.
- Naprawiono wiązanie sesji staging/runnera, przekazywanie nazwanych parametrów
  klienta i raportowanie błędu staging. Lokalny test skryptów przeszedł cztery
  kontrole z atrapami; kompilacja `dotnet build Relay.sln --no-restore`:
  0 błędów i ostrzeżeń; celowane testy Godot bez EICAR: 5/5 PASS. Nie są to
  wyniki VM ani potwierdzenie transferu obecnej kompilacji.
- Przegląd bezpieczeństwa wskazał brak niezależnego zaufania do skryptu
  wykonywanego na hoście z uprawnieniami administratora, niepełną kontrolę
  członkostwa runnera w administratorach oraz brak automatycznego dowodu
  czystego stanu VM. Wprowadzono niezależny hash kodu Bridge w bloku startowym,
  obowiązkowy zatwierdzony hash `TestLab.ps1`, kontrolę SID tokenu i grup
  autoryzacji lokalnego konta `RelayTestRunner`. Lokalnie odrzucono zmieniony
  hash, a enumeracja grup bieżącego konta zakończyła się powodzeniem; nie
  zweryfikowano jeszcze tych kontroli w gościu.
  Potwierdzenie stanu czystego nadal należy do operatora; istnienie punktu nie
  jest takim dowodem. Bez dostępu do działającego Bridge nie sprawdzono
  rzeczywistych ścieżek, uprawnień VM ani potencjalnych wyścigów reparse.
- Dodano tryb bieżącej bazy `CurrentStateCleanlinessUnknown` i read-only
  inspekcję tożsamości gościa, izolacji Hyper-V oraz stanu Defendera przed
  uruchomieniem Bridge. Tryb nie twierdzi, że checkpoint przywrócono ani że
  system jest czysty; dopuszcza staging i stały zestaw offline, blokując
  instalator/smoke/EICAR bez potwierdzonej czystej bazy. Siedem lokalnych
  kontroli skryptów PASS, celowane testy bez EICAR 5/5 PASS; brak dotąd
  wyniku tej inspekcji z VM.
- Bridge wykonał inspekcję VM `RELAY-TEST-LAB`: system Windows 11 Pro build
  26300, brak podłączonych przełączników, zweryfikowany łańcuch wirtualnych
  dysków, punkt `RELAY LAB READY` istnieje; usługa, antywirus i ochrona
  rzeczywista Defendera aktywne, sygnatury `1.465.72.0`. Status wskazuje
  `CleanInstallationVerified=false` i `CheckpointRestored=false`. Sesja
  runnera jest otwarta, a kontrola konta wykazała brak administratora.
- Próba offline `Relay1640-20261213-171430-cb4c31ac` miała wynik `BLOCKED`
  przed wykonaniem kodu testowego; kod PowerShell przekazał zapis rzutowania
  zamiast SID sesji. Zabezpieczenie runnera odmówiło uruchomienia. Odebranie
  statusu/diagnostyki przez Bridge działało, brak raportu testów gościa. Błąd
  poprawiono przez wcześniejsze obliczenie SID; osiem lokalnych kontroli
  skryptów i kompilacja Relay zakończyły się PASS. Poprawiona chroniona migawka
  została następnie uruchomiona po restarcie i zweryfikowana w VM; wyniki
  kolejnych przebiegów opisano poniżej.
- Przebieg `Relay1640-20261213-172254-5452fc18` wykonał w VM 12 kroków:
  11 PASS i 1 FAIL. Przyczyną FAIL było błędne oczekiwanie `false` przekazane
  przez runner do istniejącego testu IoStore, którego parametr testowy dla
  kompletnej pary wymaga `true`. Poprawiono runner, bez zmiany zachowania
  produktu; 9 wariantów IoStore przeszło następnie na hoście.
- Ponowiony przebieg `Relay1640-20261213-172456-4706a604` przeszedł 12/12.
  Rozszerzony przebieg `Relay1640-20261213-172627-0079390a` przeszedł 27/27
  w VM: weryfikację trzech manifestów, skan czystego syntetycznego archiwum
  SHIELD, kontrole fixture'ów i regresje syntetyczne Godot, Unreal, Unity oraz
  podglądu aktualizacji, w tym 9 wariantów par IoStore. SHA-256 odebranego
  `offline-suite-report.json`:
  `0369E3F1AA01652DABC05BF4BBC5A5D7F8FE86AD21FFD0BBE216D5AF6E43A468`.
  WALKI/UPDATES fixture checks same w sobie sprawdzają zawartość archiwów,
  nie rzeczywiste wdrożenie ani aktualizację moda. Skan czystego archiwum nie
  dowodzi reakcji Defendera na zagrożenie. Nie uruchamiano gry ani kodu modów.
- Oba przebiegi skopiowały raport gościa na hosta, ale aktywna wersja Bridge
  zgłosiła błąd `CollectRun` po kopiowaniu, ponieważ obiekt raportu startowego
  nie miał pola `CompletedUtc`. Status procesu i raport gościa potwierdzają
  wynik, natomiast formalny raport odbioru nie został utworzony, a hostowy
  `host-report.json` pozostaje `RUNNING`. Poprawiono dodawanie właściwości i
  przetestowano lokalnie scenariusz jej braku (9 kontroli skryptów PASS);
  poprawka nie była wówczas aktywna w uruchomionym chronionym Bridge.
  Po następnym uruchomieniu managera formalnie odebrano oba raporty bez
  powtarzania zaliczonych testów. Build rozwiązania: 0 błędów i ostrzeżeń;
  odpowiednie testy hosta GE/UE/UN/IoStore: 26/26 PASS, bez EICAR.
- Po zgłoszeniu przez operatora błędów sumy i odmowy dostępu aktualny klient
  otrzymał timeout, a potok Relay nie był widoczny z niepodniesionej sesji.
  To nie pozwala ustalić stanu wszystkich procesów ani faktycznego źródła
  poprzedniej odmowy. Na osobnym, losowym potoku z tymi samymi ustawieniami
  próba utworzenia drugiego serwera odtworzyła `UnauthorizedAccessException`;
  konflikt jest możliwą przyczyną, nie potwierdzoną diagnozą tamtego zdarzenia.
  Poprzedni hash Bridge różnił się od aktualnego po poprawce `CollectRun`;
  obecnie odciski w instrukcji odpowiadają plikom.
- Przygotowano managera ponawiającego wyłącznie wcześniej zatwierdzone bajty
  Bridge, używającego istniejących otwartych sesji oraz chronionego logu i
  mutexu. Nowy kod nie przejmuje ani nie zatrzymuje nieznanej instancji,
  nie odzyskuje zamkniętej sesji bez uwierzytelnienia i nie uruchamia zmienionego
  kodu uprzywilejowanego. Poprawiono także retry typowanych, również
  zlokalizowanych błędów połączenia i opóźniono komunikat gotowości do
  faktycznego utworzenia potoku. 12 lokalnych kontroli skryptów PASS; build
  0/0, hostowe regresje 26/26 PASS. W chwili przygotowania manager i odbiór
  po restarcie nie były jeszcze przetestowane w działającej VM; wyniki
  późniejszej weryfikacji podano poniżej.
- Manager uruchomiono w autoryzowanym terminalu. Status potwierdził otwartą
  sesję `RelayTestRunner` bez uprawnień administratora, brak przełączników
  sieciowych i aktywnego Defendera; czystość bieżącego systemu nadal jest
  nieznana. Raporty przebiegów 12/12 i 27/27 odebrano ponownie przez
  `CollectRun` z wynikiem PASS i zgodnym SHA-256. Automatycznego restartu po
  awarii nie sprawdzano przez rzeczywiste przerwanie managera lub sesji.
- W kolejnych partiach VM wykonano wyłącznie syntetyczne przypadki:
  `Relay1640-20261213-174101-8fcf16a5` (`Operations`, 19/19, w tym 15
  testów BAG, zależności, dziennika aktualizacji i SMART REPAIR; SHA-256
  raportu `EBA5FD9AFAAA3CBCDE8529ADC46691F5A9547A4098FE29EEC605330975795A92`);
  `Relay1640-20261213-174243-96100af5` (`Safety`, 18/18, w tym 14
  testów STORAGE, BACKUP, rollback i bramek współbieżności; SHA-256
  `453C0EB5E913297482F4D71288B47E0795922CC102867F4DB3617B491C521726`);
  `Relay1640-20261213-174406-4e802d1b` (`ShieldFlow`, 14/14, w tym 10
  testów Safe Scan i odzyskiwania; SHA-256
  `F3B787958C152F1D6A68E03C2B3BAEAE08ABBB48D69EAC744BAAFA1B2B9A4792`).
  Pozostałe cztery kroki każdej partii sprawdzają konfigurację i manifesty.
  Safe Scan używa atrapy skanera, a część testów BAG/repair używa atrap
  usług; wyniki nie potwierdzają reakcji Defendera ani operacji na rzeczywistej
  grze. Raporty odebrano przez Bridge; stderr we wszystkich trzech jest pusty.
  Hostowa regresja operacji: 39/39; wybrane testy Safe Scan: 10/10; build
  0 błędów i 0 ostrzeżeń. Nie wykonywano EICAR na hoście.
- Dalsze partie VM, każda z czterema krokami walidacji konfiguracji i manifestów:
  `Relay1640-20261213-174624-2b59aebd` (`Analysis`, 22/22: graf zależności,
  SORT, zgodność i diagnostyka; SHA-256
  `38379CCFBFCEC94076C1B1AAE9D71C4490DDFC6E56F2EBA00203D5EAADC267B3`);
  `Relay1640-20261213-174758-aeff0c0a` (`ConnectOffline`, 20/20: dopasowania,
  retry, anulowanie, sumy i przekierowania na atrapach HTTP; SHA-256
  `90B71A1F462C35B0578BFEC001D36F653574B77D2248607C972A074883D4043C`);
  `Relay1640-20261213-174907-cbc125f8` (`UpdateSafety`, 33/33: syntetyczny
  preflight GE/UE/UN, mapowania Unity i weryfikacja dowodów SHIELD; SHA-256
  `C9FAF03901C411D609A61B5DB457DD6D8DDDCE62B0F714DCC5CACEC02820A208`);
  `Relay1640-20261213-175029-cb178177` (`Engines`, 15/15: statyczne
  rozpoznawanie GE/UE/UN i cache na syntetycznych plikach; SHA-256
  `5BA493D09D1C057141993AC2643CAF38FD72E9F3419222F72FE55D62CC6B67C2`).
  Żadne syntetyczne pliki wykonywalne gry nie były uruchamiane. CONNECT nie
  używał sieci, a testy dowodów SHIELD korzystały z kontrolowanych wyników
  skanowania; nie potwierdzają one testów online ani wykrywania zagrożeń.
  Łącznie siedem nowych partii dało 141/141 kroków, w tym 113 scenariuszy
  i 28 kontroli konfiguracji/manifestów. Wszystkie raporty odebrano przez
  Bridge, ich stderr jest pusty. Hostowe regresje preflight 30/30, wykrywania
  silników 20/20; build 0 błędów i ostrzeżeń.
- Kolejne partie RELAY TEST LAB, każda z czterema kontrolami konfiguracji
  i manifestów: `Integrity` — 32/32, w tym testy SQLite i konfliktów oraz
  15 pomiarów WALKI (`Relay1640-20261213-175345-8e8e57d0`, SHA-256 raportu
  `6A081C9EF61A1EE977B712E93A7E46734EF92F0C5EFE1368CDAB640A8369F6E0`);
  `Presentation` — 19/19, w tym logika nawigacji, powiadomień i zachowania
  przycisku (`Relay1640-20261213-175451-5adde98b`, SHA-256
  `290923C31E423E6A69DE88AB92CCE7CFE525D7E2290438D9CFEE34C86240150A`);
  `Recovery` — 19/19, w tym syntetyczny rollback aktualizacji, odzyskiwanie
  instalacji i blokady podczas odzyskiwania startowego
  (`Relay1640-20261213-175634-6b1bffbb`, SHA-256
  `24BE5AE1CB060DA78DCAB01C8738D4F04FEB9ED16ECE17F169BA2A1990623762`);
  `Storage` — 15/15, w tym ochrona zmodyfikowanych wdrożeń, archiwów
  i kopii oraz obsługa uszkodzonej historii napraw
  (`Relay1640-20261213-175819-12b1132c`, SHA-256
  `2BDD914331308E04FC6BCAC2AF2A56538710810C703D97B5B3C66D0B4982EF7F`).
  Wszystkie cztery raporty odebrano przez Bridge, ich sumy zweryfikowano na
  hoście, a stderr jest pusty. Razem z wcześniejszymi siedmioma partiami:
  226/226 kroków, w tym 182 scenariusze i 44 kontrole konfiguracji/manifestów.
  Nowe testy hostowe: 40/40, 15/15 oraz 11/11; build rozwiązania bez błędów
  i ostrzeżeń. Test SQLite dotyczący busy timeout ustawia go samodzielnie,
  więc nie potwierdza wartości domyślnej produkcji. Testy prezentacji nie
  są wizualnym przeglądem UI ani skal DPI.
- Użytkownik wskazał lokalną instalację COTL. Przygotowano osobną kopię
  plików gry i sześć znalezionych archiwów modów; SHA-256 3 784 plików gry
  i sześciu archiwów zgadza się z odczytanymi źródłami na hoście. Ze względów
  prywatności i izolacji pominięto istniejący loader z konfiguracją, log
  oraz katalog debugowy. Kopia nie jest potwierdzoną czystą ani kompletną
  instalacją. Wersje i strony modów odczytano z lokalnych manifestów, bez
  potwierdzenia ich pochodzenia online. Pełny scenariusz COTL pozostaje
  niewykonany.
- Transfer COTL do RELAY TEST LAB `Relay1640-20261213-180348-3f4270a9`:
  3 791 plików, 3 699 166 801 B, manifest SHA-256
  `6ED22BDEC950F0AA3D72B206C56C1E60CF05BB3F56B610D2F2E9267CFFEB747E`;
  Bridge potwierdził hashe po stronie gościa, bez wykonywania kodu gry/modów.
  Pierwszy statyczny przebieg `Relay1640-20261213-181408-9d15d4c9` zakończył
  się FAIL: walidator runnera zabraniał również binariów w kopii gry. Zawężono
  wyjątek do plików EXE/DLL wyłącznie w katalogu `COTL\Game`; nadal nie są
  one uruchamiane. Ponowienie `Relay1640-20261213-181509-058c68e0` dało
  7/7 kroków (pięć kontroli i dwa scenariusze), raport SHA-256
  `B110CE7D4D5D580023D3D28A78F80E61740A6E875C2CACDE58BE9E3CE16073E2`.
  Relay rozpoznał Unity 2022.3.62 Mono x64 i zgodnie z manifestem odczytał
  identyfikator oraz zależność COTL API 0.2.13. Analizowano tylko manifest,
  nie DLL pluginu; nie testowano instalacji ani uruchomienia gry. Po poprawce
  build zakończył się bez błędów/ostrzeżeń, a celowane testy hostowe 2/2.
  Razem dwanaście uwzględnionych partii VM: 233/233 kroków, w tym 184
  scenariusze i 49 kontroli konfiguracji/manifestów; nie obejmuje to
  nieudanego przebiegu ani dowodu pełnego scenariusza 1–20.
- `CotlImport`, RELAY TEST LAB `Relay1640-20261213-185945-8faf2025`: 11/11
  kroków, w tym pięć kontroli i sześć scenariuszy; raport SHA-256
  `519522A9A8815167D479F773696563AA9CAD3902D41697D030D19BAD18132985`.
  W osobnej bazie i magazynie Relay zarejestrowano kopię COTL oraz zaimportowano
  rzeczywiste archiwa COTL API 0.2.13, COTL JSONLoader 0.1.1, Trait Control
  0.1.8 i NothingNegative 1.0.0. Relay użył Defendera `1.465.72.0` do skanu
  każdego archiwum i wypakowanej zawartości; wyniki CLEAN oraz ich bieżący stan
  zapisano i sprawdzono. Zweryfikowano SHA-256 kopii archiwów, zapisane
  identyfikatory, status niezainstalowany, `integrity_check=ok` i brak błędów
  `foreign_key_check`. Każdy mod miał jeden statycznie rozpoznany plugin.
  Nie wdrożono ani nie wykonano modów; ten wynik nie potwierdza ich działania
  w grze, wykrywania zagrożeń przez Defender ani pełnego scenariusza 1–20.
  Celowane testy hostowe 3/3; build rozwiązania bez błędów i ostrzeżeń.
  Łącznie 244/244 kroków zaliczonych w 13 partiach: 190 scenariuszy
  i 54 kontrole; nie obejmuje to poprzedniego nieudanego przebiegu.
- `CotlCheck`, VM `Relay1640-20261213-190405-abbaa61a`: 9/9 kroków,
  raport SHA-256
  `C2D1765DC112F27E6170CC92AD95F6D210600B6871D501143CB7D3AD50A03D1E`.
  Skopiowano bazę zakończonego importu przez SQLite backup, bez powtarzania
  importów. CHECK na czterech nieaktywnych modach wykazał brak wymaganej przez
  Trait Control paczki `p1xel8ted-BepInEx_Configuration_Manager`; wynik
  zapisano i ponownie odczytano. SORT uznał kolejność za niewymaganą.
  Potwierdzono brak problemów weryfikacji wdrożenia dla nieaktywnej biblioteki.
- Oficjalna strona Thunderstore wskazała Configuration Manager 18.4.1.
  Pobrano tę wersję na hoście bez uruchamiania; SHA-256 archiwum
  `3B64FC428CDB89DAD3DE608D7D3EBD4C6EB145D0407786DEE0731B1392839FA9`.
  Transfer do VM `Relay1640-20261213-190604-e5221d57` zakończył się PASS;
  SHA-256 manifestu
  `2E7F6E352DDBAF96ED3809BBF7D63AC48D5A03E8DB1D427D757D73C96586397E`.
  `CotlResolve` `Relay1640-20261213-190654-1038a9e5` dał 9/9 kroków;
  SHA-256 raportu
  `656EA738B95DDDEC49269C773B96A0C114FF00550DFB5B5B6572131192E4BAC2`.
  Relay zaimportował pakiet po skanach CLEAN Defendera i pozostawił go
  nieaktywnym. CHECK nadal podawał `Missing`: lokalny manifest nie zawiera
  namespace autora, a w offline VM źródło CONNECT nie zostało potwierdzone.
  Nie jest to dowód, że wymaganie rozwiązano lub że mod może być aktywowany.
  Nie wnioskowano tożsamości wyłącznie z podobieństwa nazwy; uruchomienia gry
  i modów nie było. Celowane hostowe regresje CHECK/SORT: 19/19 i 2/2;
  build bez ostrzeżeń i błędów. Łącznie 262/262 kroków w 15 zaliczonych
  partiach, w tym 198 scenariuszy i 64 kontrole.
- `CotlUpdate`, RELAY TEST LAB `Relay1640-20261213-190944-38a366fd`: 8/8
  kroków, raport SHA-256
  `1BD3EC3CBCC4EDE18AC7881D53D4FB1F01DCF2ADA7A8E3FEB2AE86EBCD41E4EE`.
  Relay przygotował rzeczywiste archiwum COTL API 0.3.4 jako aktualizację
  0.2.13 w odrębnym obszarze; Defender przeskanował archiwum i wypakowaną
  zawartość. Zweryfikowano zachowanie `Mod.Id`, hash starego archiwum,
  niezmieniony zapis starej wersji i graf zależności oraz hash nowego archiwum
  `136E917027FD218B2CC22980765A5DC61D664B288E6E8E5E2479A261F3212D6D`.
  Aktualizacji nie zastosowano; wynik nie potwierdza pełnego preflightu,
  wdrożenia ani rollbacku. Testy hostowe przygotowania: 2/2; build bez błędów
  i ostrzeżeń. Łącznie 270/270 kroków w 16 zaliczonych partiach, w tym 201
  scenariuszy i 69 kontroli.
- `CotlPlan`, RELAY TEST LAB `Relay1640-20261213-191242-5b45589d`: 8/8
  kroków, raport SHA-256
  `D1A831EBAEC2F425A254209A9E46C8DC202E1852DDB07B7DA1216A9F0764DE95`.
  Planowany CHECK/SORT dla hipotetycznie aktywnych COTL API i JSONLoader
  zwrócił odpowiednio `VersionMismatch` dla wymaganego API oraz `Invalid`
  dla kolejności. Zweryfikowano, że planowanie nie zmieniło zapisanych stanów
  modów, grafu ani zapisanej kolejności i nie zastosowało konfiguracji loadera.
  Jest to wynik symulacji, nie potwierdzona niezgodność w uruchomionej grze;
  znaczenie wersji deklaracji Thunderstore wymaga dalszej weryfikacji.
  Celowane hostowe regresje: 19/19, build bez błędów i ostrzeżeń. Łącznie
  278/278 kroków w 17 zaliczonych partiach, w tym 204 scenariusze i 74
  kontrole.
- `CotlLoader`, VM `Relay1640-20261213-191625-474acc9b`: 9/9 kroków,
  raport SHA-256
  `131DDE217FB8BB72C5E1796C48B4191373E2DC99D11F3BD957885B0729E7D012`.
  Lokalne archiwum BepInEx Windows x64 5.4.23.5 miało rozmiar i SHA-256
  `82F9878551030F54657792C0740D9D51A09500EEAE1FBA21106B0C441E6732C4`
  zgodne z [oficjalnym wydaniem GitHub](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.5).
  Relay przeskanował je Defenderem i przygotował w osobnym magazynie;
  ponownie zweryfikowano manifest i hashe kopii gry. Loader nie został
  zainstalowany ani uruchomiony; nie jest to pełny test przygotowania przez
  sieciowy wybór wersji ani instalacji.
- Naprawiono nieuprawnione traktowanie wersji pakietu o nieznanej semantyce
  jako dokładnego ograniczenia. Rozbieżna wersja daje teraz `Unknown`, a jawne
  ograniczenia nadal są sprawdzane. Kod klienta
  [r2modman](https://github.com/ebkr/r2modmanPlus/blob/develop/src/utils/DependencyUtils.ts)
  opisuje brak formalnej specyfikacji i różne zachowanie dla modów oraz
  modpacków; nie przyjęto więc arbitralnie semantyki minimum. Wcześniejsze
  wyniki CHECK oraz migawki SORT/kompatybilności wymagają ponownego
  obliczenia, bez usuwania zachowanych powiadomień. Powyższy historyczny
  `VersionMismatch` nie jest aktualnym potwierdzeniem niezgodności.
  Łączna regresja CHECK, SORT, kompatybilności, powiadomień i wyszukiwania:
  95/95. Build bez ostrzeżeń/błędów.
- Po poprawce `CotlPlan` w VM `Relay1640-20261213-191914-ee513d63`
  przeszedł 8/8. Po dodaniu wersjonowania migawek `CotlCheck`
  `Relay1640-20261213-192111-ceb0eb05` przeszedł 9/9, a `CotlPlan`
  `Relay1640-20261213-192212-f950b8bc` 8/8. Dodatkowy przebieg ze
  szczegółami SORT `Relay1640-20261213-192318-720d096b` dał 8/8;
  SHA-256 raportu
  `3F973672E391104E9C73FE13B3C3F20EC52DD1EBAA738C9625B46CB8A7B63B78`.
  Planowany CHECK wskazuje `Unknown` dla wersji API. SORT pozostaje `Invalid`
  w hipotetycznym planie m.in. z powodu niezainstalowanego BepInExPack;
  pozostałe niejednoznaczne odwołania DLL mają `CannotDetermine`. Nie
  aktywowano modów ani nie wykonano gry. Łącznie 320/320 kroków w 22
  zaliczonych partiach, w tym 221 scenariuszy i 99 kontroli; powtórzenia
  po poprawce i dla ustalenia przyczyny SORT są uwzględnione osobno.
- Testy celowane STORAGE i usuwania: 23/23; wcześniejsze testy obejmowały też
  przełączanie BAG-ów. Są to odizolowane testy automatyczne, nie pełny
  scenariusz na rzeczywistej grze.
- Bieżące `dotnet list Relay.sln package --vulnerable --include-transitive --no-restore`
  zgłosiło zero podatnych pakietów we wszystkich pięciu projektach. Skan
  wybranych wzorców sekretów w plikach tekstowych repozytorium i niezależna
  kontrola nazw / wybranych ścieżek ZIP nie wykazały trafień. Nie są to pełny
  audyt bezpieczeństwa, licencji ani dowód braku dowolnych sekretów.

## Status mechanizmów

| Obszar | Status | Dowód i brakujące sprawdzenia |
|---|---|---|
| Architektura i bezpieczeństwo | PARTIAL | Kompilacje, testy i kontrola zależności wykonane. Uzupełniający przegląd zmienionych obszarów znalazł i doprowadził do naprawy błędów retry CONNECT oraz synchronizacji BAG; nie jest to pełny audyt bezpieczeństwa, licencji ani zasobów. |
| GE, UE, UN | PARTIAL | Automatyczne testy wykrywania i analiz przechodzą; brak pełnego testu rzeczywistych instalacji wszystkich silników. |
| SHIELD i Safe Scan | PARTIAL | W izolowanym przebiegu 13:51 CET wszystkie trzy regresje EICAR aplikacji przeszły; Defender był włączony, sygnatury `1.465.72.0`. To nie dowodzi niezależnego wykrycia przez Defender. Oficjalny test EICAR/AMTSO oraz Safe Scan pozostają niewykonane. |
| STORAGE i DEPLOYMENT | PARTIAL | Testy syntetyczne i regresje ochrony manifestów/kopii przechodzą; pełne operacje rzeczywistych modów, różne dyski i warunki uprawnień pozostają do sprawdzenia. |
| BACKUP, RESTORE i ROLLBACK | PARTIAL | Istnieją testy kopii, transakcji i odtwarzania na danych testowych; komplet awarii procesów i odzyskiwania rzeczywistych operacji nie został potwierdzony. |
| MECHANIZM i SORT | PARTIAL | Testy grafu, wymagań i kolejności wykonano automatycznie; wymagany pełny scenariusz z rzeczywistymi modami nie jest ukończony. |
| WALKI | PARTIAL | Testy syntetyczne GE/UE/UN, konfliktów i wspólnych plików przechodzą; skutki pełnego rozwiązania w rzeczywistej grze wymagają weryfikacji. |
| BAGI | PARTIAL | Testy przełączają trzy BAGI i przywracają konfigurację; aktywacja/dezaktywacja trzyma per-game operation gate przez preflight, zmianę konfiguracji i rollback. Regresja potwierdza, że konkurencyjna operacja nie może wejść w trakcie preflightu. Rzeczywiste wdrożenia i pełny restart wymagają sprawdzenia. |
| CONNECT i aktualizacje | FAIL | Timeout CONNECT jest traktowany jako przejściowy i trafia do istniejącej ograniczonej kolejki ponowień. Preflight aktualizacji nadal pokrywa tylko część rzeczywistych mapowań Unity i potencjalnych kolizji zasobów GE/UE/UN; trwały indeks WALKI opisuje poprzednią wersję. Luka pokrycia i testy online z autoryzacją oraz rzeczywistą aktualizacją wszystkich platform nadal blokują wydanie. |
| DIAGNOSTICS i SMART REPAIR | PARTIAL | SMART REPAIR weryfikuje wdrożenie przed zatwierdzeniem transakcji; błąd walidacji cofa pliki, a problemy przypisane innym modom nie blokują naprawy. Regresje obejmują rollback transakcyjny i niepowiązane wyniki. Pełne rzeczywiste scenariusze i przerwania operacji pozostają otwarte. |
| Relay Engine i synchronizacja | PARTIAL | Testy wskaźników, bramek i integracji przechodzą; pełna synchronizacja na rzeczywistej grze nie jest potwierdzona. |
| Rzeczywiste mody COTL end-to-end | NOT TESTED | Nie wykonano wymaganego pełnego scenariusza 20 kroków w izolowanej instalacji gry. Wcześniejsze analizy archiwów/API nie dowodzą poprawności wdrożenia ani grywalności. |
| UI, UX i powiadomienia | PARTIAL | Na jednym hoście wizualnie sprawdzono puste okno w czterech rozmiarach oraz okno dodawania gry w 1920×1080; poprzedni pakiet sprawdzono w 1080×720. Debug i zainstalowany Release uruchomiono z izolowanymi danymi. Dodatkowo w RELAY TEST LAB potwierdzono widoczne okno `Relay` w interaktywnej sesji gościa oraz poprawne zamknięcie procesu. To nie pokrywa pozostałych ekranów, pełnej biblioteki ani skal DPI. |
| Wydajność i stabilność | FAIL | Wcześniejszy test przełącznika animacji odnotował spadek z 70,78% do 5,64%, ale nie jest profilem on-CPU aktualnego kandydata i nie rozstrzyga jego najdroższej ścieżki. Późniejsze profile `dotnet-trace` mierzą wall-clock thread-time, więc nie potwierdzają ani nie wykluczają przyczyny w rendererze, animacjach, obserwatorze SHIELD czy zadaniach w tle. Domyślne obciążenie CPU pozostaje za wysokie i nie wprowadzono optymalizacji kosztem wyglądu. Pięć niezależnych procesów Release dla 0/10/100/1 000/10 000 syntetycznych modów dało mediany 30,53/35,80/42,67/44,01/99,60 ms; zakresy to odpowiednio 27,15–36,89/34,29–42,17/40,60–48,88/42,10–47,30/93,52–108,98 ms. Pomiar 15.5 (49,66 ms) nie ma porównywalnych warunków; brak pełnych pomiarów UI/GPU i długotrwałego obciążenia. |
| Instalator i pakiet | PARTIAL | Historyczny instalator 16.4.0 (SHA-256 `6AC886ED98716F9EC30B8679A8BEA02540094B509A51F9AD4D7932759BB81592`) przesłano i zweryfikowano w odizolowanym Hyper-V. Relay pokazał widoczne okno, zamknął się kodem 0; instalacja i deinstalacja zakończyły się kodem 0, a katalog, skrót i rejestracja zostały usunięte. Nie dowodzi to instalacji bieżącego kandydata `keyboard`. Nie testowano aktualizacji, przerwania ani ograniczonych uprawnień. |
| Licencje i podpis | PARTIAL | Dla faktycznego pakietu win-x64 sprawdzono 29/29 licencji runtime i zgodnych wpisów w notach. Lokalny Inno Setup 6.7.3 ma licencję dopuszczającą zastosowania komercyjne, ale FAQ prosi komercyjnych użytkowników o zakup; wymaga wyjaśnienia komunikat „Non-commercial use only”. Nexus wymaga rejestracji aplikacji publicznej, a w mod.io pobieranie treści wymaga zgody użytkownika; w kodzie Relay nie znaleziono takiego przepływu. Prawa do Relay/grafik i zgodność platform pozostają niepotwierdzone, a pakiet jest niepodpisany. |

Pięć osobnych procesów Release bieżącego kodu dla każdego rozmiaru biblioteki
dało mediany WALKI:

| Syntetyczne mody | Mediana | Zakres | Alokacje na przebieg |
|---:|---:|---:|---:|
| 0 | 30,53 ms | 27,15–36,89 ms | 40 232 B |
| 10 | 35,80 ms | 34,29–42,17 ms | 45 240–57 600 B |
| 100 | 42,67 ms | 40,60–48,88 ms | 88 864 B |
| 1 000 | 44,01 ms | 42,10–47,30 ms | 520 872 B |
| 10 000 | 99,60 ms | 93,52–108,98 ms | 4 943 336 B |

Dla 10 000 modów working set procesu wyniósł 105 107 456–105 234 432 B;
mediana czasu CPU procesu 93,75 ms. Bieżące stałe koszty znacznie różnią się
od wcześniejszych lokalnych pomiarów; cache, obciążenie i warunki hosta nie
były kontrolowane. Wobec wyniku 15.5 wynoszącego 49,66 ms nie można orzec
regresji na podstawie nieporównywalnych przebiegów; wydajność pozostaje otwarta.

Sześć dodatkowych przebiegów Release poprzedniej wersji, każdy w osobnym
procesie testowym, dało mediany WALKI: 0 modów 1,93 ms (1,54–2,24),
10 modów 6,12 ms (5,78–6,80), 100 modów 38,10 ms (35,99–42,35),
1000 modów 9,08 ms (7,90–10,01), 10 000 modów 63,48 ms (56,91–68,52).
Przypadek 100 modów wykonywał się jako pierwszy i obejmuje efekt JIT. Stan
cache systemu nie był kontrolowany, a wersja 15.5 nie istnieje jako osobny
commit do równoległego pomiaru; wynik nie rozstrzyga regresji.

W RELAY TEST LAB wykonano również po trzy kolejne pomiary WALKI w jednym
procesie runnera dla 0/10/100/1 000/10 000 syntetycznych modów. Zakresy
czasu wyniosły odpowiednio 1,60–2,09 / 7,26–9,90 / 7,19–7,37 /
9,49–10,47 / 22,68–92,61 ms. Test sprawdza własne progi czasu; pomiary
obejmują rozgrzany proces, niekontrolowany cache i syntetyczne dane, dlatego
nie rozstrzygają wcześniejszej różnicy ani nie zastępują testów dużej
rzeczywistej biblioteki, długiego obciążenia czy UI/GPU.

## Naprawione problemy

- Niepełny lub zbyt duży fingerprint nie jest używany do odczytu ani zapisu
  cache wykrywania silnika.
- Poprzedni pakiet zawierał w trzech bibliotekach lokalne ścieżki do PDB:
  publikowanie ponownie wykorzystało wyniki kompilacji przyrostowej pomimo
  wyłączenia symboli debugowania. Pakowanie wymusza teraz pełną kompilację
  z wyłączonymi symbolami i sprawdza pliki binarne pod kątem ścieżek
  repozytorium i profilu. Sprawdzono wykrywanie ASCII i UTF-16 także na granicy
  bloków odczytu. Niezależne sprawdzenie bieżącego ZIP nie znalazło ścieżek
  lokalnego profilu ani nazw wybranych plików baz, PDB i EICAR; nie dowodzi
  to jednak braku wszystkich możliwych danych prywatnych lub sekretów.
- Błędy czyszczenia plików i katalogów tymczasowych są zgłaszane; błędy
  zatrzymania procesu SHIELD są logowane, a uszkodzona historia SMART REPAIR
  nie jest przedstawiana jako pusta.
- Timeout CONNECT trafia do ograniczonej kolejki ponowień zamiast blokować
  kolejne wyszukiwania do końca sesji aplikacji.
- Aktywacja i dezaktywacja BAG trzymają per-game operation gate przez operacje
  ochronne oraz zmianę/przywrócenie konfiguracji; aplikowanie konfiguracji ma
  jawny wariant wymagający już posiadanej bramki.
- SMART REPAIR uruchamia weryfikację wdrożenia przed zatwierdzeniem transakcji
  instalacji. Błąd dotyczący naprawianego moda wycofuje wdrożone pliki przez
  istniejący dziennik i hash-verified rollback; problemy jawnie przypisane
  innym modom nie powodują fałszywego niepowodzenia tej naprawy.
- Nieznany istniejący katalog STORAGE nie otrzymuje nadpisanego manifestu.
  Duplikaty identyfikatorów katalogów są zgłaszane zamiast arbitralnego wyboru.
  Rekord moda pozostaje zachowany, jeśli wskazanego katalogu archiwum nie da
  się zabezpieczyć przed usunięciem lub jeśli archiwum leży poza tym katalogiem.
  Wcześniejszy test tego błędu nie dochodził do usuwania; poprawiony test
  potwierdza wywołanie zabezpieczenia i zgłoszenie błędu.
- Przy brakującym wymaganym manifeście katalogu gry lub moda czyszczenie kopii
  odzyskiwania jest odkładane. Test odtworzył wcześniejsze usunięcie kopii
  innego moda, po czym potwierdził zachowanie kopii po poprawce.
- WALKI nie uznaje już aktywnego pliku za współdzielony, jeśli jego rzeczywisty
  SHA-256 lub rozmiar nie zgadza się z którymkolwiek wpisem właściciela albo
  plik jest zablokowany. Wynik pozostaje Unknown, a rzeczywisty odczytany hash
  pozostaje w indeksie. Test odtworzył fałszywy SharedFile; dodatkowo sprawdza
  poprawny wspólny plik oraz zmianę bajtów przy zachowaniu rozmiaru i czasu.
- Analiza statyczna INI Unreal zachowuje aktualną sekcję dla kolejnych wpisów
  i pomija komentarze. Test odtworzył błędne konflikty kluczy z różnych sekcji
  i komentarzy, a następnie potwierdził wykrycie różnych wartości tego samego
  klucza w tej samej sekcji. Powtarzające się wpisy o różnych wartościach
  pozostają Unknown także w indeksie SQLite. Są to syntetyczne dane testowe.
- Podgląd WALKI odświeża indeks i krawędzie wyłącznie w wycofywanej transakcji.
  Aktywność jest odczytywana w tej samej transakcji; konflikt dotyczący zmiany
  aktywności w planowanym BAG-u pozostaje Unknown, a nie potwierdzony. Testy
  sprawdzają też rollback po błędzie SQLite. Pełne indeksowanie przygotowanych
  zasobów i projekcja wszystkich konfliktów BAG-ów pozostają nieukończone.
- Odczyty indeksowanych zasobów archiwów GE/UE/UN oraz samodzielnych zasobów i
  bibliotek Unity są ograniczane podczas czytania, a nie tylko na podstawie
  deklarowanego rozmiaru. Testy odtworzyły znikanie dowodów dla dużego zasobu
  Godot i pliku Unity; po poprawce oba pozostają Unknown. Oddzielny test
  sprawdza dokładną granicę oraz przerwanie strumienia po jej przekroczeniu.
  Puste i ponadlimitowe biblioteki DLL w archiwach Unity również pozostają
  Unknown. Brak danych wspólnego zasobu Unity tworzy też krawędź Unknown i
  ostrzeżenie CHECK, zamiast znikać. Zestaw celowany przeszedł 88/88 testów.
- SMART RECOMMENDATION nie interpretuje niedostępnego grafu jako braku
  wymagających modów. Uwzględnia rozstrzygnięte identyfikatory oraz pośrednie
  wymagania, pomija opcjonalne, wymaga kompletnej i aktualnej zawartości do
  rekomendacji i nie proponuje wyłączenia modów z niezwiązanego konfliktu.
  Testy obejmują awarię grafu, częściową analizę i nieświeże archiwum.
- Zastosowanie decyzji konfliktu nie wyłącza moda wymaganego przez inne aktywne
  mody poza wyborem i wstrzymuje operację przy niepełnych lub nieświeżych danych.
  Wybrane mody są wyłączane od zależnych, wynik trafia do repozytorium, a błąd
  uruchamia odwrotny rollback z informacją o niepowodzeniu przywrócenia. Jeden
  izolowany test usuwa faktyczny plik testowy, sprawdza archiwum, SQLite i
  rejestr wdrożeń przy symulowanym grafie konfliktu; rollback jest symulowany.
  Bezpośrednia weryfikacja obejmuje konflikty; synchronizacja CHECK/SORT jest
  osobna. Nie testowano tego na rzeczywistej grze.
- Przed wyłączeniem ponownie porównywana jest migawka modów i grafu z SQLite
  bez polegania na krótkotrwałym cache. Plan nie może wyłączać niezwiązanych
  modów, a niepewne wyniki między pozostałymi aktywnymi modami nie są
  przedstawiane jako zweryfikowane. Test obejmuje również zewnętrzną zmianę
  bazy przy nieaktualnym cache oraz zmianę grafu podczas oceny.
- Test interfejsu potwierdza przekazanie zaktualizowanego stanu aktywności do
  CHECK po decyzji konfliktu; osobny test rzeczywistej usługi CHECK potwierdza
  zapis wyniku SORT. Pięć testów celowanych przeszło w Debug i Release. Nie
  jest to kompletny test tej ścieżki end-to-end ani test rzeczywistej gry.
- Główna ścieżka preflight aktualizacji blokuje nowy potwierdzony konflikt
  zwrócony przez WALKI; wcześniejsze konflikty i niepewne wyniki nie są błędnie
  traktowane jako nowy potwierdzony konflikt. Hipotetyczne konfiguracje nie
  nadpisują zapisanego wyniku CHECK. Ostrzeżenie informuje, że analiza samej
  przygotowanej nowej zawartości pozostaje nierozwiązaną luką.
- Planowany graf zależności wykrywa nowe potwierdzone deklaracje
  niekompatybilności, także przy zmianie identyfikatora celu oraz w BAG-ach.
  Stare, niejednoznaczne lub niezweryfikowane dane nie są blokadą; porównywane
  migawki muszą być zgodne i są ponownie sprawdzane przed zmianami. Analiza
  zawartości plików nowej wersji pozostaje nieukończona.
- Test odtworzył zmianę rejestru grafu po jego odczycie, a przed wykonaniem
  planowanego CHECK. Ocena odrzuca teraz taki niespójny wynik.
- Przed potwierdzeniem niekompatybilności i ponownie przed zmianami sprawdzane
  są skróty archiwum i katalogu roboczego dotyczących jej modów. Testy wykryły
  zmiany bajtów mimo zachowania rozmiaru i czasu modyfikacji. Przekroczenie
  limitu 512 plików oznacza niepewność, a nie potwierdzoną zgodność.
- Dla obsługiwanych układów BepInEx i MelonLoader preflight dodatkowo porównuje
  nieutrwalane mapowania rzeczywistych plików przygotowanej, poprzedniej i innych
  wersji z wykorzystaniem istniejących inspektorów. Uwzględnia bieżący stan i
  BAGI, blokuje nowe potwierdzone kolizje ścieżek, nie blokuje wcześniejszych
  konfliktów ani identycznych plików i odrzuca nieświeże dowody. Testy są
  syntetyczne; kompletny preflight zasobów, GE/UE oraz układów niejednoznacznych
  (m.in. DLL poza drzewem BepInEx) pozostaje otwarty.
- Dla aktywnych modów porównanie Unity korzysta z rzeczywistych ścieżek
  Deployment Registry, weryfikuje SHA-256 i rozmiar źródeł oraz celów i ponawia
  sprawdzenie przed decyzją i zmianą plików. Testy odtworzyły fałszywy konflikt
  i przeoczony konflikt przy ścieżkach innych niż przewidywane; brak lub zmiana
  dowodów nie są traktowane jako potwierdzenie. Preflight sprawdza również
  kompletność źródeł w rejestrze względem obsługiwanego planu Unity; częściowy
  rejestr powoduje ostrzeżenie zamiast pozornej pewności. Testy syntetyczne
  sprawdzają kompletne i niekompletne rejestry oraz ich ponowną weryfikację.
- Osobny podgląd indeksuje obsługiwane zasoby przygotowanego archiwum dla GE,
  UE i UN oraz zwraca jedynie niepewne ostrzeżenia dotyczące obecnej
  konfiguracji i BAG-ów. Testy sprawdzają brak zmian indeksów i krawędzi,
  zachowanie plików, odrzucenie zmienionej listy modów i rollback po błędzie.
  Nie jest to kompletna symulacja wdrożenia ani potwierdzenie braku konfliktów.
- Podgląd obejmuje teraz także PCK do 16 MiB wewnątrz obsługiwanych archiwów.
  Nadmiarowe PCK oraz powielone ścieżki z różnymi lub nieznanymi skrótami
  pozostają Unknown. Wyniki są wyłącznie ostrzeżeniami, a zwykły trwały indeks
  nie jest przez podgląd zmieniany.
- Podgląd odczytuje także indeksy PAK do 32 MiB wewnątrz archiwów Unreal;
  znalezione ścieżki i uszkodzone kontenery pozostają Unknown. Nie potwierdza
  zawartości zasobów ani kompletnej analizy IoStore.
- Dla jednoznacznych par UTOC/UCAS w tym samym katalogu archiwum podgląd
  heurystycznie wyszukuje ścieżki w ograniczonym nagłówku UTOC. Odczyt obu
  wpisów ograniczono do 32 MiB; brakujące, powielone, niepełne, zbyt duże i
  nieuwzględnione w ograniczonej liście pary pozostają Unknown. Nie jest to
  walidacja formatu ani zawartości kontenera. Testy celowane: 106/106.
- Powiadomienia rozróżniają brak loadera od niezgodnej wersji, nie sugerują
  instalacji przy niepewnym lub opcjonalnym wymaganiu i nie nazywają brakującej
  albo nieczytelnej kopii zapasowej potwierdzonym uszkodzeniem. Testy odtworzyły
  błędne tytuły i zalecenie przed poprawką.
- Adres strony aktualizacji jest udostępniany tylko, jeśli pasuje do bieżącego
  źródła i oficjalnych identyfikatorów; przyciski stron wymaganych modów wymagają
  poprawnego adresu. Brak lub niezgodność adresu nie przedstawia nieosiągalnego
  działania jako dostępnego; w chwili otwarcia źródło sprawdzane jest ponownie.

## Historyczny pakiet testowy — 13 grudnia 2026

- [Instalator 16.4.0](../artifacts/distribution/RELAY-16.4.0-win-x64/RELAY-16.4.0-Setup-win-x64.exe):
  45 448 882 bajty; SHA-256
  `6AC886ED98716F9EC30B8679A8BEA02540094B509A51F9AD4D7932759BB81592`.
- [ZIP 16.4.0](../artifacts/distribution/RELAY-16.4.0-win-x64/RELAY-16.4.0-win-x64.zip):
  103 278 760 bajtów; SHA-256
  `76A3ECA05B9C95800FBF8AD495BCA7DEA40BC1A94FE06A579D9F561447E9BDC7`.
- Zweryfikowano 243 wpisy manifestu SHA-256 i 243 pliki, bez błędów i
  dodatkowych plików; wszystkie 242 wpisy ZIP odczytano do końca. Metadane EXE
  i instalatora wskazują wersję 16.4.0.
- Instalator jest niepodpisany (`NotSigned`). Bieżący pakiet zainstalowano
  i odinstalowano w unikalnym katalogu tymczasowym; zweryfikowano cel skrótu
  oraz usunięcie rejestracji, skrótu i pliku aplikacji. Zainstalowaną aplikację
  Release uruchomiono z `RELAY_TEST_DATA_ROOT` ustawionym na unikalny katalog;
  okno było widoczne, aplikacja utworzyła własną bazę `relay.db`, a po
  zamknięciu `integrity_check=ok`, `foreign_key_check` zwrócił zero wierszy,
  baza miała 35 tabel. Instalator i deinstalator zakończyły się kodem 0; nie
  uruchamiano gry ani modów. Wcześniejsza nieudana próba instalatora zatrzymała
  się na błędnym wyszukiwaniu wpisu deinstalacji; wpis i skrót z unikalnego
  katalogu testowego zweryfikowano i usunięto przed ponowieniem pełnego testu.
  Odczytane bez otwierania zawartości metadane wskazują, że żaden
  z 172 plików w `%APPDATA%\Relay` nie został zmodyfikowany po 9 grudnia 2026;
  nie dowodzi to braku odczytu. Nie uruchamiano gry ani modów; tymczasowy katalog
  instalacji usunięto. Po deinstalacji sprawdzono, że wpis RELAY 16.4.0 nie
  pozostał w HKCU uninstall.
- Osobny test kompilacji Debug użył `RELAY_TEST_APPDATA_ROOT`
  w unikalnym katalogu tymczasowym. Okno `Relay` zostało potwierdzone jako
  widoczne przez enumerację okien systemu Windows dla PID aplikacji, a aplikacja
  utworzyła własną bazę `relay.db`. Po zamknięciu aplikacji baza zwróciła
  `integrity_check = ok`, zero błędów `foreign_key_check` i 35 tabel; aplikacja
  zamknęła się poprawnie, a katalog testowy usunięto. To weryfikuje Debug UI i
  bazę w odrębnym izolowanym przebiegu; test Release powyżej niezależnie
  potwierdza obsługę `RELAY_TEST_DATA_ROOT` przez zainstalowaną aplikację.

## Dowód z RELAY TEST LAB

Rzeczywisty przebieg `Relay1640-20261213-133034-139a40e6` zakończył się PASS.
Raporty odebrane do `artifacts\testlab\Relay1640-20261213-133034-139a40e6\collected`:

- [Raport hosta](../artifacts/testlab/Relay1640-20261213-133034-139a40e6/collected/host-report.json)
  potwierdza `IsolationVerified=true`, właściwą VM i gościa, jeden przesłany
  plik zweryfikowany manifestem SHA-256 oraz `SQLite integrity_check=ok`,
  zero błędów FK i 35 tabel.
- [Raport gościa](../artifacts/testlab/Relay1640-20261213-133034-139a40e6/collected/reports/guest-report.json)
  potwierdza Windows 11 Pro x64 build 26300, widoczne okno `Relay`, kod wyjścia
  aplikacji 0, kody instalatora/deinstalatora 0 oraz usunięcie wpisu rejestru
  i skrótu Start. Defender był włączony, a raport zapisał wersję sygnatur
  `1.465.72.0`; nie jest to wynik skanu.
- [Raporty i logi gościa](../artifacts/testlab/Relay1640-20261213-133034-139a40e6/collected/guest-reports.zip)
  zawierają `launch.json`, `app-exit.json`, `installer.log` i
  `uninstaller.log`. Deinstalator najpierw odnotował błąd usunięcia niepustego
  katalogu (145), po czym ponowił usuwanie i zapisał sukces; kod 0 i kontrole
  końcowe potwierdzają usunięcie katalogu, rejestracji oraz skrótu. Nie ma
  `guest-failure.txt` ani raportu/logu EICAR.
- [Odebrana baza](../artifacts/testlab/Relay1640-20261213-133034-139a40e6/collected/relay.db)
  została niezależnie otwarta w trybie read-only i ponownie zweryfikowana.

W tym przebiegu `ArtifactKind=Installer`, a oba raporty stwierdzają
`EicarTestsRequested=false` i `EicarTestsParameterBound=false`. Zalicza to
wyłącznie izolowany smoke test konkretnego instalatora, start/zamknięcie
aplikacji i weryfikację jej bazy. Nie zalicza testów SHIELD, EICAR, AMTSO,
Safe Scan ani testów gry/modów.

Późniejszy przebieg `Relay1640-20261213-134939-94aed0ba` zakończył się
`PASS` dla `ArtifactKind=Publish`. Raport hosta potwierdza
`IsolationVerified=true`, aktywny checkpoint CLEAN WINDOWS, brak podłączonego
vSwitcha, gościa Windows 11 Pro x64 build 26300 oraz weryfikację SHA-256
wszystkich 559 przesłanych plików. Raport gościa potwierdza
`EicarTestsRequested=true`, `EicarTestsParameterBound=true`, uruchomienie
self-contained `win-x64` runnera z .NET 10.0.15 i aktywną ochronę Defendera
(sygnatury `1.465.72.0`). `eicar-report.json` wykazuje `PASS` dla
`RelayShield_DetectsKnownEicarArchive` (443 ms),
`RelayShield_FullScanDetectsKnownEicarArchive` (10 969 ms) oraz
`RelayShield_RealArchiveScanReturnsRecordedResult` (9 129 ms).
Hostowa kontrola read-only bazy zwróciła `integrity_check=ok`, zero błędów
kluczy obcych i 35 tabel. To zalicza te trzy regresje RELAY, lecz nie test
niezależnej reakcji Defendera, oficjalny test EICAR/AMTSO ani Safe Scan.

## Źródła dotyczące dystrybucji

Sprawdzone 13 grudnia 2026 r.; nie stanowią opinii prawnej ani potwierdzenia
zgodności konkretnej konfiguracji RELAY:

- [Nexus Mods API Acceptable Use Policy](https://help.nexusmods.com/article/114-api-acceptable-use-policy):
  opisuje rejestrację publicznej aplikacji i identyfikujące nagłówki. Rejestracja
  RELAY nie została potwierdzona.
- [Inno Setup: licencja](https://jrsoftware.org/files/is/license.txt) oraz
  [pytania o licencje komercyjne](https://jrsoftware.org/inno-setup/purchase):
  lokalny kompilator to Inno Setup 6.7.3; dołączona licencja zezwala na użycie,
  także komercyjne, pod wskazanymi warunkami. Aktualne FAQ prosi użytkowników
  komercyjnych o zakup licencji, ale wyraźnie stwierdza, że nie jest to ściśle
  wymagane i że można ją nabyć przed użyciem produkcyjnym. Kompilator wyświetlił
  komunikat „Non-commercial use only”; jego znaczenie dla tej instalacji trzeba
  wyjaśnić z wydawcą przed komercyjnym wydaniem.
- Rzeczywisty manifest opublikowanego win-x64 zawiera 29 pakietów runtime.
  Sprawdzono deklarację licencji, istnienie wymaganego tekstu licencji oraz
  zgodny wpis atrybucji dla wszystkich 29; 28 używa wyrażeń SPDX, jeden
  wskazuje plik licencji. Nie potwierdza to praw do wszystkich pozostałych
  zasobów ani nie zastępuje przeglądu prawnego.
- [mod.io: Terms & User Consent](https://docs.mod.io/terms) wymaga uzyskania
  zgody na aktualne warunki użytkownika przed uwierzytelnianiem i pobieraniem
  treści UGC. `ModIoConnectAdapter` pobiera wskazany plik, ale przeszukanie
  kodu Relay nie znalazło obsługi `terms_agreed` ani przepływu tej zgody.
  Zastosowanie wymagań oraz zgodny przepływ trzeba rozstrzygnąć przed
  udostępnieniem pobierania mod.io.
- [Thunderstore: Global Rules](https://wiki.thunderstore.io/moderation/global-rules):
  reguły dotyczą pakietów publikowanych w społecznościach; nie rozstrzygają
  same w sobie zasad dostępu zewnętrznego klienta RELAY do API.
- [Thunderstore API docs](https://thunderstore.io/api/docs/?format=openapi):
  opis API określa schemat jako automatycznie generowany i nie w pełni dokładny.
  `ThunderstoreConnectAdapter` korzysta z `/api/experimental`; dokumentacja API
  nie potwierdza licencji ani zgody na publiczny dostęp klienta zewnętrznego.
  Trzeba uzyskać potwierdzenie warunków i stabilności tego użycia.

## Działania wymagane przed wydaniem

Wcześniejszy hostowy token nie miał prawa odczytu Hyper-V, ale autoryzowana
sesja PowerShell Direct wykonała wskazane przebiegi w RELAY TEST LAB. Skrypt
nie przywrócił checkpointu ani nie zmienił konfiguracji VM. Historyczna
instalacja i trzy regresje EICAR nie potwierdzają działania bieżącego pakietu;
nie powtarza się ich bez wymaganej niezależnej bazy.
Instrukcja i wymagane materiały znajdują się w
[ISOLATED-TESTS-16.4.md](ISOLATED-TESTS-16.4.md).

1. EICAR i Safe Scan pozostają zablokowane do czasu ustanowienia i
   uwierzytelnienia czystej bazy. AMTSO nie może być testowane w tej VM przy
   zachowaniu jej obecnego, całkowitego odłączenia od sieci; nie podłączaj
   sieci ani nie oznaczaj tego testu jako PASS.
2. Pełny scenariusz COTL 1–20 i test grywalności nie zostały uruchomione.
   Świeże partie statyczne/import/CHECK/resolve/update/plan/loader mają PASS,
   ale nie wykonano interakcji UI, aktywacji ani gry. Kod gry i modów pozostał
   nieuruchomiony.
3. Dokończyć brakujące testy aktualizacji, migracji, ograniczonych uprawnień,
   przerwań i odzyskiwania.
4. Dokończyć weryfikację UI wszystkich ekranów i rzeczywistych skal DPI oraz
   testy obciążenia, równoczesności, długiego działania i wydajności.
5. Wyjaśnić różnicę w pomiarach WALKI w porównywalnych warunkach i uzupełnić
   brakujące pomiary wymagane dla 15.5/16.4.
6. Zweryfikować prawa do RELAY i grafiki; wyjaśnić komunikat Inno Setup 6.7.3,
   zarejestrować publiczną aplikację Nexus Mods, ustalić warunki dostępu
   Thunderstore oraz wdrożyć lub potwierdzić wymagany przepływ zgody mod.io;
   ustalić kwestię podpisu cyfrowego.
7. Dokończyć WALKI preflight aktualizacji dla zasobów, GE/UE i pozostałych
   układów Unity bez utrwalania planowanych wyników; przetestować rzeczywiste
   aktualizacje i nowe konflikty przed podmianą.
8. Zweryfikować pełny CHECK i SORT po zastosowaniu decyzji konfliktu oraz
   rzeczywiste scenariusze częściowego wycofania, przerwania i rollbacku.
9. Po usunięciu tych braków powtórzyć testy i ocenić bramkę wydania na nowo.

## Pozytywne odzyskiwanie aktualizacji po częściowej mutacji — host, syntetyczne

- Dodano test `RestartedRecoveryRestoresPartiallyWithdrawnPckAndPreservesBagAndUnrelatedFile`
  w `Relay.Tests/Infrastructure/ModUpdateApplyTests.cs`. Na jednorazowym
  katalogu tymczasowym używa prawdziwego SQLite, magazynu, instalacji/
  wycofania PCK, trwałego dziennika `Mutating`, kopii poprzedniego archiwum
  i manifestu SHA-256 kopii work directory. Po usunięciu starego archiwum,
  wycofaniu wdrożenia i zapisaniu rekordu wersji 2.0 zamknięto pule SQLite,
  utworzono nowe instancje repozytoriów/usług i wywołano publiczne
  `RecoverInterruptedUpdatesAsync`.
- **Debug 1/1 PASS; Release 1/1 PASS.** Recovery odtworzyło bajty archiwum
  i wdrożenia, wersję/status moda, hash/rozmiar/źródło/cel wpisu
  `DeploymentRegistry` oraz aktywny BAG, jego aktywność moda i stan
  `BagSwitchState`. Niezależny `game.pck` zachował oryginalne bajty.
- To **syntetyczny restart instancji usług po zapisaniu stanu częściowej
  mutacji**, nie test zabicia procesu ani awarii zasilania. CLEAN SHIELD,
  CHECK, WALKI i SORT w tej ścieżce są kontrolowanymi atrapami; nie skanowano
  Defenderem, nie użyto VM i nie uruchamiano gry ani moda. Test nie ujawnił
  błędu wymagającego poprawki produkcyjnej.
- Pozostają otwarte: rzeczywiste przerwanie procesu i odzyskiwanie w VM,
  potwierdzenie bieżącej czystej bazy/Defendera, testy EICAR i Safe Scan,
  pełny UI/DPI, długie obciążenie oraz pozostałe bramki wydania. Decyzja
  pozostaje **NOT READY FOR RELEASE**; nie przygotowano nowego pakietu.

## Odzyskiwanie po rzeczywistym zatrzymaniu procesu aktualizacji — host, syntetyczne

- Test `ProcessCrashAfterMutatingAndFirstWithdrawalRecoversInFreshProcess`
  uruchamia potomny `dotnet test` na osobnej syntetycznej bibliotece, bazie
  SQLite i instalacji Godot. Synchroniczny callback postępu zatrzymuje
  wyłącznie ten proces po trwałym zapisie `Mutating`, wycofaniu poprzednich
  plików wdrożenia i zapisaniu metadanych nowej wersji. Przed awarią test
  odczytuje znacznik fazy `Installing`, potwierdza pending `Mutating`, brak
  completed transaction, brak wszystkich zapisanych docelowych plików,
  wersję 2.0 w rekordzie moda i niezmieniony SHA-256 niezależnego `game.pck`.
  Następnie rodzic kończy dokładnie własny proces potomny i jego potomków.
- Publiczne `RecoverInterruptedUpdatesAsync` działa w kolejnym, świeżym
  procesie testowym. Osobny trzeci proces uruchamia recovery ponownie i
  sprawdza idempotentny start bez pending transaction. Weryfikacja potwierdza
  przywrócone bajty starego archiwum, każdego pliku katalogu roboczego i
  każdego wdrożonego pliku, starą wersję i status `AKTYWNY` w SQLite,
  zgodne ścieżki oraz SHA-256 `DeploymentRegistry`, aktywny BAG i jego wpis,
  `BagSwitchState`, brak problemów `VerifyDeploymentStateAsync` oraz
  niezmieniony niezależny plik. Dziennik kończy w stanie `Recovered`.
- **Debug: build bez ostrzeżeń, test 1/1 PASS. Release: build bez ostrzeżeń,
  test 1/1 PASS.** Jest to rzeczywiste wymuszone zakończenie potomnego procesu
  testowego po potwierdzonym punkcie mutacji, a nie podstawiony stan ani
  zamknięcie procesu `Relay.App.exe`. Test sprawdza publiczną ścieżkę recovery
  usług w nowych procesach, lecz nie pełną integrację tej ścieżki z bootstrapem
  aplikacji ani awarię zasilania.
- Naprawiono dwa problemy ściśle związane z testowaną ścieżką: cleanup
  przygotowanego katalogu nie wywołuje `Path.GetFullPath` na pustej ścieżce,
  zanim zostanie ustalony aktywny katalog; katalog tymczasowy pobierania jest
  tworzony tylko dla pobierania, a nie dla lokalnie wskazanego archiwum.
  Początkowa próba ujawniła też niekompletną atrapę snapshotu zależności;
  uzupełniono ją w teście, bez zmiany zachowania produktu dla tego przypadku.
- Zakres pozostaje syntetyczny i offline: SHIELD, CHECK, WALKI, SORT i CONNECT
  są atrapami; Defender nie był uruchamiany, a gry/modów nie wykonywano.
  VM/Bridge, prawdziwa aplikacja, startup UI, inne okna awarii, EICAR/Safe Scan
  i pozostałe bramki wydania nie zostały zaliczone. Wysokie bezczynne CPU
  nadal ma status **FAIL**. Decyzja pozostaje **NOT READY FOR RELEASE**.

## Recovery podczas zwykłego startu Relay.App.exe — host, syntetyczne, BLOCKED

- Utworzono świeżą kopię wcześniej potwierdzonego checkpointu w fazie
  `Installing`: synchroniczny callback skopiował bazę i pliki po zapisie
  `Mutating` oraz wycofaniu wdrożenia; nie zatrzymywano procesu aktualizacji.
  Po zakończeniu operacji źródłowej przywrócono kopię do tych samych
  syntetycznych ścieżek, aby wpisy dziennika nie wymagały przepisywania.
  `RELAY_TEST_DATA_ROOT` skierował aplikację na tę izolowaną bazę.
- Uruchomiono rzeczywiste `Relay.App.exe` z konfiguracji Debug, a następnie
  Release, na oddzielnym, nieaktywnym pulpicie Windows. Nie przełączano
  pulpitu; enumeracja pulpitu wejściowego wykazała zero okien należących do
  testowanego procesu. W obu konfiguracjach aplikacja osiągnęła zapis
  `RelayStartup`, a po zamknięciu testowego procesu nie pozostał proces
  `Relay.App`.
- **Wykryto automatyczną próbę recovery, ale pełne odzyskanie jest BLOCKED
  przez SHIELD.** Pierwszy normalny start zmienił transakcję na
  `RecoveryFailed` z diagnostyką „Poprzednie archiwum nie przeszło pomyślnej
  weryfikacji R SHIELD”. Historia lokalnego SHIELD potwierdziła wynik
  niebędący CLEAN. Drugi normalny start wykonał nową próbę skanu tego samego
  archiwum; nie odczytano starego wpisu `RecoveryFailed` jako dowodu nowej
  próby.
- Po obu startach zweryfikowano: nowa wersja moda nadal jest zapisana,
  wdrożone pliki i wpisy `DeploymentRegistry` pozostają wycofane, niezależny
  syntetyczny `game.pck` zachował SHA-256, transakcja pozostała
  `RecoveryFailed`, a BAG, aktywność jego wpisu i `BagSwitchState` nie uległy
  zmianie. Nie podstawiano ani nie fabrykowano wyniku SHIELD. Nie zmieniano
  kodu aplikacji ani zabezpieczeń.
- **Debug: build bez ostrzeżeń, regresja 1/1 PASS; Release: build bez
  ostrzeżeń, regresja 1/1 PASS.** PASS dotyczy testu poprawnego uruchomienia
  aplikacji, wykrycia próby recovery i zachowania danych przy odmowie SHIELD;
  nie oznacza udanego rollbacku. Test nie używał danych użytkownika, VM ani
  Bridge'a i nie uruchamiał gry/moda. Przyczyna nierozstrzygniętego
  wyniku SHIELD pozostaje blokadą; nie powtarzano testu z innym, sztucznie
  potwierdzonym wynikiem. **Audyt pozostaje NOT READY FOR RELEASE.**

## Fokus po anulowaniu dialogów — host, nieaktywny pulpit

- Bazowy przebieg uruchomił zweryfikowanego kandydata
  `audit-20261215-recovery-focus` na osobnym pulpicie Windows z klonem
  syntetycznej bazy i syntetycznym PCK. SHA-256 `app/Relay.App.exe` zgodny
  z manifestem kandydata: `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`;
  DLL kandydata:
  `7C1907DAE315B8480EB497B77B97B071FCB5C0C06C7465C32E8073B7B5B26E73`.
- Przed poprawką UIA potwierdziło fokus na przycisku otwierającym Dodaj grę,
  Dodaj moda i BAG, a po anulowaniu żaden z tych przycisków nie odzyskał
  fokusu. Po poprawce `MainWindow` zapisuje kontrolkę z `FocusManager` przy
  wejściu w `CurrentModal` i przywraca ją po zamknięciu, jeśli nadal jest
  widoczna i aktywna.
- Poprawiony lokalny Release `Relay.App.dll`
  (`Relay.App/bin/Release/net10.0`) SHA-256:
  `40F40ED152242B029D99252EA638744629AD0985D9DD0E95ED9011F079E35EDC`.
  Ponowny test w tej samej izolacji wykazał `ReturnedToOpener=true` dla
  Dodaj grę, Dodaj moda i BAG. Dla każdego z czterech dialogów pełne
  migawki tabel `Games`, `Mods`, `Bags` i `BagSwitchStates` były równe przed
  i po anulowaniu. Potwierdzenie usunięcia gry nie zostało wywołane.
- **Usuń grę — częściowo sprawdzone:** anulowanie pozostawiło identyczny stan
  SQLite, a fokus wrócił do `Opcje gry: Synthetic performance fixture`.
  Otwierający element `Usuń z biblioteki` należy do zamykanego popupu, więc
  po anulowaniu nie jest dostępny; próba UIA `SetFocus` na tym elemencie
  zakończyła się błędem `Could not open the process token`. Nie potwierdzono
  więc powrotu dokładnie do menu-itemu, którego fokus przed otwarciem dialogu
  nie został wiarygodnie ustawiony.
- Wąskie `PanoramaMaskTests`: **Debug 4/4 PASS, Release 4/4 PASS**. UIA
  `SetFocus`/`Invoke` nie jest fizyczną klawiaturą ani czytnikiem. **Shift+Tab
  BLOCKED:** testowy pulpit nie jest pulpitem wejściowym; `PostMessage` użyte
  w poprzednim teście Tab nie ustanawia stanu Shift, a `SendInput` mogłoby
  trafić na aktywny pulpit, więc nie wysyłano klawiszy. Okno zgłosiło
  **96 DPI**; nie jest to dowód 125%/150%. Nie zmieniano skali hosta,
  aktywnego pulpitu, VM ani Bridge. Poprawiony Release nie został spakowany;
  pełna regresja 724/724 nie była powtarzana.

## Godot PCK: ścieżka docelowa w preflight WALKI — kontynuacja audytu

- Kod preflightu aktualizacji wywołuje zarówno `StagedFileConflictCheck`, jak
  i `StagedResourceConflictCheck`. Pierwszy nie buduje planu plików dla
  standalone PCK: brak rozpoznanego planu loadera kończy się ostrzeżeniem,
  nie potwierdzonym konfliktem. Drugi podstawia archiwum staged do
  transakcyjnego podglądu zasobów `res://`, ale nie wyznacza fizycznego celu
  wdrożenia PCK. Nie porównuje więc finalnej ścieżki pliku nowej wersji ze
  ścieżką starego wpisu indeksu.
- W instalatorze Godot cel bazuje na nazwie źródłowego PCK. Jeśli taka nazwa
  jest już zajęta, `ResolveGodotPckDestination` tworzy nazwę z losowym
  sufiksem; nie da się wiarygodnie przewidzieć jej w preflight. W normalnej
  ścieżce instalacji dwa mody z tym samym kandydatem nazwy dostają różne
  ścieżki docelowe. Dokładna kolizja dwóch identycznych, już rozstrzygniętych
  ścieżek nie była osiągalna przez publiczną instalację; nie fabrykowano
  rejestru wdrożeń ani indeksu konfliktów. Ten wariant pozostaje **BLOCKED**,
  a wynik niepewnego preflightu prawidłowo pozostaje **Unknown**.
- Rozszerzono wyłącznie izolowany test syntetyczny
  `StagedGodotPckPathRemainsUnknownWhenDeploymentMayRename` o wolną nazwę
  `unique.pck`. Preflight nie zgłasza potwierdzonego konfliktu, a instalacja
  używa dokładnie wolnej ścieżki. Istniejące przypadki zajętej nazwy dla
  różnych/identycznych bajtów oraz brakującego wdrożenia zachowują ostrzeżenie
  i brak potwierdzonej kolizji; po instalacji zajęta nazwa dostaje sufiks,
  a plik drugiego moda pozostaje niezmieniony. **Debug 4/4 PASS, Release
  4/4 PASS.**
- Wąskie testy staged nested PCK i nadmiarowego PCK potwierdziły analizę
  zasobów `res://` w podglądzie oraz zachowanie `Unknown` dla niekompletnych
  danych, bez utrwalenia tymczasowego indeksu konfliktów: **Debug 5/5 PASS,
  Release 5/5 PASS**. Katalog instalacji gry pozostał pusty w teście
  podglądu zasobów. Buildy zakończyły się bez zgłoszonych ostrzeżeń.
- Nie potwierdzono błędu wymagającego poprawki produkcyjnej; nie zmieniono
  zachowania aktualizacji. Pełnej regresji ani pakietu nie uruchamiano.
  Wyniki dotyczą wyłącznie danych syntetycznych/offline; audyt pozostaje
  **NOT READY FOR RELEASE**, a wcześniejsze CPU **FAIL** i blokady VM/SHIELD
  pozostają bez zmian. Nie zmieniano VM/Bridge ani nie rozpoczynano 16.5/17.0.

## Przygotowanie 16.5

Zachować powyższe dowody, niezaliczone scenariusze i ograniczenia jako punkt
wyjścia. Zakres i kryteria 16.5 nie zostały określone; nie uznaje się ich za
wykonane ani nie rozpoczyna etapu 17.0.

## Dystrybucja: aktualizacja i zwykła deinstalacja — 15 grudnia 2026

### Dowód statyczny w kodzie

- `installer/RELAY.iss` używa stałego `AppId`, `UsePreviousAppDir=yes`,
  instalacji per-user (`PrivilegesRequired=lowest`) i domyślnego katalogu
  `{localappdata}\Programs\RELAY`. Pliki payloadu i skróty są zarządzane
  przez Inno Setup wewnątrz katalogu programu.
- Instalator nie zawiera sekcji `[UninstallDelete]`, `[UninstallRun]` ani
  callbacków deinstalacji. Własny komunikat przed odinstalowaniem ostrzega,
  że aktywne mody nie są wyłączane ani pliki gry przywracane. Zatem zwykła
  deinstalacja usuwa programowe pliki/skrót i rejestrację Inno Setup, lecz
  nie wykonuje logiki aplikacji na bibliotekach gier ani danych RELAY poza
  `{app}`. To potwierdzenie wynika z definicji instalatora, nie z wykonania
  deinstalatora bieżącego pakietu.
- `AppDataPaths` kieruje bazę `relay.db`, `Mods`, `Backups`, `Restore`,
  `Shield`, ikony i ustawienia do `%APPDATA%\Relay`, poza katalog programu.
  `distribution/INSTALL.txt` opisuje tę separację. Usunięcie gry z biblioteki
  przez aplikację wykonuje `DELETE FROM Games`; widok usuwa rekord z kolekcji
  i historii, bez operacji na `Game.InstallPath`. Odinstalowanie nie wyłącza
  wdrożonych modów, więc wymagane kopie pozostają potrzebne do późniejszego
  odzyskiwania.
- Aktualizacja korzysta z tego samego `AppId` i poprzedniego katalogu.
  `PrepareToInstall` odrzuca reparse points, tworzy niezależną kopię
  katalogu programu pod `%LOCALAPPDATA%\RELAY-Setup-Rollback`, weryfikuje
  SHA-256 i zapisuje manifest stanu. Po zatwierdzeniu kopia tymczasowa jest
  usuwana; po przerwaniu instalator próbuje przywrócić zweryfikowane bajty.
  Gdy stan nie pasuje do kopii/manifesta, odmawia nadpisania i zachowuje
  materiał recovery. Ta transakcja dotyczy katalogu programu, nie
  `%APPDATA%\Relay`, kopii zapasowych gier ani plików instalacji gier.

### Test syntetyczny i granice dowodu

- Uruchomiono istniejący `eng/Test-InstallerRollback.ps1` z priorytetem
  `BelowNormal`; kompilator Inno Setup był już zainstalowany. Harness tworzy
  własny jednorazowy katalog pod `%TEMP%`, fixture’y zwykłych plików i
  instalatory testowe z `Uninstallable=no`. Test wykonuje produkcyjne
  funkcje przygotowania/rollbacku, sprawdza poprawne i niekompletne kopie,
  zmodyfikowane pliki oraz przerwanie procesu fixture’u, a potem odzyskanie.
  Wynik: **PASS**, w tym odzyskanie przerwanego fixture’u. Nie uruchomiono
  instalatora RELAY ani deinstalatora RELAY; nie dotknięto danych użytkownika,
  bazy, kopii gry, VM ani Bridge.
- To potwierdza ograniczoną ścieżkę rollbacku instalatora na danych
  syntetycznych, **nie** zwykłe odinstalowanie ani upgrade aktualnego
  kandydata. Dotychczasowy smoke test instalatora z 16.4 dotyczył
  wcześniejszego pakietu; nie jest dowodem dla bieżącego pakietu. Nie
  powtarzano testów pakietu ani jego hashy.
- Nie wykryto błędu wymagającego poprawki. Nie zmieniono instalatora ani
  aplikacji. Bieżący cykl install → upgrade z zachowaniem realnej bazy/modów
  → uninstall nie został wykonany.

## Pozostały CPU w spoczynku — profiler metod/stosów niedostępny

- Nie powtarzano porównania animacji włącz/wyłącz ani pomiarów cache'u.
  Dotychczasowy, porównywalny wynik cache'u pozostaje około **63,08% jednego
  rdzenia**; obszar CPU nadal ma status **FAIL**.
- Sprawdzenie lokalnych narzędzi: `dotnet-trace`, `dotnet-counters`,
  PerfView, xperf i ProcDump nie są dostępne. Jest lokalny
  `dotnet-dump 10.0.750501`: `collect --type Mini` pobiera stosy w jednej
  chwili dla wskazanego procesu, ale nie próbkuje czasu CPU ani udziału metod.
  Jest też WPR 10.0.26100 z profilem `CPU.Verbose.Memory`, który zawiera
  `SampledProfile` i stosy, lecz jego dostępny start uruchamia sesję systemową
  bez filtra PID. Nie użyto go, bo surowy ślad nie byłby ograniczony wyłącznie
  do własnego procesu. `wpr -status` potwierdził, że nic nie nagrywa.
- Kod pokazuje, że cache chmur jest odtwarzany przy zmianie rozmiaru/skali,
  a podczas ruchu jest ponownie używany. Tło ma jednak pięć niezależnych,
  nieskończonych animacji transformacji/przezroczystości oraz animowaną
  przezroczystość Canvas cząstek. Nie dowodzi to ponownego rasteryzowania
  statycznych warstw ani dominującego kosztu: Avalonia może je kompozytować
  albo ponownie renderować, czego bez profilu nie da się rozróżnić. Blur
  głównego tła jest warunkowy i przy zamkniętych overlayach ma promień 0.
  `AnimatedGridBackground` jawnie rysuje wszystkie warstwy siatki po każdym
  żądaniu klatki, lecz jest używany w szablonie dialogu i nie powinien
  animować się, gdy nie jest widoczny; nie jest dowodem kosztu spoczynkowego
  głównego widoku.
- **Atrybucja metod/stosów: BLOCKED.** Brak już zainstalowanego, niepodnoszącego
  uprawnień profilera CPU z próbkowaniem ograniczonym do PID własnego procesu.
  Nie zebrano dumpa ani śladu i nie uruchomiono procesu aplikacji. Bez tego
  brak podstaw do poprawki lub wnioskowania, czy koszt pochodzi z redraw,
  kompozytora Avalonia, innej pracy UI czy runtime. Animacje i cache pozostają
  bez zmian; nie powtarzano pomiarów bez nowych dowodów.

## Pozostałe bramki 16.4: bez VM i zablokowane

### Wykonalne bez VM

- Wąskie regresje Debug/Release i offline testy syntetyczne istniejących
  kontraktów WALKI, aktualizacji, backupu/recovery i manifestu payloadu,
  bez instalowania pakietu RELAY i bez realnych modów/gier.
- Uzupełnienie statycznej kontroli manifestu i dokumentacji dystrybucji oraz
  lokalna kompilacja kandydata są technicznie możliwe bez VM; kompilacja nie
  oznacza testu instalacji, certyfikacji ani publikacji.

### Zablokowane — brakujący warunek

- **Atrybucja CPU/metod i profilu GPU:** brak lokalnie dostępnego profilera
  procesowo ograniczonego, działającego bez podniesienia uprawnień. Potrzebny
  jest już zainstalowany profiler, który zbiera próbki/stosy wyłącznie z PID
  testowej aplikacji; nie instalowano narzędzi ani nie używano globalnego WPR.
- **Instalacja/upgrade/deinstalacja bieżącego pakietu i test czystego Windows:**
  brak autoryzowanego, jednorazowego środowiska Windows przeznaczonego do
  cyklu instalacyjnego. Hostowe install/uninstall są w tym audycie wyłączone;
  dostępna VM nie jest używana. Potrzebny będzie odrębnie zatwierdzony
  disposable Windows/VM oraz bieżący, wskazany kandydat.
- **VM, Defender/EICAR, Safe Scan/kwarantanna i pełne startup recovery:**
  bramka nie ma `VerifiedCheckpointAvailable`, `CheckpointRestored` ani
  potwierdzonego `CleanBaseline`; potrzebny jest zweryfikowany checkpoint
  oraz niezależny, zaufany weryfikator powiązany z jego ID. Nie należy
  obchodzić SHIELD.
- **Clean-image i runtime na niezależnym Windows:** brak odizolowanego,
  czystego obrazu testowego bez narzędzi deweloperskich.
- **125%/150% DPI, fizyczna klawiatura Shift+Tab i czytnik ekranu:** obecne
  testy działały przy 96 DPI na nieaktywnym pulpicie; potrzebne są właściwe
  skale DPI i rzeczywista ścieżka wejścia/czytnik w bezpiecznym środowisku.
- **Pełne WALKI, realne aktualizacje CONNECT oraz COTL/AMTSO:** syntetyczne
  testy nie zastępują zweryfikowanych archiwów, dozwolonego dostępu do
  platform, oddzielnej zgody na sieć i bezpiecznego środowiska gry/modów.
- **Podpis i publiczna dystrybucja:** potrzebne są potwierdzone prawa/polityki
  dla zasobów i platform oraz ważny zaufany certyfikat podpisywania; lokalny
  build ani smoke test tych zgód nie zastępują.

Decyzja pozostaje **NOT READY FOR RELEASE**. Nie uruchamiano hostowego
instalatora/deinstalatora, nie publikowano i nie zmieniano VM/Bridge ani
zakresu 16.5/17.0.

## Stabilność pamięci — przerwana próba harnessu, 15 grudnia 2026, 19:10 CET

- Po sprawdzeniu stanu nie było aktywnego procesu testowego ani wyniku
  12-minutowego pomiaru. Wybrany test xUnit zakończył się błędem po 111 ms,
  zanim zebrał jakąkolwiek próbkę: `EnumDesktopWindows` zwróciło błąd Win32
  203 przy pustym, nowo utworzonym pulpicie testowym. Nie powstał plik
  `results.json`.
- Aplikacja została uruchomiona przez ten test, ale jego `finally` zakończyło
  własny proces przez `TerminateProcess`; nie było normalnego zamknięcia ani
  próbek pamięci/uchwytów. To nie jest wynik stabilności i nie zalicza
  kryterium. Nie zamknięto żadnego innego procesu.
- W istniejącym harnessie zachowano test i dodano obsługę pustego pulpitu
  (błąd 203 oznacza zero okien, po czym test czeka na okno aplikacji).
  Późniejszy przebieg musi zapisać osobny log, ukończyć co najmniej 12 minut
  próbkowania oraz zamknąć Relay przez `WM_CLOSE`; dopiero wtedy będzie
  można ocenić Private Bytes, working set, uchwyty, wątki i stan SQLite.

## Wznowienie etapów 0–3 — odzyskiwanie instalacji i harness pamięci

### Klasyfikacja dowodów

- **Błąd produktu, P2 — zamknięty w kodzie:** `InstallTransactions` przechodził
  do `COMPLETED` po wdrożeniu plików i zapisaniu `DeploymentRegistry`, ale przed
  zapisem `AKTYWNY` i danych wdrożenia w tabeli `Mods`. Zwykły start pomija
  transakcje `COMPLETED`, więc awaria w tej szczelinie mogła zostawić aktywne
  pliki/rejestr przy nieaktywnym rekordzie moda.
- **Błąd fixture’u — zamknięty:** test odzyskiwania aktualizacji tworzył
  archiwum i wywoływał instalację przed zapisaniem moda w repozytorium.
  Fixture odzwierciedla teraz warunek produkcyjny: instalowany mod istnieje
  w bibliotece. Nie zmieniono zachowania dla brakującego rekordu; taki commit
  kończy się rollbackiem zamiast pozorować powodzenie.
- **Narzędzie testowe — poprawione, pomiar oczekuje na wynik:** test pamięci
  był uruchamiany przez zwykłą regresję bez `RELAY_MEMORY_AUDIT_RESULTS`,
  a poprzednia próba nie rozróżniała jeszcze pustego pulpitu od awarii
  enumeracji. Test jest teraz opt-in, sprawdza pusty nieaktywny pulpit przed
  startem i używa unikalnego katalogu każdej próby. Brak zmiennej środowiskowej
  oznacza jawne pominięcie, nie PASS pomiaru.
- **Środowisko:** nie użyto VM/Bridge, hostowych danych użytkownika, nowych
  narzędzi ani podwyższonych uprawnień. Test startowy aplikacji pozostaje
  dla odzyskiwania aktualizacji zablokowany na SHIELD zgodnie z sekcją
  powyżej; odzyskiwanie zwykłej instalacji jest osobnym scenariuszem bez
  ponownego wdrażania moda.
- **Hipoteza CPU, bez potwierdzonej przyczyny:** pięć historycznych próbek
  A/B smug wynosiło kolejno 58,43% (A), 61,34% (B), 53,43% (B), 59,36% (A)
  i 61,19% (A) jednego rdzenia. Dwie ukończone pary dają przeciwne kierunki
  (B gorsze o 2,91 p.p., następnie lepsze o 5,93 p.p.); szósta próbka B
  nie powstała. Nie ma powtarzalnego efektu blur. Nie powtarzano A/B ani nie
  zmieniono produkcyjnego wyglądu.

### Odzyskiwanie zwykłej instalacji

- Start aplikacji czeka najpierw na recovery Safe Scan. Dopiero po jego
  powodzeniu uruchamia `RecoverInterruptedInstallsAsync`, potem
  `RecoverInterruptedUpdatesAsync`; dopiero pełny sukces otwiera operacje
  użytkownika i uruchamia Background Verification. Nierozstrzygnięte Safe Scan
  lub nieudane recovery pozostawia bramkę startową zamkniętą.
- Zwykła instalacja zapisuje zamiar plików i transakcję przed mutacją.
  Recovery rollbackuje pliki w odwrotnej kolejności, weryfikuje bajty kopii
  SHA-256, odtwarza poprzedni snapshot `DeploymentRegistry` po pełnym sukcesie
  i zachowuje zmienioną/nieznaną zawartość przy odmowie. Nie skanuje ponownie
  moda, bo ścieżka odzyskuje oryginalne pliki albo usuwa nowe wdrożenie.
  Nieudany rollback oznacza `RECOVERY_BLOCKED`, zapisuje status błędu i nie
  odblokowuje operacji. Jest to odrębne od recovery aktualizacji: tam ponowne
  wdrożenie starego moda wymaga świeżego, potwierdzonego CLEAN SHIELD.
- Udany recovery instalacji pozostawiał poprzedni rekord moda, ponieważ
  nowy stan nie był jeszcze zatwierdzony. Nie-CLEAN podczas recovery
  aktualizacji pozostaje bezpieczną odmową: wcześniejszy test zwykłego startu
  wykrył próbę, zachował wycofane pliki, wpisy, BAG i niezależny plik, lecz
  zakończył się `RecoveryFailed`; nie jest to dowód udanego rollbacku.
- Naprawa: nowy kontrakt `IModInstallTransactionCommitter` aktualizuje pola
  wdrożenia moda, oznacza dziennik `COMPLETED`, unieważnia zapisane CHECK/SORT/
  compatibility i odświeża konflikty w jednej transakcji SQLite. Tym samym
  nie ma już okna między zatwierdzeniem plików/rejestru i widocznym stanem
  moda. Istniejące ścieżki UI, Safe Scan, BAG i UPDATE nadal mogą wykonać
  swoje idempotentne odświeżenie po powrocie usługi.
- Test `ModLibrary_InstallCommitsModRecordAndJournalBeforeReturning` używa
  wyłącznie tymczasowej bazy, syntetycznego archiwum i katalogu gry. Sprawdza
  `Mods`, dane wdrożenia, `InstallTransactions=COMPLETED`, brak zaległego
  recovery po utworzeniu nowych usług i pusty wynik weryfikacji rejestru.
  Wąskie testy tego przypadku i odzyskiwania aktualizacji: **Debug 2/2 PASS,
  Release 2/2 PASS**. To syntetyczny test ścieżki usług, nie test zabicia
  `Relay.App.exe` ani SHIELD/Defender.
- Dodano osobny test `NormalAppStartupRollsBackInterruptedInstallOnSyntheticData`.
  W świeżej kopii bazy zapisuje dziennik `INSTALLING`, wdrożone bajty i wpis
  `DeploymentRegistry`, a następnie uruchamia normalny `Relay.App.exe` na
  nowym, nieaktywnym pulpicie. Sprawdza odtworzenie preimage, zachowanie
  niezależnego pliku i nieaktywnego rekordu moda, usunięcie wpisu rejestru,
  próbkę ukończonego `RelayStartup`, obecność okna, poprawne SQLite i zwykłe
  zamknięcie. Karty moda nie otwierano, więc jej wizualnego odświeżenia nie
  uznano za przetestowane. Dane są syntetyczne; test nie uruchamia SHIELD ani
  nie instaluje ponownie moda. Pełny Debug i Release tego samego stanu kodu
  zakończyły się po **734 PASS, 1 opt-in SKIP, 0 FAIL** każdy; oba zawierały
  ten test zwykłego startu.

### Werdykt odzyskiwania i granice dowodu — 16 grudnia 2026

- **Pliki — PASS, host/syntetyczne:** zwykły start `Relay.App.exe` odtworzył
  zweryfikowany preimage częściowo wdrożonego pliku. Niezależny plik
  syntetycznej gry pozostał bez zmian.
- **FILE REGISTRY — PASS, host/syntetyczne:** wpis `DeploymentRegistry` dla
  przerwanej instalacji został usunięty po rollbacku.
- **SQLite — PASS, host/syntetyczne:** dziennik zakończył się stanem
  `ROLLED_BACK`, baza przechodzi `PRAGMA integrity_check=ok`, a rekord moda
  zachował `NIEZAINSTALOWANY` i `DeploymentFilesJson=[]`.
- **Start/UI — PARTIAL, host/syntetyczne:** aplikacja ukończyła etap
  `RelayStartup`, utworzyła okno wyłącznie na nieaktywnym pulpicie i zakończyła
  pracę po normalnym żądaniu zamknięcia. Nie otwierano biblioteki ani karty
  moda, więc odświeżenie prezentacji stanu nie jest dowiedzione.
- **SHIELD / Safe Scan — nie wykonywano w tym scenariuszu:** zwykłe
  odzyskiwanie instalacji cofa zweryfikowany preimage, a nie wdraża ponownie
  moda. To nie zastępuje testu niezaufanej zawartości ani Defendera.
- **Aktualizacja — odrębny rezultat:** wcześniejszy zwykły start po
  przerwanej aktualizacji pozostał `RecoveryFailed`, ponieważ SHIELD nie
  potwierdził CLEAN. Pliki/registry pozostawały wycofane; BAG i niezależny plik
  zachowano. Jest to bezpieczna odmowa, nie pełne odzyskanie aktualizacji.
- **VM/Bridge — BLOCKED / brak nowego dowodu:** żaden test z tej kontynuacji
  nie używał VM ani Bridge; wyniki hosta syntetycznego nie potwierdzają
  zachowania w RELAY TEST LAB.

Następny proponowany punkt przeglądu produkcyjnego — **nieuruchomiony w tej
turze**: prześledzić bramkę startową przy jednoczesnym oczekującym odzyskiwaniu
Safe Scan i przerwanej instalacji, w tym idempotencję po drugim starcie oraz
statusy/diagnostykę przy odmowie. Pozostaje **NOT READY FOR RELEASE**.

### Pomiar pamięci

- Zakończono jedną ograniczoną próbę Release na nieaktywnym pulpicie z 1000
  syntetycznych modów. Było 13 próbek przez 12 min 33 s po rozgrzewce 30 s;
  start aplikacji i zwykłe zamknięcie przez `WM_CLOSE` zostały potwierdzone.
  Private Bytes: **315 404 288–323 010 560 B**; working set:
  **320 262 144–323 727 360 B**; uchwyty **1112–1150**; wątki **94–103**.
  Brak monotonicznego wzrostu w tym oknie, ale krótka próba nie dowodzi braku
  wycieku ani wielogodzinnej stabilności.
- `DatabaseDataVersion` pozostał 5, plik główny miał 4096 B, WAL 1 746 912 B
  w próbkach; po normalnym zamknięciu harness potwierdził 1000 rekordów,
  `integrity_check=ok` i zero naruszeń kluczy obcych. Surowe próbki zapisano
  w `release-memory-run-01.json` w katalogu sesji. To ograniczony wynik
  **PARTIAL**, nie PASS dla całej wydajności/stabilności; CPU pozostaje FAIL.

Pełna regresja Debug/Release zakończona dla tego samego stanu kodu;
pamięciowy test opt-in był pominięty w obu przebiegach i nie został powtórzony.
Werdykt pozostaje **NOT READY FOR RELEASE**.

## Spójność startu: oczekujący Safe Scan i przerwana instalacja — 16 grudnia 2026

- **Kod produktu — brak potwierdzonego błędu; bez zmian produktu.** Start
  rozpoczyna zablokowany stan operacji, najpierw sprawdza/odzyskuje Safe Scan,
  a dopiero po jego sukcesie wywołuje recovery zwykłych instalacji i potem
  aktualizacji. Błąd lub oczekiwanie Safe Scan zwraca `false`; instalacja ani
  aktualizacja nie są wtedy cofane, operacje użytkownika i Background
  Verification pozostają zablokowane.
- Dla stanu Safe Scan `RECOVERY_REQUIRED` (także `RESTORE_IN_PROGRESS` i
  `STARTED` z aktywnymi modami) `SafeScanService` zachowuje otwartą sesję,
  nie próbuje przywracania ani nie oznacza jej jako `COMPLETED`, po czym
  zgłasza nierozstrzygnięte odzyskiwanie. Jeśli gra działa, startup odkłada
  recovery jeszcze wcześniej. Powtórny start ponawia kontrolę, ale nie
  powtarza mutacji. Nie podstawia CLEAN i nie zmienia statusu aktywnego moda,
  którego wycofania Safe Scan nie potwierdził.
- **Celowany test integracyjny — PASS, host/syntetyczne, dwukrotny zwykły
  start:** `NormalStartupKeepsInterruptedInstallUntouchedWhileSafeScanRecoveryIsPending`
  uruchomił prawdziwy `Relay.App.exe` na nieaktywnym pulpicie z syntetycznym
  `SafeScanSessions=RECOVERY_REQUIRED` i osobnym dziennikiem
  `InstallTransactions=INSTALLING`. Po obu startach sprawdzono, że stan sesji
  Safe Scan i dziennik instalacji pozostały otwarte; plik aktywnego moda,
  częściowo wdrożony plik instalacji i zweryfikowany preimage nie zmieniły
  bajtów; registry aktywnego moda oraz statusy `AKTYWNY` / `NIEZAINSTALOWANY`
  pozostały bez zmian. Każdy proces ukończył etap inicjalizacji i został
  normalnie zamknięty. Brak recovery instalacji w tym stanie jest zamierzonym
  wstrzymaniem, nie sukcesem rollbacku.
- Test nie uruchamia Defendera ani SHIELD i nie dostarcza CLEAN. Nie bada
  rzeczywistej awarii skanera/VM. Test UI `StartupSafeScanRecoveryFailureKeepsFileOperationsBlocked`
  niezależnie potwierdza, że operacje pozostają zablokowane i pojawia się
  powiadomienie z kodem `SafeScanRecovery`. Nie automatyzowano odczytu
  zawartości powiadomienia z procesu aplikacji.
- Wynik wyłącznie tego testu: **Debug 1/1 PASS, Release 1/1 PASS**. Pełnej
  regresji nie powtarzano. Zachowany wynik pełnej regresji z poprzedniego
  stanu pozostaje osobno: **Debug 734 PASS / 1 opt-in SKIP / 0 FAIL**;
  **Release 734 PASS / 1 opt-in SKIP / 0 FAIL**. Nie należy dodawać nowego
  testu do tych historycznych liczników bez pełnego przebiegu.
- **Aktualizacja — odrębna ścieżka:** wcześniejsza przerwana aktualizacja
  nadal wymaga potwierdzonego CLEAN przy ponownym wdrożeniu starej wersji.
  Wynik `RecoveryFailed` przy jego braku pozostaje bezpieczną odmową i nie
  jest równoważny rollbackowi zwykłej instalacji.
- **Granica:** wyświetlany status `NIEZAINSTALOWANY` opisuje niezatwierdzony
  rekord moda, ale w dzienniku istnieje częściowa mutacja plików. Powiadomienie
  Safe Scan wyjaśnia blokadę startu; nie odczytano automatycznie jego treści
  dla obu startów. Nie potwierdzono więc pełnej prezentacji stanu każdej
  karty w UI. Wynik dotyczy hosta i syntetycznych danych, nie VM/Bridge.

Następny proponowany punkt — **nieuruchomiony**: sprawdzić przejście
`SCAN_COMPLETE` → odtworzenie tylko świeżo potwierdzonych CLEAN wdrożeń →
zwykłe odzyskiwanie instalacji, w tym awarię pomiędzy zapisem stanu sesji
Safe Scan a zakończeniem instalacji. Werdykt wydania pozostaje
**NOT READY FOR RELEASE**.

## Kontynuacja audytu — BAG, SMART REPAIR, UPDATE i DIAGNOSTICS

### Potwierdzone poprawki

- **BAG, błąd spójności P2:** po zastosowaniu nowej konfiguracji anulowanie
mogło zatrzymać także rollback, ponieważ odwracające odczyty i operacje
dziedziczyły anulowany token użytkownika. Rollback aktywacji i dezaktywacji
używa teraz `CancellationToken.None`; zwykły odczyt stanu do naprawy również
nie jest przerywany przez anulowanie pierwotnej operacji. Celowany test
aktywacji anuluje token po zastosowaniu konfiguracji i potwierdza
niepowodzenie aktywacji, ukończone cofnięcie oraz przywrócony status moda.
Host, wyłącznie dane syntetyczne: Debug **1/1 PASS**, Release **1/1 PASS**.
- **SMART REPAIR, błąd odzyskiwania P2:** ścieżka błędu zawsze usuwała
w `finally` kopię archiwum, także wtedy, gdy archiwum lub konfiguracja nie
zostały cofnięte. Teraz rollback weryfikuje sumy SHA-256 bez tokenu
anulowania, nie nadpisuje archiwum o stanie innym niż znana wersja przed
naprawą albo zweryfikowany wynik naprawy, przechwytuje błąd cofania
konfiguracji i zachowuje dostępny backup przy niepełnym rollbacku.
Wynik jasno oznacza niepełny rollback i podaje ścieżkę zachowanej kopii.
Celowany test na plikach w katalogu tymczasowym wymusza nieudaną próbę
cofnięcia; potwierdza status `Failed`, brak sukcesu i zachowanie bajtów
zweryfikowanej kopii. Debug **1/1 PASS**, Release **1/1 PASS**.

### Przegląd bez kolejnej poprawki

- **CHECK/BAG:** kod CHECK porównuje snapshot danych w tej samej transakcji
SQLite przed zastąpieniem zapisanych wyników; usunięcie starych i zapis
nowych wyników są w jednej transakcji. BAG utrzymuje per-game operation
gate podczas preflightu, zmiany konfiguracji i zapisu aktywnego znacznika.
Test anulowania BAG jest nowym dowodem syntetycznym; nie wykonywano testu
rzeczywistej gry ani pełnej kombinatoryki wielu BAG-ów.
- **CONNECT/UPDATE:** statycznie potwierdzono ponowną walidację aktywnego
powiadomienia i dokładnego źródła/pliku/wersji, weryfikację SHIELD archiwum
oraz zawartości, sprawdzenie stage hashy i deploymentu, trwały dziennik
przed mutacją, niezależną kopię poprzedniego archiwum, snapshoty
konfiguracji/BAG oraz końcowy CHECK/WALKI/SORT. Niepełny rollback pozostawia
stan `RecoveryFailed` i diagnostykę; zachowanie zmienionej zawartości
katalogu roboczego ma istniejący test. Wąskie testy `RollbackPreservesChangedNewWorkContent`
i `GameLogAnalysis_ProcessesOnlyNewAppendedBytesAndDeduplicatesFindings`
łącznie: host, Debug **5/5 PASS**, Release **5/5 PASS**. Nie uruchamiano
pobierania z platform, rzeczywistej aktualizacji ani pełnej ścieżki recovery.
- **DIAGNOSTICS:** odczyt logów jest ograniczony rozmiarem/plikiem/wiekiem;
zapisywanie zdarzeń poprzedza przesunięcie kursora, a sygnatura deduplikuje
ponowną analizę po przerwaniu. Nie wykryto w przeglądanym przepływie
potwierdzonej utraty zdarzeń ani błędnego sukcesu. Dowód testowy dotyczy
wyłącznie syntetycznego dopisywania logu i deduplikacji; nie jest kontrolą
rzeczywistych logów ani Defendera.

### Granice i decyzja

- Testy nowych poprawek korzystają z lokalnych plików/katalogów i SQLite
tymczasowego; nie odtwarzają awarii dysku, zaniku zasilania ani awarii
rzeczywistego skanera. UPDATE/DIAGNOSTICS oceniono statycznie oraz przez
powyższe wąskie testy; nie wykonano end-to-end.
- Nie uruchamiano pełnej regresji Debug/Release, instalatora, Relay, widocznego
okna, VM ani Bridge. Rzeczywista VM, zaufana czysta baza, Defender, platformy
CONNECT i kontrola instalacji/odinstalowania pozostają **BLOCKED / NOT TESTED**.
- Bieżący werdykt wydania: **NOT READY FOR RELEASE**. Przed wydaniem wymagane
są pełna regresja Debug i Release tego samego kandydata, kontrola zgodności
instalatora oraz odblokowane testy środowiskowe; nie zaliczono ich w tej
turze.

## Ciągłość po SCAN_COMPLETE — przegląd statyczny, 16 grudnia 2026

### Potwierdzone w kodzie

- **Normalne przekazanie po pełnym sukcesie jest poprawnie uporządkowane:**
  `SafeScanService` zapisuje `COMPLETED` dopiero po zakończeniu przywracania
  kwalifikujących się modów. `MainWindowViewModel` czeka na pomyślne Safe Scan
  recovery przed `RecoverInterruptedInstallsAsync`, następnie dopiero
  odblokowuje operacje. Przerwana instalacja ma własny dziennik i jest
  rollbackowana oddzielnie od aktualizacji.
- **Stan moda nie jest zatwierdzany przed wdrożeniem:** przywrócenie używa
  `ModLibraryService.InstallAsync`; status aktywny i `InstallTransactions`
  `COMPLETED` są zapisywane atomowo dopiero po wdrożeniu. UI Safe Scan
  aktualizuje karty po powrocie usługi. Jeśli Safe Scan lub przywrócenie
  zawiedzie, utrzymuje błąd/stan otwarty, a start nie przechodzi do następnego
  recovery.
- **Potwierdzony błąd spójności, P2, warunkowy:** po skutecznym przywróceniu
  pojedynczego moda sesja wraca do `SCAN_COMPLETE`, ale zapisane
  `CleanModIdsJson` nie odróżnia „skan czysty” od „wdrożenie już odtworzone”.
  Jeżeli proces zakończy się po tym zapisie, lecz przed końcowym
  `COMPLETED`, kolejny start ponownie wywoła `RestoreModAsync` dla tego moda.
  `InstallAsync` pomija zapis tylko wtedy, gdy bajty celu są nadal identyczne
  ze źródłem. Jeśli po poprzednim przywróceniu użytkownik zmienił plik celu,
  ścieżka instalacji tworzy krótkotrwały preimage, a następnie zastępuje cel
  plikiem moda; preimage może zostać usunięty przez późniejsze sprzątanie
  zakończonych transakcji. To może utracić późniejszą zmianę użytkownika bez
  zgody.
- Sesja `RESTORE_IN_PROGRESS` jest natomiast świadomie blokowana na starcie,
  bez automatycznego ponowienia. To zapobiega ślepemu powtórzeniu nieznanej
  mutacji, ale gdy towarzyszy jej niedokończony dziennik instalacji, Safe Scan
  zatrzymuje start przed zwykłym recovery instalacji. Stan pozostaje
  nierozstrzygnięty, a nie fałszywie zgłoszony jako ukończony.
- **Aktualizacja pozostaje oddzielna:** jej journal i rollback starej wersji
  nadal wymagają własnego sprawdzenia SHIELD/CLEAN; wynik Safe Scan nie
  zastępuje tej bramki.

### Istniejące testy i granice

- Testy obecne w repozytorium pokrywają blokowanie ponowienia dla
  `RESTORE_IN_PROGRESS`, odrzucenie zmienionej zawartości archiwum oraz
  zachowanie niepewnej sesji. Testy startowe pokrywają kolejność bramki
  Safe Scan → instalacja, a ostatni test syntetyczny potwierdził zachowanie
  dwóch oczekujących dzienników po dwóch startach.
- **Brak testu** dla wąskiego okna `SCAN_COMPLETE` po jednym udanym
  przywróceniu i przed `COMPLETED`, z późniejszą zmianą pliku docelowego.
  Test `SafeScanRecovery_DoesNotRestoreChangedContent` zmienia archiwum moda,
  nie wdrożony plik po wcześniejszym przywróceniu. W tej turze nie uruchamiano
  testów ani kompilacji, zgodnie z zakresem przeglądu.
- Nie użyto SHIELD/Defendera, VM ani Bridge. Ryzyko utraty modyfikacji pliku
  wynika ze statycznego przepływu; nie odtwarzano go na danych testowych.

### Minimalny zakres poprawki — rekomendacja historyczna, później wdrożona

Rozróżnić trwały wynik skanu od postępu przywracania per mod. Przy ponownym
starcie pomijać już zakończone wdrożenie wyłącznie po świeżej weryfikacji
aktywnego statusu, wpisu FILE REGISTRY i SHA-256 wszystkich plików docelowych.
Jeśli dowód nie pasuje lub jest niekompletny, zachować zawartość i pozostawić
sesję `RECOVERY_REQUIRED`; nie wywoływać ponownie instalacji w ciemno.
Przywrócenie statusu moda nadal musi następować dopiero po atomowym commicie
wdrożenia i jego dziennika. Test regresyjny powinien przerwać syntetyczny
przebieg po pierwszym udanym modzie, zmienić wyłącznie testowy plik docelowy
i potwierdzić, że ponowny start go nie nadpisuje.

**Stan w chwili tego przeglądu:** poprawka nie była jeszcze wdrożona.
Późniejszy wpis „Safe Scan: trwały postęp przywracania — poprawka P2” na
początku raportu dokumentuje addytywną kolumnę, weryfikację przed pominięciem
wdrożenia oraz testy 25/25 Debug i Release. Ta późniejsza poprawka zastępuje
powyższą rekomendację; nie należy traktować jej jako nadal otwartej.
Werdykt wydania pozostaje **NOT READY FOR RELEASE**.

## Zbędna praca po zamknięciu biblioteki — poprawka lokalna, 16 grudnia 2026

- **Potwierdzony problem:** `MainWindow` uruchamiał polling stanu gry co 1,5 s
  przy otwarciu okna i zatrzymywał go dopiero przy zamknięciu procesu. Monitor
  SHIELD tworzył obserwatory plików po zmianie `SelectedGame`, bez sprawdzenia,
  czy widok biblioteki jest otwarty. Wyjście do biblioteki gier pozostawiało
  więc niewidoczne odpytywanie procesów i reakcje na zmiany plików.
- **Minimalna poprawka:** uruchamianie obu monitorów jest teraz związane
  z wejściem na `ModLibrary`; przejście do innej strony zatrzymuje polling,
  anuluje aktywną kontrolę i zwalnia obserwatory SHIELD. Zmiana gry uruchamia
  je tylko wtedy, gdy biblioteka jest widoczna. Dodatkowa bramka w odświeżaniu
  odrzuca pracę po opuszczeniu widoku. Zachowano częstotliwość pollingu i
  zachowanie widocznej biblioteki; nie zmieniano animacji ani efektów.
- **Celowana regresja hostowa, dane syntetyczne:** test potwierdza anulowanie
  aktywnego sprawdzenia gry przy zamknięciu biblioteki oraz zwolnienie
  obserwatora plików. Test wyników SHIELD nadal ładuje bieżącą grę i odrzuca
  spóźniony wynik poprzedniej. Debug **3/3 PASS**, Release **3/3 PASS**;
  oba przebiegi skompilowały `Relay.App` i `Relay.Tests` bez zgłoszonych
  ostrzeżeń. Pełnej regresji nie uruchamiano.
- **Granice dowodu:** nie wykonano pomiaru CPU ani porównania przed/po; nie
  deklaruje się ilościowej poprawy wydajności. Nie uruchamiano aplikacji,
  VM/Bridge ani rzeczywistych gier. Poprawka dotyczy monitorów zależnych od
  widoczności biblioteki, nie wykazuje kosztu renderowania ani innych źródeł
  CPU. Werdykt wydania pozostaje **NOT READY FOR RELEASE**.

## Skutki monitorów poza biblioteką — przegląd statyczny, 16 grudnia 2026

- **Ponowne otwarcie:** przejście na `ModLibrary` odtwarza watcher SHIELD i
  rozpoczyna natychmiastowy odczyt zapisanych wyników. Polling procesu gry
  wykonuje kontrolę od razu po uruchomieniu monitora, a potem zachowuje
  interwał 1,5 s. Ponowne otwarcie tej samej gry nie zależy od zmiany
  `SelectedGame`, więc nie pomija startu monitorów.
- **Zmiana gry:** przy widocznej bibliotece nowa gra otrzymuje własny watcher
  oraz natychmiastowy odczyt wyników; poprzedni odczyt jest anulowany, a
  aktualizacja SHIELD wymaga zgodności identyfikatora gry i wersji odświeżenia.
  Stare wyniki nie powinny nadpisać stanu nowej gry. Zdarzenia plików
  uruchamiają odświeżenie po istniejącym 250-ms debounce.
- **Powiadomienia i subskrypcje:** watcher biblioteki odczytuje wyniki
  `IModShieldResults` i odświeża stan widoku; nie jest źródłem powiadomień
  Defendera ani trwałych powiadomień bezpieczeństwa. `Background Verification`
  i odświeżanie rejestru powiadomień działają niezależnie od widoczności
  biblioteki. `ProgressChanged` SHIELD/Safe Scan jest subskrybowane raz
  w konstruktorze ViewModel, nie przy każdym otwarciu widoku. Każde
  uruchomienie skanera najpierw zatrzymuje poprzednie obserwatory; polling
  nie tworzy drugiego timera, jeśli istnieje już aktywny.
- **Werdykt:** nie znaleziono konkretnej regresji po ograniczeniu monitorów do
  widocznej biblioteki; nie zmieniano kodu. To przegląd statyczny. Nie
  powtarzano trzech celowanych testów Debug/Release z poprzedniej tury ani
  nie uruchamiano innych testów, aplikacji, widocznego okna, benchmarku,
  VM lub Bridge. Nie jest to nowy dowód runtime dla ponownego otwarcia,
  Defendera ani dostarczenia powiadomień; ich runtime w rzeczywistym labie
  pozostaje poza zakresem. Werdykt wydania pozostaje
  **NOT READY FOR RELEASE**.

## BACKUP/RESTORE: ponowienie po przerwanym przywróceniu — poprawka P2, 16 grudnia 2026

- **Potwierdzona przyczyna:** przywracanie oryginału kopiuje go do pliku
  tymczasowego, weryfikuje SHA-256 i atomowo zastępuje plik wdrożony.
  Następnie osobno usuwa wpis wdrożenia z SQLite. Jeśli ten późniejszy zapis
  zawiedzie lub zostanie anulowany, bajty oryginału są już na miejscu,
  ale wpis pozostaje. Poprzednia próba ponowienia traktowała zgodne z backupem
  bajty jako zmianę względem moda i zwracała ostrzeżenie zamiast kończyć
  bezpieczne sprzątanie rejestru.
- **Zmiana:** przy niezgodności z zawartością moda `DisableCoreAsync` teraz
  rozpoznaje już przywrócony plik wyłącznie po ponownym odczycie
  zweryfikowanego backupu oraz zgodności aktualnego rozmiaru i SHA-256.
  Nie zapisuje ponownie pliku. Zachowuje obsługę współdzielonych właścicieli,
  a sukces zgłasza dopiero po udanym usunięciu wpisu z rejestru.
- **Celowany test, host i wyłącznie dane syntetyczne:** test wstrzykuje
  błąd SQLite przy usuwaniu wpisu po przywróceniu. Pierwsze wywołanie nie
  zwraca sukcesu; sprawdzono oryginalne bajty, zachowanie zweryfikowanej kopii
  i pozostawiony wpis. Po usunięciu syntetycznej przyczyny ponowienie kończy
  się statusem `WYŁĄCZONY`, zachowuje oryginalny plik i kopię oraz usuwa
  wpis. Debug **1/1 PASS**, Release **1/1 PASS**.
- **Granice dowodu:** test dotyczy awarii zapisu metadanych po atomowym
  przywróceniu, nie przerwania systemowego zapisu samego pliku ani awarii
  zasilania/procesu. Kod kopiuje do stagingu, weryfikuje jego hash, czyści
  niedokończony staging i nie usuwa oryginalnego backupu; nie testowano
  rzeczywistego błędu dysku ani anulowania w środku `File.Copy`. Użyto
  wyłącznie tymczasowych plików i bazy. Nie uruchamiano pełnej regresji,
  widocznego okna, benchmarku, VM ani Bridge. Werdykt wydania pozostaje
  **NOT READY FOR RELEASE**.

## Kandydat 16.4.0 po poprawkach — regresja i pakiet, 16 grudnia 2026

- **Stan kandydata:** bieżący worktree po poprawce obserwatora Virus Scan:
  panel Relay Engine jest widoczny w GameLibrary i ModLibrary, więc SHIELD
  odświeża się w obu widokach; polling procesu gry nadal działa tylko
  w ModLibrary. Pierwszy pełny Debug przed tą poprawką miał dwa timeouty
  testów Virus Scan (735 PASS, 2 FAIL, 1 opt-in SKIP). Po potwierdzeniu
  przyczyny testy cyklu widoczności przeszły **3/3 PASS Debug**.
- **Pełna regresja końcowego stanu, host, ta sama sekwencja skryptu:**

  | Konfiguracja | PASS | FAIL | SKIP | Build |
  |---|---:|---:|---:|---|
  | Debug | 737 | 0 | 1 | 0 błędów, 0 ostrzeżeń |
  | Release | 737 | 0 | 1 | 0 błędów, 0 ostrzeżeń |

  Przebiegi wykonano kolejno przez `eng/Build-Distribution.ps1`
  z `-SkipEicarOnSharedHost`; dla obu jedynym raportowanym SKIP był
  `IsolatedReleaseMemoryStabilityAudit` (opt-in, bez
  `RELAY_MEMORY_AUDIT_RESULTS`). Testy z `Eicar` w nazwie i warunkowy
  `RelayShield_RealArchiveScanReturnsRecordedResult` zostały pominięte
  przez filtr dla współdzielonego hosta. Nie uruchamiano testów VM ani
  rzeczywistego Defendera.
- **Lokalny pakiet z dokładnie tego Release publish:**
  `artifacts/distribution/RELAY-16.4.0-win-x64-audit-20261216-final/`.
  Skrypt przygotował publish i instalator dopiero po zaliczeniu obu regresji;
  Inno Setup kompilował instalator z tego samego katalogu publish. Wersja
  aplikacji **16.4.0.0 / 16.4.0**; katalog pakietu zawiera 243 wpisy
  `SHA256SUMS.txt`, wszystkie sumy zweryfikowane. SHA-256 `Relay.App.dll`
  w pakiecie zgadza się z Release `win-x64` build output.
- **Instalator kandydata:** `RELAY-16.4.0-Setup-win-x64.exe`,
  **45 473 857 B**, SHA-256
  `124477A97E0DB371D0C1FA8B15885CF12419B5A49BE249A97709A1C485BCD47E`.
  Wersja produktu i pliku zgodna z `16.4.0`; podpisu Authenticode brak.
  Stary instalator z 15 grudnia, SHA-256
  `6AC886ED98716F9EC30B8679A8BEA02540094B509A51F9AD4D7932759BB81592`,
  nie jest uznawany za bieżący i nie został nadpisany.
- **PASS:** pełne dozwolone regresje i kompilacje; manifesty sum kontrolnych
  pakietu; zgodność wersji i Release `Relay.App.dll`.
- **FAIL:** brak w końcowych regresjach. Dwa wcześniejsze timeouty Debug są
  rozliczone jako naprawiony błąd aktualności Virus Scan w widocznym panelu,
  nie jako FAIL końcowego kandydata.
- **SKIP / wyłączone:** opt-in pomiar pamięci — 1 test w każdej konfiguracji;
  testy EICAR i warunkowy rzeczywisty skan EICAR wyłączone dla współdzielonego
  hosta.
- **BLOCKED / NOT TESTED:** VM/Bridge, zaufana czysta baza, rzeczywisty
  Defender, instalacja/upgrade/deinstalacja tego nowego instalatora oraz
  awaryjne scenariusze instalatora nie były uruchamiane. Nie publikowano.
- **Otwarte osobno:** CPU pozostaje znanym ryzykiem z wcześniejszych pomiarów,
  bez nowego pomiaru dla tego kandydata. 32:9 i podwyższone DPI nie mają
  świeżej kontroli dla tego kandydata. Nie przypisuje się im PASS.
- **Werdykt:** **NOT READY FOR RELEASE** — regresje hostowe są zaliczone, lecz
  otwarte ryzyko CPU, brak podpisu, wyłączone testy SHIELD/Defender i blokady
  czystego środowiska oraz instalacji uniemożliwiają certyfikację wydania.

## Wydajność i viewport aktualnego kandydata — kontrola dostępnych dowodów, 16 grudnia 2026, 16:20 CET

- **CPU spoczynkowe GameLibrary — BLOCKED; brak pomiaru w tej turze.**
- **CPU spoczynkowe ModLibrary — BLOCKED; brak pomiaru w tej turze.**
  Porównanie „przed/po” wymagałoby dwóch porównywalnych Release buildów
  różniących się wyłącznie poprawką obserwatora. Nie zachowano binarnego
  Release sprzed tej poprawki. Pakiety z 15 grudnia zawierają wcześniejszy
  stan kodu i nie są właściwą bazą A/B; nie użyto ich jako takiej. Nie
  uruchamiano benchmarku ani Relay, nie twierdzi się poprawy ani pogorszenia
  CPU.
- **Dowód ograniczenia harnessu:** `eng/TransientBlurCpuAudit.ps1` wymaga
  wariantów A/B, ale ustawia okno przez `SetWindowPos` na stałe **1280×800**.
  `GetDpiForWindow` jedynie odczytuje DPI. Skrypt tworzy nieaktywny pulpit,
  nie konfiguruje monitora ani odrębnej przestrzeni DPI. Rozmiar okna 1280×800
  nie jest dowodem dla 32:9 i nie został tu użyty jako taki.
- **UI 5120×1440 / 32:9 — BLOCKED; bez zrzutu aktualnego kandydata.**
  W dostępnych harnessach nie znaleziono metody ustawiającej rzeczywisty
  tryb 5120×1440 dla izolowanego testu bez zmiany konfiguracji wyświetlania
  Windows. Ustawienie samego okna poza rozmiarem monitora nie spełnia
  wymogu. Dawne zrzuty viewportu nie są świeżym dowodem dla bieżącego
  kandydata ani dla rzeczywistej konfiguracji monitora.
- **UI przy podwyższonym DPI — BLOCKED; bez zrzutu aktualnego kandydata.**
  Dostępny harness może odczytać DPI okna, ale nie ustawia per-window
  podwyższonej skali. Nie zmieniano globalnego DPI/ustawień Windows i nie
  symulowano DPI przez skalowanie zrzutu.
- **Zakres działań:** nie uruchamiano aplikacji, harnessu, testów, VM ani
  Bridge’a; nie zmieniano kodu, instalatora ani ustawień Windows. Zachowano
  wszystkie efekty i animacje. Wcześniejszy hostowy Release-memory audit
  pozostaje ograniczonym, odrębnym wynikiem z 1000 syntetycznych modów; nie
  zastępuje porównania CPU dla tych dwóch widoków.
- **Pozostałe blokady i werdykt:** do A/B brakuje dokładnego Release builda
  sprzed poprawki obserwatora oraz sprawdzalnej pary w identycznym harnessie.
  Do UI brakuje izolowanego monitora/środowiska, które rzeczywiście ustawia
  5120×1440 i wyższe DPI bez zmiany globalnych ustawień. **NOT READY FOR
  RELEASE** pozostaje bez zmian; wyniki tych kontroli to **BLOCKED**, nie PASS.

## Aktualizacja: CPU i UI 32:9 aktualnego Release — 16 grudnia 2026, 16:34 CET

- **Kandydat:** lokalny `Relay.App.exe` 16.4.0.0,
  SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
- **CPU — wykonany pomiar referencyjny, nie porównanie przed/po:**
  - GameLibrary: **86,19% jednego rdzenia**, próbka 30 s;
    Private Bytes 761 892 864 → 716 808 192 B.
  - ModLibrary: **89,33% jednego rdzenia**, próbka 30,02 s;
    Private Bytes 741 732 352 → 829 833 216 B.
  - Ten sam proces Release (PID 42696), priorytet `BelowNormal`, izolowany
    pulpit i syntetyczne dane. To pojedyncze krótkie próbki, bez progu
    akceptacji i bez porównywalnego starego builda: **nie dowodzą poprawy,
    regresji ani przyczyny wysokiego CPU**. Wynik CPU pozostaje punktem
    wymagającym osobnej diagnozy, nie podstawą do zmiany efektów.
- **UI 32:9 — PASS w ograniczonym zakresie zrzutów:** główny ekran był
  ustawiony na 5120×1440 (Samsung LC49G95T, DISPLAY1); zmaksymalizowane okno
  zajmowało obszar roboczy **5120×1392** (pozostała część należy do obszaru
  poza oknem). DPI okna: **96×96 / 100%**. Sprawdzono wizualnie bibliotekę
  gier, bibliotekę modów, dialog tworzenia BAG i dialog dodawania moda;
  dostępne kontrolki nie były ucięte w tych zrzutach, a UI Automation
  potwierdziła ich prostokąty w granicach okna.
  - [GameLibrary](./audit-evidence/RELAY-16.4-viewport-20261216-163330/01-game-library.png)
  - [ModLibrary](./audit-evidence/RELAY-16.4-viewport-20261216-163330/02-mod-library.png)
  - [Dialog BAG](./audit-evidence/RELAY-16.4-viewport-20261216-163330/03-create-bag-dialog.png)
  - [Dialog dodawania moda](./audit-evidence/RELAY-16.4-viewport-20261216-163330/04-add-mod-dialog.png)
  - Zrzut dialogu dodawania pokazuje dymek z długą testową ścieżką nad polem
    docelowym; ścieżka pochodzi z katalogu tymczasowego testu. Nie uznano tego
    za obcięcie kontrolki ani za trwały problem produkcyjny.
- **Granice dowodu UI:** fixture zawierał wyłącznie statyczny `project.godot`
  w pustym katalogu testowym oraz trzy nieaktywne rekordy modów bez archiwów.
  Umożliwiło to wejście do widoku Godot; nie była to rzeczywista gra ani
  walidacja detekcji na grze użytkownika. Nie uruchomiono SHIELD/Defendera,
  importu ani wdrożenia. Ścieżka artworku/VisualBrush nie była objęta próbą.
  Aktywny pulpit i ustawienia Windows pozostały bez zmian; Relay zakończył
  pracę po zwykłym zamknięciu.
- **Podwyższone DPI — BLOCKED / NOT TESTED:** bieżące DPI wynosiło 96×96;
  nie zmieniano globalnego DPI ani ustawień Windows i nie symulowano skali.
- Pełne warunki, próbki CPU i wymiary zrzutów:
  [viewport-cpu-evidence.json](./audit-evidence/RELAY-16.4-viewport-20261216-163330/viewport-cpu-evidence.json).
  Poprzedni status „brak pomiaru CPU” dotyczy wcześniejszego stanu audytu;
  **NOT READY FOR RELEASE** pozostaje bez zmian.

## Profil CPU: przyczyna wysokiego obciążenia — BLOCKED, 16 grudnia 2026, 16:42 CET

- **Objaw jest potwierdzony, przyczyna nie:** wcześniejszy pomiar kandydata
  16.4.0.0 wykazał 86,19% i 89,33% jednego rdzenia w 30-sekundowych próbkach.
  To pomiar czasu CPU procesu, nie profil stosów i nie wskazuje najdroższych
  metod.
- **Profiler per-process nie jest dostępny bez instalacji:** `dotnet-trace`,
  `dotnet-counters`, PerfView i `xperf` nie są obecne. Dostępny
  `dotnet-dump` 10.0.750501 zbiera i analizuje zrzuty pamięci; jego pomoc nie
  oferuje próbkowania CPU. Nie zebrano zrzutu pamięci ani nie instalowano
  narzędzi. `wpr.exe` istnieje, ale nie uruchomiono śladu systemowego, który
  nie spełniałby ograniczenia do izolowanego procesu.
- **Brak rozstrzygającego dowodu:** nie wykonano profilu GameLibrary ani
  ModLibrary. Nie można przypisać obciążenia renderowaniu/animacjom,
  odświeżaniu UI, obserwatorowi SHIELD ani zadaniom w tle; żadnej z tych
  ścieżek nie należy wskazywać jako winnej na podstawie samych próbek CPU.
- **Najmniejsza uzasadniona zmiana teraz:** żadnej zmiany produktu. Najpierw
  potrzebny jest już dostępny, zgodny z .NET 10 profiler próbkowy per-process,
  działający bez instalacji i podwyższania uprawnień, oraz po jednym krótkim
  profilu dla obu widoków. Dopiero gdy stosy wskażą konkretną zbędną pracę,
  można rozważyć ograniczenie wyłącznie tej pracy, np. ukrytego odświeżania;
  nie zmieniać tempa animacji, smug, blur ani innych efektów. To warunkowy
  kierunek, nie stwierdzona przyczyna ani gotowa poprawka.
- Nie uruchamiano RELAY ponownie, nie zmieniano kodu/instalatora, VM ani
  ustawień. Profilowanie i ustalenie źródła CPU pozostają **BLOCKED**;
  istniejące **NOT READY FOR RELEASE** bez zmian.

## Profile stosów .NET aktualnego Release w diagnozie CPU — wynik i granice, 16 grudnia 2026, 17:07 CET

  - **Narzędzie:** oficjalny `dotnet-trace` 10.0.750501 (`10.0.750501+ad724c4b85e7ae775e42f393c6e95a7557a57954`) zainstalowany wyłącznie przez `--tool-path` w `%LOCALAPPDATA%\Relay\Tools\dotnet-trace`. Jedynym źródłem był NuGet.org; `dotnet nuget verify --all` potwierdził podpis autora Microsoft Corporation i podpis repozytorium NuGet.org. SHA-256 pakietu: `EF17F25724A55F9685BFAF8506A778EA87C2B62783ECA2CA73263226128B0D4E`. Nie dodano narzędzia globalnie ani do PATH. Dokumentacja: [Microsoft Learn — dotnet-trace](https://learn.microsoft.com/en-us/dotnet/core/diagnostics/dotnet-trace).
  - **Kandydat:** Release **16.4.0.0**, `Relay.App.exe` SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`. Dwa oddzielne trace’y po dokładnie 30 s; priorytet procesu `BelowNormal`; okno na nieaktywnym pulpicie miało **5120×1392**, DPI **96**, a aktywny pulpit pozostał bez zmian. Bieżący ekran odczytano jako 5120×1440, obszar roboczy 5120×1392.

    | Widok | Czas trace | CPU procesu podczas zbierania* | Najwyższe `topN` (thread-time, nie CPU) |
    |---|---:|---:|---|
    | GameLibrary | 30 s | 85,99% jednego rdzenia | `WaitHandle.WaitOneNoCheck` 50%; `Win32DispatcherImpl.RunLoop` 24,68%; `WinUiCompositorConnection.RunLoop` 25% inclusive; `RenderLoop.TimerTick` 20,92% inclusive |
    | ModLibrary | 30 s | 98,31% jednego rdzenia | `IOCompletionPoller.Poll` 33,33%; `WaitHandle.WaitOneNoCheck` 22,21%; `LowLevelLifoSemaphore.WaitForSignal` 20,94%; `Win32DispatcherImpl.RunLoop` 10,96%; `RenderLoop.TimerTick` 9,42% inclusive |

    \* Odczyt `TotalProcessorTime` procesu podczas profilowania, nie próbki OS on-CPU i nie porównanie A/B. Podwyższony wynik ModLibrary może uwzględniać narzut profilera; nie jest dowodem regresji względem wcześniejszych 89,33%.
  - **Interpretacja próbek — przyczyna nadal nierozstrzygnięta:** użyty windowsowy profil `dotnet-sampled-thread-time,dotnet-common` próbkuje stosy zarządzanych wątków około co 1 ms i szacuje *wall-clock thread time*, nie czas wykonywania CPU. Widoczne szczyty obejmują `WaitHandle`, poller I/O i semafor, więc nie wolno traktować ich procentów jako udziału w CPU ani jako kosztu aplikacji. Stosy Avalonia/Skia/compositora są obecne, lecz trace nie potwierdza, że powodują wysokie obciążenie. `Missing Symbol` i granice COM/interoperacyjności dodatkowo ograniczają identyfikację.
  - **Ograniczenie platformy:** `dotnet-trace collect` na Windows nie zbiera natywnych stosów biblioteki renderującej, sterownika ani próbek kernela. W tych danych nie da się rozdzielić renderowania natywnego od pracy zarządzanej ani przypisać wcześniejszego 86–89% CPU do obserwatora SHIELD, odświeżania UI, animacji lub innej ścieżki. Brakujący dowód to dozwolony, per-process profiler próbek **on-CPU** z natywnymi stosami; nie uruchamiano `wpr`/śladu systemowego ani nie instalowano kolejnego profilera.
  - **Izolacja:** baza SQLite była kopią w tymczasowym `%TEMP%`; użyto istniejącego statycznego fixture’u Godot z jednym plikiem PCK i zerem modów, bez archiwów ani wdrożeń. Przed startem obu procesów potwierdzono zgodny fingerprint i świeżość jego cache’u, więc detektor zwracał zapisany wynik zamiast skanować i dopisywać diagnostykę. Po pierwszym profilu, przed drugim, oraz po drugim `engine-detection.log` nadal miał 29 281 975 B i czas modyfikacji UTC `2026-12-16 15:35:24`; plik cache zachował czas `2026-12-15 16:50:06`. Oba procesy zamknięto normalnie, a kopie baz tymczasowych usunięto. Nie uruchamiano SHIELD/Defendera, VM ani Bridge’a.
  - **Dowody:** [GameLibrary — trace](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/game-library.nettrace), [stosy exclusive](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/game-library.exclusive.topN.txt), [stosy inclusive](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/game-library.inclusive.topN.txt), [ModLibrary — trace](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/mod-library.nettrace), [stosy exclusive](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/mod-library.exclusive.topN.txt), [stosy inclusive](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/mod-library.inclusive.topN.txt), [metadane i SHA-256](./audit-evidence/RELAY-16.4-dotnet-trace-20261216/).
  - **Decyzja:** profili nie użyto do zmiany produktu ani efektów; nie wykazują konkretnej zbędnej pracy. Przyczyna wysokiego CPU pozostaje **BLOCKED / nierozstrzygnięta** do czasu dostępności procesu-only profilera on-CPU z natywnymi stosami. Werdykt wydania pozostaje **NOT READY FOR RELEASE**.

## UI przy podwyższonym DPI — BLOCKED, odczyt ekranów 16 grudnia 2026, 17:11 CET

- **Odczyt bez zmiany konfiguracji Windows:** użyto efektywnego DPI każdego aktualnie podłączonego monitora (`GetDpiForMonitor`, `MDT_EFFECTIVE_DPI`).

  | Monitor | Główny | Rozdzielczość | Efektywne DPI | Skala |
  |---|---|---|---|---|
  | `\\.\DISPLAY1` | tak | 5120×1440 | 96×96 | 100% |
  | `\\.\DISPLAY2` | nie | 2560×1440 | 96×96 | 100% |

- **Decyzja:** żaden ekran nie ma skali powyżej 100%, więc zgodnie z bramką nie uruchamiano RELAY ani nie tworzono zrzutów. Obcięcia, fokus i dialogi nie zostały ocenione w tej próbie; wynik kontroli podwyższonego DPI to **BLOCKED**, nie PASS. Wcześniejsze zrzuty 32:9 przy DPI 96 nie zastępują tej kontroli.
- Nie zmieniano ustawień Windows, kodu ani instalatora. Nie powtarzano pomiarów CPU, regresji ani prób VM. Werdykt wydania pozostaje **NOT READY FOR RELEASE**; kolejny krok jest możliwy dopiero, gdy któryś monitor będzie już działał powyżej 100%, bez zmiany konfiguracji na potrzeby testu.

## Bramka UI dla 125% DPI — BLOCKED, 16 grudnia 2026, 17:14 CET

- **Kandydat:** Release **16.4.0.0**, `Relay.App.exe` SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
- **Rzeczywiste okno:** uruchomiono je na odizolowanym pulpicie z kopią syntetycznej bazy. Okno przeniesiono na górny monitor `\\.\DISPLAY2` (bounds `{X=2568,Y=-1440,Width=2560,Height=1440}`), jego środek znajdował się na tym ekranie, a `GetDpiForWindow` zwróciło **96 DPI / 100%**, nie oczekiwane 120 DPI / 125%. W tej samej sesji odczyt `GetDpiForMonitor` zwrócił 96×96 dla obu monitorów.
- **Wynik widoków — nie oceniano przy 125%:** nie otwierano widoków ani dialogów po niezaliczeniu bramki DPI; nie zapisywano zrzutów, bo pokazywałyby wyłącznie okno przy 96 DPI.

  | Widok / dialog | Wynik | Zrzut | Obcięcia / fokus |
  |---|---|---|---|
  | Biblioteka gier | **BLOCKED** — okno 96 DPI | brak | nie oceniano |
  | Biblioteka modów | **BLOCKED** — okno 96 DPI | brak | nie oceniano |
  | Dialog BAG | **BLOCKED** — okno 96 DPI | brak | nie oceniano |
  | Dialog dodawania moda | **BLOCKED** — okno 96 DPI | brak | nie oceniano |

- Testowe okno zamknięto normalnie; aktywny pulpit pozostał bez zmian. Nie zmieniano ustawień Windows, kodu, instalatora ani efektów. Nie powtarzano CPU, regresji ani prób VM. Wymóg testu przy 120 DPI nie został spełniony; wszystkie cztery wyniki pozostają **BLOCKED**, nie PASS. Werdykt wydania: **NOT READY FOR RELEASE**.

## FINAL FULL CHECK 2.0 — rozliczenie etapów 0–6, 16 grudnia 2026, 18:53 CET

| Etap | Status | Rozliczenie oparte na bieżących dowodach |
|---|---|---|
| 0. Uporządkowanie dowodów | **PASS — rozliczenie, nie pełny przegląd repozytorium** | Rozdzielono błędy produktu, ograniczenia narzędzi, blokady środowiska i hipotezy oraz host/VM, syntetyczne/rzeczywiste i historyczne/końcowe buildy. Dla ostatniego kandydata zapisano Debug 737 PASS / 0 FAIL / 1 opt-in SKIP i Release 737 PASS / 0 FAIL / 1 opt-in SKIP. Ograniczony cykl moda w Debug oraz benign CLEAN zostały oddzielone od threat-response, pełnego restartu UI i VM. Nadal nie wykonano przeglądu linia po linii wszystkich 143 zmienionych/nowych ścieżek. |
| 1. Analiza kodu produkcyjnego | **PASS — zakres ukierunkowany** | Przegląd objął odzyskiwanie instalacji i Safe Scan, BACKUP/RESTORE, BAG, CHECK, CONNECT/UPDATE, DIAGNOSTICS/SMART REPAIR oraz usuwanie moda. Dla usuwania sprawdzono staging archiwum, walidację jego lokalizacji, rollback rekordu/archiwum/deploymentów i jawny błąd sprzątania. Testy odmowy, rollbacku i usuwania tylko wybranego moda istnieją. Nie wykazano wyczerpującego przeglądu wszystkich kombinacji ani działania na rzeczywistej grze. |
| 2. Naprawa potwierdzonych problemów | **PASS — celowane poprawki** | Poprawki Safe Scan, BACKUP/RESTORE, BAG, SMART REPAIR oraz inne opisane w raporcie mają zapisane testy celowane. W tym rozliczeniu nie znaleziono nowego potwierdzonego błędu produktu; nie wprowadzono zmian ani nie powtarzano testów. Nie oznacza to zaliczenia wszystkich recovery/failure modes. |
| 3. Wydajność bez obniżania jakości | **FAIL** | W spoczynku pozostawało wysokie CPU. Najnowsze izolowane A/B smug na G9 dało 83,30% vs 82,33% jednego rdzenia (jedna próbka 30 s na wariant, różnica −0,97 p.p.); to nie jest wiarygodna poprawa, płynność 240 Hz nie została zmierzona, a obraz nie wykazał klatkowej równoważności 1:1. Późniejsze `dotnet-sampled-thread-time` mierzyło wall-clock thread-time, nie OS on-CPU i nie rozstrzyga przyczyny. Nie zmieniono produktu ani efektów; stabilność długotrwała pozostaje NOT TESTED. |
| 4. UX i podwyższone DPI | **BLOCKED — ograniczony PASS przy 96 DPI** | Zrzuty przy 5120×1440/32:9, oknie 5120×1392 i 96 DPI nie wykazały oczywistych obcięć dla GameLibrary, ModLibrary, BAG i Dodaj mod. Próba na monitorze ustawionym przez użytkownika na 125% potwierdziła jednak `GetDpiForWindow=96 DPI`, nie 120; widoków/dialogów przy wysokim DPI nie oceniano i nie ma dla nich zrzutów. Fokus/Tab ma częściowe, osobne wyniki. |
| 5. Reprezentatywny scenariusz w istniejącym labie | **BLOCKED — wąski podtest hostowy PASS; rozszerzone warianty ODŁOŻONE** | W Debug wykonano jeden połączony test na syntetycznej grze: rzeczywisty SHIELD/Defender dał `CLEAN` dla bezpiecznego ZIP-a i zawartości (0 wykryć), CHECK zachował `Unknown`, BAG A→B→A, odtworzenie usług/SQLite, dezaktywacja i chronione usunięcie przeszły; oryginalny plik gry zachował SHA-256, SQLite integrity/FK checks były czyste. To nie test zagrożenia ani niezależnej detekcji Defendera, nie pełny restart procesu UI (tylko nowe usługi), nie instalator i nie VM. Pełny test VM/Bridge, threat-response, restart UI i COTL 1–20 pozostają NOT TESTED/BLOCKED. Kombinacje silników/platform i rozszerzone BAG są **ODŁOŻONE**. Checkpoint nie jest zaufany: `VerifiedCheckpointAvailable=false`, `CheckpointRestored=false`, `CleanBaseline=Unknown`. |
| 6. Jeden końcowy kandydat | **PASS — powiązanie buildów/artefaktu; BLOCKED — runtime instalatora** | Zapis testów 737/0/1 w obu konfiguracjach odpowiada sekwencji `Build-Distribution.ps1`: Debug build/test, Release build/test, następnie Release win-x64 publish, z którego skrypt kompiluje installer. W finalnym katalogu `20261216-final` faktyczny `Relay.App.exe` ma SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`, zgodny z zapisanym kandydatem; installer `124477A97E0DB371D0C1FA8B15885CF12419B5A49BE249A97709A1C485BCD47E` i ZIP `48881F5DFD71A92E7116439363C8AE91F956958F9D84D69E8818D337511DF2E0` zgadzają się z `SHA256SUMS.txt`. Istniejące dowody wskazują więc ten sam checkout/publish lineage, ale nie dowodzą, że testy uruchomiono na zainstalowanym installerze ani nie są niezależnym podpisanym przypięciem do commitu; w `artifacts` nie ma zachowanych surowych `.trx`. Dołączony smoke-test jest datowany 13 grudnia i nie wiąże wykonania z hashem instalatora z 16 grudnia; obecny installer nie był testowany w czystej VM. Brak Authenticode. |

### Uzgodnienie starszych wpisów

- Liczniki 724/724, 734/734 oraz wcześniejsze 735 PASS / 2 timeouty opisują
  starsze stany. Nie zastępują pełnej regresji końcowego kandydata 737/0/1.
- Wpisy „profiler niedostępny” i „brak pomiaru CPU” poprzedzają późniejsze
  pomiary oraz dwa trace’y `dotnet-trace`. Nowsze trace’y nie rozstrzygają
  przyczyny; wcześniejszy związek z przełącznikiem animacji pozostaje
  obserwacją historyczną, a nie potwierdzonym profilem on-CPU aktualnego
  kandydata.
- Pierwszy odczyt DPI bez uruchomienia aplikacji został uzupełniony późniejszą
  próbą okna na DISPLAY2. Rzeczywisty wynik tej próby to 96 DPI; kontrola 125%
  nadal jest BLOCKED.
- Dawna rekomendacja poprawki postępu Safe Scan została wdrożona i ma
  odnotowane testy. Z kolei wcześniejsze częściowe testy VM/instalatora nie
  odblokowują wymaganej czystej bazy ani testu lifecycle bieżącego instalatora.
- Wiersze starszej tabeli statusów obszarów są migawkami z wcześniejszych
  etapów, a nie aktualnym podsumowaniem. Powyższa tabela 0–6 jest bieżącym
  rozliczeniem; pozostawione wpisy historyczne nie są nowymi PASS.
- Ostatni test cyklu moda potwierdza wyłącznie benign CLEAN i operacje na
  syntetycznych danych w Debug. Nie zmienia statusu testu reakcji Defendera na
  zagrożenie, pełnego restartu UI ani instalatora w VM.

**Werdykt końcowy: NOT READY FOR RELEASE.** Etap 3 pozostaje FAIL z powodu
wysokiego CPU bez rozstrzygającej poprawy lub atrybucji. Etap 4 pozostaje
BLOCKED dla 125% DPI, a etap 5 dla pełnego testu w zaufanej VM.

### Najkrótsze warunki zamknięcia

1. **CPU:** zebrać na tym samym Release kandydata process-scoped OS on-CPU
   profile dla obu widoków; przy proponowanej optymalizacji wykazać
   powtarzalną poprawę z zachowaniem efektów oraz wiarygodną płynność/obrazu.
2. **DPI:** uzyskać faktyczne `GetDpiForWindow=120` na ekranie 125%, a następnie
   udokumentować cztery widoki/dialogi oraz fokus/Tab/Anuluj. Obecny wynik
   96 DPI nie zamyka punktu.
3. **VM/Defender/instalator:** dostarczyć niezależnie uwierzytelniony dowód
   czystego stanu sprzed RELAY powiązany z dokładnym `VmId` i GUID checkpointu;
   skonfigurowany zaufany weryfikator Bridge musi potwierdzić dostępność
   i odtworzenie tej bazy. Dopiero wtedy przetestować bieżący installer
   `124477A97E0DB371D0C1FA8B15885CF12419B5A49BE249A97709A1C485BCD47E`
   w tej VM oraz autoryzowany test reakcji Defendera.
4. **Pełny restart UI:** w tym samym odizolowanym scenariuszu zamknąć i ponownie
   uruchomić rzeczywisty proces Relay, po czym zweryfikować trwały stan,
   CHECK/BAG i pliki. Restart usług/repozytoriów nie wystarcza.

Nie uruchomiono ponownie regresji, nie zmieniono produktu, ustawień, VM ani
nie opublikowano. Nie rozpoczęto 16.5.

## Etap 3 — ocena cache’u dwóch rozmytych smug, 16 grudnia 2026, 17:27 CET

- **Porównanie z cache’em chmur:** istniejący `CacheAmbientCloudTexture`
  rasteruje źródłowy obraz chmur do `RenderTargetBitmap` po otwarciu okna,
  zmianie rozmiaru lub skali, a potem ponownie wykorzystuje bitmapę podczas
  animowanego przesuwania. To cache gotowego obrazu, nie dwóch wektorowych
  ścieżek z `BlurEffect`.
- **Porównanie z wcześniejszym A/B blur:** wcześniejszy harness ustawia okno
  na 1280×800. Zapisane próbki smug A/B (58,43%, 61,34%, 53,43%, 59,36%,
  61,19% jednego rdzenia; brak szóstej próbki B) nie wykazały powtarzalnej
  przewagi. Była to próba porównująca zachowanie blur, a nie cache’owanie
  rasteryzowanych smug; nie jest dowodem dla G9 ani dla proponowanego wariantu.
- **Ocena nowego wariantu:** w `MainWindow.axaml` dwie smugi to wektorowe
  ścieżki z promieniem blur 22 i 20, w osobnych przesuwanych `Border`.
  Wstępne narysowanie ich do pojedynczej tekstury, a następnie przesuwanie
  bitmapy jest inną zmianą niż cache chmur i poprzednie A/B. Nie można jednak
  zagwarantować obrazu 1:1 dla wszystkich faz: ciągłe animowane przesunięcia
  mogą być ułamkowe, a bitmapa wymaga próbkowania/interpolacji, podczas gdy
  oryginał rasteruje ścieżkę i blur przy aktualnej geometrii. Różnice
  antyaliasingu, krawędzi i marginesów blur mogą być widoczne. Zgodność fazy
  krycia nie rozwiązuje tej różnicy obrazu.
- **Bramka i decyzja:** wygląd dokładnie 1:1 nie jest potwierdzony, więc
  zgodnie z warunkiem zadania nie przygotowano nawet kopii wariantu ani nie
  wykonano porównania CPU/płynności/obrazu na G9 5120×1440. Wynik tych
  pomiarów: **NOT TESTED**, nie PASS ani dowód pogorszenia. Nie zmieniono
  produktu, instalatora, VM, ustawień ani efektów. **Nie rekomenduje się
  wdrożenia tej konkretnej optymalizacji** bez rozwiązania problemu
  równoważności obrazu; wcześniejsze A/B pozostaje nierozstrzygające.

## Etap 5 — bramka zaufanej bazy dla testu instalatora, 16 grudnia 2026, 17:29 CET

- **Dowód z zapisanego przebiegu VM:** `Relay1640-20261215-125508-94001919`,
  `collected/host-report.json`, ma `Result=PASS` dla `StartOfflineSuite`,
  potwierdza izolację, włączony Defender oraz nieadministracyjne konto
  `RelayTestRunner`, ale zapisuje `BaselineState=CurrentStateCleanlinessUnknown`.
  `offline-suite-status.json` potwierdza tylko ukończenie partii Storage.
  Wynik tej partii nie dowodzi czystości systemu ani nie odblokowuje
  instalatora. W zebranych artefaktach tej partii nie ma niezależnego raportu
  weryfikacji checkpointu.
- **Samo istnienie nazwy `CLEAN WINDOWS` nie jest potwierdzeniem bazy.**
  Wcześniejszy odczyt Hyper-V odnotował checkpoint o tej nazwie, lecz nie
  uwierzytelnił jego pochodzenia ani czystości. `TestLabBridge.ps1` przypina
  checkpoint o nazwie `RELAY LAB READY` i jego ID; nie wybiera ani nie
  weryfikuje `CLEAN WINDOWS`. `Status` raportuje dla przypiętego punktu
  `CheckpointRestored=false`, `VerifiedCheckpointAvailable=false` oraz
  `CheckpointRestoreBlockReason='No trusted checkpoint verifier is configured.'`.
  `Assert-CheckpointRestoreUnavailable` bezwarunkowo blokuje
  `RestoreVerifiedCheckpoint`.
- **Warunek, który zatrzymuje nowy instalator:** tryb Bridge’a /
  `TestLab.ps1` `UseCurrentTestBaseline` oznacza czystość jako nieznaną.
  Bridge odrzuca w nim operację `Run` instalatora; wejście `-ConfirmCleanCheckpointApplied`
  jest wyłącznie oświadczeniem operatora. Status przy takim oświadczeniu
  nadal określa bazę jako `OperatorConfirmedNotIndependentlyVerified`.
  Reconnect managera celowo wraca do `UseCurrentTestBaseline`, nie zachowuje
  potwierdzenia po utracie sesji. Zatem blockerem nie jest brak działającego
  Defendera ani brak checkpointu o czytelnej nazwie, lecz brak
  uwierzytelnionego, niezależnego powiązania czystości z dokładnym checkpointem
  i brak weryfikatora, który Bridge może zaufać.
- **Jakie świadectwo jest potrzebne:** obecny Bridge nie akceptuje żadnego
  niezależnego manifestu — `VerifiedCheckpointAvailable` jest ustawione na
  `false`, a skrypt nie ładuje `clean-baseline-manifest.json`. Do przyszłego
  odblokowania potrzebne będzie uwierzytelnione świadectwo weryfikatora,
  chronione przed nieautoryzowaną zmianą i jednoznacznie związane z przypiętym
  `VmId` oraz GUID checkpointu. Musi potwierdzać clean installation,
  rzeczywiste odtworzenie tego checkpointu i izolację; deklaracja, nazwa,
  metadane Hyper-V lub ręcznie utworzony manifest nie wystarczą. Oczekiwany
  kontrakt walidacji opisany w `Install-TestLabBaseline.ps1` dodatkowo wiąże
  wynik z zatwierdzonym SHA-256 ISO i dyskiem bazowym, ale Bridge nie ma
  obecnie integracji z tym manifestem.
- **Minimalna czynność właściciela / wznowienie:** jednorazowo autoryzować
  wyłącznie odczyt chronionego, niezależnego dowodu pochodzenia i weryfikacji
  dla dokładnego GUID `CLEAN WINDOWS` (wraz z jego powiązaniem z ID tej VM).
  Nie wystarczy samo potwierdzenie słowne. Dopiero po pozytywnej niezależnej
  walidacji można osobno zatwierdzić konfigurację weryfikatora Bridge’a;
  wymagane jest wtedy, aby jego `Status` zwrócił zweryfikowaną dostępność
  i odtworzenie bazy. Nie przywracano checkpointu ani nie zmieniano Bridge’a,
  uprawnień, ustawień, kodu lub VM w tej turze.
- **Status testów:** test nowego instalatora na czystej VM i testy Defendera
  pozostają **BLOCKED**. Nie ponawiano żadnej próby.

## Etap 3 — bezczynne CPU po minimalizacji aktualnego Release

- **Kandydat:** Release 16.4.0.0, `Relay.App.exe` SHA-256
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
- **Warunki:** jeden proces Relay (PID 18584), widok GameLibrary, ta sama
  izolowana baza syntetyczna przez cały przebieg (1 gra, 0 modów;
  `integrity_check=ok`), 30 s rozgrzewki, priorytet `BelowNormal`, okno
  5120×1392 przy 96 DPI na dedykowanym nieaktywnym pulpicie. Środowisko
  APPDATA i `RELAY_TEST_DATA_ROOT` wskazywało wyłącznie na kopię testową.
  Aktywny pulpit pozostał niezmieniony.
- **Wynik:** `Process.TotalProcessorTime` dał **85,14% jednego rdzenia**
  przez 30,01 s, gdy okno było widoczne i niezminimalizowane, oraz
  **6,14%** przez 30,01 s po potwierdzeniu stanu minimalizacji. Spadek:
  **79,00 punktów procentowych**. Warunek widoczności i braku minimalizacji
  sprawdzono przed pierwszą próbką; minimalizację potwierdzono przed drugą.
  To pojedyncze porównanie tego samego procesu i widoku, bez zmian efektów.
- **Wniosek i granice:** na badanym nieaktywnym pulpicie wysokie zużycie
  CPU nie utrzymało się po minimalizacji; pozostało 6,14% jednego rdzenia.
  Pomiar nie identyfikuje pracy pozostałej po minimalizacji ani jej przyczyny
  i nie dowodzi identycznego zachowania na aktywnym pulpicie. Jedna próbka nie
  jest pomiarem powtarzalności. PowerShell zwrócił nietypowy kod
  `-532265403` (`0xE0434352`) po wypisaniu kompletnego wyniku; proces testowy
  zakończył się, nie znaleziono pasującego zdarzenia aplikacji, a izolowane
  dane tymczasowe usunięto. Przyczyna tego kodu zakończenia pozostaje
  nierozstrzygnięta. Pole `VisibleStateVerified` z końcowego JSON nie opisuje
  pierwszej próbki, ponieważ zostało odczytane już po minimalizacji; obowiązuje
  wcześniejsza kontrola stanu przed pomiarem.
- **Status:** porównanie dla aktualnego kandydata **PASS — pojedynczy pomiar
  kontrolowany**, z powyższymi ograniczeniami. Nie zmieniano kodu, instalatora,
  efektów, ustawień Windows ani VM. Etap 3 pozostaje **FAIL** dla wysokiego
  CPU przy widocznym oknie; jego źródło nie zostało ustalone. Werdykt wydania
  pozostaje **NOT READY FOR RELEASE**.

## Etap 3 — ścieżka animacji wspólnego tła i koszt blur — 16 grudnia 2026, 17:49 CET

- **Kod aplikacji:** `Relay.App` używa standardowych `Style.Animations` w
  `Styles/Theme.axaml:379-395` dla dwóch smug. Każda animuje `Opacity` i
  `TranslateTransform.X` (odpowiednio 5,5 s oraz 6,5 s, nieskończone
  odwracanie kierunku). W `Views/MainWindow.axaml:56-89` smugi są
  wektorowymi `Path` z niezmiennym `Data`; ich promienie `BlurEffect` wynoszą
  22 i 20. Nie ma w `Relay.App` wywołania `ElementComposition` /
  `StartAnimation` dla tych elementów ani innej compositor-native animacji.
- **Dowód ścieżki Avalonia 11.3.8:** używana jest ta wersja pakietu
  (`Relay.App.csproj:15`). Dokumentacja Avalonia rozróżnia XAML/keyframe
  animations (UI thread) od `CompositionAnimation`/`StartAnimation`
  (render thread):
  [Composition animations](https://docs.avaloniaui.net/docs/graphics-animation/composition-animations).
  W kodzie 11.3.8 `AnimationInstance<T>` subskrybuje zegar, oblicza wartość
  interpolowaną w `Step` i publikuje ją do animowanej właściwości;
  [źródło wersji 11.3.8](https://github.com/AvaloniaUI/Avalonia/blob/11.3.8/src/Avalonia.Base/Animation/AnimationInstance%601.cs).
  `Visual` deklaruje `OpacityProperty` jako `AffectsRender`, a zmiana
  `RenderTransform`/mutable transform wywołuje `InvalidateVisual`;
  [źródło wersji 11.3.8](https://github.com/AvaloniaUI/Avalonia/blob/11.3.8/src/Avalonia.Base/Visual.cs).
  `TranslateTransform.X` zgłasza zmianę transformacji:
  [źródło wersji 11.3.8](https://github.com/AvaloniaUI/Avalonia/blob/11.3.8/src/Avalonia.Base/Media/TranslateTransform.cs).
- **Wniosek potwierdzony:** aktualna ścieżka nie jest w pełni compositor-only.
  Na tickach animacji standardowy mechanizm XAML wykonuje pracę zegara i
  interpolacji na UI thread, zmienia właściwości i unieważnia wizual. To nie
  jest dowód na layout przy każdej klatce: `Opacity` i `RenderTransform`
  wpływają na renderowanie, nie na miarę/układ kontrolek. Renderer/compositor
  nadal uczestniczy w prezentacji zaktualizowanego wizualu.
- **Czego nie rozstrzygnięto:** `BlurEffect.Radius` i `Path.Data` nie są
  animowane, a ścieżka blur ma własne `AffectsRender` tylko dla zmiany Radius.
  Zmiany transformacji/opacity wymagają wizualnego odświeżenia, lecz sam kod
  nie pokazuje, czy Skia za każdym razem ponownie rasteruje efekt blur, czy
  ponownie używa warstwy pośredniej. Dotychczasowy `dotnet-trace` mierzył
  thread-time, nie on-CPU ani liczbę wywołań efektu. Nie zebrano liczników
  renderów/layoutu i nie powtarzano pomiaru CPU.
- **Istniejący cache:** `MainWindow.axaml.cs:113-149` rasteruje i ponownie
  wykorzystuje wyłącznie obraz chmur `AmbientCloudTexture`; nie obejmuje
  wektorowych smug ani ich `BlurEffect`.
- **Najmniejszy kandydat do testu, nie zmiana produktu:** w kopii testowej
  zastąpić wyłącznie style animujące dwie smugi compositor-native
  `CompositionAnimation` na `CompositionVisual.Offset` i `Opacity`, zachowując
  obecne czasy, zakresy, kierunek alternate, geometryczne `Path` i promienie
  blur. Przed rekomendacją wdrożenia porównać fazy obrazu i płynność oraz
  zliczyć UI-thread property updates, layout invalidations i wywołania ścieżki
  efektu. `CompositionVisual` obsługuje `Offset` i `Opacity`, ale nie dowodzi
  to samo w sobie identycznego obrazu ani ponownego użycia blur.
- **Status:** UI-thread property updates i render invalidation dla
  standardowych animacji są **POTWIERDZONE**; layout na każdej klatce —
  **NIE**; ponowne liczenie blur na każdej klatce — **NIEROZSTRZYGNIĘTE**.
  Nie zmieniano produktu, DPI, instalatora, VM ani efektów. Wysokiego CPU
  widocznego okna nie przypisuje się tym animacjom bez pomiaru kosztu on-CPU.

## Etap 3 — izolowane A/B animacji compositorowych smug na G9 — 16 grudnia 2026, 18:12 CET

- **Odrębny wariant:** to nie jest wcześniejsze cache’owanie tekstury chmur
  ani A/B blur w 1280×800. W kopii testowej zastąpiono wyłącznie XAML-owe
  animacje dwóch smug animacjami `CompositionVisual.Offset` i `Opacity`.
  Pozostawiono te same ścieżki wektorowe, blur 22/20, czasy 5,5/6,5 s,
  zakresy X −55…+55 i +40…−40, krycie, easing liniowy, alternate i zapętlenie.
  Kod produktu i instalatora nie zmienił się.
- **Środowisko i identyczność:** `DISPLAY1` pracował w 5120×1440, 240 Hz,
  obszar roboczy 5120×1392 i 96 DPI. Oba procesy działały na osobnym,
  nieaktywnym pulpicie w oknie 5120×1392, z tą samą syntetyczną GameLibrary
  (1 gra, 0 modów), świeżo skopiowaną osobno dla każdego przebiegu. SHA-256
  źródłowej bazy fixture przed uruchomieniem:
  `34C6A55E582D332194CF74072E5F3DAD9927659D05ABD5FF6433AAC777FCD99F`.
  Oba katalogi danych skopiowano z tego samego źródła przed startem; SQLite
  blokował odczyt hasha otwartej bazy, a kopie po zakończeniu miały różne
  hashe, więc nie traktuję hashy końcowych jako dowodu tożsamości wejścia.
  Aplikacja używała dokładnego kandydata Release
  (`Relay.App.exe` `A32DC6F…BB833`); wariant różnił się tylko
  `Relay.App.dll` (`510335…BC843` zamiast `ABF0DD…82366`), a pozostałe
  biblioteki Core/GameProfiles/Infrastructure były zgodne. Windows nie był
  zmieniany.
- **CPU — niejednoznaczne, bez poprawy do wdrożenia:** po 30 s rozgrzewki
  wykonano po jednej 30-sekundowej próbce `Process.TotalProcessorTime`,
  przed przechwytywaniem obrazów i przy BelowNormal priority:
  **oryginał 83,30%**, **compositor 82,33% jednego rdzenia**, różnica
  **−0,97 p.p.**. Pojedyncze próbki nie rozstrzygają tak małej różnicy; wysokie
  obciążenie pozostało w obu wariantach.
- **Obraz i fazy — podobne w próbkach, nie dowód 1:1:** zebrano po 131
  zrzutów `PrintWindow`, a następnie dopasowano je po rzeczywistym czasie
  przechwycenia. Najlepsze dopasowanie w wycinku smug wymagało przesunięcia
  275 ms i dało MAE **0,52/255** w obrazie 320×87. Dla pełnych zrzutów
  dopasowanych w czasie 0,257/0,238 s, 3,026/2,755 s oraz 19,704/19,565 s
  odnotowane MAE wycinka smug wyniosło **1,45–2,00/255**; nie widać
  oczywistej zmiany geometrii ani krycia. To potwierdza podobieństwo
  wybranych faz, nie pikselową identyczność każdej klatki.
- **Płynność — NOT TESTED:** mimo celu próbkowania co 100 ms rzeczywiste
  mediany odstępu wyniosły 176,4 ms i 153,2 ms, a P95 453,9 ms i 445,1 ms.
  Daje to najwyżej około 5,7–6,5 próbek/s i nie pozwala ocenić płynności
  prezentacji na monitorze 240 Hz ani wykluczyć krótkich przycięć. Ruch smug
  był widoczny między odległymi próbkami; nie jest to pomiar klatek
  prezentowanych przez compositor.
- **Dowody:** [kontakt faz](./audit-evidence/RELAY-16.4-ambient-composition-ab-20261216-g9/phase-comparison-contact-sheet.png),
  [metryki i ograniczenia](./audit-evidence/RELAY-16.4-ambient-composition-ab-20261216-g9/phase-comparison-metrics.json),
  pełne zrzuty: [oryginał 0,257 s](./audit-evidence/RELAY-16.4-ambient-composition-ab-20261216-g9/baseline-0.26s-frame-000.png),
  [wariant 0,238 s](./audit-evidence/RELAY-16.4-ambient-composition-ab-20261216-g9/composition-0.24s-frame-000.png),
  [oryginał 19,704 s](./audit-evidence/RELAY-16.4-ambient-composition-ab-20261216-g9/baseline-19.70s-frame-098.png),
  [wariant 19,565 s](./audit-evidence/RELAY-16.4-ambient-composition-ab-20261216-g9/composition-19.56s-frame-110.png).
- **Decyzja:** **nie wdrażać**. Zmiana jest odrębna od wcześniejszego cache’u,
  lecz CPU nie wykazało przekonującej korzyści, a płynność i dokładna
  równoważność obrazu pozostają niepotwierdzone. Etap 3 nadal **FAIL**;
  wymagany jest profiler on-CPU oraz wiarygodny pomiar prezentowanych klatek,
  bez wyłączania efektów. Nie zmieniano produktu, instalatora, ustawień
  Windows ani VM; nie rozpoczęto 16.5/17.0.

## Etap 5 — izolowana migracja SQLite 16.3.0 → 16.4.0 — 16 grudnia 2026, 18:31 CET

- **Zakres:** weryfikacja zachowania danych dla istniejącej bazy utworzonej
  przez inicjalizator pakietu 16.3.0, a następnie otwartej przez inicjalizator
  z dokładnego kandydata 16.4.0. Użyto jawnego katalogu syntetycznego;
  nie uruchamiano UI ani instalatora i nie dotykano rzeczywistego AppData,
  VM ani ustawień Windows.
- **Pakiety:** 16.3.0
  (`RELAY-16.3.0-win-x64/app/Relay.Infrastructure.dll`,
  SHA-256 `0F6E63F156B6CE008E826B5B55F2C8850F7902639019B34809A6D471FCF8DF6B`);
  kandydat 16.4.0
  (`RELAY-16.4.0-win-x64-audit-20261216-final/app/Relay.Infrastructure.dll`,
  SHA-256 `2DF4AEAA4D0D4639BC7F2F763C68B7A8EC39BD2DD11011B53B224D0D39B74CA5`).
- **Fixture:** jeden rekord Game, jeden Mod przypisany do gry, jeden BAG,
  jego wpis BagMods oraz aktywny BagSwitchState. Wskazano istniejący syntetyczny
  mod archive i kopię oryginalnego pliku gry; ścieżka kopii była zapisana
  w `Mods.BackupFilesJson`. Zachowano migawkę SQLite sprzed uruchomienia 16.4
  wyłącznie do porównania.
- **Wynik — PASS w tym zakresie:** wartości wszystkich rekordów Game, Mod,
  Bags, BagMods i BagSwitchStates były identyczne przed i po inicjalizacji;
  relacje i aktywny BAG nadal wskazywały te same ID. `integrity_check` zwrócił
  `ok`, `foreign_key_check` nie zwrócił błędów. Zachowano 34 tabele oraz
  wszystkie sprawdzone wcześniejsze kolumny. SHA-256 archiwum pozostał
  `0dddfe0b16bed2ff184a7fd3312992e72316b6cac7899770240aa93fe3323241`,
  a kopii oryginalnego pliku
  `e9495bcb8f86e62d7184596c7b40c935610e74d645ea47664d77f45aaf4e2564`.
  Oba inicjalizatory, przy tym samym jawnym katalogu, wskazały ten sam układ
  `Relay`, `Relay/Mods` i `Relay/Backups`.
- **Istotne ograniczenie:** obie bazy zgłaszały `PRAGMA user_version=1`.
  Inicjalizator 16.4 nie utworzył więc automatycznej kopii bazy przed
  inicjalizacją; katalog `Backups/Database` pozostał pusty. Migawka użyta
  w teście była zewnętrznym artefaktem testowym, nie kopią wykonaną przez
  aplikację. Nie stwierdzono utraty zasianych danych, ale ten test nie dowodzi
  ochrony przed przerwaniem rzeczywistej aktualizacji.
- **Poza zakresem / status:** uruchomienie aplikacji, startowa migracja
  archiwów przez `ModWarehouseService`, domyślne ścieżki Windows,
  aktualizacja pełnym instalatorem oraz odinstalowanie/reinstalacja nie były
  testowane. Wcześniejszy smoke test 16.3 sprawdzał sentinel, nie zawartość
  relacyjną SQLite ([INSTALLER-SMOKE-TESTS.txt](./INSTALLER-SMOKE-TESTS.txt)).
  Zachowanie danych przez inicjalizator SQLite: **PASS — ograniczony test
  syntetyczny**. Pełna aktualizacja instalatorem 16.3→16.4: **BLOCKED**;
  pozostałe przypadki migracji z listy izolowanej pozostają otwarte
  ([ISOLATED-TESTS-16.4.md](./ISOLATED-TESTS-16.4.md)). Nie zmieniano kodu
  produktu, instalatora, efektów, VM ani ustawień; nie rozpoczęto 16.5/17.0.

## Etap 5 — startowa migracja archiwów modów 16.3→16.4 — 16 grudnia 2026

- **Uruchamianie przy zwykłym starcie:** `App.axaml.cs` wywołuje
  `MainWindowViewModel.InitializeAsync`. Ta metoda planuje
  `MigrateModWarehouseInBackgroundAsync` bez warunku wersji bazy, gdy
  `IModWarehouseService` i `IModRepository` są dostępne; DI rejestruje oba
  serwisy. Worker odczytuje mody każdej załadowanej gry, a magazyn wybiera
  rekordy z niepustym `ArchivePath`, istniejącym plikiem i `GameId` obecnym
  w bibliotece. Po migracji nowa ścieżka jest zapisywana przez
  `IModRepository.UpsertAsync`. Zatem istniejące rekordy 16.3 spełniające te
  warunki są objęte zwykłym startupem 16.4; nie trzeba ręcznie wywoływać
  migracji.
- **Ukierunkowany test — PASS:** na izolowanym katalogu utworzonym schematem
  16.3 zasiano jedną syntetyczną grę i jeden mod z nieszkodliwym ZIP-em
  tekstowym. Wywołano `MainWindowViewModel.InitializeAsync`, bez bezpośredniego
  wywoływania metody migracji. Test był filtrowany do jednej pozycji:
  **1 passed, 0 failed**. Test-host załadował DLL-e Relay dokładnie z pakietu
  kandydata: `Relay.App.dll` SHA-256
  `ABF0DD800781C0C3B4AADDFDD6FA3F0B1109728D5750FA1EE4C4C51A5BF82366`
  i `Relay.Infrastructure.dll` SHA-256
  `2DF4AEAA4D0D4639BC7F2F763C68B7A8EC39BD2DD11011B53B224D0D39B74CA5`.
  Wstępny przebieg z DLL-ami z innego builda źródłowego odrzucono po
  niezgodności hashy; nie jest częścią wyniku PASS.
- **Porównanie przed/po:** rekord `Mod` zachował `Id`, `GameId`, nazwę,
  wersję, status i rozmiar 155 B. `ArchivePath` zmienił się z
  `Relay/Mods/legacy-fixture/sample.zip` na
  `Relay/Mods/Synthetic 16.3 Game-16400000/Synthetic 16.3 Mod-16400000/sample.zip`.
  Oryginalny plik pozostał, plik docelowy miał identyczne bajty i SHA-256
  `2c6ec4366551d67eaa58d531a8871c8d1d571c0e61a99417f32e03ae90417c5a`.
  ZIP przeszedł sprawdzenie struktury i odczyt wpisu
  `mod-info.txt` po migracji.
- **Granice dowodu:** użyto prawdziwego inicjalizatora 16.3 wyłącznie do
  przygotowania syntetycznego schematu i danych; nie powtarzano testu migracji
  SQLite. Pełnego procesu UI nie uruchamiano, ponieważ `App.axaml.cs`
  bezpośrednio tworzy katalog pod rzeczywistym `%LOCALAPPDATA%`; zamiast tego
  przetestowano dokładny kandydatowy `MainWindowViewModel.InitializeAsync`
  z izolowanymi repozytorium i magazynem. Nie uruchamiano instalatora ani VM
  i nie dotykano rzeczywistych danych. Pełna aktualizacja instalatorem,
  odinstalowanie i reinstalacja pozostają **BLOCKED / NOT TESTED**. Wynik
  dotyczy jednej istniejącej ścieżki archiwum; nie dowodzi zachowania
  dla brakujących, nieczytelnych ani niejednoznacznych źródeł. Nie rozpoczęto
  16.5.

## Etap 3 — próbkowanie rzeczywistego CPU: BLOCKED, 16 grudnia 2026, 19:15 CET

- **Kandydat:** Release 16.4.0.0, `Relay.App.exe` SHA-256
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
- **Dostępny profiler:** lokalny `dotnet-trace` 10.0.750501 jest obecny w
  `%LOCALAPPDATA%\Relay\Tools\dotnet-trace`; nie uruchamiano instalacji ani
  nie zmieniano PATH. `dotnet-trace list-profiles` wykazuje
  `cpu-sampling (collect-linux)`, czyli próbkowanie CPU jądra dostępne dla
  Linux, a nie dla tego hosta Windows. Windowsowy profil
  `dotnet-sampled-thread-time` próbkuje stosy zarządzanych wątków, by
  szacować czas ścienny; nie mierzy czasu wykonywania CPU i nie może
  rozstrzygnąć żądanego pytania. Wcześniejsze profile tego rodzaju są
  wyłącznie dowodem historycznym i nie zostały powtórzone ani potraktowane
  jako próbki CPU.
- `PerfView`, `xperf` i `dotnet-counters` nie są dostępne; katalog Windows
  Performance Toolkit także nie istnieje. Systemowe `wpr.exe` jest dostępne,
  ale nie uruchomiono go: zbiera ślad systemowy, a nie profil wyłącznie
  procesu RELAY. Użycie go nie spełniłoby ograniczenia zakresu.
- **Nie wykonano próbek:** nie uruchamiano RELAY, nie tworzono fixture'u ani
  śladów i nie zebrano nowych 30-sekundowych próbek dla widocznego lub
  zminimalizowanego okna. Odczyt geometrii ekranu potwierdził DISPLAY1
  5120×1440 (obszar roboczy 5120×1392); nie jest to dowód działania
  aplikacji ani pomiar DPI okna.
- **Wynik:** przyczyna wcześniejszego wysokiego CPU pozostaje
  **BLOCKED / nierozstrzygnięta**. Nie ma nowych dowodów przypisujących
  koszt do kodu RELAY, Avalonia/Skia ani renderowania natywnego. Do wznowienia
  potrzebny jest już dostępny i dozwolony profiler on-CPU dla Windows,
  który ogranicza zbieranie do procesu RELAY i udostępnia stosy użyteczne
  do atrybucji. Bez niego nie należy wnioskować o przyczynie ani zmieniać
  produktu. Nie zmieniano kodu, efektów, ustawień, instalatora, Bridge'a ani
  VM; nie podnoszono uprawnień. **NOT READY FOR RELEASE** bez zmian.

## Etap 3 — liczniki CPU procesu i wątków: 16 grudnia 2026, 19:38 CET

- **Kandydat i warunki:** Release 16.4.0.0, `Relay.App.exe` SHA-256
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
  Jeden proces **PID 19796**; oba okna mierzono w tym samym PID, po
  30-sekundowej rozgrzewce, przy priorytecie `BelowNormal`. Świeża baza,
  `RELAY_TEST_DATA_ROOT`, `APPDATA`, `LOCALAPPDATA` i katalog tymczasowy
  wskazywały na odizolowaną kopię; w bazie było 0 gier i 0 modów.
- **Położenie i widok:** okno było na G9 (`\\.\DISPLAY1`, 5120×1440),
  bounds `0,0–5120,1392`, na pierwszym planie, przy `GetDpiForWindow=96`.
  Strona świeżego profilu to domyślna `GameLibrary`. Przed drugim oknem
  potwierdzono stan zminimalizowany. Geometria i DPI nie były zmieniane
  w ustawieniach systemowych.
- **Liczniki:** `Process.TotalProcessorTime` oraz `ProcessThread.TotalProcessorTime`;
  procent jednego rdzenia = przyrost CPU / rzeczywisty czas okna. Każdy TID
  pochodzi z badanego PID; poniżej podano pięć najwyższych przyrostów na okno.

  | Okno | Czas ms | CPU procesu ms | Proces, % 1 rdzenia | Suma przyrostów wątków ms | Najbardziej kosztowne wątki: TID — CPU ms (% 1 rdzenia) |
  |---|---:|---:|---:|---:|---|
  | GameLibrary widoczne | 30 033,5 | 29 296,9 | **97,55%** | 29 282,0 | 3424 — 20 922 (69,66%); 11920 — 3 750 (12,49%); 41380 — 2 078 (6,92%); 38096 — 1 609 (5,36%); 37636 — 844 (2,81%) |
  | Zminimalizowane | 30 018,5 | 6 765,6 | **22,54%** | 6 766,0 | 11920 — 3 703 (12,34%); 38096 — 2 219 (7,39%); 3424 — 828 (2,76%); 13288 — 16 (0,05%) |

- Różnica między sumą widocznych przyrostów wątków a licznikiem procesu
  wyniosła 14,9 ms w pierwszym oknie i 0,4 ms w drugim. Odczyty wątków
  miały zero błędów; liczba wątków zmieniła się z 70 do 67 w pierwszym
  oknie i pozostała 67 w drugim.
- **Atrybucja:** liczniki potwierdzają, że widoczne okno koncentrowało CPU
  głównie na TID 3424, a po minimalizacji największe przyrosty miały TID
  11920 i 38096. Nie zebrano stosów ani symboli; role tych wątków oraz
  pochodzenie pracy (kod RELAY, Avalonia/Skia lub kod natywny) pozostają
  **nierozstrzygnięte**. Nie przypisuje się im ról na podstawie TID z
  wcześniejszych procesów.
- **Porównywalność i werdykt:** poprzednie 85,14% / 6,14% dotyczyło
  syntetycznej bazy z 1 grą i 0 modów; ten zestaw używał świeżej bazy
  z 0 grami i 0 modów. Dane nie są więc ścisłym powtórzeniem poprzedniego
  porównania, choć w ramach tej pary PID, dane, kandydat, monitor i rozmiar
  okna były stałe. Nowe pomiary pokazują **97,55%** przy widocznym oknie
  oraz **22,54%** po minimalizacji; nie wyjaśniają przyczyny i nie są
  dowodem regresji względem poprzedniej próbki. Wydajność pozostaje
  **FAIL / nierozstrzygnięta** do czasu atrybucji stosów.
- Pierwszy techniczny przebieg potwierdził PID i warunki, lecz wrapper
  przechwycił wyniki do zmiennych; nie został użyty jako dowód. Powyżej
  zapisano jeden poprawnie wyemitowany zestaw dwóch okien. Izolowane pliki
  tymczasowe usunięto. Nie instalowano narzędzi, nie uruchamiano profilera,
  śladu systemowego, VM ani regresji; nie zmieniano produktu, ustawień
  Windows, efektów ani płynności. **NOT READY FOR RELEASE** bez zmian.

## Etap 5 — import zablokowany przez symulowany wynik SHIELD: PASS w ograniczonym zakresie, 16 grudnia 2026, 19:30 CET

- **Brakujący wcześniejszy dowód:** `RelayShield_EicarThreatBlocksImport`
  sprawdzał wyjątek i brak magazynu moda przy wyniku atrapy, a osobny test
  sprawdzał odczyt historii. Żaden nie łączył blokady importu, kwarantanny
  i ponownego otwarcia bazy. Nie użyto próbki EICAR.
- **Kandydat:** Release 16.4.0.0, `Relay.App.exe` SHA-256
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`;
  harness załadował dokładnie z tego pakietu `Relay.Infrastructure.dll`
  SHA-256 `2DF4AEAA4D0D4639BC7F2F763C68B7A8EC39BD2DD11011B53B224D0D39B74CA5`
  i `Relay.Core.dll` SHA-256
  `0CCF262B2037125F481DF2EB0F0E7CBFF381F953A3853CA06BB282D3DBD00E9C`.
- **Ukierunkowany test — PASS:** w jednorazowym katalogu tymczasowym
  użyto nieszkodliwego ZIP-a `readme.txt`, SHA-256
  `02C2B27A8DF69C4313E5EFC048F1E662873FB69530384BD2250546A00659760D`.
  Wyłącznie atrapa w harnessie zwróciła `THREAT_FOUND`, jedną syntetyczną
  nazwę wykrycia i `WasQuarantined=true`; sama atrapa przeniosła ZIP do
  swojego katalogu kwarantanny, zachowując jego hash. Wynik zapisano przez
  writer historii SHIELD kandydata, a `ImportAsync` zakończył się
  `RelayShieldThreatException`.
- Po blokadzie importu repozytorium nie zawierało rekordu moda, rejestr
  wdrożeń nie zawierał wpisu, magazyn `Mods` był pusty, a syntetyczny
  katalog gry zachował wyłącznie oryginalny plik i jego hash. Po wyczyszczeniu
  pul SQLite nowa instancja `RelayShieldService` odczytała historię z tym
  samym ID skanu, `GameId`, `ModId`, ścieżką i SHA-256 oraz zgodnymi
  `THREAT_FOUND`, liczbą wykryć, etykietą harnessu i `WasQuarantined=true`.
- **Granice dowodu:** testował kod importu i zapis/odczyt historii kandydata,
  ale odpowiedź oraz ruch do kwarantanny wykonała wyłącznie atrapa testowa;
  nie uruchomiono `Relay.App.exe`, prawdziwego Defendera ani rzeczywistego
  zagrożenia. To nie potwierdza reakcji Defendera ani jego rzeczywistej
  kwarantanny — pozostają osobno **BLOCKED / NOT TESTED**. Tymczasowy harness
  i jego pliki wynikowe usunięto po teście; produkt i SHIELD nie były zmieniane.
  CPU pozostaje odłożone, bez nowego pomiaru; VM, ustawień ani pełnej regresji
  nie uruchamiano. **NOT READY FOR RELEASE** bez zmian.

## Etap 3 — właściciel głównego HWND a koszt CPU: 16 grudnia 2026, 19:41 CET

- **Zachowane dowody:** przeszukanie raportu i `audit-evidence` nie znalazło
  TID właściciela HWND dla poprzedniego PID 19796. Historyczny TID 3424 nie
  może więc zostać powiązany z właścicielem okna na podstawie zapisanych
  danych.
- **Jeden krótki odczyt:** dokładny Release 16.4.0.0, `Relay.App.exe`
  SHA-256 `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`;
  świeża pusta baza, 0 gier i 0 modów, domyślna `GameLibrary`, G9
  `\\.\DISPLAY1`, okno 5120×1392 przy 96 DPI, priorytet `BelowNormal`.
  Przez 10 031,7 ms licznik procesu wzrósł o **10 125,0 ms (100,93% jednego
  rdzenia)**. `GetWindowThreadProcessId` dla głównego HWND zwrócił PID 42152
  i właściciela **TID 12108**; jego CPU wzrósł o **437,5 ms (4,36%)**.
  Najdroższy w tym PID był **TID 38976** z **7 343,8 ms (73,21%)**.
  Zatem w tym odczycie najdroższy wątek **nie był właścicielem HWND**.
- **Zakres wniosku:** porównanie zawęża bieżący koszt do wątku innego niż
  wątek właściciela głównego okna; nie identyfikuje, czy jest to compositor,
  renderer, inny kod RELAY czy praca natywna. Nie dowodzi, czy historyczny
  TID 3424 z PID 19796 był właścicielem HWND — TID 38976 należy do nowego
  PID i nie jest z nim utożsamiany. Bez stosów i symboli rola oraz przyczyna
  pozostają **nierozstrzygnięte**.
- Izolowane dane tymczasowe usunięto. Nie instalowano narzędzi, nie zbierano
  śladu systemowego, nie zmieniano produktu, efektów ani ustawień; nie
  uruchamiano VM ani regresji. Status wydajności pozostaje **FAIL**,
  a wydanie **NOT READY FOR RELEASE**.

## Etap 3 — opis Windows najdroższego wątku: 16 grudnia 2026

- **Poprzednie ślady nie wiązały nazw z licznikami:** zapisane `dotnet-trace`
  należą do PID 35584 i 40148 oraz profilu `dotnet-sampled-thread-time`,
  który szacuje wall-clock thread-time, nie OS on-CPU. Nie dotyczą PID 19796,
  42152 ani nowego PID 43192; nie pozwalają przypisać historycznego TID 3424.
- **Jeden odczyt 10 s:** dokładny Release 16.4.0.0, PID 43192, pusta
  izolowana baza (0 gier/modów), domyślna `GameLibrary`, widoczne na
  pierwszym planie okno G9 `\\.\DISPLAY1` 5120×1392 przy 96 DPI.
  `Process.TotalProcessorTime` wzrósł o **10 015,6 ms** w **10 035,8 ms**
  (99,80% jednego rdzenia). Najdroższy był TID **33924**: **7 375,0 ms**
  (73,49%); `GetThreadDescription` zwrócił `DwmRenderTimerLoop`.
  Odczyt używał wyłącznie `THREAD_QUERY_LIMITED_INFORMATION`, a PID wątku
  sprawdzono przez `GetProcessIdOfThread`.
- **Weryfikacja nazwy:** kandydatowy `Relay.App.deps.json` wskazuje
  `Avalonia.Win32/11.3.8`. Oficjalne źródło wersji
  [WinUiCompositorConnection.cs](https://github.com/AvaloniaUI/Avalonia/blob/11.3.8/src/Windows/Avalonia.Win32/WinRT/Composition/WinUiCompositorConnection.cs)
  i
  [DirectCompositionConnection.cs](https://github.com/AvaloniaUI/Avalonia/blob/11.3.8/src/Windows/Avalonia.Win32/DComposition/DirectCompositionConnection.cs)
  tworzy w obu przypadkach background STA thread o nazwie
  `DwmRenderTimerLoop`, który wchodzi do `connect.RunLoop()`. W kodzie Relay
  nie nadano własnej nazwy o tej wartości. Opis potwierdza zatem rolę wątku
  jako **pętli połączenia compositorowego Avalonia**. Sama nazwa nie
  rozróżnia wariantu WinUI od DirectComposition. Wcześniejszy ślad PID 35584
  zawiera `WinUiCompositorConnection.RunLoop`, ale nie jest powiązany z TID
  33924 ani jego licznikiem on-CPU.
- **Hipoteza do ewentualnej późniejszej weryfikacji:** widoczny compositor
  Avalonia wykonuje nadmierną lub zbyt częstą pracę w pętli `Tick`/commit,
  powodując wysoki CPU. Odczyt nazwy i licznika nie dowodzi przyczyny
  wewnątrz pętli ani ponownego renderowania smug; nie zebrano stosów.
  Nie wykonywać kolejnej próby w tym etapie. CPU pozostaje **FAIL**,
  przyczyna szczegółowa — nierozstrzygnięta.
- Nie instalowano narzędzi, nie używano administratora ani śladu systemowego;
  dane tymczasowe usunięto. Nie zmieniano produktu, ustawień, efektów ani
  płynności; nie uruchamiano VM ani pełnej regresji. **NOT READY FOR RELEASE**.

## Etap 3 — kontrola pustego okna Avalonia: PASS kontrolny, 16 grudnia 2026, 19:54 CET

- **Naprawiony launcher:** poprawiona próba użyła zweryfikowanego
  `C:\Program Files\dotnet\dotnet.exe` i apphosta buildu, osobnego
  `$controlPid` oraz oddzielnie raportowała start i sprzątanie. Nie użyto
  nieistniejącej ścieżki `System32\dotnet.exe` ani zmiennej `$PID`.
- **Układ kontroli:** projekt poza repozytorium, osobny katalog,
  .NET 10.0.404 x64, Release, Avalonia 11.3.8, `UseWin32` + `UseSkia`,
  brak animacji i danych użytkownika. Build był poprawny; proces kontrolny
  wystartował przez apphost.
- **Warunki potwierdzone:** PID 38860, G9 `\\.\DISPLAY1`, widoczne i aktywne
  okno 5120×1392, `GetDpiForWindow=96`; położenie i DPI nie były zmieniane
  przez ustawienia systemowe. Po rozgrzewce wykonano dokładnie jedno
  30-sekundowe okno pomiarowe.
- **Wynik kontroli:** 30 039,4 ms; `Process.TotalProcessorTime` wzrósł o
  **812,5 ms**, czyli **2,70% jednego rdzenia**. Wątek **TID 34128**
  o nazwie `DwmRenderTimerLoop` zużył **500,0 ms**, czyli **1,66% jednego
  rdzenia**.
- **Porównanie tylko z zapisanym pomiarem RELAY:** poprzedni wiarygodny
  pomiar pustej izolowanej biblioteki RELAY miał proces **99,80%**
  i `DwmRenderTimerLoop` **73,49% jednego rdzenia** przez 10 035,8 ms.
  Ta kontrola RELAY nie była ponawiana. Różnica w procesie wynosi około
  **97,10 punktu procentowego**; różnica w opisanym wątku około
  **71,83 punktu procentowego**.
- **Zgodność i ograniczenia:** oba pomiary używały tego samego G9,
  Avalonia 11.3.8, `UseWin32` + `UseSkia`, 5120×1392 i 96 DPI. RELAY
  mierzył 10 s, kontrola 30 s; RELAY miał pustą bazę i widoczną GameLibrary,
  a kontrola była bez danych i bez UI produktu. Backend compositorowy
  nie został zweryfikowany jako identyczny: `DwmRenderTimerLoop` potwierdza
  pętlę Avalonia, ale nazwa sama nie rozróżnia WinUI od DirectComposition.
  Różny czas próbkowania i treść UI ograniczają wnioski; brak potwierdzenia
  identycznego backendu blokuje przypisanie całości różnicy do kodu RELAY.
- **Werdykt kontrolny:** to porównanie w istotny sposób obala wersję
  silną hipotezy, że *puste okno 11.3.8 samo zużywa podobne 99/73% CPU*.
  Nie dowodzi przyczyny RELAY ani nie rozwiązuje pozostałego kosztu:
  wymaga on późniejszej profilowanej weryfikacji. Etap 3 nie zostaje PASS;
  pozostaje **FAIL / przyczyna szczegółowa nierozstrzygnięta**, a wydanie
  **NOT READY FOR RELEASE**.
- Wykonano dokładnie jeden poprawiony pomiar kontrolny. Projekt, apphost i
  dane tymczasowe usunięto; błąd sprzątania był brak. Nie instalowano
  narzędzi, nie podnoszono uprawnień, nie zmieniano kodu RELAY, efeków,
  ustawień, VM ani instalatora; nie powtórzono regresji i nie rozpoczęto 16.5.

## Etap 3 — izolacja animowanego AmbientBackground: PASS pomiarowy, 16 grudnia 2026, 19:57 CET

- **Układ izolacji:** tymczasowy projekt poza repozytorium, Release .NET
  10.0.404 x64, Avalonia 11.3.8, `UseWin32` + `UseSkia`. Odtworzono wyłącznie
  warstwy `AmbientBackground`: geometrie smug i ścieżek, marginesy, gradienty,
  krycie, blury 22 i 20, sześć cząstek, obraz `storm.png` oraz animacje
  z `Theme.axaml`.
- **Kontrola tożsamości:** obraz `storm.png` SHA-256
  `0BBABE19D3064EBF66AAF1A575F2168AC0901F8261D5D44D70B851B128B08E6D`.
  Jedno widoczne na pierwszym planie okno G9 `\\.\DISPLAY1`, 5120×1392,
  `GetDpiForWindow=96`, jeden PID 28336 i jeden HWND dla obu faz. Backend
  był identyczny w ramach A/B: `UseWin32` + `UseSkia`.
- **Para A/B:** po 30 s rozgrzewki potwierdzono `PHASE=A`, wykonano
  30 035,9 ms z blokadą animacji, a następnie potwierdzono automatyczną
  zmianę `PHASE=B` i wykonano 30 019,0 ms z oryginalnymi iteracjami,
  alternate, przesunięciami TranslateTransform i opacity.

  | Faza | CPU procesu ms | Proces, % jednego rdzenia | DwmRenderTimerLoop TID | Dwm, CPU ms | Dwm, % jednego rdzenia |
  |---|---:|---:|---:|---:|---:|
  | A — animacje wyłączone | 2 453,1 | 8,17% | 42556 | 1 328,1 | 4,42% |
  | B — oryginalne animacje | 14 640,6 | 48,77% | 42556 | 12 750,0 | 42,47% |

  Różnica B−A wyniosła **40,60 punktu procentowego** dla procesu i
  **38,05 punktu procentowego** dla `DwmRenderTimerLoop`.
- **Wniosek:** samo animowanie odtworzonych warstw AmbientBackground jest
  wystarczające, by wywołać duży, mierzony koszt; przejście z fazy A do B
  podniosło proces z 8,17% do 48,77% i TID Dwm z 4,42% do 42,47%.
  Kontrola nie odtworzyła całego kosztu zapisanej biblioteki RELAY
  (99,80% procesu i 73,49% Dwm przez 10 s), więc nie dowodzi, że
  AmbientBackground jest jedyną przyczyną ani że pozostający koszt pochodzi
  z całego UI.
- **Granice dowodu:** kontrola nie zawierała cache'u chmur
  `RenderTargetBitmap` używanego przez RELAY, pełnego AppShell, GameLibrary,
  artwork modułu, timerów stanu gry ani pozostałych blurów. Zachowano te same
  warstwy tła i animacje, ale nie pełny pipeline RELAY. Backend Windows został
  potwierdzony tylko na poziomie wyboru Avalonia `UseWin32` + `UseSkia`,
  nie jako identyczna implementacja shadow/compositor na tym konkretnym hoste.
- Dane i proces kontrolny usunięto. Nie zmieniano RELAY, efektów,
  ustawień, VM, instalatora ani pełnej regresji; nie rozpoczęto 16.5.

## Etap 3 — zsynchronizowana izolacja rozmycia 22/20: BLOCKED, 16 grudnia 2026, 20:10 CET

- **Naprawiona metoda:** poza repozytorium przygotowano osobną aplikację
  Avalonia 11.3.8/.NET 10.0.404, która utrzymuje fazę A do czasu sygnału
  z osobnego pliku. Nie używa timera przełączania A→B i zapisuje plik stanu
  `PHASE=A_EFFECTS=22,20` albo `PHASE=B_EFFECTS=NULL` razem z tytułem okna.
- **Warunki:** scena miała identyczne animacje, geometrię, krycie i zasoby
  w obu fazach; B miało usuwać wyłącznie efekty 22 i 20 z dwóch smug.
  Konfiguracja była `UseWin32` + `UseSkia`, G9 5120×1392, 96 DPI.
- **Próba nieprzeprowadzona:** projekt buildował się w Release bez błędów.
  Pierwsza próba launchera została zatrzymana na błędzie kolizji nazwy
  zmiennej `$pid` z zastrzeżonym `$PID` i nie uruchomiła pomiaru. W
  poprawionym launchu używającym `$blurPid` okno nie przejęło potwierdzonego
  foregroundu G9 i kontrola zwróciła `Blur window state mismatch`. Pomiar
  A/B, sygnał przejścia i stabilizacja B nie zostały wykonane.
- **Decyzja:** warunki fazy i widocznego okna nie zostały zweryfikowane,
  więc koszt rozmycia pozostaje **BLOCKED / NOT TESTED**. Nie wykonano
  kolejnej próby ani ponownego pomiaru pustego okna, pełnego RELAY,
  poprzedniego ruchu lub wcześniejszego A/B.
- Projekt i katalog tymczasowy usunięto. Nie instalowano narzędzi,
  nie zmieniano kodu RELAY, efektów, ustawień, VM ani instalatora;
  nie uruchamiano pełnej regresji ani 16.5.

## Etap 4A — diagnoza ziarnistości tła: BLOCKED, 17 grudnia 2026

- **Odnalezione ślady i stan produktu:** nie istnieje potwierdzona
  zmiana ani poprawka ziarnistości. Rozdzielono jednak `storm.png` od
  warstw nakładki i renderowania za pomocą istniejącego zasobu i zrzutu.
  Zasób ma rozdzielczość 3840×2160, format PNG, RGB i SHA-256
  `0BBABE19D3064EBF66AAF1A575F2168AC0901F8261D5D44D70B851B128B08E6D`.
  Zapisane zrzuty biblioteki są 5120×1392 przy rzeczywistym DPI 96;
  widok ten nie stanowi potwierdzonego porównania przed/po.
- **Analiza wysokoczęstotliwościowa:** po filtrze GaussianBlur radius 3
  ciemny region `storm.png` miał high-pass standard deviation około
  1,94 (p95 bezwzględnych różnic około 4 poziomów). Dalszy centralny
  ciemny region zrzutu miał high-pass standard deviation około 1,95
  (p95 około 3 poziomów). Lewy region zrzutu miał około 1,47.
- **Wniosek źródłowy:** ten wynik pokazuje zgodne drobne komponenty
  obrazu w zasobie i w zrzucie, ale nie rozróżnia ich źródła: nie da się
  dowieść, czy ziarnistość pochodzi z `storm.png`, nakładki animowanej
  chmury, smugi/blur, maski lub przepływu Avalonia/Skia. Brak próbki
  bez danego zasobu i brak pary przed/po w tym samym oknie powstrzymuje
  klasyfikację jako potwierdzone ziarno zasobu.
- **Decyzja 4A:** **BLOCKED**, bez zmiany produktu ani zasobu.
  Nie usunięto ani nie wygładzono `storm.png`, nie zmieniono
  `MainWindow.axaml`, `MainWindow.axaml.cs`, `Theme.axaml`, gradientu,
  palety, smug, blurów, animacji, Liquid Glass, Dynamic Push, LED ani
  Relay Engine.
- Nie wykonano nowego uruchomienia aplikacji ani nowego zrzutu przed/po.
  Nie zmieniano rozdzielczości, DPI ani ustawień ekranu; nie uruchamiano
  VM, instalatora, pełnej regresji ani 16.5. Ograniczenie kosztu blur
  pozostaje osobno **BLOCKED** i nie było ponawiane.

## Etap 4A — kontrola przyczynowa zasobu storm.png: BLOCKED, 17 grudnia 2026

- **Ostatnia próba:** przygotowano tymczasowy projekt poza repozytorium,
  Avalonia 11.3.8, Avalonia Headless + Skia, bez widocznego okna i bez
  przejmowania fokusu. Rozdzielczość sceny ustawiono na 5120×1392; nie
  zmieniano ustawień ekranu ani DPI. Dwie próby miały wczytać te same
  warstwy i jedną z dwóch kopii zasobu.
- **Obraz A — oryginał:** `Relay.App/Assets/Backgrounds/storm.png`, RGB,
  3840×2160, SHA-256
  `0BBABE19D3064EBF66AAF1A575F2168AC0901F8261D5D44D70B851B128B08E6D`.
- **Obraz B — kontrolna kopia:** jedynie drobna składowa RGB około 1 px
  została ograniczona do 35% amplitudy względem gaussowskiego podłoża.
  Kopia pozostała RGB, 3840×2160 i zachowała szerokie struktury chmur.
  SHA-256
  `608AC8780B643BF4B1EE1C3F030F05BAAF62DDF50CB5D5AFB62A1BAA93301BAA`.
  Średnia różnica wszystkich kanałów wynosiła 0,788 poziomu, p95 różnicy
  2 poziomy i maksimum 12; średnie RGB i odchylenia standardowe pozostały
  bliskie oryginałowi.
- **Wynik renderowania:** build kontrolny przeszedł. Utrzymywał się poza
  repozytorium, ale dwa uruchomienia nie wypisały żadnego PNG frame'u
  (`A-frame.png` ani `B-frame.png`). Nie uzyskano identycznej klatki
  Avalonia 1:1 ani porównania tego samego ciemnego wycinku pod pasmowaniem
  i ubytkiem detali.
- **Decyzja:** nie można potwierdzić, że ziarnistość pochodzi z zasobu,
  ani że filtrowana kopia poprawia obraz. Zatem 4A pozostaje **BLOCKED**.
  Nie zmieniono `storm.png`, MainWindow, Theme, gradientu, kolorów, smug,
  bluru, animacji, Liquid Glass, Dynamic Push, LED ani Relay Engine.
- Nie wykonano pomiarów CPU, przejęcia fokusu, instalacji narzędzi ani
  nowego testu G9. Wystąpił jeden problem uruchomienia renderu headless,
  ale nie został ponawiany. Projekt, obrazy i katalog kontrolny usunięto.

## Etap 3 — izolacja kosztu rozmycia 22/20: BLOCKED, 16 grudnia 2026, 20:02 CET

- **Cel i konfiguracja:** jedna para poza repozytorium, Avalonia 11.3.8,
  .NET 10.0.404 x64, Release, `UseWin32` + `UseSkia`, to samo G9
  `\\.\DISPLAY1`, jedno okno 5120×1392, `GetDpiForWindow=96`, jeden PID
  31928 i identyczne animacje warstw w obu fazach.
- **Faza zakładana jako A:** oryginalne `BlurEffect` 22 i 20 na dwóch
  smugach. Faza B miała usuwać wyłącznie te dwa efekty, zachowując geometrię,
  krycie, obrazy i konfigurację animacji.
- **Wynik pomiarowy niezaliczony:** po rozgrzewce i pierwszym oknie
  30 049,8 ms skrypt odczytał tytuł `PHASE=B`, nie `PHASE=A`.
  Licznik tego okna dał 49,40% procesu i 43,31% w
  `DwmRenderTimerLoop`, TID 5872. Drugie okno 30 023,5 ms również miało
  `PHASE=B` i dało 44,55% procesu oraz 39,19% w tym samym wątku.
- Ponieważ pierwsza faza nie została potwierdzona, nie można wykonać
  poprawnego odejmowania A−B ani uznać różnicy 4,85 punktu procentowego
  procesu i 4,12 punktu procentowego Dwm za wynik rozmycia. Nie było
  potwierdzonej, rozdzielonej fazy A; pomiar nie spełnia wymagania jednej
  pary bez nakładania się faz.
- **Decyzja:** kierunek rozdzielenia rozmycia od ruchu pozostaje
  **BLOCKED / NOT TESTED**, bez kolejnej próby. Nie przeprowadzano
  ponownie pomiaru pustego okna, pełnego RELAY ani poprzedniej kontroli
  ruchu. Dane i proces kontrolny usunięto. Nie instalowano, nie zmieniano
  kodu produktu, efektów, ustawień, VM ani instalatora; nie wykonano pełnej
  regresji i nie rozpoczęto 16.5.

## 6I: lokalny instalator po 5B.2 — 17 grudnia 2026

- Osobny niepodpisany instalator 16.4.0: `artifacts/audit-evidence/RELAY-16.4-5B2-20261217/publish-6G/installer-6H/RELAY-16.4.0-Setup-win-x64.exe`.
- 45 465 767 bajtów, SHA-256 `9A2A7BD18F70AB146A9DBCB030D1BCE3E25EDBC87CDE3D24E49C893E16F9F5AD`. Przed i po kompilacji wszystkie 235 plików wejścia były zgodne z APP-SHA256.txt. Manifest instalatora zawiera 236 pozycji z notą licencyjną. Instalator 6B pozostaje niezmieniony.
- Lokalny ZIP bez instalatora z tego samego katalogu aplikacji: SHA-256 `4A04113AF08A66FAE8F9E52CC9C93D035460641B9DCFEB7EB7A2461A516CB247`.
- PASS dotyczy kompilacji i integralności wejść, nie uruchomienia instalatora. Nie uruchomiono aplikacji, instalatora ani VM, nie powtórzono regresji. Testy startu, instalacji, aktualizacji i odinstalowania na czystej VM pozostają niewykonane. Status wydania: NOT READY FOR RELEASE.

## 5A.2 — przygotowanie instalacji i aktualizacji 16.3 → 16.4 — 18 grudnia 2026

- **Dokładne instalatory:**
  - 16.3.0:
    `artifacts/distribution/RELAY-16.3.0-win-x64/RELAY-16.3.0-Setup-win-x64.exe`
    SHA-256
    `02EDEB06C6DEAD6C626D38777E5A598FAC96016BA6334F35899EBD64D9102185`.
  - 6L 16.4.0:
    `artifacts/distribution/RELAY-16.4.0-win-x64-6L/RELAY-16.4.0-Setup-win-x64.exe`
    SHA-256
    `EF39CBB463296040E0D7BD0A11C8C584553A4D85A9F8ACE02758EFB7D2C69DC2`,
    długość 45 471 422 bajty.
- **Pierwotny dostawca 16.3:** wcześniejszy wspierany instalator 16.3.0 istnieje
  lokalnie: `artifacts/distribution/RELAY-16.3.0-win-x64/RELAY-16.3.0-Setup-win-x64.exe`,
  hash został ponownie potwierdzony statycznie i nie wskazuje instalatora 6L.
- **Jedyny scenariusz końcowy:**
  1. **Start warunku:** rozpocząć dopiero po osobnej zgodzie Mateusza,
     na świeżo przywróconym czystym Windowsie w odłączonej VM i po potwierdzeniu
     integralności checkpointu oraz obu hashy instalatorów.
  2. **Instalacja 16.3:** uruchomić dokładnie 16.3.0 i potwierdzić start,
     skrót, rejestrację, katalog programu i zapis początkowy AppData.
     Oczekiwany wynik: brak utraty danych, bo `relay.db` powinien być pusty
     na czystej VM; pliki gry użytkownika nie są dostępne.
  3. **Przygotowanie danych testowych:** w UI 16.3 utworzyć syntetyczną grę
     z nieszkodliwym tekstowym fixture, jeden bezpieczny ZIP moda bez kodu
     wykonywalnego i aktywny BAG. Oryginał gry i moda nie mogą być prawdziwymi
     plikami gry ani kodem. Zapisano stan: ID/nazwa gry i moda, ścieżki,
     SHA-256 archiwum i pliku rekordu, aktywny BagId, BagMods,
     BagSwitchState, kopię zapasową i oryginalny plik.
  4. **Aktualizacja do 6L:** zatrzymać 16.3, uruchomić dokładnie 6L
     EF39CBB463296040E0D7BD0A11C8C584553A4D85A9F8ACE02758EFB7D2C69DC2
     w tym samym katalogu danych i bez usuwania AppData/magazynu.
     Oczekiwany wynik: skrót i start 6L bez osobnego .NET w PATH, migracja
     `relay.db` z `integrity_check=ok` i zero naruszeń FK.
  5. **Weryfikacja zachowania:** po 6L potwierdzić tożsamość gry/moda,
     oryginalny ArchivePath i SHA-256, jeden aktywny BAG i BagMods,
     BagSwitchState, magazyn, backup i niezmieniony oryginalny plik gry.
     Oczekiwany wynik: brak utraty rekordów, BAGów, kopii zapasowych,
     aktywnego wdrożenia i oryginalnych bajtów gry.
  6. **Odinstalowanie:** uruchomić 6L uninstall i potwierdzić usunięcie
     programu, skrótu i rejestracji przy zachowaniu AppData, magazynu,
     rekordów gry/moda/BAG, kopii zapasowej i oryginalnego pliku gry.
     Oczekiwany wynik: brak usunięcia danych testowych ani plików gry przez
     sam uninstall.
- **Warunki rozpoczęcia:** osobna zgoda Mateusza; odłączona czysta VM;
  potwierdzony checkpoint i integralność jego dysków; oba hashe instalatorów;
  16.3 i 6L dostępne lokalnie; fixture z hashami; pełne prawa do modyfikacji
  testowej VM; wynik nie może mieszać danych poprzedniego przebiegu.
- **Brakujące, co blokuje PASS:** pełny wykonanie UI, migracji, aktualizacji,
  backupu, odinstalowania i reinstall; brak rzeczywistego Defendera i
  kwarantanny; brak potwierdzonego pełnego startu UI i rollbacku na czystej
  VM. Ten plan nie był wykonany i nie zmienia werdyktu.

## 5A.3 — fixture danych zachowania 16.3 → 16.4 — 18 grudnia 2026

- **Wsparty przykład:** nie znaleziono gotowego komercyjnego pakietu gry,
  ale istnieją potwierdzone syntetyczne wzorce repozytorium z tekstowym
  `game.pck`, tekstowym ZIP-em i brakiem kodu wykonywalnego. Przygotowano
  osobny fixture w
  `artifacts/audit-evidence/RELAY-16.4-5A3-data-fixture-20261218`.
- **Pliki:** syntetyczny oryginalny `synthetic-original.pck`
  SHA-256 `F298BFDF1DD70B5F2855F98E30C6393EBAB1A9BAC8FA9DC092D4E0AAB76BEAD3`;
  identyczna kopia backup tej samej zawartości;
  ZIP moda `relay-5A3-synthetic-mod.zip`
  SHA-256 `95CF89C5E61FA97F595DCD0011C08E8EE22E09E81B3E1838B0C0A878C49B4825`,
  zawierający tylko `inert.txt` i `mod-info.txt`.
- ZIP i oba pliki gry są nieszkodliwymi tekstami; żaden plik nie ma rozszerzenia
  wykonywalnego ani metadanych wymagających uruchomienia gry/modu. Plik fixture
  i manifest:
  [fixture-manifest.json](../artifacts/audit-evidence/RELAY-16.4-5A3-data-fixture-20261218/fixture-manifest.json).
- **Dane aplikacyjne pozostają nietworzone:** przed właściwym testem UI 16.3
  nie utworzono `relay.db`, BAGów, BagMods ani rekordów. Baza i aktywny BAG
  muszą powstać z interfejsu 16.3 przez Dodaj grę, Dodaj mod i aktywację BAG.
- **Kontrole 16.3:** zapisać ID i nazwę gry, ścieżkę instalacji, rekord moda,
  ścieżkę i SHA-256 archiwum, status aktywnego moda, ID aktywnego BAGu,
  BagMods i BagSwitchState; potwierdzić istnienie kopii zapasowej oryginalnego
  pliku i jego hash.
- **Kontrole po 16.4:** te same ID gry/moda/BAG i stany BagMods/BagSwitchState,
  numer wersji programu, istnienie archiwum i jego SHA-256, ścieżkę/backup
  oraz niezmieniony SHA-256 syntetycznego pliku gry.
- **Kontrole po odinstalowaniu:** aplikacja i skrót/registration 16.4 usunięte,
  AppData/testowy magazyn i kopia zapasowa zachowane, wpisy gry/moda/BAG
  nieusunięte przez sam uninstall; oryginalny plik `synthetic-original.pck`
  nadal ma ten sam SHA-256 i nie został zmieniony.
- **Status:** fixture i manifest są gotowe. Nie uruchomiono RELAY, skanu,
  instalatora ani VM i nie utworzono bazy ręcznie. Szczegółowe dane aplikacji
  są zablokowane do właściwego testu UI.

## 5B.5 — zachowanie aktywnego BAG-u i moda po restarcie — 18 grudnia 2026

- **Werdykt:** **BLOCKED — zestaw 5A.3 nie przechodzi kontroli gotowości UI
  przed startem**. Nie uruchomiono RELAY ani drugiego przebiegu.
- **Powód techniczny:** fixture 5A.3 jest tekstowym `synthetic-original.pck`
  i nie zawiera prawdziwego, rozpoznawalnego katalogu instalacyjnego silnika.
  [GameEngineDetector](../Relay.Infrastructure/Storage/GameEngineDetector.cs)
  może zwrócić `NK/Unknown Engine`, gdy żaden z silników nie zdobędzie
  wymaganej prógowej i mocnej dowodowej oceny. W takim stanie karta gry ma
  `Biblioteka modów niedostępna`, a [GameLibraryView](../Relay.App/Views/GameLibraryView.axaml)
  wyświetla wyłączony przycisk zamiast wejścia do importu moda.
- **Ograniczenie zestawu:** tekstowy ZIP `relay-5A3-synthetic-mod.zip` nie
  uruchamia kodu i jest zastrzeżony dla przygotowania danych testowych, ale
  nie potwierdza kompatybilnego projektu gry ani wymaganej struktury silnika.
  Nie można bezpiecznie przejść do dodania gry i aktywacji BAGu na podstawie
  samego wpisu tekstowego.
- **Niepodjęte operacje:** bez uruchamiania aplikacji, tworzenia nowych danych
  UI/bazy, zmiany produktu, użycia instalatora, VM, Defendera, przejmowania
  aktywnego pulpitu, pełnej regresji i ponawiania. Widoczne dane testowe i
  katalogi 5A.3 nie zostały zmienione.
- **Co pozostałoby do wykonania po dostarczeniu zgodnego fixture:** dodanie
  gry przez UI, import i aktywacja bezpiecznego moda, utworzenie aktywnego BAGu,
  normalne zamknięcie, jeden restart z tym samym `RELAY_TEST_DATA_ROOT`,
  porównanie UI/SQLite, dezaktywacja moda i sprawdzenie SHA-256 pliku gry
  względem manifestu.
- **Wynik nie zastępuje testu instalatora ani testu czystej VM i nie zmienia
  werdyktu NOT READY FOR RELEASE.**

## 5B.5a — prawidłowy zestaw dla restartu BAG-u — 18 grudnia 2026

- **Werdykt:** **KANDYDAT GOTOWY DO PÓŹNIEJSZEGO TESTU 5B.5; brak wykonania
  UI pozostaje osobną blokadą**. Nie podstawiono istniejącego EXE ani nie
  uruchomiono RELAY.
- **Zaliczony test detektora:** `EngineDetection_GodotPckAndProjectFileReturnsGE`
  tworzy niepusty katalog testowy z [InfrastructureTests.cs](/Relay.Tests/Infrastructure/InfrastructureTests.cs:4930)
  i zapisuje dokładnie:
  - `project.godot`: `[application]\nconfig_version=5\n`;
  - `game.pck`: sygnatura `GDPC`, format PCK `2`, wersja Godot `4`,
    fields header `4,3,1` i długość 32 bajty.
- Ten test oczekuje `GE`, `Godot Engine 4.x`, `GodotScore >= 100` i przewagi
  co najmniej 30 nad Unreal. Jest to zaliczona ścieżka wykrywania i nie jest
  jedynie syntaktycznym sprawdzeniem parsera PCK.
- **Zwykła ścieżka dodania gry:** [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:5970)
  wymaga istniejącego niepustego folderu i nazwy gry, a
  [ValidateGameFolderAsync](/Relay.App/ViewModels/MainWindowViewModel.cs:6144)
  potwierdza istnienie katalogu i co najmniej jednego wpisu. Nie wymaga prawdziwego
  EXE ani nie odrzuca zestawu z `project.godot` i `game.pck`.
- **Weryfikacja UI istniejącego audytu:** ograniczony przejrzany widok 32:9
  korzystał ze statycznego `project.godot` i pokazał bibliotekę Godot. Zgodnie
  z raportem nie był to realny test gry/SHIELD/Defendera ani importu.
- **Kandydat moda:** zaliczony generator
  [CreatePck](/Relay.Tests/Infrastructure/ModConflictGodotTests.cs:210)
  tworzy `.pck` z sygnaturą `GDPC`, headerversion `2`, major wersją `3` lub
  `4`, wpisem `res://content/shared.tres` i treścią testową. UI uznaje rozszerzenie
  `.pck` za obsługiwane i [ModLibraryService](/Relay.Infrastructure/Storage/ModLibraryService.cs:474)
  oznacza takie wejście jako `PCK / Pakiet Godot PCK`.
- **Dokładny zestaw późniejszego testu 5B.5:**
  1. katalog gry zawierający `project.godot` z `config_version=5` oraz
     32-bajtowy `game.pck` Godot 4.x opisany testem detektora;
  2. jeden krótkotrwały, nieszkodliwy `.pck` wygenerowany przez `CreatePck`
     z `major=4` i treścią `first` lub inną stałą treścią tekstową;
  3. osobny tymczasowy `RELAY_TEST_DATA_ROOT` i zwykłe dane UI utworzone
     dopiero przez 16.4.
- **Dowód zgodności:** zestaw spełnia kontrolę folderu UI, jest rozpoznawany
  przez detektor jako GE i ma format `.pck` bezpośrednio obsługiwany przez
  bibliotekę moda. Nie przypisywano mu prawdziwej gry ani potwierdzono
  Defendera/SHIELD/importu przed właściwym uruchomieniem.
- **Status wykonania:** odczyt repozytorium i audytu zakończony. Nie tworzono
  plików, nie uruchomiono RELAY, nie zmieniono kodu, nie ruszono VM ani
  instalatora i nie powtórzono 5B.5.

## 5B.5b — próbny restart aktywnego BAG-u Godot — 18 grudnia 2026

- **Werdykt:** **BLOCKED przed detektorem/SHIELD — zwykły UI nie został
  osiągnięty przez automatyzację osobnego pulpitu**. Nie powtórzono scenariusza.
- **Zestaw 5B.5a przygotowany:** utworzono katalog gry z
  `project.godot` i `game.pck` oraz osobny plik moda PCK. `game.pck` ma 32
  bajty; dokładny SHA-256 podano w punkcie stanu fixture poniżej.
- **Dokładny stan fixture:** projekt:
  [fixture-manifest.json](../artifacts/audit-evidence/RELAY-16.4-5B5b-Godot-Restart-20261218/fixture-manifest.json).
  Oryginalny `game.pck` SHA-256
  `5E8AE1714A2813BBE9A8258BC88C58528EA652F47AB100426F8DBE73C79AB984`;
  moduł PCK `relay-5b5b-synthetic-mod.pck` SHA-256
  `7A55267EE5F8791A0B24E3C816EA2FCC15D2FA89782133CEBF562E2411B9C9ED`;
  brak fałszywego EXE.
- **Etap startu:** uruchomiono dokładnie jeden proces publish 5B.2 na osobnym
  pulpicie z tymczasowym profilem 5B.4 i katalogiem `RELAY_TEST_DATA_ROOT`.
  Skrypt sprawdził pulpit wejściowy `Default`, utworzył okno procesu i
  zakończył próbę po nieodnalezieniu elementu `Dodaj grę` przez UI Automation.
- **Dokładna blokada:** [result.json](../artifacts/audit-evidence/RELAY-16.4-5B5b-Godot-Restart-20261218/result.json)
  odnotował `UI blocked or element not found: Dodaj grę`.
  Mechanizm osobnego pulpitu nie zapewnił dostępnego do sterowania elementu
  zwykłego interfejsu, więc nie wykonano dodania gry, detektora, importu,
  SHIELD, aktywacji moda, BAG-u, restartu, bazowego porównania UI/SQLite,
  dezaktywacji ani ponownego sprawdzenia hasha.
- **Izolacja i cleanup:** po zakończeniu nie pozostał proces `Relay.App`.
  Atry `APPDATA` i `LOCALAPPDATA` nie zawierały folderu `Relay`;
  `isolated-data\relay.db` pozostał w tymczasowym katalogu profilu.
  Nie użyto prawdziwego profilu, prawdziwych plików gier/modów, VM ani
  instalatora.
- **Status:** nie zatwierdzono PASS ani przejścia restartu BAG-u. Nie wykonano
  ponawiania ani obejścia blokady. Wynik nie zastępuje testu instalatora i nie
  zmienia werdyktu NOT READY FOR RELEASE.

## 5B.6 — statyczna weryfikacja izolacji startu — 18 grudnia 2026

**Zakres:** tylko odczyt kodu kandydatów i istniejących raportów/logów 5B.4.
Nie czytano prywatnego profilu, `relay.db` produkcyjnej ani poświadczeń.

1. **Główne dane RELAY są przekierowane przez `RELAY_TEST_DATA_ROOT`.**
   [AppDataPaths.cs](/Relay.Infrastructure/Storage/AppDataPaths.cs:7)
   zwraca `RootDirectory` bezpośrednio z tego zmiennego środowiska i tworzy
   relę baz, Backupów, Mods, Shield i Backups/Restore pod tym katalogiem.
   DI rejestruje ten sam `AppDataPaths` w
   [ServiceCollectionExtensions.cs](/Relay.Infrastructure/DependencyInjection/ServiceCollectionExtensions.cs:13),
   a [SqliteDatabaseInitializer.cs](/Relay.Infrastructure/Database/SqliteDatabaseInitializer.cs:3)
   zapisuje relą i Shield DB przez `paths.DatabasePath` oraz
   `paths.ShieldDatabasePath`. [Program.cs](/Relay.App/Program.cs:14) nie zastępuje
   tego w Release dodatkowym `RELAY_TEST_APPDATA_ROOT` — to jest gałąź DEBUG.
   [App.axaml.cs](/Relay.App/App.axaml.cs:48) samo tworzy katalog
   `%LOCALAPPDATA%\Relay` tylko gdy zmienna testowa nie jest ustawiona.

2. **Nie wszystkie pomocnicze zapisy są objęte `AppDataPaths`.**
   Detektor silnika ma osobny cache i log w
   `%LOCALAPPDATA%\Relay\EngineDetectionCache` oraz `\logs`
   w [GameEngineDetector.cs](/Relay.Infrastructure/Storage/GameEngineDetector.cs:1845).
   [ModLibraryService.cs](/Relay.Infrastructure/Storage/ModLibraryService.cs:4741)
   może utworzyć `_inspection\<guid>-manifest.json` pod rzeczywistym
   `LocalApplicationData` dla ZIP zawierającego manifest Godot.
   [DiagnosticsService.cs](/Relay.Infrastructure/Storage/DiagnosticsService.cs:474)
   może także odczytywać profile Godot/Unreal i logi użytkownika. To nie są
   potwierdzone zapisy 5B.4: po stronie danych używały realnego `GetFolderPath`
   tylko jako ścieżki cache/logów/diagnostyki, a ich wykonanie podczas tego
   przebiegu nie zostało potwierdzono w raportowanym stanie.

3. **Rejestr i prywatny profil nie mają dowodu aktywnego zapisu startowego.**
   Stary i istniejący zakres wyszukiwania nie znalazł bezpośrednich zapisów
   `Registry.CurrentUser`, `Registry.LocalMachine` lub `Microsoft.Win32`
   w kodzie startu, bazie i usługach RELAY objętych przeglądem.
   Jednak [GameDetectionService.cs](/Relay.Infrastructure/Storage/GameDetectionService.cs:576)
   przeszukuje rzeczywiste katalogi Steam, a
   [RelayShieldService.cs](/Relay.Infrastructure/Storage/RelayShieldService.cs:511)
   używa rzeczywistych katalogów Windows Defender.
   Pełny brak zapisu w rejestrze/prywatnym profilu pozostaje
   **niezweryfikowany**, bo nie było operacji pełnej detekcji/importu.

- **Zakres PASS 5B.4:** potwierdzono jedynie startowe utworzenie
  `relay.db`, `shield.db` i katalogów pod `RELAY_TEST_DATA_ROOT`, brak katalogu
  `Relay` w dwóch atrapach oraz brak zmiany aktywnego pulpitu. Wynik
  [5B.4 result](../artifacts/audit-evidence/RELAY-16.4-5B4-data-isolation-20261218/result.json)
  i [stan po procesie](../artifacts/audit-evidence/RELAY-16.4-5B4-data-isolation-20261218/after-postprocess.json)
  potwierdzają ten zakres. Nie potwierdzono pełnej izolacji całej aplikacji
  ani wszystkich ścieżek pobocznych.
- **Warunek dalszej próby UI:** przed 5B.5c/ponowną próbą należy pokazać
  snapshot/whitelist wszystkich zapisywanych ścieżek procesu po dodaniu gry,
  detekcji, SHIELD i imporcie, z wykluczeniem rzeczywistych katalogów profilu
  lub potwierdzonym przekierowaniem ich odpowiednią zmienną. Do tego czasu
  kolejne UI/SHIELD pozostaje BLOCKED. Brak dowodu nie został zamieniony na
  stwierdzenie, że taki zapis wystąpił.

## 5B.6a — przekierowanie pomocniczych zapisów detektora i parserów — 18 grudnia 2026

- **Potwierdzony zapis detektora:** na ścieżce dodania gry
  [MainWindowViewModel.cs](/Relay.App/ViewModels/MainWindowViewModel.cs:6018)
  wywołuje `GameEngineDetector.DetectAsync`; ta operacja zapisuje
  `EngineDetectionCache/*.json` i `logs/engine-detection.log`.
  Oryginalne implementacje korzystały z
  [GetFolderPath(LocalApplicationData)](/Relay.Infrastructure/Storage/GameEngineDetector.cs:1845),
  więc przy profilu testowym mogły osiągać ścieżkę poza
  `RELAY_TEST_DATA_ROOT`.
- **Potwierdzony zapis parsera ZIP/7Z/RAR:** podczas importu moda
  [ModLibraryService.cs](/Relay.Infrastructure/Storage/ModLibraryService.cs:4705)
  tworzy `_inspection/<guid>-manifest.json`, gdy archiwum zawiera `manifest.json`.
  PCK 5B.5 nie wykonuje tej gałęzi; dla archiwów Godot ZIP/7Z/RAR zapis
  był wcześniej zbudowany bezpośrednio z
  `LocalApplicationData\Relay\_inspection`.
- **Minimalna poprawka:** dodano [AppDataPaths](/Relay.Infrastructure/Storage/AppDataPaths.cs:7)
  do detektora i kierowane pomocnicze zapisy cache/logów do
  `RootDirectory` tylko gdy ustawione jest `RELAY_TEST_DATA_ROOT`.
  Bez tej zmiennej zachowanie zachowało poprzednią ścieżkę
  `LocalApplicationData\Relay`.
- **Parser importu:** ten sam warunek przekierowuje manifest inspekcji Godot
  do `_inspection` pod `AppDataPaths.RootDirectory`; bez zmiennej testowej
  zachowano poprzednią ścieżkę `LocalApplicationData\Relay\_inspection`.
  Reguły detekcji, Safe Scan i SHIELD nie zostały zmienione.
- **Celowany test:** wykonano jeden filtr
  `EngineDetection_GodotPckAndProjectFileReturnsGE` z izolowanym procesem.
  Wynik: 1 PASS, 0 FAIL, bez uruchomienia okna. Test potwierdził, że
  `EngineDetectionCache` i `logs/engine-detection.log` powstają pod
  `RELAY_TEST_DATA_ROOT`, a nie pod atrapą `LOCALAPPDATA`.
- **Build:** `dotnet build Relay.sln --no-restore` zakończyło się bez ostrzeżeń
  i błędów. Nie uruchomiono VM, instalatora, pełnej regresji ani 5B.5b.
- **Ważna granica binarna:** zmiana dotyczy bieżącego kodu pracy i nie została
  wbudowana w publish 5B.2 ani instalator 6I. Dotychczasowe binaria 5B.4 i
  6I pozostają starszym kandydatem bez tej poprawki.

## 6K — regresja Debug i Release po poprawce 5B.6a — 18 grudnia 2026

- **Stan wejściowy i identyczność:** HEAD
  `cd4b389fbfe68e409954377faeb928fbec2e7031`.
  Zapisano manifest working-tree i zasobów przed i po regresji w katalogu
  `artifacts/audit-evidence/RELAY-16.4-6K-20261218`.
  Porównanie kontrolowanych plików i hashe źródeł było identyczne po obu
  przebiegach; HEAD nie zmienił się.
- **Profil testowy i wykluczenia:** oba `dotnet test` ustawiały osobne
  `RELAY_TEST_DATA_ROOT`, `APPDATA` i `LOCALAPPDATA`. Wykluczono testy o nazwach
  zawierających `Eicar`/`EICAR`, w tym pełny skan Defendera.
  Nie uruchomiono UI, VM, rzeczywistego skanu, instalatora ani 16.5/17.0.
- **Debug:** 738 PASS, 0 FAIL, 1 SKIP
  (`ModUpdateApplyTests.IsolatedReleaseMemoryStabilityAudit`).
  TRX:
  [Relay164-6K-Debug.trx](../artifacts/audit-evidence/RELAY-16.4-6K-20261218/Relay164-6K-Debug.trx),
  SHA-256 `C07B48BA6F2F9BB53B2EFE5A8CB68487B23EBB5B3702F7EC2E57F573568EBEAF`.
- **Release:** 738 PASS, 0 FAIL, 1 SKIP
  (`ModUpdateApplyTests.IsolatedReleaseMemoryStabilityAudit`).
  TRX:
  [Relay164-6K-Release.trx](../artifacts/audit-evidence/RELAY-16.4-6K-20261218/Relay164-6K-Release.trx),
  SHA-256 `D9F27B0A19653B6290B5ED357584C93CA758D2CDED2D0D9CF93494198CE874C3`.
- **Cel 5B.6a:** test
  `Relay.Tests.Infrastructure.InfrastructureTests.EngineDetection_GodotPckAndProjectFileReturnsGE`
  wystąpił i zakończył `Passed` w obu przebiegach.
- **Ocena:** brak FAIL i brak zmiany kodu podczas regresji. Nie przebudowano
  instalatora: istniejący 6I nadal pochodzi ze starszego kodu przed 5B.6a.

## 6L — lokalny instalator testowy po 5B.6a — 18 grudnia 2026

- **Porównanie wejścia:** aktualne hashe kontrolowanych źródeł i zasobów były
  identyczne z `source-state-after.json` po 6K. Nie znaleziono zmiany kodu ani
  zasobu wpływającego na build.
- **Build:** wykonano Release win-x64 self-contained, bez Debug/Release
  regression rerun, bez restore/download, UI, VM, instalatora i podpisu.
  Build i publish zakończyły się 0 błędami i 0 ostrzeżeniami.
- **Katalog:** [RELAY-16.4.0-win-x64-6L](../artifacts/distribution/RELAY-16.4.0-win-x64-6L).
- **Payload:** 236 entries, wszystkie hashe manifestu zgodne z opublikowanym
  katalogiem; 0 PDB i 0 reparse points.
- **EXE:** 16.4.0.0 / 16.4.0, SHA-256
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
- **Instalator:** SHA-256
  `EF39CBB463296040E0D7BD0A11C8C584553A4D85A9F8ACE02758EFB7D2C69DC2`,
  długość 45 471 422 bajty.
- **ZIP:** SHA-256
  `10D3E2C41CDB5583022C8EE2B1A66B86C979E5F9EB188C68BF8DAC3EA78C127C`.
- **Powiązanie 6K:** Debug TRX
  `C07B48BA6F2F9BB53B2EFE5A8CB68487B23EBB5B3702F7EC2E57F573568EBEAF`,
  Release TRX
  `D9F27B0A19653B6290B5ED357584C93CA758D2CDED2D0D9CF93494198CE874C3`.
- **Istniejący 6I:** niezmieniony, SHA-256
  `9A2A7BD18F70AB146A9DBCB030D1BCE3E25EDBC87CDE3D24E49C893E16F9F5AD`.
- **Manifest:** [6L-BUILD-MANIFEST.json](../artifacts/audit-evidence/RELAY-16.4-6L-20261218/6L-BUILD-MANIFEST.json).
- **Status:** nowy instalator jest gotowy do testu, ale nadal
  **NOT READY FOR RELEASE**. Nie uruchomiono aplikacji ani instalatora i nie
  podpisano/publikowano paczki.

## 6P — odczytowy przegląd deinstalatora 6L — 18 grudnia 2026

- **Źródło użyte do 6L:** build [Build-Distribution.ps1](../eng/Build-Distribution.ps1)
  przekazał do ISCC dokładnie
  [RELAY.iss](../installer/RELAY.iss) z `AppVersion=16.4.0`.
  To jest bezpośredni powiązany skrypt instalatora 6L; zapisany EXE nie był
  rozpakowywany ani wykonywany.
- **Ścieżka programu:** `DefaultDirName={localappdata}\Programs\RELAY`,
  katalog per-user `{app}`.
  Deinstalator Inno usuwa standardowo pliki, skróty i rejestrację programu
  powiązane z sekcjami `[Files]` i `[Icons]`, łącznie z
  `{localappdata}\Programs\RELAY`.
- **Pliki gry i modów:** `.iss` nie odwołuje się do arbitralnego katalogu gry,
  magazynu modów ani contentu poza `{app}`. Nie ma `[UninstallDelete]`,
  `[UninstallRun]` ani `CurUninstallStepChanged` usuwających gry/modów.
- **Dane RELAY w AppData:** brak reguł usuwających `%APPDATA%\Relay`,
  `%LOCALAPPDATA%\Relay`, `relay.db`, `shield.db`, `Backups`, `Mods`,
  `Restore`, `GameIcons` lub `Shield`. Wiadomość deinstalatora mówi, że
  uninstall usuwa tylko program i skróty i nie przywraca plików gier.
- **Rollback update/install:** sekcja `[Code]` tylko w czasie instalacji/aktualizacji
  tworzy i zapisuje `{localappdata}\RELAY-Setup-Rollback\Active`,
  co zawiera `files.txt`, `originals.txt`, `installed.txt`, `state.txt`,
  backupy plików i flaga `committed.flag`. Po zakończonej instalacji
  `DeinitializeSetup` usuwa `RollbackDirectory`; przy niepełnej instalacji
  próbuje odtworzyć tylko wcześniej podjęte pliki aplikacji i zachować
  rollback, jeśli recovery się nie powiedzie.
- **Skrypt deinstalacji:** nie znaleziono custom akcji uninstall; `[Code]`
  nie definiuje `CurUninstallStepChanged`. Usunięcie danych user/AppData
  nie jest potwierdzonym efektem tego skryptu.
- **Granica:** powiązanie to źródło `.iss` użytego do builda 6L, nie wynik
  uruchomienia EXE ani testu faktycznego uninstall. Nie potwierdzono przez
  .iss, że backup/mod/gra zostanie zachowane po rzeczywistym deinstalatorze.
  Potwierdzenie wymaga czystej VM i uruchomienia 6L.
- Nie uruchomiono 6L, aplikacji ani VM, nie rozpakowano EXE ponownie,
  nie pobierano narzędzi i nie zmieniono kodu/ustawień. Status wydania
  pozostaje NOT READY FOR RELEASE.

## 6M — statyczna weryfikacja zawartości paczki 6L — 18 grudnia 2026

- **Kontrola ZIP:** **PASS — zgodność potwierdzona dla katalogu `app`**.
  ZIP zawiera dokładnie 235 plików app z katalogu paczki 6L.
  Zero wpisów ZIP-only, zero app-only i zero rozbieżności SHA-256.
  Pliki ZIP są pod prefiksami `app\`; odpowiadają bezpośrednio aktualnemu
  katalogowi `artifacts/distribution/RELAY-16.4.0-win-x64-6L/app`.
- **Manifest instalatora:** zapisany manifest kompilacji ma 236 pozycji:
  235 plików app plus `Licenses\THIRD-PARTY-NOTICES.txt`.
  Zero brakujących plików app i zero rozbieżności SHA-256 między 235
  plikami app a zapisanymi hashami kompilacji.
- **Wewnętrzna zawartość EXE:** **NOT VERIFIED** z zapisanych artefaktów.
  Dostępne są hash i rozmiar samego EXE 6L oraz odrębny manifest użyty do
  kompilacji, ale nie ma zapisanej niezależnej listy fiszy z wnętrza EXE
  ani ekstrakcji plików instalatora. Nie można zatem potwierdzić, że wnętrze
  EXE ma dokładną tę samą zawartość app i notę bez uruchomienia lub dalszego
  statycznego parsera Inno. Nie próbowano takich operacji w tej turze.
- **Oddzielna blokada instalacji:** test instalacji na czystym Windowsie
  pozostaje **NOT EXECUTED**. Kontrola ZIP nie zastępuje instalacji,
  aktualizacji/odinstalowania ani uruchomienia setupu.
- **Artefakt:** [6M-PACKAGE-CONTENT-VERIFICATION.json](../artifacts/audit-evidence/RELAY-16.4-6M-20261218/6M-PACKAGE-CONTENT-VERIFICATION.json).
- **Werdykt:** 6M potwierdza zawartość ZIP i zgodność manifestu app,
  ale nie potwierdza wnętrza EXE ani instalacji czystej VM.
  Pozostaje **NOT READY FOR RELEASE**.

## 6O — statyczne odczytanie wnętrza instalatora 6L — 18 grudnia 2026

- **Zainstalowane narzędzie:** 7-Zip 26.01 był dostępny lokalnie.
  Inno Setup 6 był dostępny jako zestaw kompilatora, ale nie znaleziono
  zainstalowanego `innounp`/`innoextract` ani kompatybilnego narzędzia
  ekstrakcji Inno.
- **Tryb odczytu:** instalator nie był uruchamiany ani wykonywany.
  7-Zip uruchomiono wyłącznie z listą `l -slt`.
- **Wynik narzędzia:** 7-Zip rozpoznał tylko `gzip` z jednym strumieniem o
  217 378 bajtach i wpisem `RELAY-16.4.0-Setup-win-x64`; zgłosił dane po
  końcu archiwum i nie zwrócił katalogu plików Inno Setup.
  Nie potwierdzono rozpakowalnej struktury Inno ani nazw plików aplikacji
  z wnętrza setupu.
- **Rozdzielenie dowodu:** zgodność listy i SHA-256 została wcześniej
  potwierdzona dla ZIP 6L i 235 plików app oraz manifestu 236 pozycji.
  Nie potwierdza to wnętrza EXE ani bajtów zapisanych przez setup.
- **Werdykt 6O:** **NOT VERIFIED**. Narzędzie pokazało otoczkę PE/gzip,
  a nie kompatybilne dane Inno Setup. Brak `innounp/innoextract` i ostrzeżenie
  7-Zip nie pozwalają na porównanie ścieżek ani SHA-256 wnętrza.
- Nie pobierano ani nie instalowano narzędzi, nie uruchomiono setupu,
  nie przebudowano paczki i nie użyto VM. To nie był test instalacji.
  Werdykt pozostaje **NOT READY FOR RELEASE**.

## 4A.8 — porównanie ziarna przy identycznej fazie panoramy — 18 grudnia 2026

- **Werdykt:** **BLOCKED — faza ruchu nie może być wiarygodnie potwierdzona
  dla tej pary gotowych buildów**. Nie uruchomiono kolejnej klatki A/B.
- **Dowód braku instrumentacji:** zapis 4A.6d zawiera
  `PhaseInstrumentation: "Not present"`; capture A/B miał osobne PID
  (`34372` i `4160`) i nie rejestrował wspólnego znacznika fazy.
  [4A6d-MANIFEST.json](../artifacts/audit-evidence/RELAY-16.4-4A6c-capture-20261218/run-4A6d/4A6d-MANIFEST.json)
  zatem nie ustala tej samej fazy, tylko rozmiar/DPI i czas przechwycenia.
- **Ruch jest niezależny między procesami:** [MainWindow.axaml](../Relay.App/Views/MainWindow.axaml:29)
  uruchamia teksturę chmury i smugi jako osobne `Avalonia Animation`
  o okresach 5–8 s w [Theme.axaml](../Relay.App/Styles/Theme.axaml:352).
  Każdy proces ma własny zegar animacji i nie ma wspólnego seedu, timestampu
  startu ani pola fazy dostępnego do przechwycenia.
- **Brak precyzyjnego wiązania klatki:** [4A.7](./FINAL-AUDIT-16.4.md)
  stwierdził już, że różne fazy mogą maskować efekt; wcześniejsza para 4A.6d
  nie zmienia tego braku. Sam moment PrintWindow nie potwierdza stanu animacji
  ani identycznych Translation/Opacity dla dwóch osobnych okien.
- **Limity próby:** nie uruchomiono 4A.5b ponownie, nie przejmowano aktywnego
  pulpitu, nie zmieniano Windows/DPI, produktu, ustawień ani VM i nie
  wykonano CPU/regresji. Oryginalne buildy i `storm.png` nie zostały zmienione.
- **Status:** ziarno tła pozostaje **NIEPOTWIERDZONE**. BLOCKED dotyczy
  metody samej fazy; nie jest nowym dowodem braku ani obecności różnicy.

## 4A.9 — przygotowanie porównania piasku w jednej procesie — 18 grudnia 2026

- **Werdykt przygotowania:** **PRZYGOTOWANY I SKOMPILOWANY; NIE URUCHOMIONY**.
  Nie otwarto okna ani nie wykonano capture ani pomiaru CPU.
- **Izolowany projekt:** [4A.9](../artifacts/audit-evidence/RELAY-16.4-4A9-same-phase-sand).
  Projekt Avalonii został przygotowany poza repo produkcyjnego i poza buildami
  RELAY. Nie zmienia kodu, zasobów ani efektów produkcyjnego 16.4.
- **Dwie klatki w jednym procesie:** projekt generuje warianty A i B sekwencyjnie
  po ustawieniu tej samej sceny i przełączeniu wyłącznie bitmapy tekstury.
  Każda klatka ma jawne parametry fazy:
  tekstura X `12.5`, cloud 1 X `17.5`, cloud 2 X `-17.5`,
  ribbon 1 X `27.5`, ribbon 2 X `20.0`, ribbon 1 opacity `0.85`,
  ribbon 2 opacity `0.825`.
- **Geometria:** 5120×1392, DPI 96.
- **Jedyna różnica źródła:** `storm-original.png`
  SHA-256 `0BBABE19D3064EBF66AAF1A575F2168AC0901F8261D5D44D70B851B128B08E6D`
  i `storm-filtered-grain.png`
  SHA-256 `608AC8780B643BF4B1EE1C3F030F05BAAF62DDF50CB5D5AFB62A1BAA93301BAA`.
- **Lokalne zależności:** Avalonia 11.3.8, Headless i Skia z lokalnego cache.
  Build Release z `--no-restore`: 0 błędów, 1 ostrzeżenie NU1903 dla
  `Tmds.DBus.Protocol 0.21.2`. Nie pobierano pakietów.
- **DLL testowa:** SHA-256
  `E88BE7DB413439F1BCCDFB1D8A73A27F4F55AC8036148E14808722A515A7FFBC`.
- **Manifest:** [4A9-PREPARE-MANIFEST.json](../artifacts/audit-evidence/RELAY-16.4-4A9-same-phase-sand/4A9-PREPARE-MANIFEST.json).
- Nie uruchomiono aplikacji, instalatora, VM, testu CPU ani 5B/6O.
  Nie zmieniono Windows, RELAY, efektów ani instalatora.

## 4A.10 — jedna para klatek piasku w tej samej fazie — 18 grudnia 2026

- **Werdykt:** **BLOCKED — gotowy projekt nie uruchomił headless XAML**.
  DLL została potwierdzona przed startem jako
  `E88BE7DB413439F1BCCDFB1D8A73A27F4F55AC8036148E14808722A515A7FFBC`,
  zgodna z manifestem 4A.9.
- **Pojedyncza próba:** uruchomiono istniejący EXE 4A.9 raz, z trzema
  argumentami headless (`A.png`, `B.png`, manifest JSON). Nie wykonano
  rekompilacji ani zmiany projektu.
- **Dokładna blokada:** Avalonia zakończyło działanie wyjątkiem
  `XamlLoadException: No precompiled XAML found for
  Relay164R4A9.SamePhase.App, make sure to specify x:Class and include
  your XAML file as AvaloniaResource`.
- **Brak wyniku:** nie powstały PNG A ani B i nie powstał manifest 4A.10.
  Rzeczywiste wymiary, DPI i porównanie ziarna/gradientu/smug/rozmycia nie
  zostały ocenione. Nie wykonano drugiego podejścia ani fallbacku na aktywny
  pulpit.
- **Granica wyniku:** metoda nie potwierdza wyglądu całego RELAY i nie dowodzi
  różnicy ani braku różnicy tekstury. Nie zmieniono produktu, efektów,
  ustawień Windows ani VM i nie rozpoczęto 16.5.

## 4A.11 — naprawa XAML i jedna para capture w tej samej fazie — 18 grudnia 2026

- **Minimalna naprawa izolowanego projektu:** porównanie 4A.3 i 4A.9 wykazało,
  że pierwszy build 4A.9 używał poprzedniego artefaktu `obj`. Usunięto tylko
  `bin/obj` projektu 4A.9, wykonano własny restore z lokalnej pamięci NuGet
  i usunięto duplikaty jawnych zasobów XAML.
- **Weryfikacja zasobu i DLL:** build 4A.9 zakończył się 0 błędami i 0
  ostrzeżeniami; DLL ma SHA-256
  `C544D3F0349A982F17FC5F69ABA0FC518E121FEBB3224AD29A36BDB94ED8A811`
  i zasób `!AvaloniaResources`.
- **Jedyna para headless:** wykonano jeden capture A/B, bez widocznego okna i
  bez przełączania pulpitu. Obie klatki mają 5120×1392 i 96×96 DPI.
  A SHA-256 `EB88CA78D88F0C0D7B8F28B1CE0CBFDFBF65C37C78DD3ED6412B38299B0DE93E`;
  B SHA-256 `E5556C0A39D75C1B66D1ABD8E4BF8AD8E0787880CA9727A622186CC0C7CFEA74`.
- **Jednolita faza:** jedna procesowa scena ustawiała identycznie
  texture X `12.5`, cloud 1 X `17.5`, cloud 2 X `-17.5`,
  ribbon 1 X `27.5`, ribbon 2 X `20.0`, opacity ribbon 1 `0.85`,
  opacity ribbon 2 `0.825`. Jedyna różnica danych to tekstura A/B.
- **Ciemny wycinek:** ten sam obszar `(1800,400)-(3000,1100)` na obu klatkach.
  Średnia różnica RGB `0.5542`, RMSE `0.8362`, średnie luminancje
  `31.7460` vs `31.5755`, delta `0.1705`; brak pikseli różniących się o
  więcej niż 10%, a `0.3502%` pikseli różni się o więcej niż 3 RGB.
- **Obraz obok siebie:** [A/B dark crop](../artifacts/audit-evidence/RELAY-16.4-4A11-same-phase-capture-20261218/A-B-dark-crops-side-by-side.png).
  Pełne klatki:
  [A 5120×1392](../artifacts/audit-evidence/RELAY-16.4-4A11-same-phase-capture-20261218/A-5120x1392.png),
  [B 5120×1392](../artifacts/audit-evidence/RELAY-16.4-4A11-same-phase-capture-20261218/B-5120x1392.png).
  Gradient i smugi zachowały ten sam układ; ziarno/drobne detale są podobne,
  bez potwierdzonej szerokiej różnicy jasności.
- **Werdykt:** **SCENA TESTOWA PASS — capture, faza i pary dane potwierdzone**
  dla izolowanego projektu. Nie jest to potwierdzenie wyglądu całego RELAY.
  Nie wykonano retry ani aktywnego pulpitu i nie zmieniono produktu, ustawień
  ani VM. Wersja 16.4 i 16.5 pozostają bez nowych działań.

## 4A.12 — redukcja ziarna na klatkach 4A.11 — 18 grudnia 2026

- **Zgodność wejścia:** oba PNG mają 5120×1392 i 96×96 DPI.
  A SHA-256 `EB88CA78D88F0C0D7B8F28B1CE0CBFDFBF65C37C78DD3ED6412B38299B0DE93E`;
  B SHA-256 `E5556C0A39D75C1B66D1ABD8E4BF8AD8E0787880CA9727A622186CC0C7CFEA74`.
  Manifest potwierdza jeden proces, tę samą fazę i tylko inną teksturę.
- **Metoda ziarna:** dla każdego identycznego ROI 256×256 wykonano luminancję,
  lokalne rozmycie Gaussa promieniem 3 px i RMS różnicy
  `luminancja - lokalne rozmycie`. To mierzy drobne residua, nie RMSE całego obrazu.
- **Wyniki czterech ciemnych ROI poza smugami:** R1 (100,100) —
  A `0.980861`, B `0.523241`, zmiana `-46.6549%`; R2 (3000,100) —
  A `1.066668`, B `0.625701`, zmiana `-41.3406%`; R3 (400,900) —
  A `1.439887`, B `0.743759`, zmiana `-48.3460%`; R4 (3900,900) —
  A `1.428401`, B `0.735943`, zmiana `-48.4778%`.
- **Jasność i kolor:** B było ciemniejsze w ROI o `0.7653–2.7255%`
  luminancji. Średnie RGB zmieniały się minimalnie, a delta pełnego obrazu
  wyniosła `(R -0.3513, G +0.0189, B -0.2242)` i spadek luminancji
  `-0.5989%`.
- **Smugi i gradient:** energia gradientu spadła o `5.5480%` w smudze 1
  i `7.9471%` w smudze 2; średnia luminancja zmieniła się odpowiednio
  `-0.1920%` i `-0.4641%`. Krawędzie ROI straciły `44.3683–54.1958%`
  energii, zgodnie z redukcją drobnego residuum.
- **Obraz obok siebie:** [4A12-A-B-ROIS-4X-SIDE-BY-SIDE.png](../artifacts/audit-evidence/RELAY-16.4-4A11-same-phase-capture-20261218/4A12-A-B-ROIS-4X-SIDE-BY-SIDE.png).
- **Artefakty:** [4A12-GRAIN-METRICS.json](../artifacts/audit-evidence/RELAY-16.4-4A11-same-phase-capture-20261218/4A12-GRAIN-METRICS.json)
  i [4A12-GRADIENT-RIBBON-METRICS.json](../artifacts/audit-evidence/RELAY-16.4-4A11-same-phase-capture-20261218/4A12-GRADIENT-RIBBON-METRICS.json).
- **Werdykt wizualnego kandydata:** **B jest lepszym kandydatem do wizualnego
  porównania w pełnym RELAY**, bo konsekwentnie redukuje drobne ziarno przy
  małych zmianach luminancji i koloru. Dotyczy tylko sceny testowej 4A.11;
  tekstura nie została wdrożona i nie potwierdzono pełnego G9/RELAY.
- Nie wykonano ponownego renderowania ani kompilacji i nie zmieniono produktu/VM.

## 5B.7 — restart zestawu usług po aktywacji BAG-u — 18 grudnia 2026

- **Istniejący test zbliżony:** znaleziono
  `BagSwitch_RestoresOriginalConfigurationAndPersistsState` i
  `BagDeactivationRestoresDisabledModAndWithdrawsItsDeployedFile`.
  Oba były PASS w 6K Debug i Release, ale pierwszy nie otwierał nowego zestawu
  usług po aktywacji i nie sprawdzał oryginalnego pliku gry; drugi sprawdzał
  dezaktywację i wycofanie pliku modu, nie restart DB/usług i hash oryginału.
- **Dodany test integracyjny:** [InfrastructureTests.cs](../Relay.Tests/Infrastructure/InfrastructureTests.cs)
  dodano `BagActivationSurvivesServiceRestartAndDeactivationRestoresOriginalState`.
  Test tworzy tymczasową SQLite i syntetyczny `game.pck`, aktywuje BAG przez
  realny `ModConfigurationService`, zamyka pierwszy zestaw repozytoriów,
  tworzy nowe repozytorium BAG/modów i nowy zestaw konfiguracji/usług,
  potwierdza aktywny BAG/mod i dezaktywuje konfigurację.
- **Wynik pierwotny 5B.7:** **FAIL jednego testowego przełączenia** z powodu
  nieprawidłowo przygotowanych danych SHIELD.
  Test został uruchomiony raz w Release pod filtrem dokładnej nazwy.
  Nie przeprowadzono pełnej regresji. Raport xUnit:
  [Relay164-5B7-ServiceRestart.trx](../Relay.Tests/TestResults/Relay164-5B7-ServiceRestart.trx),
  SHA-256 `4452E148E361EA8632D35EB09C0CCAFA16F0C7773A1B52F184CE5557B6452E50`.
- **Dokładna przyczyna wyniku:** dezaktywacja zatrzymała się na preflighcie
  SHIELD z komunikatem
  `SHIELD nie potwierdził aktualnego, czystego wyniku dla moda „Synthetic mod”`.
  Nie potwierdzono zatem dezaktywacji, stanu WYŁĄCZONY po restartcie ani
  niezmienionego hasha oryginalnego `game.pck` w tym przebiegu.
- **Granica dowodu:** test dotyczy warstwy serwisów i trwałych repozytoriów,
  nie pełnego restartu okna/aplikacji. Nie wykonano próby UI Automation
  5B.5b, VM, instalatora ani pełnej regresji.
- **Wartość 6K:** nowe 5B.7 nie było obecne w TRX 6K.
  Istniejące testy BAG/6K pozostały PASS, ale nie zastępują tego wyniku.
- **Nie wykonano naprawy:** status zostaje
  **NOT READY FOR RELEASE**. Brak realnych danych gry/modu, bez zmian 16.5/17.0.

## 5B.8 — przyczyna i korekta danych testu 5B.7 — 18 grudnia 2026

- **Źródło pierwszego FAIL:** test 5B.7 nie zapisywał clean SHIELD przez
  `ModShieldResults.RecordAsync`; tworzył mod i aktywował BAG, ale nowy zestaw
  usług nie miał żadnego rekordu czystego skanu w `relay.db`.
- **Warunek produktu:** [ModConfigurationService.cs](../Relay.Infrastructure/Storage/ModConfigurationService.cs)
  sprawdza SHIELD przed dezaktywacją i zwraca
  `SHIELD nie potwierdził aktualnego, czystego wyniku`, gdy
  `ModShieldResults.GetSummaryAsync` nie widzi clean archiwum/work dla moda.
  Nie osłabiło to asercji ani SHIELD i nie zmieniło produktu.
- **Normalny import:** [MainWindowViewModel.cs](../Relay.App/ViewModels/MainWindowViewModel.cs)
  po `ImportAsync` wywołuje `ModShieldResults.RecordAsync(mod, ArchiveScan,
  ExtractedScan)`. Wynika z tego, że normalny import zapisuje stan przed
  późniejszym przełączeniem/odczytem.
- **Korekta wyłącznie fixture:** do testu dodano jeden `RecordAsync(mod,
  ScanResult(archive, "CLEAN"), null)` przed aktywacją BAG. Pozostałe
  dane i asercje SHIELD pozostały bez zmian.
- **Po korekcie:** test przechodzi raz w Release:
  `1 PASS, 0 FAIL, 0 SKIP`, czas `329 ms`.
- **TRX:** [Relay164-5B8-ServiceRestart-Fixed.trx](../Relay.Tests/TestResults/Relay164-5B8-ServiceRestart-Fixed.trx),
  SHA-256 `AF89DF3F8BC786056511BFB5DAC05A3E6146DADB0F38421F3E9EB1ABDF69D00A`.
- **Rozpoznanie przyczyny:** nie wykazano utraty stanu SHIELD ani złego
  odczytu nowego zestawu usług. Pierwszy FAIL był brakującym krokiem danych
  testowych. Test potwierdza aktywny BAG/mod, nową instancję repozytoriów i
  dezaktywację z clean rekordem, oraz oryginalny hash `game.pck`.
- **Granica:** to dowód warstwy serwisów i SQLite, nie pełnego restartu UI.
  Nie użyto UI Automation, VM, instalatora, realnych danych ani pełnej regresji.

## 5B.10 — świeży ViewModel pokazuje zapisany aktywny BAG i mod — 18 grudnia 2026

- **Istniejący test podstawowy:** w
  [NavigationAndEngineTests.cs](../Relay.Tests/Interface/NavigationAndEngineTests.cs)
  istnieje `BagCommands_CreateAndEditPersistAcrossNewViewModel`.
  Weryfikuje nowy ViewModel i BAG po operacjach, ale kończy stan po
  dezaktywacji i nie jest post-restart asercją aktywnego BAG.
- **Dodany celowy test:** `FreshViewModelShowsPersistedActiveBagAndModAfterRestart`
  tworzy SQLite, aktywny przez `BagService` BAG i moda, następnie tworzy
  nowe repozytorium modu/BAG i nowy `MainWindowViewModel`, inicjalizuje go,
  a `OpenModLibraryCommand` odczytuje stan gry.
- **Asercje:** nowy ViewModel ma jeden aktywny `BagCardViewModel` o tym samym Id,
  jego wpis moda ma `IsActive=true`, a karta moda ma status `AKTYWNY`.
  Osobne sprawdzenie `SqliteModRepository.GetByGameAsync` też zwraca
  `AKTYWNY`.
- **Wynik:** **PASS — 1 test, 0 FAIL, 0 SKIP** w Release, czas `1 s`.
- **TRX:** [Relay164-5B10-FreshViewModelRestart-Fixed.trx](../Relay.Tests/TestResults/Relay164-5B10-FreshViewModelRestart-Fixed.trx),
  SHA-256 `365D6493C560638888FD82B483BE04148F577837F5735611A12CF982C580910B`.
- **Granica:** potwierdzono stan ViewModelu i odczyt SQLite po nowym zestawie
  obiektów. Nie potwierdzono wiązania AXAML/zrzutu ani pełnego restartu okna.
  Nie uruchomiono widocznego okna, UI Automation, VM ani instalatora.

## 3S.2 — przygotowanie czterostanowego pomiaru smug i globalnego blur — 18 grudnia 2026

- **Projekt:** [RELAY-16.4-3S2-ribbon-blur-pair-20261218](../artifacts/audit-evidence/RELAY-16.4-3S2-ribbon-blur-pair-20261218).
- **Build:** Release, 0 błędów i 0 ostrzeżeń. DLL SHA-256
  `8610FED80D499AAB837DAD99C421BC9DC0F6B089B21443C077BA3EB7F5974C12`.
- **Warunki:** stałe/ruchome smugi × globalny blur `10/0`.
  Lokalne blur pozostaje `22` i `20`, tekstura `storm-original.png`,
  geometria i DPI `5120×1392/96` oraz backend Skia są wspólne.
- **Wartość globalnego blur:** typowy idle ma `0`;
  menu/modal ustawiają `10`, rozwinięta Navi `6.5`, a otwarcie opcji moda/gry
  albo powiadomień może dać `10`.
  W eksperymencie globalny warunek jest zatem `10` dla stanu z globalnym blur,
  a `0` dla kontroli. Nie zakładano jednej stałej normalnej wartości dla wszystkich widoków.
- **Plan CPU:** 20 s rozgrzewki i 30 s próbki `% jednego rdzenia`
  dla każdego z czterech wariantów.
  Interakcja:
  `(CPU moving-global10 - CPU fixed-global10) -
  (CPU moving-global0 - CPU fixed-global0)`.
  Wynik mierzy dodatkowy koszt połączenia ruchu i globalnego blur,
  nie udowadnia ponownego przeliczenia każdego obrazu co klatkę.
- **Pliki:** [plan pomiaru](../artifacts/audit-evidence/RELAY-16.4-3S2-ribbon-blur-pair-20261218/3S2-MEASUREMENT-PLAN.json)
  i [manifest builda](../artifacts/audit-evidence/RELAY-16.4-3S2-ribbon-blur-pair-20261218/3S2-BUILD-MANIFEST.json).
- **Status:** projekt gotowy i skompilowany, pomiar i okno nie zostały uruchomione.
  Nie zmieniono produktu, ustawień, VM ani instalatora i nie rozpoczęto 16.5.

## 3S.4 — seria CPU lokalnego blur smug — 18 grudnia 2026

- **Werdykt:** **BLOCKED przed pierwszą rozgrzewką**.
  Pierwszy tryb `fixed-local-on` procesu 3S.3 zakończył się przed
  utworzeniem wariantowego manifestu i przed rozpoczęciem pomiaru 20/30 s.
- **Weryfikacja wejścia:** DLL 3S.3 SHA-256
  `25F8D5B1E57B836F39BA63C70557B7E08BDACA412DEA88F07908C27F15DD481B`.
  Manifest projektu deklaruje globalny `0`, geometry `5120×1392/96 DPI`,
  backend Avalonia 11.3.8/Skia i cztery tryby.
- **Pulpit i cleanup:** aktywny pulpit pozostawał `Default`, bez przełączania.
  Nie pozostał proces `Relay164.3S3.LocalBlurControls`;
  nie wykonano żadnego zamknięcia gry ani zmiany fokusu.
- **Brak wyników CPU:** nie ukończono rozgrzewki ani 30 s pomiaru;
  nie zapisano czterech wartości `% jednego rdzenia` i nie porównano
  ruch–bez ruchu dla lokalnego blur ON/OFF.
- **Granica:** seria nie potwierdza ruchu ani kosztu bluru. Nie wykazano
  działania gry, ale pierwszy proces 3S.3 nie osiągnął stanu pomiaru.
- **Artefakt:** [3S4-BLOCKED.json](../artifacts/audit-evidence/RELAY-16.4-3S4-local-blur-series-20261218/3S4-BLOCKED.json).
- Nie powtórzono pomiaru, nie zmieniono RELAY/efektów/ustawień, VM ani
  instalatora i nie rozpoczęto 16.5.

## 3S.5 — przyczyna przedwczesnego zakończenia 3S.4 — 18 grudnia 2026

- **Dokładna komenda 3S.4:** `Relay164.3S3.LocalBlurControls.exe`
  z argumentami `fixed local-on <ścieżka-runroot\variant-manifest.json>`.
  Working directory było katalogiem binarnym 3S.3:
  `bin\Release\net10.0`.
- **Wymagania programu:** [Program.cs](../artifacts/audit-evidence/RELAY-16.4-3S3-local-blur-controls-20261218/Program.cs)
  wymaga dokładnie trzech argumentów i wywołuje
  `fixed/moving`, `local-on/local-off` oraz ścieżkę manifestu.
  Komenda 3S.4 spełniała tę część.
- **Brakujący artefakt przy starcie:** [MainWindow.axaml.cs](../artifacts/audit-evidence/RELAY-16.4-3S3-local-blur-controls-20261218/MainWindow.axaml.cs)
  po otwarciu buduje `AppContext.BaseDirectory\Assets\storm-original.png`
  i przekazuje ją do `Bitmap(...)`.
  Po buildzie w `bin\Release\net10.0` nie istnieje podkatalog `Assets`
  ani `Assets\storm-original.png`. Program oczekuje pliku, mimo że projekt
  może zawierać zasób Avalonia.
- **Skutek:** prawdopodobny punkt błędu jest `OnOpened`/load bitmapy przed
  utworzeniem manifestu wariantu i przed warmupem. Potwierdza to brak
  `variant-manifest.json` i natychmiastowe `process.HasExited` w pierwszym
  trybie. Nie zapisano kodu zakończenia ani stdout/stderr, więc brak usuniętej
  bitmapy nie jest formalnym exit-code dowodem, lecz jest jedną przyczyną
  popartą pełną zgodnością kodu i katalogu.
- **Porównanie z działającą 3R.6a:** 3R.6a używało tej samej metody
  `lpDesktop = WinSta0\<desk>`, `CreateProcess` i working directory obok EXE,
  po czym czekało na znalezienie okna i świeży plik fazy/PID.
  W 3S.4 brakowało kontrolnego okna/fazy i nie przechwycono stdout/stderr,
  a błąd startu nie był zapisywany przez launcher.
- **Dowód niewystarczający:** brak pracy procesu, exit code i stderr nie pozwala
  rozstrzygnąć, czy jedynym błędem był brak bitmapy, brak XAML/resources,
  lub inne błędy runtime. Potrzebny byłby zapis exit code i stderr, ale nie
  wykonano ponownego uruchomienia w tej turze.
- **Status:** jedna rekomendowana przyczyna: brak `Assets\storm-original.png`
  obok EXE. Nie zmieniono produktu, ustawień ani kompilacji i nie wykonano
  ponownego uruchomienia.

## 3S.3 — cztery tryby lokalnego blur przy globalnym blur 0 — 18 grudnia 2026

- **Projekt:** osobna kopia
  [RELAY-16.4-3S3-local-blur-controls-20261218](../artifacts/audit-evidence/RELAY-16.4-3S3-local-blur-controls-20261218),
  bez przebudowy 3S.2.
- **Tryby:** `fixed-local-on`, `moving-local-on`,
  `fixed-local-off`, `moving-local-off`.
  We wszystkich trybach globalny `AmbientBlurRadius`/globalny efekt sceny
  ma wartość `0`.
- **Przełącznik lokalny:** w `MainWindow.axaml.cs` oba
  `RibbonOnePath.Effect` i `RibbonTwoPath.Effect` są ustawiane na `null`
  tylko w trybie `local-off`; dla `local-on` pozostają promienie `22` i `20`.
- **Manifest:** [3S3-MANIFEST.json](../artifacts/audit-evidence/RELAY-16.4-3S3-local-blur-controls-20261218/3S3-MANIFEST.json)
  potwierdza globalny radius `0`, tryby 3S.3 i lokalne radiusy `22/20`.
  Kontrola tekstowa nie znalazła `fixed-global10` ani `moving-global10`
  ani wartości 10 w manifestach trybów 3S.3.
- **Build:** Release 0 błędów i 0 ostrzeżeń. DLL SHA-256
  `25F8D5B1E57B836F39BA63C70557B7E08BDACA412DEA88F07908C27F15DD481B`.
- **Manifest builda:** [3S3-BUILD-MANIFEST.json](../artifacts/audit-evidence/RELAY-16.4-3S3-local-blur-controls-20261218/3S3-BUILD-MANIFEST.json).
- **Status:** pomiar i okno nie zostały uruchomione. Nie zmieniono RELAY,
  ustawień, VM ani instalatora i nie rozpoczęto 16.5.

## 5B.11 — rzeczywisty widok AXAML w Headless — 18 grudnia 2026

- **Środowisko:** lokalnie były dostępne `Avalonia.Headless` 11.3.8,
  `Avalonia.Skia` 11.3.8 i zasoby `Relay.App`/`ModLibraryView`.
  Czasową lokalną referencję Headless i pojedynczy test usunięto po blokadzie,
  aby nie zostawić testu wieszającego pełną regresję.
- **Cel próby:** instancjonować rzeczywiste `MainWindow` i `ModLibraryView`,
  podać ViewModel z 5B.10 i sprawdzić aktywny przycisk BAG oraz
  `Aktywny · zainstalowany` w rzeczywistej kontrolce AXAML.
- **Wynik:** **BLOCKED — test przekroczył limit 300 s bez wyniku**.
  Został zatrzymany przez stop procesu. Nie powstał TRX PASS/FAIL ani klatka
  widoku i nie wykonano retry.
- **Brak wiązania:** nie potwierdzono wykonania bindingów AXAML ani aktualizacji
  rzeczywistego drzewa wizualnego. Wynik 5B.10 nadal potwierdza tylko
  ViewModel i bazę.
- **Granice:** nie uruchomiono widocznego okna, UI Automation ani aktywnego
  pulpitu; nie zmieniono produktu, ustawień, VM ani instalatora i nie
  rozpoczęto 16.5.

## 5B.9 — normalny import i restart usług z testowym CLEAN SHIELD — 18 grudnia 2026

- **Istniejący brak 5B.7:** poprzedni test nie wykonywał normalnego importu
  `ModLibraryService.ImportAsync` i ręcznie tworzył rekord moda.
- **Wersja 5B.9:** test używa `ModLibraryService.ImportAsync` z
  `FakeRelayShield(actualHashes: true)` zwracającym CLEAN.
  Nie wywołuje ręcznie `ModShieldResults.RecordAsync`.
  Importuje nieszkodliwy ZIP z `fixture.pak` do testowej gry PCK.
- **Zapisywanie wyniku:** aktywacja BAG przez `BagService.ActivateAsync`
  przekazuje ten sam zestaw `relayShield` i `shieldResults` do preflighu;
  preflight zapisuje wynik CLEAN przez `BagService` i `ModShieldResults`.
- **Restart usług:** po aktywacji test tworzy nowy
  `SqliteModRepository`, `SqliteBagRepository`, `ModShieldResults`,
  `ModConfigurationService` i `BagService`.
  Nowy zestaw odczytuje aktywny BAG i aktywny stan moda z tej samej SQLite.
- **Dezaktywacja i oryginał:** `DeactivateAsync` przywraca poprzedni stan
  konfiguracji; test potwierdził stan WYŁĄCZONY i `SHA-256` syntetycznego
  `game.pck` po dezaktywacji.
- **Wynik:** **PASS — 1 test, 0 FAIL, 0 SKIP** w Release,
  czas `572 ms`.
- **TRX:** [Relay164-5B9-NormalImportRestart.trx](../Relay.Tests/TestResults/Relay164-5B9-NormalImportRestart.trx),
  SHA-256 `CA43D1D40D23BEF4BF20C66919DAF2B2C388504A564EF37227C2CA21FC779D1`.
- **Granica dowodu:** integracja serwisów i trwałej SQLite z testowym skanerem.
  Nie potwierdza realnego Microsoft Defender, realnej kwarantanny, pełnego
  restartu okna/UI ani czystej VM. Nie uruchomiono pełnej regresji,
  instalatora, VM ani UI.

## 4A.13 — wariant C z redukcją tylko najdrobniejszego składu — 18 grudnia 2026

- **Wariant testowy:** z oryginalnej tekstury A utworzono jedno `C` przez
  GaussianBlur 0.65 px i usunięcie `35%` najdrobniejszego residuum
  `A - rozmycie`. Zachowano szerokie przejścia, bez zmiany parametrów smuga,
  blur, animacji ani RELAY.
  SHA-256 C `46E0FBCA563F367A4C7A2112620844096FE17600F959A71AB670D33B4E379030`.
- **Build i capture:** jeden własny restore lokalny i jeden build 4A.13:
  0 błędów i 0 ostrzeżeń. DLL SHA-256
  `B4E9228C5235EBA05740CEFD5114BE5C89034BE5EBA4B0AE2689375446883FBC`.
  Jedna para headless A/C: 5120×1392, 96×96 DPI, identyczna faza.
  A SHA-256 `EB88CA78D88F0C0D7B8F28B1CE0CBFDFBF65C37C78DD3ED6412B38299B0DE93E`;
  C SHA-256 `222406972393C82C77617AD6BD6B28C47D655C200429C9D7C20FAD0E9CD78647`.
- **Drobne ziarno A/C:** R1 `-6.2987%`, R2 `-5.9670%`, R3 `-8.0596%`,
  R4 `-7.9210%` energii high-pass. C jest mniej ziarniste, ale redukcja jest
  mała w porównaniu z B: B osiągnęło `41.3406–48.4778%` redukcji.
- **Jasność i kolor:** C zmniejszyło luminancję ROI o `0.2763–1.5796%`,
  a zmianę pełnego obrazu do `-0.3229%`. Delta średniego RGB pełnej klatki
  `(R -0.1337, G -0.0576, B -0.0900)` jest mniejsza niż odpowiadające
  zmiany B w 4A.12.
- **Smugi i krawędzie:** smuga 1 — zmiana luminancji C `-0.1082%`, gradient
  `-1.2300%`; smuga 2 — luminancja `-0.2608%`, gradient `-1.8167%`.
  To jest mniejsze niż B: `-0.1920%/-5.5480%` i
  `-0.4641%/-7.9471%`. Wycinki krawędzi C spadły o `7.2384–10.0816%`.
- **Obraz obok siebie:** [A/C side-by-side 4 ROI](../artifacts/audit-evidence/RELAY-16.4-4A13-same-phase-capture-20261218/4A13-A-C-ROIS-4X-SIDE-BY-SIDE.png).
- **Artefakty:** [4A13-GRAIN-METRICS.json](../artifacts/audit-evidence/RELAY-16.4-4A13-same-phase-capture-20261218/4A13-GRAIN-METRICS.json),
  [4A13-GRADIENT-RIBBON-METRICS.json](../artifacts/audit-evidence/RELAY-16.4-4A13-same-phase-capture-20261218/4A13-GRADIENT-RIBBON-METRICS.json),
  [A](../artifacts/audit-evidence/RELAY-16.4-4A13-same-phase-capture-20261218/A-5120x1392.png),
  [C](../artifacts/audit-evidence/RELAY-16.4-4A13-same-phase-capture-20261218/C-5120x1392.png).
- **Werdykt:** C spełnia zachowanie szerokich jasności i gradientu lepiej niż B,
  ale redukcja ziarna jest zbyt subtelna, żeby nazwać cel w pełni spełniony.
  Nie tuned ani kolejny wariant; tekstura nie została podmieniona w RELAY.
  W pełnym RELAY B daje silniejszą redukcję ziarna, a C — najmniejsze
  zmiany smuga/gradientu; wybór wymagany jest dopiero przy porównaniu
  rzeczywistej aplikacji G9.

## 5B.4 — izolacja danych po poprawce 5B.2 — 18 grudnia 2026

- **Zakres:** jeden start publikacji Release 5B.2 z
  `publish-6G/app/Relay.App.exe`, SHA-256
  `A32DC6F06B52CBEFD8DE507E7FF631E3290D1FF8DC83568F656ECDDB215BB833`.
  Nie uruchomiono instalatora, VM, pełnej regresji ani Defendera.
- **Warunki procesu:** `APPDATA`, `LOCALAPPDATA` i `TEMP/TMP` zostały
  przekierowane wyłącznie do osobnych atrap w katalogu audytu;
  `RELAY_TEST_DATA_ROOT` wskazywał osobny `isolated-data`.
  RELAY uruchomiono na osobnym pulpicie Windows, bez przełączania aktywnego
  pulpitu. Nazwa aktywnego pulpitu pozostała `Default` przed i po starcie;
  aktywny pulpit się nie zmienił.
- **Stan przed startem:** w atrapach `APPDATA` i `LOCALAPPDATA` istniał tylko
  odpowiedni plik sentinel; `isolated-data` był pusty. Państwa obu katalogów
  zostały zapisane w [before.json](../artifacts/audit-evidence/RELAY-16.4-5B4-data-isolation-20261218/before.json).
- **Faktyczny wynik:** utworzone zostało okno `Relay` oraz baza
  `isolated-data\relay.db`. Po zamknięciu własnego procesu bazy wynosił
  393 216 bajtów i miał SHA-256
  `CBD409713DFD61D04AD97E58457F5B16350E9FD99D8E7DBF4253955ECF88B421`.
  Zainicjalizowane zostały również katalogi Backups, GameIcons, Loaders, Mods,
  Restore i Shield oraz `Shield\shield.db`
  SHA-256 `60C5398F4C8023813E63A871BF0F40108AE0AAEAD16E061FBF330A4A88DECAD0`.
- **Izolacja:** po starcie i po zamknięciu procesów w atrapowych
  `APPDATA` i `LOCALAPPDATA` nie było folderu `Relay`; sentinele zachowały
  poprzednie hashe i nie zostały zmienione. Nie używano prawdziwego profilu
  ani rzeczywistych plików gier.
- **Weryfikacja końcowa:** proces PID `16644` nie pozostał, zachowano
  [result.json](../artifacts/audit-evidence/RELAY-16.4-5B4-data-isolation-20261218/result.json),
  stabilny stan po procesie
  [after-postprocess.json](../artifacts/audit-evidence/RELAY-16.4-5B4-data-isolation-20261218/after-postprocess.json)
  oraz skrypt tego jednego przebiegu.
- **Status:** **PASS tylko dla pomiarów bazy i dwóch atrap**: `relay.db` i
  `Shield\shield.db` powstały w `RELAY_TEST_DATA_ROOT`, natomiast w atrapach
  `APPDATA` i `LOCALAPPDATA` nie powstał folder `Relay`, a ich sentinele nie
  zmieniły hasha. Ten wynik nie potwierdza pełnej izolacji wszystkich folderów
  Windows ani wszystkich pomocniczych ścieżek startowych. Nie zastępuje testu
  instalacji/aktualizacji na czystej VM i nie zmienia werdyktu
  **NOT READY FOR RELEASE**.
