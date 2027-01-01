#!/bin/sh
set -eu
root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
out=${1:-"$root/RoundReplayCli/bin/linux-x64"}
mkdir -p "$out"
out=$(CDPATH= cd -- "$out" && pwd)
docker run --rm --platform linux/amd64 -v "$root:/source:ro" -v "$out:/output" mcr.microsoft.com/dotnet/sdk:10.0.405-noble sh -eu -c '
  apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev
  mkdir -p /work/RoundReplayCli /work/ValorantApp/Valorant/Helpers /work/ValorantApp/Valorant/Enums /work/ValorantApp/HenrikJson /work/ValorantAppTests
  cp /source/RoundReplayCli/*.cs /source/RoundReplayCli/*.csproj /work/RoundReplayCli/
  cp /source/ValorantApp/Valorant/Helpers/RoundRules.cs /work/ValorantApp/Valorant/Helpers/
  cp /source/ValorantApp/Valorant/Enums/ModesEnum.cs /work/ValorantApp/Valorant/Enums/
  cp /source/ValorantApp/HenrikJson/MatchRoundsJson.cs /source/ValorantApp/HenrikJson/MatchPlayerJson.cs /work/ValorantApp/HenrikJson/
  cp /source/ValorantAppTests/RoundReplayContract.cs /work/ValorantAppTests/
  dotnet publish /work/RoundReplayCli -c Release -r linux-x64 --self-contained false -o /output/release
  dotnet publish /work/RoundReplayCli -c Release -r linux-x64 -p:PublishAot=true -o /output/aot
'
