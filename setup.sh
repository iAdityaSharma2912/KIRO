#!/bin/sh
set -eu
if [ "$#" -ne 0 ]; then
    printf '%s\n' 'Usage: sh ./setup.sh' >&2
    exit 2
fi
root=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
dotnet publish "$root/agent/PhoneBox.Agent/PhoneBox.Agent.csproj" -c Release -f net10.0 -o "$root/artifacts/desktop"
printf '%s\n' "Nivora desktop agent: $root/artifacts/desktop/NivoraAgent"
