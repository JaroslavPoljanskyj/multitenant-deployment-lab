#!/usr/bin/env python3
"""Ilustracni graf jednoho pilotniho/merenecho behu - ne vysledkovy graf do kapitoly
Vysledky (ten potrebuje median a rozsah z vice opakovani, viz CLAUDE.md). Tohle jen
vizualizuje jeden konkretni beh: provoz podle verze, chybovost zateze a naroky na
prostredky v case, se znackami okamziku z pravidla detekce/obnovy.

Vstup: slozka vytvorena pomoci `MetricsCompute --export-dir <slozka>` (timeline.csv + summary.json).

Pouziti:
    python scripts/plot-run-timeline.py <export-slozka> [--out <soubor.png>]
"""
import argparse
import json
from datetime import datetime
from pathlib import Path

import matplotlib.pyplot as plt
import pandas as pd


def parse_time(value: str | None) -> datetime | None:
    if not value:
        return None
    return datetime.fromisoformat(value)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("export_dir", type=Path)
    parser.add_argument("--out", type=Path, default=None)
    args = parser.parse_args()

    summary = json.loads((args.export_dir / "summary.json").read_text(encoding="utf-8"))
    df = pd.read_csv(args.export_dir / "timeline.csv", parse_dates=["time"])

    original_version = summary["originalVersion"]
    new_version = summary["newVersion"]
    original_col = f"{original_version}_req_per_s"
    new_col = f"{new_version}_req_per_s"

    markers = {
        "referenceStart": ("referencni usek", "gray"),
        "deployStart": ("start nasazeni", "tab:blue"),
        "newVersionFirstTraffic": ("nova verze - prvni provoz", "tab:cyan"),
        "deployEnd": ("nova verze preb. provoz", "tab:green"),
        "firstFaultTime": ("prvni selhani", "tab:red"),
        "originalRestored": ("navrat dokoncen", "tab:purple"),
    }

    fig, axes = plt.subplots(3, 1, sharex=True, figsize=(11, 8))

    axes[0].plot(df["time"], df[original_col], label=f"verze {original_version}", color="tab:blue")
    axes[0].plot(df["time"], df[new_col], label=f"verze {new_version}", color="tab:orange")
    axes[0].set_ylabel("požadavky/s")
    axes[0].set_title(f"{summary['strategy']}: provoz podle verze katalogu")
    axes[0].legend(loc="upper right")

    axes[1].bar(df["time"], df["k6_failure_ratio"] * 100, width=1 / 8640, color="tab:red", label="podíl neúspěšných (k6)")
    axes[1].axhline(summary["threshold"] * 100, color="black", linestyle="--", linewidth=1, label=f"práh {summary['threshold'] * 100:.0f} %")
    axes[1].set_ylabel("neúspěšné [%]")
    axes[1].set_title("chybovost zátěže (k6, 10s okna)")
    axes[1].legend(loc="upper right")

    ax_cpu = axes[2]
    ax_cpu.plot(df["time"], df["cpu_cores"], color="tab:green", label="CPU [jádra]")
    ax_cpu.set_ylabel("CPU [jádra]")
    ax_ram = ax_cpu.twinx()
    ax_ram.plot(df["time"], df["ram_mb"], color="tab:brown", label="RAM [MB]")
    ax_ram.set_ylabel("RAM [MB]")
    ax_cpu.set_title("nároky na prostředky (součet přes pody)")
    lines1, labels1 = ax_cpu.get_legend_handles_labels()
    lines2, labels2 = ax_ram.get_legend_handles_labels()
    ax_cpu.legend(lines1 + lines2, labels1 + labels2, loc="upper right")

    for ax in axes:
        for key, (label, color) in markers.items():
            t = parse_time(summary.get(key))
            if t is None:
                continue
            ax.axvline(t, color=color, linestyle=":", linewidth=1.5)

    # popisky svislych znacek jen jednou, nad prvnim grafem - znacky blizko sebe v case
    # se odsazuji pod sebe, aby se text nepropisoval pres sebe
    present_markers = sorted(
        ((key, parse_time(summary.get(key))) for key in markers if parse_time(summary.get(key)) is not None),
        key=lambda item: item[1],
    )
    total_seconds = (df["time"].max() - df["time"].min()).total_seconds()
    close_threshold = total_seconds * 0.03
    stack_level = 0
    prev_time = None
    for key, t in present_markers:
        label, color = markers[key]
        if prev_time is not None and (t - prev_time).total_seconds() < close_threshold:
            stack_level += 1
        else:
            stack_level = 0
        prev_time = t
        axes[0].annotate(label, xy=(t, axes[0].get_ylim()[1]), xytext=(2 + stack_level * 16, -10 - stack_level * 18),
                          textcoords="offset points", rotation=90, fontsize=7, color=color, va="top")

    fig.autofmt_xdate()
    fig.tight_layout()

    out_path = args.out or (args.export_dir / "timeline.png")
    fig.savefig(out_path, dpi=150)
    print(f"Graf ulozen do: {out_path}")


if __name__ == "__main__":
    main()
