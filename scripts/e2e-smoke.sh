#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
./scripts/build-fixtures.sh
./scripts/build.sh
dotnet test engine/dnSpyMac.Engine.Tests -c Debug --filter "FullyQualifiedName~EmbeddedEngineTests"
echo "e2e smoke: PASS"
