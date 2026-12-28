#!/usr/bin/env bash
# Externí pravidlo detekce a návratu pro strategie Recreate, Rolling/Ramped a Blue/Green,
# a pro Canary po dokončení přechodu na 100 %.
#
# Použití:
#   ./detection-rule.sh --strategy recreate|rolling|bluegreen|canary --new-version <hodnota APP_VERSION>
#
# Skript běží ve smyčce, dokud nenastane porušení prahu, nebo dokud ho operátor neukončí
# (na konci měřicího okna). Při porušení provede návrat a skončí.
set -euo pipefail

STRATEGY=""
NEW_VERSION=""
PROMETHEUS_URL="http://localhost:9090"
INTERVAL=10
THRESHOLD="0.01"

usage() {
  echo "Použití: $0 --strategy recreate|rolling|bluegreen|canary --new-version <verze> [--prometheus-url URL] [--interval sekundy] [--threshold podíl]" >&2
  exit 1
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --strategy) STRATEGY="$2"; shift 2 ;;
    --new-version) NEW_VERSION="$2"; shift 2 ;;
    --prometheus-url) PROMETHEUS_URL="$2"; shift 2 ;;
    --interval) INTERVAL="$2"; shift 2 ;;
    --threshold) THRESHOLD="$2"; shift 2 ;;
    *) usage ;;
  esac
done

[[ -z "$STRATEGY" || -z "$NEW_VERSION" ]] && usage

case "$STRATEGY" in
  recreate|rolling) ;;
  bluegreen) ;;
  canary) ;;
  *) usage ;;
esac

breach_query() {
  local app="$1" label_filter="$2" window_now="$3" window_prev="$4"
  cat <<EOF
(
  sum(rate(http_requests_total{app="$app"${label_filter}, status_code=~"5.."}[${window_now}s]))
  /
  sum(rate(http_requests_total{app="$app"${label_filter}}[${window_now}s]))
) > $THRESHOLD
and
(
  sum(rate(http_requests_total{app="$app"${label_filter}, status_code=~"5.."}[${window_prev}s] offset 10s))
  /
  sum(rate(http_requests_total{app="$app"${label_filter}}[${window_prev}s] offset 10s))
) > $THRESHOLD
EOF
}

query_has_result() {
  local query="$1"
  curl -s --get "$PROMETHEUS_URL/api/v1/query" --data-urlencode "query=$query" \
    | python -c "import json,sys; d=json.load(sys.stdin); sys.exit(0 if d['data']['result'] else 1)"
}

rollout_phase() {
  kubectl get rollout catalog-api -o jsonpath='{.status.phase}' 2>/dev/null || echo ""
}

# Pravidlo se uplatnuje "od okamziku, kdy nova verze zacne obsluhovat provoz" (viz osnova.md) -
# bez tohohle cekani by vypadek pri samotnem Recreate (stare pody uz dole, nove jeste
# nahoru) mohl zpusobit, ze Orders selze na volani do katalogu a skript by to vyhodnotil
# jako chybu nove verze jeste pred tim, nez vubec zacala neco obsluhovat.
NEW_VERSION_START=0

wait_for_new_version_traffic() {
  local epsilon="0.05"
  echo "$(date -u +%FT%TZ) cekam, az verze $NEW_VERSION zacne obsluhovat provoz"
  while true; do
    local query="sum(rate(http_requests_total{app=\"catalog-api\", version=\"$NEW_VERSION\"}[20s])) > $epsilon"
    if query_has_result "$query"; then
      NEW_VERSION_START=$(date +%s)
      echo "$(date -u +%FT%TZ) verze $NEW_VERSION zacala obsluhovat provoz, spoustim vyhodnocovani"
      return
    fi
    sleep "$INTERVAL"
  done
}

rollback() {
  echo "$(date -u +%FT%TZ) prekrocen prah ve dvou po sobe jdoucich vyhodnocenich, spoustim navrat (strategie: $STRATEGY)"
  case "$STRATEGY" in
    recreate)
      # deploy-version.sh u Recreate maze cely Deployment a zaklada novy (viz tam),
      # takze "kubectl rollout undo" nema historii, kam se vratit - navrat je proto
      # stejny manevr znovu, s vychozim obsahem manifestu (= v1).
      kubectl delete deployment catalog-api --ignore-not-found
      kubectl wait --for=delete pod -l app=catalog-api --timeout=60s 2>/dev/null || true
      kubectl apply -f k8s/catalog-api-recreate.yaml
      kubectl rollout status deployment/catalog-api --timeout=120s
      ;;
    rolling) kubectl rollout undo deployment/catalog-api ;;
    bluegreen|canary) kubectl argo rollouts undo catalog-api ;;
  esac
}

catalog_label_filter=", version=\"$NEW_VERSION\""

echo "$(date -u +%FT%TZ) start sledovani (strategie: $STRATEGY, nova verze: $NEW_VERSION, interval ${INTERVAL}s, prah $THRESHOLD)"

wait_for_new_version_traffic

while true; do
  if [[ "$STRATEGY" == "canary" && "$(rollout_phase)" != "Healthy" ]]; then
    sleep "$INTERVAL"
    continue
  fi

  # Okno roste od T0 (NEW_VERSION_START) ke stropu 30 s, mista pevnych 30 s od "ted" -
  # jinak by prvni vyhodnoceni po startu smycky poradne sahalo i do doby pred tim, nez
  # nova verze vubec zacala obsluhovat provoz (viz komentar u wait_for_new_version_traffic).
  elapsed=$(( $(date +%s) - NEW_VERSION_START ))
  window_now=$elapsed
  if (( window_now > 30 )); then window_now=30; fi
  window_prev=$(( elapsed - 10 ))
  if (( window_prev > 30 )); then window_prev=30; fi

  if (( window_now < 5 || window_prev < 5 )); then
    # Prilis brzy po T0 na smysluplne okno (min. jeden scrape interval dat) - necekat
    # na vysledek, jen pockat na dalsi tik.
    sleep "$INTERVAL"
    continue
  fi

  catalog_query="$(breach_query catalog-api "$catalog_label_filter" "$window_now" "$window_prev")"
  orders_query="$(breach_query orders-api "" "$window_now" "$window_prev")"

  if query_has_result "$catalog_query" || query_has_result "$orders_query"; then
    rollback
    exit 0
  fi

  sleep "$INTERVAL"
done
