#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
dotnet publish "$root/agent/PhoneBox.Agent/PhoneBox.Agent.csproj" -c Release -f net10.0 -o "$root/artifacts/desktop"
printf '%s\n' "Nivora desktop agent: $root/artifacts/desktop/PhoneBoxAgent"
