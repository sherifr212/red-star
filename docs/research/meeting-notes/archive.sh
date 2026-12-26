#!/usr/bin/env bash
# Saves every page in sources.txt to sources/ (git-ignored) and records URL, time, status and SHA-256 in manifest.tsv.
# Usage: ./archive.sh [name ...]   (no name: every entry). An existing snapshot is never overwritten.
# Downloads run at most 6 at a time.
cd "$(dirname "$0")" || exit 1
mkdir -p sources
[ -f manifest.tsv ] || printf 'name\tretrieved_utc\thttp\tsha256\tbytes\turl\tfinal_url\n' > manifest.tsv
save() {
  local name=$1 url=$2 f out code
  f="sources/$name.html"; case "$url" in *.txt|*.ts|*.js|*.md|*.cs) f="sources/$name.txt";; esac
  [ -e "$f" ] && return
  out=$(curl -sSL --compressed --max-time 40 -A 'Mozilla/5.0 (compatible; docs-archive)' -o "$f" -w '%{http_code}\t%{url_effective}' "$url") || out=$'000\t-'
  code=${out%%$'\t'*}
  [ -e "$f" ] || : > "$f"
  printf '%s\t%s\t%s\t%s\t%s\t%s\t%s\n' "$name" "$(date -u +%FT%TZ)" "$code" "$(sha256sum < "$f" | cut -d' ' -f1)" "$(wc -c < "$f" | tr -d ' ')" "$url" "${out#*$'\t'}" >> manifest.tsv
  [ "$code" = 200 ] || rm -f "$f"
}
while read -r name url; do
  [ -z "$name" ] && continue
  if [ $# -gt 0 ] && [[ " $* " != *" $name "* ]]; then continue; fi
  while [ "$(jobs -rp | wc -l)" -ge 6 ]; do wait -n; done
  save "$name" "$url" &
done < sources.txt
wait
