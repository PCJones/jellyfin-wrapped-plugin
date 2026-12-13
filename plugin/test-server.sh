#!/bin/sh
# Empty Jellyfin for testing the plugin, only reachable on this machine: http://127.0.0.1:8097
# Usage: ./test-server.sh        install the current build and (re)start
#        ./test-server.sh stop   remove the container (test-config/ stays)
cd "$(dirname "$0")"; N=wrapped-test-jellyfin
docker rm -f $N wrapped-test-fake0 wrapped-test-fake1 >/dev/null 2>&1; [ "$1" = stop ] && exit
D=test-config/data/plugins/Wrapped; mkdir -p "$D" && rm -f "$D"/*.dll && cp dist/Wrapped/Jellyfin.Plugin.Wrapped.dll "$D"/
docker run -d --name $N -e PUID="$(id -u)" -e PGID="$(id -g)" -e TZ=Europe/Berlin -p 127.0.0.1:8097:8096 -v "$PWD/test-config:/config" lscr.io/linuxserver/jellyfin:latest >/dev/null
for i in $(seq 60); do curl -sf http://127.0.0.1:8097/System/Info/Public | grep -q '"ServerName"' && break; sleep 2; done
docker logs $N 2>&1 | grep -i 'wrapped\|\[ERR\]\|\[FTL\]' | tail -20
