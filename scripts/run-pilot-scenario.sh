#!/usr/bin/env bash
# Pomocny skript pro pilotni overovani (muj navrh, neni to jeden z povinnych skriptu
# z prace) - spoji do jednoho okna to, co se jinak delalo rucne ve 3 terminalech:
# zatez (k6) a sledovani (detection-rule.sh) bezi na pozadi soubezne, po referencnim
# useku se nasadi zadana verze na popredi, pak se ceka, az zatez dobehne.
#
# Predpoklada uz hotovy reset prostredi (scripts/reset-environment.sh) pro danou
# strategii - ten tenhle skript nedela, spoustej ho zvlast pred timhle.
#
# Pouziti:
#   scripts/run-pilot-scenario.sh --strategy recreate|rolling|bluegreen|canary \
#     --image <image:tag> --app-version <hodnota> \
#     [--load-duration 150s] [--reference-wait 30]
set -euo pipefail

STRATEGY=""
IMAGE=""
APP_VERSION=""
LOAD_DURATION="150s"
REFERENCE_WAIT=30

usage() {
  echo "Pouziti: $0 --strategy recreate|rolling|bluegreen|canary --image <image:tag> --app-version <hodnota> [--load-duration 150s] [--reference-wait 30]" >&2
  exit 1
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --strategy) STRATEGY="$2"; shift 2 ;;
    --image) IMAGE="$2"; shift 2 ;;
    --app-version) APP_VERSION="$2"; shift 2 ;;
    --load-duration) LOAD_DURATION="$2"; shift 2 ;;
    --reference-wait) REFERENCE_WAIT="$2"; shift 2 ;;
    *) usage ;;
  esac
done

[[ -z "$STRATEGY" || -z "$IMAGE" || -z "$APP_VERSION" ]] && usage

DETECTION_PID=""

cleanup() {
  if [[ -n "$DETECTION_PID" ]] && kill -0 "$DETECTION_PID" 2>/dev/null; then
    echo "== Zastavuji detection-rule.sh (bezelo i po skonceni zateze) =="
    kill "$DETECTION_PID" 2>/dev/null || true
  fi
}
trap cleanup EXIT

set -a; source k6/.env; set +a

REFERENCE_START="$(date -u +%FT%TZ)"

echo "== Spoustim zatez (k6, ${LOAD_DURATION}) na pozadi - vystup az po dobehnuti v k6/summary.txt, k6/confirmed-writes.ndjson a k6/raw-metrics.json =="
MSYS_NO_PATHCONV=1 docker run --rm -v "$(pwd)/k6:/scripts" \
  -e BASE_URL=http://host.docker.internal:5100 \
  -e DURATION="$LOAD_DURATION" \
  -e TENANT1_TOKEN -e TENANT2_TOKEN -e TENANT3_TOKEN \
  --add-host=host.docker.internal:host-gateway \
  grafana/k6 run --log-format raw --quiet --out json=/scripts/raw-metrics.json /scripts/load-test.js \
  2> k6/confirmed-writes.ndjson \
  1> k6/summary.txt &
K6_PID=$!

echo "== Spoustim sledovani (detection-rule.sh) na pozadi - hlasky uvidis primo tady =="
bash scripts/detection-rule.sh --strategy "$STRATEGY" --new-version "$APP_VERSION" &
DETECTION_PID=$!

echo "== Cekam ${REFERENCE_WAIT}s na cisty referencni usek pred nasazenim =="
sleep "$REFERENCE_WAIT"

DEPLOY_START="$(date -u +%FT%TZ)"
echo "== Nasazuji image=$IMAGE, APP_VERSION=$APP_VERSION (strategie: $STRATEGY) =="
bash scripts/deploy-version.sh --strategy "$STRATEGY" --image "$IMAGE" --app-version "$APP_VERSION"

echo "== Cekam, az zatez dobehne (${LOAD_DURATION} od jejiho startu) =="
wait "$K6_PID" || echo "(k6 skoncil s nenulovym navratovym kodem - zkontroluj k6/summary.txt)"

LOAD_END="$(date -u +%FT%TZ)"
cat > k6/run-metadata.json <<EOF
{
  "strategy": "$STRATEGY",
  "image": "$IMAGE",
  "appVersion": "$APP_VERSION",
  "referenceStart": "$REFERENCE_START",
  "deployStart": "$DEPLOY_START",
  "loadEnd": "$LOAD_END"
}
EOF

echo "== Hotovo. k6/run-metadata.json zapsano. Dalsi kroky: IntegrityCheck nad k6/confirmed-writes.ndjson, MetricsCompute nad k6/raw-metrics.json + k6/run-metadata.json =="
