#!/usr/bin/env bash
set -euo pipefail

# Compare this provider with DuckDB.BloodProvider (https://github.com/skuirrels/DuckDB.BloodProvider): time, bytes
# allocated and peak process memory. Both use the same installed DuckDB 2.x library. The EF Core provider also runs on
# the DuckDB version that its package ships. Results and method: docs/BLOOD-PROVIDER-BENCHMARK.md.
#
#   scripts/bench-blood-provider.sh check               # only compare the data that both providers read and write
#   scripts/bench-blood-provider.sh run <output-dir>    # check, then measure; takes about 13 minutes
#
# macOS only: it relies on '/usr/bin/time -l' and on Homebrew's libduckdb, which BloodProvider links. Requires the .NET
# SDK, git, python3, 'brew install duckdb', and blood 0.0.28 or later on PATH or in ~/.blood/bin.
#
# Everything is built in a temporary directory, which is removed at the end. Workloads run one at a time, each in its
# own process, because parallel runs would distort each other. Close other busy applications first.
#
# Tunables (env): BENCH_ROUNDS (3), BENCH_FRAMEWORK (net11.0), BLOOD_PROVIDER_COMMIT, BLOOD_PROVIDER_URL.

MODE="${1:-}"
OUT="${2:-}"
ROUNDS="${BENCH_ROUNDS:-3}"
FRAMEWORK="${BENCH_FRAMEWORK:-net11.0}"
BLOOD_URL="${BLOOD_PROVIDER_URL:-https://github.com/skuirrels/DuckDB.BloodProvider.git}"
BLOOD_COMMIT="${BLOOD_PROVIDER_COMMIT:-bd4f81b630dfe63092868132fe52371c367845bb}"
REPO="$(cd "$(dirname "$0")/.." && pwd)"
PROJECT="$REPO/test/DuckDB.EFCoreProvider.ProviderComparison"
export PATH="$PATH:$HOME/.blood/bin"

case "$MODE" in
  check) ;;
  run) [ -n "$OUT" ] || { echo "error: 'run' needs an output directory." >&2; exit 2; } ;;
  *) echo "Usage: $0 check | run <output-dir>" >&2; exit 2 ;;
esac
[ "$(uname)" = Darwin ] || { echo "error: this script supports macOS only." >&2; exit 1; }
for tool in dotnet git python3 brew blood; do
  command -v "$tool" >/dev/null 2>&1 || { echo "error: '$tool' is required." >&2; exit 1; }
done
LIBDUCKDB="$(brew --prefix duckdb)/lib/libduckdb.dylib"
[ -f "$LIBDUCKDB" ] || { echo "error: $LIBDUCKDB not found; run 'brew install duckdb'." >&2; exit 1; }

WORK="$(mktemp -d "${TMPDIR:-/tmp}/bench-blood.XXXXXX")"
trap 'rm -rf "$WORK"' EXIT
mkdir -p "$WORK/data" "$WORK/raw"

echo "Building the EF Core harness ($FRAMEWORK)..."
dotnet build "$PROJECT" -c Release -f "$FRAMEWORK" -v q --nologo
cp -R "$PROJECT/bin/Release/$FRAMEWORK" "$WORK/ef-shipped"
cp -R "$WORK/ef-shipped" "$WORK/ef"
cp -f -L "$LIBDUCKDB" "$WORK/ef/runtimes/osx/native/libduckdb.dylib"

echo "Building the Blood harness (BloodProvider $BLOOD_COMMIT)..."
git init -q "$WORK/blood"
git -C "$WORK/blood" fetch -q --depth 1 "$BLOOD_URL" "$BLOOD_COMMIT"
git -C "$WORK/blood" checkout -q FETCH_HEAD
cp -R "$PROJECT/blood" "$WORK/blood/tools/provider_comparison"
(cd "$WORK/blood" && blood build provider_comparison.main -o "$WORK/blood-harness")

# ef-nc is the EF Core harness with concurrent garbage collection off.
harness() {
  case "$1" in
    ef | ef-nc) echo "$WORK/ef/DuckDB.EFCoreProvider.ProviderComparison" ;;
    ef-shipped) echo "$WORK/ef-shipped/DuckDB.EFCoreProvider.ProviderComparison" ;;
    blood) echo "$WORK/blood-harness" ;;
  esac
}

# measure <lane> <workload> <round> <warm-up seconds>
measure() {
  local concurrent=1
  [ "$1" = ef-nc ] && concurrent=0
  rm -f "$WORK"/data/ef.db* "$WORK"/data/blood.db*
  DOTNET_gcConcurrent=$concurrent /usr/bin/time -l "$(harness "$1")" "$WORK/data" "$2" "$4" \
    > "$WORK/raw/$1.$2.$3.out" 2> "$WORK/raw/$1.$2.$3.time" \
    || { cat "$WORK/raw/$1.$2.$3.time" >&2; echo "error: $1 failed on $2." >&2; exit 1; }
}

for lane in ef ef-shipped blood; do measure "$lane" check 0 0; done
python3 "$REPO/scripts/bench-blood-provider-report.py" check "$WORK/raw"
[ "$MODE" = run ] || exit 0

orders=("ef blood ef-shipped ef-nc" "blood ef-shipped ef-nc ef" "ef-nc ef-shipped ef blood")
workloads="idle bulk_insert bulk_insert_with_build save_insert save_insert_batched save_update save_update_batched
  read filtered_read point_lookup upsert group_by"
for ((round = 0; round < ROUNDS; round++)); do
  echo "Round $((round + 1)) of $ROUNDS, load$(uptime | sed 's/.*averages*://')"
  for workload in $workloads; do
    # In a fresh process, .NET took far longer to reach steady timings on batched saves than on the rest.
    case "$workload" in *_batched) warmup=12 ;; *) warmup=3 ;; esac
    for lane in ${orders[$((round % 3))]}; do
      if [ "$lane" = ef-nc ]; then
        case "$workload" in read | filtered_read | bulk_insert_with_build) ;; *) continue ;; esac
      fi
      measure "$lane" "$workload" "$round" "$warmup"
    done
  done
done

echo "Cold starts..."
"$(harness ef-shipped)" "$WORK/data" seed
for lane in ef blood ef-shipped; do mkdir "$WORK/data/$lane" && cp "$WORK/data/cold.db" "$WORK/data/$lane/"; done
for ((launch = 0; launch < 20; launch++)); do
  for lane in ef blood ef-shipped; do
    python3 - "$(harness "$lane")" "$WORK/data/$lane" "$WORK/raw/$lane.cold.$launch" <<'PY'
import subprocess, sys, time
with open(sys.argv[3] + ".time", "w") as err:
    started = time.perf_counter_ns()
    subprocess.run(["/usr/bin/time", "-l", sys.argv[1], sys.argv[2], "cold"], check=True, stdout=subprocess.DEVNULL, stderr=err)
    elapsed = time.perf_counter_ns() - started
with open(sys.argv[3] + ".out", "w") as out:
    out.write(f"sample,cold,{elapsed},1,\n")
PY
  done
done

mkdir -p "$OUT"
python3 "$REPO/scripts/bench-blood-provider-report.py" report "$WORK/raw" "$OUT"
