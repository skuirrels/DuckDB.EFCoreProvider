#!/usr/bin/env python3
"""Checks and summarises the raw output of bench-blood-provider.sh.

  bench-blood-provider-report.py check <raw-dir>             fail unless every lane read and wrote the same data
  bench-blood-provider-report.py report <raw-dir> <out-dir>  write samples.csv, processes.csv and summary.csv
"""
import collections
import csv
import pathlib
import re
import statistics
import sys

LANES = ["ef", "blood", "ef-shipped", "ef-nc"]
WORKLOADS = ["idle", "bulk_insert", "bulk_insert_with_build", "save_insert", "save_insert_batched", "save_update",
             "save_update_batched", "read", "filtered_read", "point_lookup", "upsert", "group_by", "cold"]


def lines(path, kind):
    return [line.split(",")[1:] for line in path.read_text().splitlines() if line.startswith(kind + ",")]


def check(raw):
    engines = {lane: lines(raw / f"{lane}.check.0.out", "engine")[0] for lane in LANES[:3]}
    for lane, (version, threads) in engines.items():
        print(f"{lane}: DuckDB {version}, {threads} thread(s)")
    if engines["ef"] != engines["blood"]:
        sys.exit("error: the providers did not use the same DuckDB version and thread count.")

    # Blood prints whole doubles as "1.0" and .NET as "1".
    results = {lane: [(name, re.sub(r"\.0(?=/)", "", value)) for name, value in lines(raw / f"{lane}.check.0.out", "check")]
               for lane in LANES[:3]}
    if not results["ef"] or any(result != results["ef"] for result in results.values()):
        sys.exit(f"error: the data differs between lanes: {results}")
    print(f"All {len(results['ef'])} data checks match.")


def report(raw, out):
    samples, processes = [], []
    for path in sorted(raw.glob("*.time")):
        lane, workload, launch = path.stem.split(".")
        if workload == "check":
            continue
        text = path.read_text()
        peak = int(re.search(r"(\d+)\s+maximum resident set size", text)[1])
        processes.append((lane, workload, int(launch), peak))
        for index, (_, ns, result, allocated) in enumerate(lines(path.with_suffix(".out"), "sample")):
            samples.append((lane, workload, int(launch), index, int(ns), int(result), allocated))

    times, allocations, results, peaks = (collections.defaultdict(list) for _ in range(4))
    for lane, workload, _, _, ns, result, allocated in samples:
        times[workload, lane].append(ns / 1e6)
        results[workload].append(result)
        if allocated:
            allocations[workload, lane].append(int(allocated) / 2**20)
    for lane, workload, _, peak in processes:
        peaks[workload, lane].append(peak / 2**20)
    for workload, values in results.items():
        if len(set(values)) != 1:
            sys.exit(f"error: lanes returned different results for {workload}: {set(values)}")

    def median(values, digits):
        return f"{statistics.median(values):.{digits}f}" if values else ""

    summary = []
    for workload in WORKLOADS:
        for lane in LANES:
            if peaks[workload, lane]:
                t = times[workload, lane]
                summary.append((workload, lane, len(t), median(t, 3), f"{min(t):.3f}" if t else "", f"{max(t):.3f}" if t else "",
                                median(allocations[workload, lane], 4), median(peaks[workload, lane], 1)))

    tables = {
        "samples.csv": (("lane", "workload", "launch", "sample", "ns_per_op", "result", "allocated_bytes_per_op"),
                        sorted(samples)),
        "processes.csv": (("lane", "workload", "launch", "peak_rss_bytes"), sorted(processes)),
        "summary.csv": (("workload", "lane", "samples", "median_ms", "min_ms", "max_ms", "median_allocated_mib",
                         "median_peak_rss_mib"), summary),
    }
    for name, (header, rows) in tables.items():
        with open(out / name, "w", newline="") as file:
            writer = csv.writer(file, lineterminator="\n")
            writer.writerow(header)
            writer.writerows(rows)
    print((out / "summary.csv").read_text())


if __name__ == "__main__":
    if len(sys.argv) == 3 and sys.argv[1] == "check":
        check(pathlib.Path(sys.argv[2]))
    elif len(sys.argv) == 4 and sys.argv[1] == "report":
        report(pathlib.Path(sys.argv[2]), pathlib.Path(sys.argv[3]))
    else:
        sys.exit(__doc__)
