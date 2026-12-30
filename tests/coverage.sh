#!/bin/bash
# Runs one test project and measures how much of our code it runs:  tests/coverage.sh PROJECT
# Prints "Coverage: 63.4%" (the pipeline shows it) and writes coverage.xml (Cobertura, for the merge request). Microsoft's collector comes
# with Microsoft.NET.Test.Sdk and needs libxml2 on Linux.
set -euo pipefail
cd "$(dirname "$0")/.."
if command -v apt-get >/dev/null; then (apt-get update -qq && apt-get install -y -qq libxml2) >/dev/null; fi
out=$(mktemp -d)
dotnet test "$1" --nologo --settings tests/coverage.runsettings --collect "Code Coverage;Format=cobertura" --results-directory "$out"
report=$(find "$out" -name '*.cobertura.xml' -print -quit)
[ -n "$report" ] || { echo "No coverage report was written."; exit 0; }
sed "s|filename=\"$PWD/|filename=\"|g" "$report" > coverage.xml
awk 'match($0, /<coverage [^>]*line-rate="[^"]*"/) { s = substr($0, RSTART, RLENGTH); sub(/.*line-rate="/, "", s); sub(/".*/, "", s); printf "Coverage: %.1f%%\n", s * 100; exit }' coverage.xml
