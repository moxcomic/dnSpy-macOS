#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
rm -rf engine/publish
dotnet publish engine/dnSpyMac.Engine/dnSpyMac.Engine.csproj \
  -c Release -r osx-arm64 --self-contained true \
  -p:PublishSingleFile=false \
  -o engine/publish
echo "engine published → engine/publish/dnSpyMac.Engine"
