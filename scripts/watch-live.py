#!/usr/bin/env python3
"""Pomocny skript pro zivy textovy pohled na pilot/mereny beh (muj navrh, neni to jeden
z povinnych skriptu z prace, nema vliv na mereni - jen pohodlne sledovani v terminalu).

Prometheus (v3 UI) nema auto-refresh graf, tak misto rucniho klikani na Execute tenhle
skript kazdych pár vterin znovu zepta na stejne dotazy, co pouziva scripts/detection-rule.sh
a tools/MetricsCompute, a prepise terminal aktualnimi cisly.

Pouziti:
    python scripts/watch-live.py [--prometheus-url http://localhost:9090] [--interval 2]
Konec: Ctrl+C.
"""
import argparse
import os
import time
import urllib.parse
import urllib.request
import json


def query(prometheus_url: str, promql: str) -> list[dict]:
    url = f"{prometheus_url}/api/v1/query?{urllib.parse.urlencode({'query': promql})}"
    with urllib.request.urlopen(url, timeout=5) as response:
        data = json.load(response)
    return data["data"]["result"]


def by_version(results: list[dict]) -> dict[str, float]:
    return {r["metric"].get("version", "?"): float(r["value"][1]) for r in results}


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--prometheus-url", default="http://localhost:9090")
    parser.add_argument("--interval", type=float, default=2.0)
    args = parser.parse_args()

    while True:
        try:
            traffic = by_version(query(args.prometheus_url, 'sum(rate(http_requests_total{app="catalog-api"}[10s])) by (version)'))
            errors = by_version(query(args.prometheus_url, 'sum(rate(http_requests_total{app="catalog-api", status_code=~"5.."}[10s])) by (version)'))
            orders_error_ratio = query(args.prometheus_url,
                'sum(rate(http_requests_total{app="orders-api", status_code=~"5.."}[30s])) / sum(rate(http_requests_total{app="orders-api"}[30s]))')
            cpu = query(args.prometheus_url, 'sum(rate(process_cpu_seconds_total{app=~"catalog-api|orders-api"}[1m]))')
            ram = query(args.prometheus_url, 'sum(system_runtime_dotnet_process_memory_working_set{app=~"catalog-api|orders-api"})')
        except Exception as exc:  # Prometheus docasne nedostupny, zkusit znovu po intervalu
            os.system("cls" if os.name == "nt" else "clear")
            print(f"Chyba pri dotazu na Prometheus: {exc}")
            time.sleep(args.interval)
            continue

        os.system("cls" if os.name == "nt" else "clear")
        print(f"Zivy pohled na provoz catalog-api (aktualizace kazdych {args.interval:.0f} s, Ctrl+C = konec)")
        print()
        print("Provoz podle verze [pozadavky/s]:")
        for version, rate in sorted(traffic.items()):
            error_rate = errors.get(version, 0.0)
            ratio = (error_rate / rate * 100) if rate > 0.0001 else 0.0
            print(f"  {version:10s} celkem={rate:7.2f}  5xx={error_rate:6.2f}  chybovost={ratio:5.1f} %")
        if not traffic:
            print("  (zadny provoz)")
        print()
        if orders_error_ratio:
            ratio = float(orders_error_ratio[0]["value"][1]) * 100
            print(f"Chybovost orders-api (30s okno, stejne jako pravidlo detekce): {ratio:.2f} %")
        print()
        if cpu:
            print(f"CPU (soucet pres pody catalog-api+orders-api): {float(cpu[0]['value'][1]):.3f} jader")
        if ram:
            print(f"RAM (soucet pres pody catalog-api+orders-api): {float(ram[0]['value'][1]) / 1024 / 1024:.1f} MB")

        time.sleep(args.interval)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        pass
