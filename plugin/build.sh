#!/bin/sh
# Builds the plugin with the .NET SDK in docker (nothing to install) → plugin/dist/Wrapped/
cd "$(dirname "$0")" && mkdir -p dist/Wrapped "$HOME/.cache/wrapped-nuget" && rm -rf dist/Wrapped/*
docker run --rm -u "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_TELEMETRY_OPTOUT=1 -e NUGET_PACKAGES=/nuget -v "$HOME/.cache/wrapped-nuget:/nuget" -v "$PWD/..:/src" -w /src/plugin \
  mcr.microsoft.com/dotnet/sdk:10.0 dotnet build Jellyfin.Plugin.Wrapped -c Release -v q --nologo -o /tmp/o -p:PublishDir=/src/plugin/dist/Wrapped -t:Build,Publish -p:NoBuild=false && ls -la dist/Wrapped
