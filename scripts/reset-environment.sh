#!/usr/bin/env bash
# Reset prostředí do výchozího stavu před dalším během měření:
# - smaže libovolný dřívější workload catalog-api (Deployment i Rollout, ať zbyl po
#   jakékoli strategii) a nasadí čistou verzi v1 podle zvolené strategie,
# - vrátí CatalogDb a OrdersDb na výchozí schéma (bez scénářových migrací, např. S3)
#   a smaže veškerá data.
set -euo pipefail

STRATEGY=""
CATALOG_MIGRATION=""
ORDERS_MIGRATION=""

usage() {
  echo "Použití: $0 --strategy recreate|rolling|bluegreen|canary [--catalog-migration <jméno>] [--orders-migration <jméno>]"
  echo "  --catalog-migration / --orders-migration: cílová migrace výchozího stavu (výchozí: nejnovější)."
  exit 1
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --strategy) STRATEGY="$2"; shift 2 ;;
    --catalog-migration) CATALOG_MIGRATION="$2"; shift 2 ;;
    --orders-migration) ORDERS_MIGRATION="$2"; shift 2 ;;
    *) usage ;;
  esac
done

case "$STRATEGY" in
  recreate|rolling|bluegreen|canary) ;;
  *) usage ;;
esac

ENV_FILE="$(dirname "$0")/../k8s/.env"
if [[ ! -f "$ENV_FILE" ]]; then
  echo "Chybí $ENV_FILE - zkopíruj k8s/.env.example na k8s/.env a vyplň skutečné hodnoty." >&2
  exit 1
fi
set -a
source "$ENV_FILE"
set +a

CATALOG_DB_CONNECTION="${CATALOG_DB_CONNECTION:-Host=localhost;Port=15432;Database=CatalogDb;Username=Jerry;Password=$POSTGRES_SUPERUSER_PASSWORD}"
ORDERS_DB_CONNECTION="${ORDERS_DB_CONNECTION:-Host=localhost;Port=15432;Database=OrdersDb;Username=Jerry;Password=$POSTGRES_SUPERUSER_PASSWORD}"

echo "== Mažu dřívější workload catalog-api (bez ohledu na předchozí strategii) =="
kubectl delete deployment catalog-api --ignore-not-found
kubectl delete rollout catalog-api --ignore-not-found
# Čekat, až staré pody doopravdy zaniknou - jinak mohou ještě chvíli dožívat a (při
# opakovaném použití stejné hodnoty APP_VERSION) zmást detection-rule.sh, že nová verze
# už obsluhuje provoz dřív, než je doopravdy nasazená (viz osnova.md, pilotní nález).
kubectl wait --for=delete pod -l app=catalog-api --timeout=60s 2>/dev/null || true

echo "== Nasazuji čistou verzi v1 pro strategii: $STRATEGY =="
case "$STRATEGY" in
  recreate)  kubectl apply -f k8s/catalog-api-recreate.yaml ;;
  rolling)   kubectl apply -f k8s/catalog-api-rolling.yaml ;;
  bluegreen) sed "s|__TENANT1_SMOKE_TEST_TOKEN__|$TENANT1_SMOKE_TEST_TOKEN|g" k8s/catalog-api-bluegreen.yaml | kubectl apply -f - ;;
  canary)    kubectl apply -f k8s/catalog-api-canary.yaml ;;
esac

echo "== Čekám, až bude catalog-api připravené =="
if [[ "$STRATEGY" == "bluegreen" || "$STRATEGY" == "canary" ]]; then
  kubectl argo rollouts status catalog-api --timeout 120s
else
  kubectl rollout status deployment/catalog-api --timeout=120s
fi

echo "== Resetuji CatalogDb (schéma + data) =="
# Navrat na "0" dela pres vetev scenario/s3 (ne hlavni src/Catalog.Api), i kdyz se prave
# netestuje S3 - jeji migrace jsou nadmnozina (vsechno z main + prejmenovani sloupce).
# Kdyby se "0" delalo pres main, migraci RenamePriceToUnitPrice neumi rozpoznat/vratit
# (neni v jeji sestaveni) - po libovolnem drivejsim S3 behu by tak zustal nekonzistentni
# stav: historie migraci rika "aplikovano", ale sloupec uz by byl zpatky na "Price"
# (pres jinou cestu), takze dalsi pokus o aplikaci S3 migrace by se tise preskocil
# jako "already up to date" a nova verze by pak padala na chybejicim UnitPrice.
S3_WORKTREE="$(dirname "$0")/../../mdl-s3-migration"
if [[ -d "$S3_WORKTREE" ]]; then
  dotnet build "$S3_WORKTREE/src/Catalog.Api"
  dotnet ef database update 0 --no-build --project "$S3_WORKTREE/src/Catalog.Api" --startup-project "$S3_WORKTREE/src/Catalog.Api" --connection "$CATALOG_DB_CONNECTION"
else
  echo "Pozor: worktree $S3_WORKTREE nenalezen, navrat na 0 jde jen pres main - po libovolnem S3 behu muze zustat nekonzistentni historie migraci (viz komentar vyse)." >&2
  dotnet build src/Catalog.Api
  dotnet ef database update 0 --no-build --project src/Catalog.Api --startup-project src/Catalog.Api --connection "$CATALOG_DB_CONNECTION"
fi
dotnet build src/Catalog.Api
dotnet ef database update $CATALOG_MIGRATION --no-build --project src/Catalog.Api --startup-project src/Catalog.Api --connection "$CATALOG_DB_CONNECTION"

echo "== Zakládám pevný vzorek produktů pro test Blue/Green před přepnutím =="
# Deterministická ID, mimo skupinu zasaženou chybou S2 (IsAffectedByS2Bug: poslední bajt % 5 == 0)
# - zde je poslední bajt 1/2/3, takže vzorek zůstává mimo bug bez ohledu na scénář.
POSTGRES_POD="$(kubectl get pod -l app=postgres -o jsonpath='{.items[0].metadata.name}')"
kubectl exec -i "$POSTGRES_POD" -- psql -U Jerry -d CatalogDb -c "
INSERT INTO \"Products\" (\"Id\", \"TenantId\", \"Name\", \"Price\") VALUES
  ('00000000-0000-0000-0000-000000000001', '11111111-1111-1111-1111-111111111111', 'bluegreen-smoke-1', 10.00),
  ('00000000-0000-0000-0000-000000000002', '11111111-1111-1111-1111-111111111111', 'bluegreen-smoke-2', 20.00),
  ('00000000-0000-0000-0000-000000000003', '11111111-1111-1111-1111-111111111111', 'bluegreen-smoke-3', 30.00);
"

echo "== Resetuji OrdersDb (schéma + data) =="
dotnet build src/Orders.Api
dotnet ef database update 0 --no-build --project src/Orders.Api --startup-project src/Orders.Api --connection "$ORDERS_DB_CONNECTION"
dotnet ef database update $ORDERS_MIGRATION --no-build --project src/Orders.Api --startup-project src/Orders.Api --connection "$ORDERS_DB_CONNECTION"

echo "== Hotovo =="
