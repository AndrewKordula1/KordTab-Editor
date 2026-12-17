#!/usr/bin/env bash
set -e
cd "$(dirname "$0")"

if ! command -v dotnet >/dev/null 2>&1; then
  echo "dotnet not found. Install the .NET 10 SDK first:"
  echo "  Arch: sudo pacman -S dotnet-sdk"
  echo "  Or: https://dotnet.microsoft.com/download"
  exit 1
fi

dotnet publish -c Release -r linux-x64 --self-contained -f net10.0 -o bin/linux-x64
echo
echo "Done. Run bin/linux-x64/KordTab"
