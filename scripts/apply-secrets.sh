#!/usr/bin/env bash
# Vytvoří/aktualizuje Kubernetes Secrets (catalog-api-secrets, orders-api-secrets,
# postgres-secrets) ze souboru k8s/.env, který se necommituje do gitu (viz k8s/.env.example).
# Spouští se jednou po nasazení clusteru nebo při změně hesel/klíče - není součástí
# scripts/reset-environment.sh, protože hesla a klíč zůstávají stejné mezi jednotlivými
# běhy měření.
set -euo pipefail

ENV_FILE="$(dirname "$0")/../k8s/.env"
if [[ ! -f "$ENV_FILE" ]]; then
  echo "Chybí $ENV_FILE - zkopíruj k8s/.env.example na k8s/.env a vyplň skutečné hodnoty." >&2
  exit 1
fi
set -a
source "$ENV_FILE"
set +a

kubectl create secret generic postgres-secrets \
  --from-literal=POSTGRES_USER=Jerry \
  --from-literal=POSTGRES_PASSWORD="$POSTGRES_SUPERUSER_PASSWORD" \
  --from-literal=POSTGRES_DB=CatalogDb \
  --dry-run=client -o yaml | kubectl apply -f -

kubectl create secret generic catalog-api-secrets \
  --from-literal=ConnectionStrings__CatalogDb="Host=postgres;Port=5432;Database=CatalogDb;Username=catalog_api;Password=$CATALOG_DB_PASSWORD" \
  --from-literal=Jwt__SigningKey="$JWT_SIGNING_KEY" \
  --dry-run=client -o yaml | kubectl apply -f -

kubectl create secret generic orders-api-secrets \
  --from-literal=ConnectionStrings__OrdersDb="Host=postgres;Port=5432;Database=OrdersDb;Username=orders_api;Password=$ORDERS_DB_PASSWORD" \
  --from-literal=Jwt__SigningKey="$JWT_SIGNING_KEY" \
  --from-literal=CatalogApi__BaseUrl="http://traefik.kube-system.svc.cluster.local/catalog-api/" \
  --dry-run=client -o yaml | kubectl apply -f -

echo "Secrets vytvořeny/aktualizovány."
