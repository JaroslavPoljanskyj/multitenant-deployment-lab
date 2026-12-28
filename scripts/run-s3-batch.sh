#!/usr/bin/env bash
# Davkovy beh S3 (muj navrh, pomocny skript - neni to jeden z povinnych skriptu
# z prace). Projede 12 behu (3 opakovani x 4 strategie, strategie se stridaji po
# kazdem behu dle osnova.md), kazdy beh: reset prostredi -> migrace schematu ve
# spravnem okamziku pro danou strategii (--migrate-cmd) -> pilotni scenar bez
# pravidla detekce (--skip-detection, v S3 se nepouziva) -> IntegrityCheck s
# --catalog-price-column UnitPrice -> MetricsCompute (vcetne --export-dir pro
# kazdy beh a spolecneho souhrnneho CSV).
#
# Jedno selhani beh neukonci cely skript - zaloguje se a pokracuje se dalsim
# behem, aby jedna technicka chyba nezabila celou davku.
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
MIGRATE_CMD="dotnet ef database update 20261214182719_RenamePriceToUnitPrice --no-build --project ../mdl-s3-migration/src/Catalog.Api --startup-project ../mdl-s3-migration/src/Catalog.Api --connection \"Host=localhost;Port=15432;Database=CatalogDb;Username=Jerry;Password=$POSTGRES_SUPERUSER_PASSWORD\""

IMAGE="catalog-api:s3"
APP_VERSION="v2-s3"
LOAD_DURATION="240s"
REFERENCE_WAIT=30
# Prvni opakovani (rep=1) uz existuje pro vsechny 4 strategie z rucniho overeni
# se stejnou (opravenou) konfiguraci readinessProbe - viz k6/pilot-runs/s3-summary.csv
# a slozky k6/pilot-runs/s3-<strategie>-1-timeline. Zacina se proto od rep=2, aby
# se nepsalo pres existujici "-1-" slozky (presne ta chyba kolize nazvu z 24.12.,
# viz osnova "Souběh při zpětném doplňování dat").
REP_START=1
REP_END=3
STRATEGIES=(recreate rolling bluegreen canary)

OUT_DIR="k6/pilot-runs/s3-batch-$(date -u +%Y%m%dT%H%M%SZ)"
mkdir -p "$OUT_DIR"
LOG="$OUT_DIR/batch.log"

log() { echo "$(date -u +%FT%TZ) $*" | tee -a "$LOG"; }

log "== Start davky: opakovani ${REP_START}-${REP_END} x ${#STRATEGIES[@]} strategie = $(( (REP_END - REP_START + 1) * ${#STRATEGIES[@]})) behu =="

run_no=0
for rep in $(seq "$REP_START" "$REP_END"); do
  for strategy in "${STRATEGIES[@]}"; do
    run_no=$((run_no + 1))
    run_dir="$OUT_DIR/run-${run_no}-${strategy}"
    mkdir -p "$run_dir"
    log "---- Beh $run_no/$(( (REP_END - REP_START + 1) * ${#STRATEGIES[@]} )): strategie=$strategy (opakovani $rep) ----"

    if ! bash scripts/reset-environment.sh --strategy "$strategy" > "$run_dir/reset.log" 2>&1; then
      log "CHYBA: reset-environment.sh selhal pro beh $run_no ($strategy) - preskakuji, viz $run_dir/reset.log"
      continue
    fi

    SCENARIO_ARGS=(--strategy "$strategy" --image "$IMAGE" --app-version "$APP_VERSION"
      --load-duration "$LOAD_DURATION" --reference-wait "$REFERENCE_WAIT"
      --skip-detection --migrate-cmd "$MIGRATE_CMD")
    if [[ "$strategy" == "canary" ]]; then
      SCENARIO_ARGS+=(--manifest-override k8s/catalog-api-canary-s3.yaml)
    fi

    if ! bash scripts/run-pilot-scenario.sh "${SCENARIO_ARGS[@]}" > "$run_dir/scenario.log" 2>&1; then
      log "VAROVANI: run-pilot-scenario.sh skoncil s chybou pro beh $run_no ($strategy) - zkousim presto spocitat metriky, viz $run_dir/scenario.log"
    fi

    cp k6/summary.txt "$run_dir/summary.txt" 2>/dev/null || true
    cp k6/confirmed-writes.ndjson "$run_dir/confirmed-writes.ndjson" 2>/dev/null || true
    cp k6/run-metadata.json "$run_dir/run-metadata.json" 2>/dev/null || true
    cp k6/raw-metrics.json "$run_dir/raw-metrics.json" 2>/dev/null || true

    if ! dotnet run --project tools/IntegrityCheck -- k6/confirmed-writes.ndjson \
        --run-metadata k6/run-metadata.json --catalog-price-column UnitPrice \
        --summary-csv k6/pilot-runs/s3-integrity-summary.csv > "$run_dir/integrity.log" 2>&1; then
      log "VAROVANI: IntegrityCheck selhal pro beh $run_no ($strategy), viz $run_dir/integrity.log"
    fi

    if ! dotnet run --project tools/MetricsCompute -- \
        --run-metadata k6/run-metadata.json \
        --k6-raw k6/raw-metrics.json \
        --node-cpu-cores 2 \
        --export-dir "k6/pilot-runs/s3-${strategy}-${rep}-timeline" \
        --summary-csv k6/pilot-runs/s3-summary.csv > "$run_dir/metrics.log" 2>&1; then
      log "CHYBA: MetricsCompute selhal pro beh $run_no ($strategy), viz $run_dir/metrics.log"
    else
      log "OK: beh $run_no ($strategy) hotovy, metriky pripsany do k6/pilot-runs/s3-summary.csv"
    fi
  done
done

log "== Davka hotova. Vysledky: k6/pilot-runs/s3-summary.csv, k6/pilot-runs/s3-integrity-summary.csv, podrobnosti kazdeho behu v $OUT_DIR =="
