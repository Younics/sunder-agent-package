#!/usr/bin/env bash
set -euo pipefail
export LC_ALL=C
registry_api_key="${SUNDER_REGISTRY_API_KEY:-}"
unset GH_TOKEN GITHUB_TOKEN SUNDER_REGISTRY_API_KEY SUNDER_REGISTRY_PUBLISH_TOKEN SUNDER_REGISTRY_CLI_TOKEN \
  SUNDER_REGISTRY_NATIVE_READ_TOKEN SUNDER_AGENT_NATIVE_REGISTRY_TOKEN
script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

usage() {
  printf 'Usage: publish-registry-package.sh [--verify-only] [--expected-publication <expected-publication.json>] [--publication-output <new-evidence.json>] [--current-availability Yanked|Listed|Either] [--published-at-utc <retained-timestamp>] <registry-api-url> <archive> <package-id> <version>\n' >&2
}

check_credential() {
  [[ -n "$registry_api_key" ]] \
    || { printf 'SUNDER_REGISTRY_API_KEY is not configured for Registry publication.\n' >&2; return 1; }
  [[ "$registry_api_key" =~ ^sunder_pub_v1_[A-Za-z0-9_-]{43}$ ]] \
    || { printf 'SUNDER_REGISTRY_API_KEY must be a valid scoped sunder_pub_v1 API key.\n' >&2; return 1; }
}

if [[ $# == 1 && "$1" == --check-credential ]]; then
  check_credential
  exit 0
fi

verify_only=false
expected_publication_input=''
publication_output=''
current_availability=Listed
current_availability_supplied=false
expected_published_at=''
while [[ $# -gt 0 ]]; do
  case "$1" in
    --verify-only)
      [[ "$verify_only" == false ]] || { usage; exit 2; }
      verify_only=true
      shift
      ;;
    --expected-publication)
      [[ $# -ge 2 && -n "$2" && -z "$expected_publication_input" ]] || { usage; exit 2; }
      expected_publication_input="$2"
      shift 2
      ;;
    --current-availability)
      [[ $# -ge 2 && "$current_availability_supplied" == false ]] || { usage; exit 2; }
      current_availability="$2"
      current_availability_supplied=true
      shift 2
      ;;
    --publication-output)
      [[ $# -ge 2 && -n "$2" && -z "$publication_output" ]] || { usage; exit 2; }
      publication_output="$2"
      shift 2
      ;;
    --published-at-utc)
      [[ $# -ge 2 && -n "$2" && -z "$expected_published_at" ]] || { usage; exit 2; }
      expected_published_at="$2"
      shift 2
      ;;
    --*) usage; exit 2 ;;
    *) break ;;
  esac
done

if [[ -n "$publication_output" ]]; then
  [[ -n "$expected_publication_input" && ! -e "$publication_output" && ! -L "$publication_output" ]] \
    || { printf 'Publication output requires verified publication fields and a new evidence path.\n' >&2; exit 2; }
fi

if [[ -n "$expected_published_at" ]]; then
  [[ "$verify_only" == true && -n "$expected_publication_input" ]] || { usage; exit 2; }
fi

if [[ "$current_availability_supplied" == true ]]; then
  [[ "$verify_only" == true && -n "$expected_publication_input" \
      && "$current_availability" =~ ^(Yanked|Listed|Either)$ ]] || { usage; exit 2; }
fi

if [[ $# -ne 4 ]]; then
  usage
  exit 2
fi

registry_api="${1%/}"
archive="$2"
package_id="$3"
version="$4"

[[ -n "$registry_api" && -n "$package_id" && -n "$version" ]] || { usage; exit 2; }
[[ "$registry_api" =~ ^https://[^/@?#]+$ ]] \
  || { printf 'Registry API URL must be an absolute HTTPS origin without user info, path, query, or fragment.\n' >&2; exit 2; }
[[ -f "$archive" ]] || { printf 'Registry package archive not found: %s\n' "$archive" >&2; exit 1; }
if [[ "$verify_only" != true ]]; then
  check_credential
fi

for required_command in cat cmp curl cut grep jq mktemp sed sort tr unzip wc; do
  command -v "$required_command" >/dev/null 2>&1 \
    || { printf '%s is required to publish and verify Registry packages.\n' "$required_command" >&2; exit 127; }
done
if ! command -v sha256sum >/dev/null 2>&1 && ! command -v shasum >/dev/null 2>&1; then
  printf 'sha256sum or shasum is required to verify Registry packages.\n' >&2
  exit 127
fi

hash_file() {
  local path="$1"
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$path" | cut -d ' ' -f 1
  else
    shasum -a 256 "$path" | cut -d ' ' -f 1
  fi
}

hash_stream() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum | cut -d ' ' -f 1
  else
    shasum -a 256 | cut -d ' ' -f 1
  fi
}

file_size() {
  wc -c < "$1" | tr -d '[:space:]'
}

write_uint32_be() {
  local value="$1"
  local encoded
  [[ "$value" =~ ^[0-9]+$ && "$value" -le 4294967295 ]] || return 1
  printf -v encoded '\\0%03o\\0%03o\\0%03o\\0%03o' \
    "$((value / 16777216 % 256))" \
    "$((value / 65536 % 256))" \
    "$((value / 256 % 256))" \
    "$((value % 256))"
  printf '%b' "$encoded"
}

append_identity_value() {
  local value="$1"
  write_uint32_be "${#value}"
  printf '%s' "$value"
}

compute_projection_identity() {
  local kind="$1"
  local rid="$2"
  local content_index_path="$3"
  # Mirrors SunderPackageProjectionIdentity v1: 32-bit big-endian byte lengths and a -1 null marker.
  {
    append_identity_value 'sunder-registry-projection-v1'
    append_identity_value '1'
    append_identity_value "$package_id"
    append_identity_value "$version"
    append_identity_value "$expected_sha"
    append_identity_value "$kind"
    if [[ -n "$rid" ]]; then
      append_identity_value "$rid"
    else
      printf '%b' '\0377\0377\0377\0377'
    fi
    append_identity_value "$expected_manifest_sha"
    write_uint32_be "$(file_size "$content_index_path")"
    command cat "$content_index_path"
  } | hash_stream
}

extract_archive_entry() {
  local archive_path="$1"
  local entry="$2"
  local entry_pattern
  entry_pattern="$(printf '%s' "$entry" | sed -e 's/\\/\\\\/g' -e 's/\[/[[]/g' -e 's/\*/\\*/g' -e 's/?/\\?/g')"
  unzip -p "$archive_path" "$entry_pattern"
}

projection_directory_allowed() {
  local path="$1"
  local kind="$2"
  local rid="$3"
  case "$path" in
    manifest|payload)
      return 0
      ;;
  esac
  if [[ "$kind" == 'shared' ]]; then
    [[ "$path" == 'payload/shared' || "$path" == payload/shared/* ]]
    return
  fi
  if [[ "$rid" == browser-wasm ]]; then
    [[ "$kind" == app && ( "$path" == payload/app || "$path" == payload/app/browser-wasm || "$path" == payload/app/browser-wasm/* ) ]]
    return
  fi
  [[ "$path" == "payload/$kind" \
    || "$path" == "payload/$kind/shared" \
    || "$path" == "payload/$kind/shared/"* \
    || "$path" == "payload/$kind/$rid" \
    || "$path" == "payload/$kind/$rid/"* ]]
}

resolve_download_url() {
  local advertised_url="$1"
  local advertised_origin
  case "$advertised_url" in
    https://*)
      [[ "$advertised_url" =~ ^(https://[^/@?#]+)(/[^?#]*)$ ]] || return 1
      advertised_origin="${BASH_REMATCH[1]}"
      jq -e --arg origin "$advertised_origin" '.trustedArtifactOrigins | index($origin) != null' \
        "$details_path" >/dev/null || return 1
      printf '%s' "$advertised_url"
      ;;
    /*)
      printf '%s%s' "$registry_api" "$advertised_url"
      ;;
    *)
      return 1
      ;;
  esac
}

encoded_id="$(jq -rn --arg value "$package_id" '$value | @uri')"
encoded_version="$(jq -rn --arg value "$version" '$value | @uri')"
details_url="$registry_api/api/v1/packages/$encoded_id/versions/$encoded_version"
expected_sha="$(hash_file "$archive")"
expected_size="$(file_size "$archive")"

temp_root="${TMPDIR:-/tmp}"
temp_dir="$(mktemp -d "${temp_root%/}/sunder-agent-registry-publish.XXXXXX")"
trap 'rm -rf "$temp_dir"' EXIT
details_path="$temp_dir/version-details.json"
details_status=''
local_entries_path="$temp_dir/local-archive-entries.txt"
local_manifest_path="$temp_dir/local-sunder-package.json"
local_content_index_path="$temp_dir/local-content-index.json"
expected_projection_keys_path="$temp_dir/expected-projection-keys.json"
expected_publication_path="$temp_dir/expected-publication.json"

if [[ -n "$expected_publication_input" ]]; then
  [[ -f "$expected_publication_input" && ! -L "$expected_publication_input" ]] \
    || { printf 'Expected publication evidence must be a regular non-link JSON file.\n' >&2; exit 1; }
  command -v python3 >/dev/null 2>&1 \
    || { printf 'python3 is required to validate publication evidence.\n' >&2; exit 127; }
  # First publication expects only artifact-derived fields. Retained Registry
  # evidence also pins the server-returned owner for exact retry/readback checks.
  python3 - "$expected_publication_input" "$expected_publication_path" <<'PY'
import json
import sys

def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError("Duplicate publication evidence member")
        result[key] = value
    return result

with open(sys.argv[1], "rb") as stream:
    data = stream.read(16385)
if len(data) > 16384:
    raise ValueError("Publication evidence exceeds 16 KiB")
value = json.loads(data.decode("utf-8"), object_pairs_hook=unique_object)
with open(sys.argv[2], "w", encoding="utf-8") as stream:
    json.dump(value, stream, ensure_ascii=True, allow_nan=False)
PY
  jq -e --arg package_id "$package_id" --arg version "$version" --argjson read_only "$verify_only" '
    type == "object"
    and (keys == ["initialAvailability","package","publicInventorySha256"]
      or keys == ["initialAvailability","ownerPrincipalId","package","publicInventorySha256"])
    and (.initialAvailability == "Listed" or ($read_only and .initialAvailability == "Yanked"))
    and (if has("ownerPrincipalId") then
      (.ownerPrincipalId | type == "string" and test("^[0-9a-f]{32}$") and . != "00000000000000000000000000000000")
      else true end)
    and (.publicInventorySha256 | type == "string" and test("^[0-9a-f]{64}$"))
    and (.package | type == "object" and keys == ["packageContentIdentity","packageId","version"])
    and .package.packageId == $package_id and .package.version == $version
    and (.package.packageContentIdentity | type == "string" and test("^[0-9a-f]{64}$"))
  ' "$expected_publication_path" >/dev/null \
    || { printf 'Expected publication evidence has an invalid identity, initial availability or schema.\n' >&2; exit 1; }
fi

if ! unzip -tqq "$archive" >/dev/null 2>&1 \
  || ! unzip -Z1 "$archive" > "$local_entries_path"; then
  printf 'Local Registry package is not a readable canonical .sunderpkg archive: %s\n' "$archive" >&2
  exit 1
fi
manifest_entry_count="$(grep -Fxc 'manifest/sunder-package.json' "$local_entries_path" || true)"
content_index_entry_count="$(grep -Fxc 'manifest/content-index.json' "$local_entries_path" || true)"
if [[ "$manifest_entry_count" -ne 1 || "$content_index_entry_count" -ne 1 ]]; then
  printf 'Local Registry package must contain exactly one canonical manifest and content index: %s\n' "$archive" >&2
  exit 1
fi
if ! extract_archive_entry "$archive" 'manifest/sunder-package.json' > "$local_manifest_path" \
  || ! extract_archive_entry "$archive" 'manifest/content-index.json' > "$local_content_index_path"; then
  printf 'Could not read canonical package metadata from %s.\n' "$archive" >&2
  exit 1
fi
if ! jq -e --arg package_id "$package_id" --arg version "$version" '
  type == "object"
  and .id == $package_id
  and .version == $version
  and .archiveFormatVersion == 1
  and (.targets | type == "array")
  and (if any(.targets[]; .rid == "browser-wasm") then
         .manifestVersion == 2 and any(.targets[]; .role == "app" and .rid != "browser-wasm")
       else .manifestVersion == 1 end)
  and all(.targets[];
    type == "object"
    and ((.role == "runtime") or (.role == "app"))
    and (if .rid == "browser-wasm" then
           .role == "app" and .kind == "browser" and .entryPoint == "index.html"
           and (.sdkVersion | type == "string" and length > 0)
           and (.views | type == "array" and length >= 1 and length <= 32 and all(.[]; type == "object"))
           and (.requiredHostCapabilities | type == "array" and index("browser-bridge.v1") != null)
           and (has("targetFramework") or has("executionRuntime") or has("avaloniaVersion") | not)
         else
           .kind != "browser" and (has("browserAccess") | not)
           and (.rid | type == "string" and test("^(win|linux|osx)-(x64|arm64)$"))
         end))
  and ([.targets[] | "\(.role)/\(.rid)"] | length == (unique | length))
' "$local_manifest_path" >/dev/null; then
  printf "Local canonical manifest does not match package '%s' %s or has invalid target keys.\n" \
    "$package_id" "$version" >&2
  exit 1
fi
expected_manifest_sha="$(hash_file "$local_manifest_path")"
expected_manifest_size="$(file_size "$local_manifest_path")"
if ! jq -e \
  --arg manifest_sha "$expected_manifest_sha" \
  --slurpfile manifest "$local_manifest_path" \
  --argjson manifest_size "$expected_manifest_size" '
    def portable_path:
      type == "string"
      and length > 0 and length <= 240
      and test("^[ -~]+$")
      and (startswith("/") | not)
      and (contains("\\") | not)
      and (split("/") | length <= 32 and all(.[];
        length > 0 and . != "." and . != ".."
        and (endswith(" ") | not) and (endswith(".") | not)
        and (test("[<>:\"|?*]") | not)));
    type == "object"
    and keys == ["files", "schemaVersion"]
    and .schemaVersion == 1
    and (.files | type == "array" and length <= 4096)
    and all(.files[];
      type == "object"
      and keys == ["path", "sha256", "size"]
      and (.path | portable_path)
      and (.sha256 | type == "string" and test("^[0-9a-f]{64}$"))
      and (.size | type == "number" and floor == . and . >= 0))
    and ([.files[].path] | length == (unique | length))
    and ("payload/app/browser-wasm/" as $root
      | [.files[] | select(.path | startswith($root)) | .path |= ltrimstr($root)]
      | if $manifest[0].manifestVersion == 2 then
          length <= 512 and any(.[]; .path == "index.html" and .size > 0)
          and all(.[]; .size <= 33554432 and (.path | length <= 200 and (test("[^A-Za-z0-9._~/-]") | not)
            and (split("/") | length <= 24 and all(.[]; test("^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\\.|$)"; "i") | not))))
          and (map(.size) | add) <= 67108864
          and (map(.path) as $assets
            | all($manifest[0].targets[] | select(.rid == "browser-wasm") | .views[] | select(has("icon")) | .icon;
                type == "string" and (. as $icon | $assets | index($icon) != null)))
        else length == 0 end)
    and ([.files[] | select(.path == "manifest/sunder-package.json")]
      == [{path: "manifest/sunder-package.json", sha256: $manifest_sha, size: $manifest_size}])
  ' "$local_content_index_path" >/dev/null; then
  printf "Local canonical content index does not bind the manifest for package '%s' %s.\n" \
    "$package_id" "$version" >&2
  exit 1
fi
jq -c '
  [{kind: "shared", rid: null}]
  + ([.targets[] | {kind: .role, rid: .rid}]
    | unique_by([.kind, .rid])
    | sort_by([(if .kind == "runtime" then 1 else 2 end), .rid]))
' "$local_manifest_path" > "$expected_projection_keys_path"

read_registry() {
  local url="$1" output="$2" maximum="$3" timeout="$4"
  local status transport attempt
  for attempt in 1 2; do
    rm -f -- "$output"
    transport=0
    status="$(curl --disable -sS --proto '=https' --connect-timeout 10 --max-time "$timeout" \
      --retry 2 --retry-connrefused --retry-max-time 45 --max-filesize "$maximum" \
      -o "$output" -w '%{http_code}' "$url")" || transport=$?
    if [[ "$transport" == 0 && "$status" =~ ^[0-9]{3}$ ]]; then
      printf '%s' "$status"
      return 0
    fi
    case "$transport" in
      5|6|16|18|52|55|56|92)
        [[ "$attempt" == 1 ]] || return 1
        printf 'Registry read interrupted (curl %s); retrying the same resource.\n' "$transport" >&2
        sleep 1
        ;;
      *) return 1 ;;
    esac
  done
}

fetch_version_details() {
  if ! details_status="$(read_registry "$details_url" "$details_path" 4194304 45)"; then
    printf "Could not fetch Registry version details for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  fi
}

inspect_projection_archive() {
  local projection_download="$1"
  local index="$2"
  local kind="$3"
  local rid="$4"
  local advertised_projection_identity="$5"
  local projection_label="$kind${rid:+/$rid}"
  local entries_path="$temp_dir/projection-$index.entries"
  local actual_files_path="$temp_dir/projection-$index.actual-files"
  local expected_files_path="$temp_dir/projection-$index.expected-files"
  local descriptor_path="$temp_dir/projection-$index-descriptor.json"
  local manifest_path="$temp_dir/projection-$index-manifest.json"
  local content_index_path="$temp_dir/projection-$index-content-index.json"
  local payload_path="$temp_dir/projection-$index-payload"
  local entry
  local directory
  local entry_hash
  local entry_size
  local indexed_hash
  local indexed_size
  local descriptor_identity
  local computed_identity

  if ! unzip -tqq "$projection_download" >/dev/null 2>&1 \
    || ! unzip -Z1 "$projection_download" > "$entries_path"; then
    printf "Registry projection '%s' is not a readable projection archive for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if [[ "$(grep -Fxc 'manifest/sunder-projection.json' "$entries_path" || true)" -ne 1 \
    || "$(grep -Fxc 'manifest/sunder-package.json' "$entries_path" || true)" -ne 1 \
    || "$(grep -Fxc 'manifest/content-index.json' "$entries_path" || true)" -ne 1 ]]; then
    printf "Registry projection '%s' does not contain exactly one copy of each projection metadata file for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if ! extract_archive_entry "$projection_download" 'manifest/sunder-projection.json' > "$descriptor_path" \
    || ! extract_archive_entry "$projection_download" 'manifest/sunder-package.json' > "$manifest_path" \
    || ! extract_archive_entry "$projection_download" 'manifest/content-index.json' > "$content_index_path"; then
    printf "Registry projection '%s' has unreadable projection metadata for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if ! cmp -s "$local_manifest_path" "$manifest_path"; then
    printf "Registry projection '%s' does not contain the exact local canonical manifest for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if ! jq -e \
    --arg package_id "$package_id" \
    --arg version "$version" \
    --arg kind "$kind" \
    --arg rid "$rid" \
    --arg source_archive_sha "$expected_sha" \
    --arg manifest_sha "$expected_manifest_sha" '
      type == "object"
      and keys == [
        "kind", "manifestSha256", "packageId", "packageVersion",
        "projectionFormatVersion", "projectionSha256", "rid", "sourceArchiveSha256"
      ]
      and .projectionFormatVersion == 1
      and .packageId == $package_id
      and .packageVersion == $version
      and .sourceArchiveSha256 == $source_archive_sha
      and .kind == $kind
      and (if $rid == "" then .rid == null else .rid == $rid end)
      and .manifestSha256 == $manifest_sha
      and (.projectionSha256 | type == "string" and test("^[0-9a-f]{64}$"))
    ' "$descriptor_path" >/dev/null; then
    printf "Registry projection '%s' descriptor does not match the local release identity for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if ! jq -e --arg kind "$kind" --arg rid "$rid" '
    def portable_path:
      type == "string"
      and length > 0 and length <= 240
      and test("^[ -~]+$")
      and (startswith("/") | not)
      and (contains("\\") | not)
      and (split("/") | length <= 32 and all(.[];
        length > 0 and . != "." and . != ".."
        and (endswith(" ") | not) and (endswith(".") | not)
        and (test("[<>:\"|?*]") | not)));
    def belongs:
      if $kind == "shared" then
        startswith("payload/shared/")
      elif $rid == "browser-wasm" then
        startswith("payload/app/browser-wasm/")
      else
        startswith("payload/" + $kind + "/shared/")
        or startswith("payload/" + $kind + "/" + $rid + "/")
      end;
    type == "object"
    and keys == ["files", "schemaVersion"]
    and .schemaVersion == 1
    and (.files | type == "array" and length <= 4096)
    and all(.files[];
      type == "object"
      and keys == ["path", "sha256", "size"]
      and (.path | portable_path and belongs)
      and (.sha256 | type == "string" and test("^[0-9a-f]{64}$"))
      and (.size | type == "number" and floor == . and . >= 0))
    and ([.files[].path] as $paths
      | $paths == ($paths | sort) and ($paths | length) == ($paths | unique | length))
  ' "$content_index_path" >/dev/null; then
    printf "Registry projection '%s' has an invalid projection content index for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if ! jq -e \
    --arg kind "$kind" \
    --arg rid "$rid" \
    --slurpfile canonical "$local_content_index_path" '
      ($canonical[0].files
        | map(select(
          if $kind == "shared" then
            .path | startswith("payload/shared/")
          elif $rid == "browser-wasm" then
            .path | startswith("payload/app/browser-wasm/")
          else
            (.path | startswith("payload/" + $kind + "/shared/"))
            or (.path | startswith("payload/" + $kind + "/" + $rid + "/"))
          end))
        | sort_by(.path)) as $expected
      | .schemaVersion == 1 and .files == $expected
    ' "$content_index_path" >/dev/null; then
    printf "Registry projection '%s' content index is not the exact local canonical projection for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi

  computed_identity="$(compute_projection_identity "$kind" "$rid" "$content_index_path")"
  descriptor_identity="$(jq -r '.projectionSha256' "$descriptor_path")"
  if [[ "$computed_identity" != "$descriptor_identity" ]]; then
    printf "Registry projection '%s' content identity does not match its descriptor for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi
  if [[ "$computed_identity" != "$advertised_projection_identity" ]]; then
    printf "Registry projection '%s' content identity differs from Registry metadata for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi

  : > "$actual_files_path"
  while IFS= read -r entry || [[ -n "$entry" ]]; do
    [[ -n "$entry" && ${#entry} -le 241 && "$entry" =~ ^[[:print:]]+$ ]] || {
      printf "Registry projection '%s' contains an unsafe archive entry for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    }
    if [[ "$entry" == */ ]]; then
      directory="${entry%/}"
      projection_directory_allowed "$directory" "$kind" "$rid" || {
        printf "Registry projection '%s' contains directory '%s' outside its projection roots for package '%s' %s.\n" \
          "$projection_label" "$directory" "$package_id" "$version" >&2
        return 1
      }
      continue
    fi
    printf '%s\n' "$entry" >> "$actual_files_path"
  done < "$entries_path"
  {
    printf '%s\n' \
      'manifest/content-index.json' \
      'manifest/sunder-package.json' \
      'manifest/sunder-projection.json'
    jq -r '.files[].path' "$content_index_path"
  } > "$expected_files_path"
  sort -o "$actual_files_path" "$actual_files_path"
  sort -o "$expected_files_path" "$expected_files_path"
  if ! cmp -s "$actual_files_path" "$expected_files_path"; then
    printf "Registry projection '%s' archive inventory differs from its content index for package '%s' %s.\n" \
      "$projection_label" "$package_id" "$version" >&2
    return 1
  fi

  while IFS=$'\t' read -r entry indexed_hash indexed_size; do
    if ! extract_archive_entry "$projection_download" "$entry" > "$payload_path"; then
      printf "Registry projection '%s' payload '%s' is unreadable for package '%s' %s.\n" \
        "$projection_label" "$entry" "$package_id" "$version" >&2
      return 1
    fi
    entry_hash="$(hash_file "$payload_path")"
    entry_size="$(file_size "$payload_path")"
    if [[ "$entry_hash" != "$indexed_hash" || "$entry_size" != "$indexed_size" ]]; then
      printf "Registry projection '%s' payload '%s' does not match its content index for package '%s' %s.\n" \
        "$projection_label" "$entry" "$package_id" "$version" >&2
      return 1
    fi
  done < <(jq -r '.files[] | [.path, .sha256, (.size | tostring)] | @tsv' "$content_index_path")
}

verify_version_details() {
  local canonical_url
  local canonical_download="$temp_dir/canonical.sunderpkg"
  local canonical_sha
  local canonical_size
  local advertised_canonical_sha
  local advertised_canonical_size
  local projection_count
  local index
  local kind
  local rid
  local projection_label
  local projection_url
  local projection_download
  local projection_sha
  local projection_size
  local advertised_projection_sha
  local advertised_projection_size
  local source_archive_sha
  local manifest_sha
  local projection_identity
  local projection_format

  if [[ -n "$expected_publication_input" ]]; then
    python3 -B "$script_dir/agent_release.py" check-json "$details_path" || return 1
  fi
  if [[ -n "$expected_published_at" ]]; then
    python3 - "$details_path" "$expected_published_at" <<'PY' || return 1
import json
import sys
with open(sys.argv[1], encoding="utf-8") as stream:
    stamp = json.load(stream)["publishedAtUtc"]
# Same UTC/fraction normalization as Core's publication importer; retain all seven digits.
if stamp.endswith("+00:00"):
    stamp = stamp[:-6] + "Z"
if "." in stamp and stamp.endswith("Z"):
    stamp = stamp[:-1].rstrip("0").rstrip(".") + "Z"
if stamp != sys.argv[2]:
    sys.exit("Registry publication timestamp differs from the evidence commit")
PY
  fi

  if ! jq -e --arg package_id "$package_id" --arg version "$version" '
    type == "object"
    and .packageId == $package_id
    and .version == $version
    and (.canonicalArtifact | type == "object")
    and (.canonicalArtifact.sha256 | type == "string" and test("^[0-9a-f]{64}$"))
    and (.canonicalArtifact.size | type == "number" and floor == . and . >= 0)
    and (.canonicalArtifact.downloadUrl | type == "string" and length > 0)
    and (.trustedArtifactOrigins | type == "array" and all(.[];
      type == "string" and test("^https://[^/@?#]+$")))
    and (.projections | type == "array" and length > 0)
    and ([.projections[] | "\(.kind)/\(.rid // "")"] | length == (unique | length))
    and (([.projections[] | [
      (if .kind == "shared" then 0 elif .kind == "runtime" then 1 elif .kind == "app" then 2 else 3 end),
      (.rid // "")
    ]]) as $keys | $keys == ($keys | sort))
    and all(.projections[];
      type == "object"
      and has("rid")
      and ((.kind == "shared" and .rid == null)
        or (.kind == "app" and .rid == "browser-wasm")
        or ((.kind == "runtime" or .kind == "app")
          and (.rid | type == "string" and test("^(win|linux|osx)-(x64|arm64)$"))))
      and (.sha256 | type == "string" and test("^[0-9a-f]{64}$"))
      and (.size | type == "number" and floor == . and . >= 0)
      and (.downloadUrl | type == "string" and length > 0)
      and (.sourceArchiveSha256 | type == "string" and test("^[0-9a-f]{64}$"))
      and (.manifestSha256 | type == "string" and test("^[0-9a-f]{64}$"))
      and (.projectionContentIdentity | type == "string" and test("^[0-9a-f]{64}$"))
      and .projectionFormatVersion == 1)
  ' "$details_path" >/dev/null; then
    printf "Registry returned invalid version details for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  fi

  if [[ -n "$expected_publication_input" ]]; then
    jq -e --arg availability "$current_availability" --slurpfile expected "$expected_publication_path" '
      (.isYanked | type == "boolean")
      and (if $availability == "Either" then true else .isYanked == ($availability == "Yanked") end)
      and (.publication | type == "object" and keys == ["initialAvailability","ownerPrincipalId","package","publicInventorySha256"])
      and (.publication.ownerPrincipalId | type == "string" and test("^[0-9a-f]{32}$") and . != "00000000000000000000000000000000")
      and ((.publication | del(.ownerPrincipalId)) == ($expected[0] | del(.ownerPrincipalId)))
      and (if $expected[0] | has("ownerPrincipalId") then .publication.ownerPrincipalId == $expected[0].ownerPrincipalId else true end)
    ' "$details_path" >/dev/null || {
      printf "Registry publication owner/content/inventory/initial availability or current Yanked state differs for package '%s' %s.\n" \
        "$package_id" "$version" >&2
      return 1
    }
  fi

  if ! jq -e --slurpfile expected "$expected_projection_keys_path" '
    [.projections[] | {kind: .kind, rid: .rid}] == $expected[0]
  ' "$details_path" >/dev/null; then
    printf "Registry projection inventory differs from the local canonical targets for package '%s' %s.\n" \
      "$package_id" "$version" >&2
    return 1
  fi
  if ! jq -e --arg manifest_sha "$expected_manifest_sha" \
    'all(.projections[]; .manifestSha256 == $manifest_sha)' "$details_path" >/dev/null; then
    printf "Registry projection manifestSha256 differs from the local canonical manifest for package '%s' %s.\n" \
      "$package_id" "$version" >&2
    return 1
  fi

  advertised_canonical_sha="$(jq -r '.canonicalArtifact.sha256' "$details_path")"
  [[ "$advertised_canonical_sha" == "$expected_sha" ]] || {
    printf "Registry canonical SHA-256 differs from the local archive for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  }
  advertised_canonical_size="$(jq -r '.canonicalArtifact.size' "$details_path")"
  [[ "$advertised_canonical_size" == "$expected_size" ]] || {
    printf "Registry canonical size differs from the local archive for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  }

  if ! canonical_url="$(resolve_download_url "$(jq -r '.canonicalArtifact.downloadUrl' "$details_path")")"; then
    printf "Registry advertised an invalid canonical download URL for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  fi
  if [[ "$(read_registry "$canonical_url" "$canonical_download" "$advertised_canonical_size" 150)" != 200 ]]; then
    printf "Could not download the Registry canonical archive for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  fi
  canonical_sha="$(hash_file "$canonical_download")"
  canonical_size="$(file_size "$canonical_download")"
  [[ "$canonical_sha" == "$advertised_canonical_sha" && "$canonical_size" == "$advertised_canonical_size" ]] || {
    printf "Registry canonical download checksum or size differs for package '%s' %s.\n" "$package_id" "$version" >&2
    return 1
  }

  projection_count="$(jq '.projections | length' "$details_path")"
  for ((index = 0; index < projection_count; index++)); do
    kind="$(jq -r --argjson index "$index" '.projections[$index].kind' "$details_path")"
    rid="$(jq -r --argjson index "$index" '.projections[$index].rid // empty' "$details_path")"
    projection_label="$kind${rid:+/$rid}"
    source_archive_sha="$(jq -r --argjson index "$index" '.projections[$index].sourceArchiveSha256' "$details_path")"
    manifest_sha="$(jq -r --argjson index "$index" '.projections[$index].manifestSha256' "$details_path")"
    projection_identity="$(jq -r --argjson index "$index" '.projections[$index].projectionContentIdentity' "$details_path")"
    projection_format="$(jq -r --argjson index "$index" '.projections[$index].projectionFormatVersion' "$details_path")"
    [[ "$source_archive_sha" == "$expected_sha" ]] || {
      printf "Registry projection '%s' has the wrong sourceArchiveSha256 for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    }
    [[ "$manifest_sha" == "$expected_manifest_sha" ]] || {
      printf "Registry projection '%s' has the wrong manifestSha256 for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    }

    if ! projection_url="$(resolve_download_url "$(jq -r --argjson index "$index" '.projections[$index].downloadUrl' "$details_path")")"; then
      printf "Registry projection '%s' has an invalid download URL for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    fi
    projection_download="$temp_dir/projection-$index.sunderpkg"
    advertised_projection_sha="$(jq -r --argjson index "$index" '.projections[$index].sha256' "$details_path")"
    advertised_projection_size="$(jq -r --argjson index "$index" '.projections[$index].size' "$details_path")"
    if [[ "$(read_registry "$projection_url" "$projection_download" "$advertised_projection_size" 150)" != 200 ]]; then
      printf "Could not download Registry projection '%s' for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    fi
    projection_sha="$(hash_file "$projection_download")"
    projection_size="$(file_size "$projection_download")"
    [[ "$projection_sha" == "$advertised_projection_sha" && "$projection_size" == "$advertised_projection_size" ]] || {
      printf "Registry projection '%s' checksum or size differs for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    }
    [[ "$projection_format" == '1' ]] || {
      printf "Registry projection '%s' has an unsupported projection format for package '%s' %s.\n" \
        "$projection_label" "$package_id" "$version" >&2
      return 1
    }
    inspect_projection_archive \
      "$projection_download" "$index" "$kind" "$rid" "$projection_identity"
  done
}

retain_publication() {
  if [[ -n "$publication_output" ]]; then
    # Emit only after canonical bytes and every projection have been verified.
    (set -o noclobber; jq -cS '.publication' "$details_path" > "$publication_output")
  fi
}

summarize_publish_response() {
  # Only fixed, public Registry vocabulary may reach a workflow log. The body
  # (including unknown codes, errors, ProblemDetails and parse errors) is private.
  jq -ers --arg http "$publish_status" --arg id "$package_id" --arg version "$version" '
    select(length == 1) | .[0] | objects |
    if ($http | startswith("2")) and .success == true and .packageId == $id and .version == $version then
      "confirmed"
    else
      (.errorCode // .code) as $code |
      (first(("registry.v1.resource.conflict", "registry.v1.package.version_exists",
        "registry.v1.contract.descriptor_conflict", "package-api.candidate-authority-unconfirmed",
        "package.identity-reservation-required", "contract-version.history-unavailable",
        "contract-version.bump-required", "contract-authority.revoked", "package.security-blocked",
        "registry.v1.package.requirement_unsatisfied", "registry.v1.auth.unauthorized",
        "registry.v1.auth.forbidden", "registry.v1.request.invalid", "registry.v1.request.too_large",
        "registry.v1.request.rate_limited", "registry.v1.internal") | select(. == $code)) // "unrecognized") as $safe_code |
      (.errors | if type == "array" then . else [] end) as $errors |
      (first(("Reserve the exact package identity before first publication.",
        "The package reservation is expired or cancelled.", "A public contract reservation is expired or cancelled.",
        "A reservation expired before commit.", "Publication could not acquire its required authority.",
        "The immutable package version already exists.",
        "The exact restore-selected artifact has not been accepted by this Registry.",
        "The selected artifact content, reviewed range or complete public inventory does not match.",
        "Restore authority constraints must match the entire immutable selected inventory.",
        "An imported platform contract requires a catalog accepted by this Registry.",
        "Platform descriptor or catalog identity differs from Registry publication evidence.") as $known |
        $errors[] | select(. == $known) | $known) // "unrecognized") as $reason |
      "errorCode=\($safe_code); reason=\($reason)"
    end' "$publish_body" 2>/dev/null
}

fetch_version_details
case "$details_status" in
  200)
    verify_version_details
    retain_publication
    if [[ "$verify_only" == true ]]; then
      printf "Verified immutable Registry package '%s' %s canonical archive and projections.\n" \
        "$package_id" "$version"
    else
      printf "Registry package '%s' %s already exists and matches the verified release archive and projections.\n" \
        "$package_id" "$version"
    fi
    exit 0
    ;;
  404)
    if [[ "$verify_only" == true ]]; then
      printf "Immutable Registry package '%s' %s does not exist.\n" "$package_id" "$version" >&2
      exit 1
    fi
    ;;
  *)
    printf "Registry version preflight for package '%s' %s returned HTTP %s.\n" \
      "$package_id" "$version" "$details_status" >&2
    exit 1
    ;;
esac

publication_form=(-F 'setLatest=false' -F 'initialAvailability=Listed')

# The private temporary directory is removed by the existing exit trap. Keep the
# bearer value out of argv, even on runners where process arguments are observable.
authorization_file="$temp_dir/authorization.headers"
(umask 077; printf 'Authorization: Bearer %s\n' "$registry_api_key" > "$authorization_file")
unset registry_api_key
publish_body="$temp_dir/publish-response.json"
response_limit=65536
curl_exit=0
publish_status="$(curl --disable -s --proto '=https' --connect-timeout 10 --max-time 240 \
  --max-filesize "$response_limit" -o "$publish_body" -w '%{http_code}' \
  -H "@$authorization_file" \
  -H "X-Sunder-Expected-Resource-Id: $package_id" \
  -H 'X-Sunder-Set-Latest: false' \
  -F "package=@$archive" \
  "${publication_form[@]}" \
  "$registry_api/api/v1/packages/publish")" || curl_exit=$?
[[ "$publish_status" =~ ^[0-9]{3}$ ]] || publish_status=unknown
unknown='errorCode=unrecognized; reason=unrecognized'
publish_summary="$unknown"
if [[ "$curl_exit" == 0 && -f "$publish_body" ]] && [[ "$(file_size "$publish_body")" -le "$response_limit" ]]; then
  publish_summary="$(summarize_publish_response)" || publish_summary="$unknown"
fi
if [[ "$publish_summary" != confirmed ]]; then
  printf "Registry publish POST for '%s' %s: HTTP %s (curl %d); %s\n" \
    "$package_id" "$version" "$publish_status" "$curl_exit" "$publish_summary" >&2
  if [[ -z "$expected_publication_input" ]]; then
    exit 1
  fi
fi

# Only a successful or ambiguous upload may need time to become observable.
# A readback never sends a second upload or changes availability or tags.
fetch_version_details
if [[ "$details_status" == 404 && ( "$publish_status" =~ ^(000|2[0-9]{2}|5[0-9]{2})$ \
     || "$publish_summary" == 'errorCode=registry.v1.package.version_exists;'* \
     || "$curl_exit" =~ ^(5|6|7|16|18|28|52|55|56|92)$ ) ]]; then
  for delay in 1 2; do
    printf 'Registry version is not visible yet; checking the result of the same upload in %ss.\n' "$delay" >&2
    sleep "$delay"
    fetch_version_details
    [[ "$details_status" == 404 ]] || break
  done
fi
[[ "$details_status" == "200" ]] || {
  printf "Registry version details for package '%s' %s returned HTTP %s after publication.\n" \
    "$package_id" "$version" "$details_status" >&2
  exit 1
}
verify_version_details
retain_publication
if [[ "$publish_summary" != confirmed ]]; then
  printf "Recovered exact Listed publication for package '%s' %s after an ambiguous response.\n" \
    "$package_id" "$version"
  exit 0
fi
printf "Published and verified Registry package '%s' %s canonical archive and projections.\n" \
  "$package_id" "$version"
