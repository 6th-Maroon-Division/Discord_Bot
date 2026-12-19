#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
dotnet restore SixMd.Bot.sln --locked-mode
dotnet build SixMd.Bot.sln --no-restore -c Release -m:1
dotnet run --project tests/SixMd.Bot.Tests --no-build -c Release
python3 -W ignore::DeprecationWarning tools/check_contracts.py
