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

CATALOG_DB_CONNECTION="${CATALOG_DB_CONNECTION:-Host=localhost;Port=5432;Database=CatalogDb;Username=Jerry;Password=CatalogPSGpass}"
ORDERS_DB_CONNECTION="${ORDERS_DB_CONNECTION:-Host=localhost;Port=5432;Database=OrdersDb;Username=Jerry;Password=CatalogPSGpass}"

echo "== Mažu dřívější workload catalog-api (bez ohledu na předchozí strategii) =="
kubectl delete deployment catalog-api --ignore-not-found
kubectl delete rollout catalog-api --ignore-not-found

echo "== Nasazuji čistou verzi v1 pro strategii: $STRATEGY =="
case "$STRATEGY" in
  recreate)  kubectl apply -f k8s/catalog-api-recreate.yaml ;;
  rolling)   kubectl apply -f k8s/catalog-api-rolling.yaml ;;
  bluegreen) kubectl apply -f k8s/catalog-api-bluegreen.yaml ;;
  canary)    kubectl apply -f k8s/catalog-api-canary.yaml ;;
esac

echo "== Čekám, až bude catalog-api připravené =="
if [[ "$STRATEGY" == "bluegreen" || "$STRATEGY" == "canary" ]]; then
  kubectl argo rollouts status catalog-api --timeout 120s
else
  kubectl rollout status deployment/catalog-api --timeout=120s
fi

echo "== Resetuji CatalogDb (schéma + data) =="
dotnet ef database update 0 --project src/Catalog.Api --startup-project src/Catalog.Api --connection "$CATALOG_DB_CONNECTION"
dotnet ef database update $CATALOG_MIGRATION --project src/Catalog.Api --startup-project src/Catalog.Api --connection "$CATALOG_DB_CONNECTION"

echo "== Resetuji OrdersDb (schéma + data) =="
dotnet ef database update 0 --project src/Orders.Api --startup-project src/Orders.Api --connection "$ORDERS_DB_CONNECTION"
dotnet ef database update $ORDERS_MIGRATION --project src/Orders.Api --startup-project src/Orders.Api --connection "$ORDERS_DB_CONNECTION"

echo "== Hotovo =="
