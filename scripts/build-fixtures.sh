#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet build fixtures/SampleLib/SampleLib.csproj -c Release
echo "fixture → fixtures/SampleLib/bin/Release/net10.0/SampleLib.dll"
dotnet build fixtures/CoreDebuggee/CoreDebuggee.csproj -c Release
echo "fixture → fixtures/CoreDebuggee/bin/Release/net10.0/CoreDebuggee.dll"
