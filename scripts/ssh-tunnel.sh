#!/usr/bin/env bash
# Sebe-obnovujici SSH tunel na Azure VM (port 6443 -> k3s API server).
# Dnes v noci dvakrát spadl obyčejný "ssh -L ..." bez obnovy - tenhle skript
# ho po pádu sám restartuje, aby prezil cely noc bez dohledu.
#
# Pouziti: scripts/ssh-tunnel.sh <cesta-k-pem> <uzivatel@ip>
# Spustit v samostatném okně Git Bash a nechat běžet (před port-forward.sh).
set -uo pipefail

PEM="${1:?Zadej cestu k PEM souboru jako 1. argument}"
HOST="${2:?Zadej uzivatel@ip jako 2. argument}"

echo "SSH tunel na $HOST (6443) - Ctrl+C pro ukonceni"
while true; do
  ssh -i "$PEM" \
    -o ServerAliveInterval=10 \
    -o ServerAliveCountMax=3 \
    -o ExitOnForwardFailure=yes \
    -N -L 6443:localhost:6443 "$HOST" || true
  echo "$(date -u +%FT%TZ) [ssh-tunnel] spojeni spadlo, zkousim znovu za 3s..."
  sleep 3
done
