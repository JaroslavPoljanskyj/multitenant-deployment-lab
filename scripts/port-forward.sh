#!/usr/bin/env bash
# Přesměruje na localhost potřebné služby z clusteru:
# - 15432 -> Postgres (dotnet ef, reset-environment.sh)
# - 9090  -> Prometheus (MetricsCompute, detection-rule.sh, diagnostika)
# - 5100  -> Traefik (BASE_URL pro k6, smoke testy)
#
# Všechny tři se samy restartují, když spadnou (např. při restartu podu po změně
# manifestu). Spustit v samostatném okně Git Bash a nechat běžet.
set -euo pipefail

forward_loop() {
  local name="$1" ns="$2" target="$3" ports="$4"
  while true; do
    kubectl -n "$ns" port-forward "$target" "$ports" || true
    echo "$(date -u +%FT%TZ) [$name] spojeni spadlo, zkousim znovu za 1s..."
    sleep 1
  done
}

echo "Port-forward: Postgres (15432), Prometheus (9090), Traefik (5100) - Ctrl+C pro ukonceni"
forward_loop "postgres" "default" "svc/postgres" "15432:5432" &
forward_loop "prometheus" "default" "svc/prometheus" "9090:9090" &
forward_loop "traefik" "kube-system" "svc/traefik" "5100:80" &
wait
