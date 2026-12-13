#!/usr/bin/env python3
"""Builds a release: python3 release.py 1.0.0.0 "What changed" → dist/wrapped_1.0.0.0.zip and an entry in ../manifest.json.
Then commit and push manifest.json and upload the ZIP as release v1.0.0.0 (the order does not matter, but both are needed)."""
import datetime, hashlib, json, os, re, subprocess, sys, zipfile
os.chdir(os.path.dirname(os.path.abspath(__file__))); version, changes = sys.argv[1:3]; assert re.fullmatch(r'\d+(\.\d+){3}', version), 'version like 1.0.0.0'
REPO = 'https://github.com/PCJones/jellyfin-wrapped-plugin'; ABI = '12.4.0.0'; P = 'Jellyfin.Plugin.Wrapped/'
s = open(P + 'Jellyfin.Plugin.Wrapped.csproj').read(); open(P + 'Jellyfin.Plugin.Wrapped.csproj', 'w').write(re.sub(r'<Version>.*?</Version>', f'<Version>{version}</Version>', s))
out = subprocess.run(['./build.sh'], capture_output=True, text=True); assert out.returncode == 0 and '0 Error(s)' in out.stdout, out.stdout
name = f'dist/wrapped_{version}.zip'
with zipfile.ZipFile(name, 'w', zipfile.ZIP_DEFLATED) as z: z.write('dist/Wrapped/Jellyfin.Plugin.Wrapped.dll', 'Jellyfin.Plugin.Wrapped.dll'); z.write('../LICENSE', 'LICENSE')
M = '../manifest.json'; guid = re.search(r'Guid Id => new\("([^"]+)"\)', open(P + 'Plugin.cs').read())[1]
m = json.load(open(M)) if os.path.exists(M) else [{'guid': guid, 'name': 'Wrapped', 'description': 'An animated yearly review for every user: hours, series, movies, rankings and quirks of the year. Needs Tracearr, Playback Reporting and Seerr. Slides are in German.',
    'overview': 'Yearly review for every user', 'owner': REPO.split('/')[3], 'category': 'General', 'versions': []}]
m[0]['versions'] = [{'version': version, 'changelog': changes, 'targetAbi': ABI, 'sourceUrl': f'{REPO}/releases/download/v{version}/{os.path.basename(name)}', 'checksum': hashlib.md5(open(name, 'rb').read()).hexdigest(),
    'timestamp': datetime.datetime.now(datetime.UTC).strftime('%Y-%m-%dT%H:%M:%SZ')}] + [v for v in m[0]['versions'] if v['version'] != version]
json.dump(m, open(M, 'w'), indent=2); open(M, 'a').write('\n'); print(name, os.path.getsize(name) // 1024, 'KB')
