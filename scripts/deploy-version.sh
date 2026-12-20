#!/usr/bin/env bash
# Nasadí zadaný image a APP_VERSION pro catalog-api podle zvolené strategie.
# Spouští se PO scripts/reset-environment.sh (ten nasadí čistou v1), tohle je ten
# krok "nová verze jde na provoz" ze scénářů S1-S4.
set -euo pipefail

STRATEGY=""
IMAGE=""
APP_VERSION=""

usage() {
  echo "Použití: $0 --strategy recreate|rolling|bluegreen|canary --image <image:tag> --app-version <hodnota>" >&2
  exit 1
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --strategy) STRATEGY="$2"; shift 2 ;;
    --image) IMAGE="$2"; shift 2 ;;
    --app-version) APP_VERSION="$2"; shift 2 ;;
    *) usage ;;
  esac
done

[[ -z "$STRATEGY" || -z "$IMAGE" || -z "$APP_VERSION" ]] && usage

case "$STRATEGY" in
  recreate)  MANIFEST=k8s/catalog-api-recreate.yaml ;;
  rolling)   MANIFEST=k8s/catalog-api-rolling.yaml ;;
  bluegreen) MANIFEST=k8s/catalog-api-bluegreen.yaml ;;
  canary)    MANIFEST=k8s/catalog-api-canary.yaml ;;
  *) usage ;;
esac

if [[ "$STRATEGY" == "recreate" ]]; then
  echo "== Recreate: ukončuji všechny repliky původní verze před spuštěním nové =="
  kubectl delete deployment catalog-api --ignore-not-found
  kubectl wait --for=delete pod -l app=catalog-api --timeout=60s 2>/dev/null || true
fi

echo "== Nasazuji image=$IMAGE, APP_VERSION=$APP_VERSION (strategie: $STRATEGY) =="
IMAGE_SED="s#multitenant-deployment-lab-catalog-api:latest#$IMAGE#"
VERSION_SED='s#value: "v1"#value: "'"$APP_VERSION"'"#'

if [[ "$STRATEGY" == "bluegreen" ]]; then
  ENV_FILE="$(dirname "$0")/../k8s/.env"
  if [[ ! -f "$ENV_FILE" ]]; then
    echo "Chybí $ENV_FILE - zkopíruj k8s/.env.example na k8s/.env a vyplň skutečné hodnoty." >&2
    exit 1
  fi
  set -a
  source "$ENV_FILE"
  set +a
  sed "$IMAGE_SED; $VERSION_SED; s|__TENANT1_SMOKE_TEST_TOKEN__|$TENANT1_SMOKE_TEST_TOKEN|g" "$MANIFEST" | kubectl apply -f -
else
  sed "$IMAGE_SED; $VERSION_SED" "$MANIFEST" | kubectl apply -f -
fi

if [[ "$STRATEGY" == "canary" ]]; then
  echo "== Hotovo. Postup sleduj přes kubectl argo rollouts get rollout catalog-api -w (analýza běží přímo v Argu). =="
else
  echo "== Hotovo. Spusť scripts/detection-rule.sh --strategy $STRATEGY --new-version $APP_VERSION. =="
fi
