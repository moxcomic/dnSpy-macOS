#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet build fixtures/SampleLib/SampleLib.csproj -c Release
echo "fixture → fixtures/SampleLib/bin/Release/net10.0/SampleLib.dll"
# Debug (unoptimized) so the debuggee's sequence points/locals are reliable for the CoreCLR DAP spike
# (Release could inline Work() or elide line 5, making the breakpoint flake).
dotnet build fixtures/CoreDebuggee/CoreDebuggee.csproj -c Debug
echo "fixture → fixtures/CoreDebuggee/bin/Debug/net10.0/CoreDebuggee.dll"
