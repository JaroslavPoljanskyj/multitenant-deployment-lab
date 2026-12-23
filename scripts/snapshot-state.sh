#!/usr/bin/env bash
# Jednorázový snímek aktuálního stavu clusteru a Promethea do JSON souboru -
# pro stránku tools/PipelineOverview (boční CV projekt, mimo BP). Nejde o live
# napojení - stránka jen zobrazí soubor, který zde vznikne.
set -euo pipefail

PROMETHEUS_URL="http://localhost:9090"
OUT_FILE="snapshot.json"

usage() {
  echo "Použití: $0 [--prometheus-url URL] [--out <soubor>]" >&2
  exit 1
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --prometheus-url) PROMETHEUS_URL="$2"; shift 2 ;;
    --out) OUT_FILE="$2"; shift 2 ;;
    *) usage ;;
  esac
done

rollout_json="$(kubectl get rollout catalog-api -o json 2>/dev/null || echo '{}')"
orders_json="$(kubectl get deployment orders-api -o json 2>/dev/null || echo '{}')"
postgres_json="$(kubectl get statefulset postgres -o json 2>/dev/null || echo '{}')"
traefik_json="$(kubectl get traefikservice catalog-api-weighted -o json 2>/dev/null || echo '{}')"

prometheus_instant_query() {
  curl -s --get "$PROMETHEUS_URL/api/v1/query" --data-urlencode "query=$1"
}

catalog_error_rate="$(prometheus_instant_query 'sum(rate(http_requests_total{app="catalog-api", status_code=~"5.."}[1m])) / sum(rate(http_requests_total{app="catalog-api"}[1m]))')"
orders_error_rate="$(prometheus_instant_query 'sum(rate(http_requests_total{app="orders-api", status_code=~"5.."}[1m])) / sum(rate(http_requests_total{app="orders-api"}[1m]))')"
catalog_requests_by_version="$(prometheus_instant_query 'sum by (version) (rate(http_requests_total{app="catalog-api"}[1m]))')"

ROLLOUT_JSON="$rollout_json" \
ORDERS_JSON="$orders_json" \
POSTGRES_JSON="$postgres_json" \
TRAEFIK_JSON="$traefik_json" \
CATALOG_ERROR_RATE_JSON="$catalog_error_rate" \
ORDERS_ERROR_RATE_JSON="$orders_error_rate" \
CATALOG_REQUESTS_BY_VERSION_JSON="$catalog_requests_by_version" \
python - "$OUT_FILE" <<'PY'
import json
import os
import sys
from datetime import datetime, timezone


def load_env_json(name):
    return json.loads(os.environ[name])


def prometheus_scalar(result):
    data = result.get("data", {}).get("result", [])
    if not data:
        return None
    return float(data[0]["value"][1])


def prometheus_vector_by_label(result, label):
    data = result.get("data", {}).get("result", [])
    return [
        {"label": item["metric"].get(label, ""), "value": float(item["value"][1])}
        for item in data
    ]


rollout = load_env_json("ROLLOUT_JSON")
orders = load_env_json("ORDERS_JSON")
postgres = load_env_json("POSTGRES_JSON")
traefik = load_env_json("TRAEFIK_JSON")

rollout_status = rollout.get("status", {})
rollout_spec_canary = rollout.get("spec", {}).get("strategy", {}).get("canary", {})

snapshot = {
    "capturedAtUtc": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    "catalogRollout": {
        "phase": rollout_status.get("phase"),
        "replicas": rollout_status.get("replicas"),
        "readyReplicas": rollout_status.get("readyReplicas"),
        "updatedReplicas": rollout_status.get("updatedReplicas"),
        "currentStepIndex": rollout_status.get("currentStepIndex"),
        "totalSteps": len(rollout_spec_canary.get("steps", [])),
        "stableRevisionHash": rollout_status.get("stableRS"),
        "currentRevisionHash": rollout_status.get("currentPodHash"),
    },
    "ordersDeployment": {
        "replicas": orders.get("status", {}).get("replicas"),
        "readyReplicas": orders.get("status", {}).get("readyReplicas"),
    },
    "postgresStatefulSet": {
        "replicas": postgres.get("status", {}).get("replicas"),
        "readyReplicas": postgres.get("status", {}).get("readyReplicas"),
    },
    "traefikWeights": [
        {"service": s.get("name"), "weightPercent": s.get("weight")}
        for s in traefik.get("spec", {}).get("weighted", {}).get("services", [])
    ],
    "errorRates": [
        {
            "target": "catalog-api (veškerý provoz, 1m)",
            "value": prometheus_scalar(load_env_json("CATALOG_ERROR_RATE_JSON")),
        },
        {
            "target": "orders-api (1m)",
            "value": prometheus_scalar(load_env_json("ORDERS_ERROR_RATE_JSON")),
        },
    ],
    "catalogRequestRateByVersion": prometheus_vector_by_label(
        load_env_json("CATALOG_REQUESTS_BY_VERSION_JSON"), "version"
    ),
}

out_path = sys.argv[1]
with open(out_path, "w", encoding="utf-8") as f:
    json.dump(snapshot, f, ensure_ascii=False, indent=2)

print(f"Hotovo: {out_path}")
PY
