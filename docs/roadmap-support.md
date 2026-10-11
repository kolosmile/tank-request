# Roadmap támogatások → StreamElements

A szerver tárolja a sikeres támogatást. A tankkérő lekéri, majd egyetlen
SE tip importot végez; az SE intézi a pontokat és a Streambossot, a meglévő
SE Tip trigger pedig a tokent. Nincs külön közvetlen tokenjóváírás.

A fizetés és az adatbázis pénzneme EUR. Az SE import jutalomszámítása
szándékosan 1:1: **5 EUR támogatás → 5 USD import**, árfolyamlekérdezés
nélkül. Így a dolláralapú SE szabályok és a roadmap jutalmai azonos számértékből
dolgoznak. Az SE előzményekben ezért USD látszik, a fizetési nyilvántartásban
EUR. A régi, már elkezdett EUR importok ellenőrzése az eredeti pénznemmel történik.

## Frissítés és egyszeri Streamer.bot setup

1. A GitHub Actions `Build TankRequest` futásának `TankRequest` artifactjából
   frissítsd a DLL-t. Állítsd le a botot a csere előtt; a wrapper változatlan.
2. A DLL mellé másold a `roadmap-support.example.json` fájlt
   `roadmap-support.local.json` néven. A titkos fájlt ne exportáld/ne commitold.
   Más elérési út megadható a persisted `cfg.roadmapConfigPath` változóban.
3. Állítsd be: `Enabled: true`, `ApiUrl`, `ApiToken`, `SeChannelId`, `SeJwt`.
   ApiToken = a weboldal `ROADMAP_BOT_API_TOKEN` értéke. Az SE JWT és Channel ID
   ugyanahhoz a csatornához tartozzon, amelyhez a bot natív SE-kapcsolata csatlakozik.
   Production API: https://mrscheff.eu/api/roadmap/rewards
   Dev API: https://roadmap.mrscheff.eu/api/roadmap/rewards
   A dev API sem ad ki sandbox támogatást: az SE-nek nincs sandboxja.
4. Új action: `Roadmap poll`, Set Argument `action = roadmap_poll`, majd
   ugyanaz az Execute Code wrapper és DLL-referencia, mint a Controllerben.
   Timed Action / timer: 10 másodperc, chatüzenet-küszöb nélkül, offline is fusson.
   A triggerhez a Core → Timed Actions / timer menüt használd (verziófüggő név).
   Külön non-blocking action queue-ban fusson, hogy az HTTP ne foglalja a tankkérések sorát.
5. A meglévő Controllerhez add hozzá a StreamElements **Connected** és
   **Disconnected** triggereket. A DLL felismeri a `__source` értéket;
   külön action esetén Set Argument `action = roadmap_connected`, illetve
   `roadmap_disconnected`, majd wrapper. A Connected azonnal behozza a lemaradást.
   SE Auto Connect és Auto Reconnect legyen bekapcsolva.
   A Streamer.bot Started trigger továbbra is a meglévő Controlleren legyen.
6. A meglévő SE Tip trigger változatlan. Nem kell új tokenjóváíró action.

**Csak DLL-frissítés nem elég az első bekötéskor:** kell a konfigurációs fájl,
a timer és a kapcsolódási triggerek. Későbbi kódfrissítéshez elég a DLL cseréje.
Ha működés közben kapcsolod be, az SE-kapcsolatot bontsd/kapcsold újra, hogy
a Connected trigger beállítsa a nem persisted kapcsolódási jelzőt.

## Biztonság és hibakezelés

- Egyszerre egy poll, legfeljebb 5 támogatás; 10 másodpercenként újra fut.
- A claim 2 percig él, amíg nem kezdődik el a küldés. Begin után a szerver
  `sending` státuszra vált, ezt sosem foglalja le automatikusan újra.
- Az SE POST előtt a bot persisted naplót ír `tq.roadmap.deliveries` néven.
  A sikeres SE tip ID-t megőrzi, és ACK-hibánál csak a visszaigazolást ismétli.
- Timeout/5xx esetén az egyedi `ROADMAP:<support UUID>` közlemény alapján
  ellenőriz az SE előzményekben. Egyetlen megfelelő rekord → sikeres ACK;
  hiányzó vagy több találat → `uncertain`, nincs automatikus újraküldés.
- Biztos SE 400/401/403/404/422/429 elutasítás → legfeljebb 5 kísérlet,
  növekvő 1–5 perces várakozással. A titkok és teljes API-válaszok nem kerülnek logba.
- `processed` = az SE elfogadta az importot. Nem bizonyítja a Tip handler
  helyi lefutását. Az Action History és tokennapló ezt külön igazolja.
- A meglévő SE Tip handler a tip ID-t és a tokent egy ledger-mentésben tárolja;
  az azonos tip ID ismételt eseménye 90 napig nem ad még egyszer tokent.
- Crash/journalvesztés vagy elmaradt helyi Tip esemény esetén kézi egyeztetés
  kell. SE importot ne ismételj csak azért, hogy a tokent újra aktiváld.
- A későbbi visszatérítés nem vonja vissza automatikusan az SE-pontot,
  Streamboss-sebzést vagy tokent; ez külön operátori egyeztetés.
- A SE API kötelező email mezőjében technikai placeholder van, nem kérünk
  és nem továbbítunk támogatói emailt. Twitch ID/név, összeg és eseményazonosító megy az SE-nek.

## Ellenőrzés

`dotnet run --project test/RoadmapSupport.Test/RoadmapSupport.Test.csproj`

`dotnet build src/TankRequest/TankRequest.csproj -c Release -p:SkipRootDllCopy=true`

A CI a tényleges szolgáltatást és Tip handlert teszteli, majd net48 DLL-t épít.
