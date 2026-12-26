#!/usr/bin/env bash
set -euo pipefail

# Runs QuackProfileTests, including the live client/server tests, against the published Quack extension.
# Both target frameworks run by default, one after the other because the tests share one port.
# Set DUCKDB_QUACK_EXTENSION_PATH to test another build, and DUCKDB_QUACK_TEST_PORT to change the port.

ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TEST_PROJECT="$ROOT_DIR/test/DuckDB.EFCoreProvider.FunctionalTests/DuckDB.EFCoreProvider.FunctionalTests.csproj"

framework_args=()
if [[ -n "${DUCKDB_TEST_FRAMEWORK:-}" ]]; then
    case "$DUCKDB_TEST_FRAMEWORK" in
        net10.0|net11.0) framework_args=(--framework "$DUCKDB_TEST_FRAMEWORK") ;;
        *) echo "Unsupported DUCKDB_TEST_FRAMEWORK: $DUCKDB_TEST_FRAMEWORK" >&2; exit 2 ;;
    esac
fi

cd "$ROOT_DIR"

if [[ -z "${DUCKDB_QUACK_EXTENSION_PATH:-}" ]]; then
    extension_directory="$(mktemp -d)"
    trap 'rm -rf "$extension_directory"' EXIT
    DUCKDB_QUACK_EXTENSION_PATH="$(dotnet run scripts/install-quack-extension.cs -- "$extension_directory")"
fi
if [[ ! -f "$DUCKDB_QUACK_EXTENSION_PATH" ]]; then
    echo "Quack extension not found: $DUCKDB_QUACK_EXTENSION_PATH" >&2
    exit 1
fi
export DUCKDB_QUACK_EXTENSION_PATH

# Without TreatNoTestsAsError, renaming the test class would leave this suite green with nothing run.
dotnet test "$TEST_PROJECT" "${framework_args[@]+"${framework_args[@]}"}" \
    --filter "FullyQualifiedName~.QuackProfileTests." \
    "$@" \
    -- RunConfiguration.TreatNoTestsAsError=true
