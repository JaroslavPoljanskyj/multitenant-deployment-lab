#!/usr/bin/env bash
# Davkovy beh S2 (muj navrh, pomocny skript - neni to jeden z povinnych
# skriptu z prace). Projede 20 behu (5 opakovani x 4 strategie, strategie se
# stridaji po kazdem behu dle osnova.md), kazdy beh: reset prostredi -> pilotni
# scenar s NORMALNIM pravidlem detekce/navratu (scenar nema odchylky od
# spolecnych pravidel) -> kontrola integrity -> zapis metrik do
# k6/pilot-runs/s2-summary.csv.
#
# Jedno selhani beh neukonci cely skript - zaloguje se a pokracuje se dalsim
# behem, aby jedna technicka chyba nezabila celou noc.
set -uo pipefail

ENV_FILE="$(dirname "$0")/../k8s/.env"
if [[ ! -f "$ENV_FILE" ]]; then
  echo "Chybi $ENV_FILE - zkopiruj k8s/.env.example na k8s/.env a vyplň skutecne hodnoty." >&2
  exit 1
fi
set -a
source "$ENV_FILE"
set +a
export CATALOG_DB_CONNECTION="${CATALOG_DB_CONNECTION:-Host=localhost;Port=15432;Database=CatalogDb;Username=Jerry;Password=$POSTGRES_SUPERUSER_PASSWORD}"
export ORDERS_DB_CONNECTION="${ORDERS_DB_CONNECTION:-Host=localhost;Port=15432;Database=OrdersDb;Username=Jerry;Password=$POSTGRES_SUPERUSER_PASSWORD}"

IMAGE="catalog-api:s2"
APP_VERSION="v2-s2"
LOAD_DURATION="185s"
REFERENCE_WAIT=30
REPEATS=5
STRATEGIES=(recreate rolling bluegreen canary)

OUT_DIR="k6/pilot-runs/s2-batch-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "$OUT_DIR"
LOG="$OUT_DIR/batch.log"

log() { echo "$(date -u +%FT%TZ) $*" | tee -a "$LOG"; }

log "== Start davky: ${REPEATS} opakovani x ${#STRATEGIES[@]} strategie = $((REPEATS * ${#STRATEGIES[@]})) behu =="

run_no=0
for rep in $(seq 1 "$REPEATS"); do
  for strategy in "${STRATEGIES[@]}"; do
    run_no=$((run_no + 1))
    run_dir="$OUT_DIR/run-${run_no}-${strategy}"
    mkdir -p "$run_dir"
    log "---- Beh $run_no/$((REPEATS * ${#STRATEGIES[@]})): strategie=$strategy (opakovani $rep) ----"

    if ! bash scripts/reset-environment.sh --strategy "$strategy" > "$run_dir/reset.log" 2>&1; then
      log "CHYBA: reset-environment.sh selhal pro beh $run_no ($strategy) - preskakuji, viz $run_dir/reset.log"
      continue
    fi

    if ! bash scripts/run-pilot-scenario.sh \
        --strategy "$strategy" \
        --image "$IMAGE" \
        --app-version "$APP_VERSION" \
        --load-duration "$LOAD_DURATION" \
        --reference-wait "$REFERENCE_WAIT" > "$run_dir/scenario.log" 2>&1; then
      log "VAROVANI: run-pilot-scenario.sh skoncil s chybou pro beh $run_no ($strategy) - zkousim presto spocitat metriky, viz $run_dir/scenario.log"
    fi

    cp k6/summary.txt "$run_dir/summary.txt" 2>/dev/null || true
    cp k6/confirmed-writes.ndjson "$run_dir/confirmed-writes.ndjson" 2>/dev/null || true
    cp k6/run-metadata.json "$run_dir/run-metadata.json" 2>/dev/null || true
    cp k6/raw-metrics.json "$run_dir/raw-metrics.json" 2>/dev/null || true

    if ! dotnet run --project tools/IntegrityCheck -- k6/confirmed-writes.ndjson \
        --run-metadata k6/run-metadata.json \
        --summary-csv k6/pilot-runs/s2-integrity-summary.csv > "$run_dir/integrity.log" 2>&1; then
      log "VAROVANI: IntegrityCheck selhal pro beh $run_no ($strategy), viz $run_dir/integrity.log"
    fi

    if ! dotnet run --project tools/MetricsCompute -- \
        --run-metadata k6/run-metadata.json \
        --k6-raw k6/raw-metrics.json \
        --node-cpu-cores 2 \
        --export-dir "k6/pilot-runs/s2-${strategy}-${rep}-timeline" \
        --summary-csv k6/pilot-runs/s2-summary.csv > "$run_dir/metrics.log" 2>&1; then
      log "CHYBA: MetricsCompute selhal pro beh $run_no ($strategy), viz $run_dir/metrics.log"
    else
      log "OK: beh $run_no ($strategy) hotovy, metriky pripsany do k6/pilot-runs/s2-summary.csv"
    fi
  done
done

log "== Davka hotova. Vysledky: k6/pilot-runs/s2-summary.csv, podrobnosti kazdeho behu v $OUT_DIR =="
