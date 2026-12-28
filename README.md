# Multitenant Deployment Lab

Demonstrátor pro praktickou část bakalářské práce **„Porovnání různých strategií nasazení pro snížení výpadků v cloudovém multitenantním distribuovaném prostředí“** (Unicorn University).

Dvě služby (Catalog API, Orders API) nad sdílenou PostgreSQL databází s multitenancy přes Row-Level Security, na kterých se měří čtyři strategie nasazení – Recreate, Rolling/Ramped, Blue/Green a Canary Releasing – podle dopadu na dostupnost, dobu nasazení, dobu obnovy a nároky na prostředky.

## Architektura

- **Catalog.Api** – katalog produktů; vlastní databáze a databázová role, izolace tenantů vynucená v PostgreSQL přes Row-Level Security.
- **Orders.Api** – objednávky; při vytvoření objednávky volá Catalog.Api přes HTTP (síťová závislost mezi službami), cenu produktu validuje a bez platné odpovědi katalogu objednávku neuloží.
- Identita tenanta je JWT s claimem `tenant_id` (bez přihlašovacího serveru – tokeny jsou předem vygenerované), obě služby tenanta předávají z tokenu do databáze.
- Obě služby vrací v odpovědi hlavičku `X-App-Version` a metriku `http_requests_total{version,status_code}` (Prometheus) – podle toho se při nasazení pozná, která verze požadavek obsloužila.

## Struktura repozitáře

- `src/Catalog.Api`, `src/Orders.Api` – minimal API služby (.NET 10)
- `tests/` – integrační testy (xUnit, Testcontainers + PostgreSQL)
- `k8s/` – Kubernetes a Argo Rollouts manifesty pro jednotlivé strategie
- `scripts/` – nasazení verze, reset prostředí, pravidlo detekce/návratu, dávkové běhy měření
- `tools/` – generování JWT tokenů, kontrola integrity dat po běhu, výpočet metrik z běhu
- `k6/` – zátěžové testy

## Stack

ASP.NET Core (.NET 10), PostgreSQL, EF Core, JWT. Lokálně Docker Compose; pro měření na clusteru k3s, Argo Rollouts, Traefik, Prometheus, k6, GitHub Actions (CI).

## Spuštění lokálně

```bash
cp .env.example .env   # doplnit hesla a JWT klíč
docker compose up --build
```

Catalog API běží na `localhost:5160`, Orders API na `localhost:5170`.

## Scénářové větve (S1–S4)

Každý scénář z metodiky práce (S1 zpětně kompatibilní změna API, S2 funkční chyba, S3 nekompatibilní změna schématu, S4 nekompatibilní změna API) žije na vlastní větvi založené z `main` (`scenario/s1`…`s4`) – `main` zůstává čistý baseline (V1), se kterým se každá scénářová verze porovnává.

**Lokální DB při přepínání větví:** všechny větve sdílejí jednu lokální Postgres databázi (`docker-compose.yml`). `scenario/s3` mění schéma (přejmenovává sloupec `Price` → `UnitPrice`) – po vyzkoušení je potřeba sloupec před přepnutím na jinou větev ručně vrátit zpět (`ALTER TABLE "Products" RENAME COLUMN "UnitPrice" TO "Price"` a smazat odpovídající řádek v `__EFMigrationsHistory`). Při ostrém měření se prostředí resetuje do výchozího stavu před každým během, takže tam tohle neplatí.
