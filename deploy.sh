#!/usr/bin/env bash
# Copyright (c) Microsoft Corporation.
# SPDX-License-Identifier: MIT
#
# Publish to the existing FediProfile App Service.
# Backups contain private application data; protect them accordingly.

set -euo pipefail

readonly SUBSCRIPTION="9e4be01c-985e-4886-bca8-990d4b722050"
readonly RESOURCE_GROUP="rg-badgefed"
readonly APP_NAME="fediprofile"
readonly SCM_URL="https://${APP_NAME}.scm.azurewebsites.net"
readonly BACKUP_DIR="${HOME}/.local/share/fediprofile/backups"

wait_for_build_setting() {
  local expected="$1" response actual attempt
  for ((attempt = 0; attempt < 36; attempt++)); do
    if response="$(jq -nc \
      '{command:"printenv SCM_DO_BUILD_DURING_DEPLOYMENT",dir:"/home/site"}' |
      curl --fail --silent --show-error --max-time 10 \
        --config "${temp_dir}/curl.conf" -H 'Content-Type: application/json' \
        --data-binary @- "${SCM_URL}/api/command")"; then
      actual="$(jq -r '.Output' <<< "${response}" | tr -d '\r\n')"
      if [[ "${actual,,}" == "${expected}" ]]; then
        return 0
      fi
    fi
    sleep 5
  done
  printf 'SCM build setting did not become %s in time.\n' "${expected}" >&2
  return 1
}

cleanup() {
  local status=$?
  trap - EXIT
  if [[ "${restore_build_setting}" == "true" ]]; then
    if ! az webapp config appsettings set --subscription "${SUBSCRIPTION}" \
      --resource-group "${RESOURCE_GROUP}" --name "${APP_NAME}" \
      --settings SCM_DO_BUILD_DURING_DEPLOYMENT=true --output none; then
      printf 'Could not restore SCM_DO_BUILD_DURING_DEPLOYMENT=true.\n' >&2
      status=1
    fi
  fi
  rm -rf -- "${temp_dir}"
  exit "${status}"
}

main() {
  if [[ "${1:-}" == "--help" || "${1:-}" == "-h" ]]; then
    printf 'Usage: %s\nPublishes to the production FediProfile App Service.\n' "${0##*/}"
    printf 'A private backup is saved in %s before deployment.\n' "${BACKUP_DIR}"
    return
  fi
  if (( $# != 0 )); then
    printf 'Unexpected argument: %s\n' "$1" >&2
    return 1
  fi

  local tool
  for tool in az base64 curl dotnet jq mktemp sha256sum tar zip; do
    if ! command -v "${tool}" >/dev/null; then
      printf 'Required command not found: %s\n' "${tool}" >&2
      return 1
    fi
  done

  umask 077
  local root remote_backup backup_file credentials auth build_setting
  root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
  temp_dir="$(mktemp -d)"
  restore_build_setting=false
  trap cleanup EXIT
  mkdir -p -- "${BACKUP_DIR}"
  chmod 700 "${BACKUP_DIR}"

  dotnet publish "${root}/src/FediProfile/FediProfile.csproj" \
    --configuration Release --output "${temp_dir}/publish"

  if [[ -d "${temp_dir}/publish/App_Data" ||
        -d "${temp_dir}/publish/wwwroot/profiles" ||
        -d "${temp_dir}/publish/wwwroot/uploads" ]]; then
    printf 'Publish output contains mutable application data; refusing deployment.\n' >&2
    return 1
  fi

  local landing
  while IFS= read -r -d '' landing; do
    rm -f -- "${landing}" "${landing}.br" "${landing}.gz"
  done < <(find "${temp_dir}/publish/wwwroot" -mindepth 2 -maxdepth 2 \
    -type f -name landing.html -print0)

  credentials="$(az webapp deployment list-publishing-credentials \
    --subscription "${SUBSCRIPTION}" --resource-group "${RESOURCE_GROUP}" \
    --name "${APP_NAME}" --output json)"
  auth="$(printf '%s' "${credentials}" | jq -erj \
    '.publishingUserName + ":" + .publishingPassword' | base64 | tr -d '\n')"
  unset credentials
  printf 'header = "Authorization: Basic %s"\n' "${auth}" > "${temp_dir}/curl.conf"
  unset auth

  remote_backup="/home/site/fediprofile-backup-$(date -u +%Y%m%dT%H%M%SZ)-$$.tar.gz"
  backup_file="${BACKUP_DIR}/${remote_backup##*/}"
  local payload command response remote_hash local_hash
  payload="$(base64 < <(cat <<'PY'
import json
import pathlib
import sqlite3
import sys
import tarfile
import tempfile
from contextlib import closing
from urllib.parse import quote

root = pathlib.Path("/home/site/wwwroot")
data = root / "App_Data"
archive = pathlib.Path(sys.argv[1])
if not data.is_dir():
    raise RuntimeError("Production App_Data directory was not found")
with tempfile.TemporaryDirectory(prefix="fediprofile-snapshot-") as directory:
    snapshot = pathlib.Path(directory)
    count = 0
    problems = []
    for path in sorted(data.rglob("*")):
        if path.is_dir():
            continue
        if not path.is_file() or path.is_symlink():
            raise RuntimeError(f"Unexpected data entry: {path}")
        if path.name.endswith((".db-wal", ".db-shm")):
            continue
        if path.suffix != ".db":
            raise RuntimeError(f"Unexpected data file: {path}")
        target = snapshot / path.relative_to(data)
        target.parent.mkdir(parents=True, exist_ok=True)
        uri = "file:" + quote(str(path)) + "?mode=ro"
        with closing(sqlite3.connect(uri, uri=True, timeout=30)) as source:
            with closing(sqlite3.connect(target)) as destination:
                source.backup(destination)
                result = destination.execute("PRAGMA integrity_check").fetchone()
                if result != ("ok",):
                    problems.append({"database": str(path.relative_to(data)), "error": result[0]})
        count += 1
    if count == 0:
        raise RuntimeError("No production databases found")
    def exclude_data(info):
        if info.name == "wwwroot/App_Data":
            return None
        return info
    with tarfile.open(archive, "x:gz") as bundle:
        bundle.add(root, arcname="wwwroot", filter=exclude_data)
        bundle.add(snapshot, arcname="wwwroot/App_Data")
print(json.dumps({"databases": count, "problems": problems}))
PY
  ) | tr -d '\n')"
  command="python3 -c \"exec(__import__('base64').b64decode('${payload}'))\" ${remote_backup}"
  response="$(jq -nc --arg command "${command}" \
    '{command:$command,dir:"/home/site"}' | curl --fail --silent --show-error \
    --max-time 1800 --config "${temp_dir}/curl.conf" \
    -H 'Content-Type: application/json' --data-binary @- "${SCM_URL}/api/command")"
  if [[ "$(jq -r '.ExitCode' <<< "${response}")" != "0" ]]; then
    jq -r '.Error' <<< "${response}" >&2
    printf 'Production backup failed; nothing was deployed.\n' >&2
    return 1
  fi
  local snapshot_report
  snapshot_report="$(jq -er '.Output | fromjson' <<< "${response}")"

  command="sha256sum ${remote_backup}"
  response="$(jq -nc --arg command "${command}" \
    '{command:$command,dir:"/home/site"}' | curl --fail --silent --show-error \
    --config "${temp_dir}/curl.conf" -H 'Content-Type: application/json' \
    --data-binary @- "${SCM_URL}/api/command")"
  if [[ "$(jq -r '.ExitCode' <<< "${response}")" != "0" ]]; then
    jq -r '.Error' <<< "${response}" >&2
    return 1
  fi
  remote_hash="$(jq -r '.Output' <<< "${response}" | cut -d ' ' -f 1)"
  curl --fail --silent --show-error --max-time 1800 \
    --config "${temp_dir}/curl.conf" \
    "${SCM_URL}/api/vfs/site/${remote_backup##*/}" --output "${backup_file}"
  local_hash="$(sha256sum "${backup_file}" | cut -d ' ' -f 1)"
  if [[ "${remote_hash}" != "${local_hash}" ]] || ! tar -tzf "${backup_file}" >/dev/null; then
    printf 'Backup verification failed; nothing was deployed. Remote copy: %s\n' \
      "${remote_backup}" >&2
    return 1
  fi
  printf 'Verified backup: %s\n' "${backup_file}"
  curl --fail --silent --show-error --config "${temp_dir}/curl.conf" \
    -H 'If-Match: *' -X DELETE \
    "${SCM_URL}/api/vfs/site/${remote_backup##*/}" >/dev/null

  if ! jq -e '.problems | length == 0' <<< "${snapshot_report}" >/dev/null; then
    printf 'Database integrity errors detected; nothing was deployed:\n' >&2
    jq -r '.problems[] | "\(.database): \(.error)"' <<< "${snapshot_report}" >&2
    return 1
  fi
  printf 'Checked %s SQLite databases.\n' "$(jq -r '.databases' <<< "${snapshot_report}")"

  local config
  for config in appsettings.json appsettings.Development.json; do
    curl --fail --silent --show-error --config "${temp_dir}/curl.conf" \
      "${SCM_URL}/api/vfs/site/wwwroot/${config}" \
      --output "${temp_dir}/publish/${config}"
  done
  (cd "${temp_dir}/publish" && zip -qr "${temp_dir}/app.zip" .)

  build_setting="$(az webapp config appsettings list \
    --subscription "${SUBSCRIPTION}" --resource-group "${RESOURCE_GROUP}" \
    --name "${APP_NAME}" --query "[?name=='SCM_DO_BUILD_DURING_DEPLOYMENT'].value | [0]" \
    --output tsv)"
  if [[ "${build_setting,,}" != "true" && "${build_setting,,}" != "false" ]]; then
    printf 'Unexpected remote build setting; refusing deployment.\n' >&2
    return 1
  fi

  if [[ "${build_setting,,}" == "true" ]]; then
    restore_build_setting=true
    az webapp config appsettings set --subscription "${SUBSCRIPTION}" \
      --resource-group "${RESOURCE_GROUP}" --name "${APP_NAME}" \
      --settings SCM_DO_BUILD_DURING_DEPLOYMENT=false --output none
    wait_for_build_setting false
  fi

  local deploy_status=0
  az webapp deploy --subscription "${SUBSCRIPTION}" \
    --resource-group "${RESOURCE_GROUP}" --name "${APP_NAME}" \
    --src-path "${temp_dir}/app.zip" --type zip --clean false \
    --restart true --output none || deploy_status=$?

  if [[ "${build_setting,,}" == "true" ]]; then
    if ! az webapp config appsettings set --subscription "${SUBSCRIPTION}" \
      --resource-group "${RESOURCE_GROUP}" --name "${APP_NAME}" \
      --settings SCM_DO_BUILD_DURING_DEPLOYMENT=true --output none; then
      printf 'Could not restore SCM_DO_BUILD_DURING_DEPLOYMENT=true.\n' >&2
      return 1
    fi
    restore_build_setting=false
    wait_for_build_setting true
  fi
  if (( deploy_status != 0 )); then
    printf 'Deployment failed; see verified backup at %s\n' "${backup_file}" >&2
    return "${deploy_status}"
  fi

  command="sha256sum /home/site/wwwroot/FediProfile.dll"
  response="$(jq -nc --arg command "${command}" \
    '{command:$command,dir:"/home/site"}' | curl --fail --silent --show-error \
    --config "${temp_dir}/curl.conf" -H 'Content-Type: application/json' \
    --data-binary @- "${SCM_URL}/api/command")"
  local_hash="$(sha256sum "${temp_dir}/publish/FediProfile.dll" | cut -d ' ' -f 1)"
  remote_hash="$(jq -r '.Output' <<< "${response}" | cut -d ' ' -f 1)"
  if [[ "$(jq -r '.ExitCode' <<< "${response}")" != "0" ||
        "${remote_hash}" != "${local_hash}" ]]; then
    printf 'Deployed application does not match the published build.\n' >&2
    return 1
  fi

  local host
  for host in fediprofile.azurewebsites.net hub.vocalcat.com \
    hub.communitycredentials.org me.maho.dev profile.stone-soup.ca; do
    curl --fail --silent --show-error --location --max-time 60 \
      "https://${host}/" --output /dev/null
    printf 'Verified: https://%s/\n' "${host}"
  done
}

main "$@"
