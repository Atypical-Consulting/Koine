#!/usr/bin/env bash
# Package extension submissions into the registry layout (issue #2237, ADR 0034):
#   <out>/index.json                     {"schemaVersion":1,"extensions":[...]}, sorted by id
#   <out>/artifacts/<id>-<version>.zip   one archive per extension, koine-extension.json at its root
#
# Every source folder is validated FIRST by `koine ext validate`, the client's own
# ExtensionManifestValidator, never a re-implemented check. An invalid manifest exits non-zero before
# anything is packaged. Run by .github/workflows/publish-extensions.yml, and locally for a dry run:
#
#   KOINE="dotnet run --project src/Koine.Cli -c Release --no-build --" scripts/ci/package-extensions.sh out
#
# Arguments: <out-dir> [source-dir ...]. Default sources: extensions/examples extensions/registry
# (a missing source is skipped). Needs jq and zip.
set -euo pipefail

out=${1:?usage: package-extensions.sh <out-dir> [source-dir ...]}
shift
sources=("$@")
[ ${#sources[@]} -gt 0 ] || sources=(extensions/examples extensions/registry)
: "${KOINE:?set KOINE to the koine CLI command, e.g. 'dotnet run --project src/Koine.Cli -c Release --no-build --'}"

if command -v sha256sum >/dev/null; then sha() { sha256sum "$1" | cut -d' ' -f1; }; else sha() { shasum -a 256 "$1" | cut -d' ' -f1; }; fi

rm -rf "$out"
mkdir -p "$out/artifacts" "$out/.entries"
for src in "${sources[@]}"; do
  [ -d "$src" ] || continue
  $KOINE ext validate "$src"
  for dir in "$src"/*/; do
    manifest="$dir/koine-extension.json"
    [ -f "$manifest" ] || continue
    id=$(jq -r .id "$manifest")
    version=$(jq -r .version "$manifest")
    if [ -e "$out/.entries/$id.json" ]; then
      echo "error: extension id '$id' is submitted twice ($dir)" >&2
      exit 1
    fi
    artifact="artifacts/$id-$version.zip"
    (cd "$dir" && zip -q -X -r - .) > "$out/$artifact"
    jq --arg sha "$(sha "$out/$artifact")" --arg artifact "$artifact" '{
        id, version, apiVersion, name, description, license,
        source: (.repository // ""),
        artifact: $artifact,
        sha256: $sha,
        capabilities: (.capabilities // []),
        kinds: [(.contributes // {}) | to_entries[] | select((.value | length) > 0) | .key],
        contributes: (.contributes // {})
      }' "$manifest" > "$out/.entries/$id.json"
  done
done

if compgen -G "$out/.entries/*.json" >/dev/null; then
  jq -s '{schemaVersion: 1, extensions: sort_by(.id)}' "$out"/.entries/*.json > "$out/index.json"
else
  echo '{"schemaVersion":1,"extensions":[]}' > "$out/index.json"
fi
rm -rf "$out/.entries"
echo "packaged $(jq '.extensions | length' "$out/index.json") extension(s) into $out"
