#!/usr/bin/env bash
# Starts the Nachos API (in-memory provider) for the upstream-SDK conformance suites and writes the suites' environment
# file. With --run it also runs both suites and always tears the API down; without it, the API stays up until this
# script is interrupted. Twin: Start-NachosForConformance.ps1.
#
# Auth is strict by default: the script starts the API with authentication enforced and probes it with an admin key.
# If the probe is refused it prints an error and exits non-zero before any suite runs, so a CI gate cannot go green
# on an authentication regression. --require-auth selects that default explicitly, so a CI line documents itself
# (`--run --require-auth`); combining it with --allow-auth-disabled is a usage error (exit 2).
#
# --allow-auth-disabled is the development-only escape hatch for a branch where auth is not published yet. It applies
# only to the two answers a fail-closed API gives (HTTP 401 or 501 from the probe): the script then restarts the API
# with authentication disabled (allowed in Development only) and records NACHOS_AUTH_MODE=disabled, so the scoped-key
# scenario reports "not executed" rather than passing against an open server. Any other probe result (a 5xx, a
# refused connection, a timeout) is a hard failure with or without the flag.
#
# Hermetic: every dotnet process that can start application code runs inside an allow-listed environment, so an ambient
# SQL, Key Vault, Entra, Azure, auth or telemetry setting cannot redirect or break the in-memory, offline run. That
# includes the builds: building src/Nachos.Api runs its OpenAPI document generation, which starts the application's
# startup code. Variables not on the lists below are dropped (unset; the signing secret never reaches a command line).
#   * API and CLI (runtime) steps see: PATH, HOME, DOTNET_ROOT, LANG, LC_ALL, TMPDIR, TEMP, TMP (the last two are what
#     Windows Git Bash gives dotnet for scratch space), DOTNET_CLI_TELEMETRY_OPTOUT=1,
#     DOTNET_NOLOGO=1, plus the synthetic settings this script sets itself (ASPNETCORE_ENVIRONMENT, ASPNETCORE_URLS,
#     Nachos__Auth__*; the CLI gets only the signing secret variable).
#   * build steps (dotnet build, dotnet msbuild -getProperty) see the runtime list plus, only when set, package-feed
#     access: HTTP_PROXY, HTTPS_PROXY, NO_PROXY, ALL_PROXY and their lower-case forms, SSL_CERT_FILE, SSL_CERT_DIR,
#     REQUESTS_CA_BUNDLE, NUGET_PACKAGES, NUGET_HTTP_CACHE_PATH, DOTNET_NUGET_SIGNATURE_VERIFICATION, DOTNET_CLI_HOME,
#     and on Git Bash the Windows profile directories needed by NuGet.
#     Never Nachos__*, ConnectionStrings__*, SQLAZURECONNSTR_*, SQLCONNSTR_*, AZURE_*, ASPNETCORE_*, DOTNET_ENVIRONMENT,
#     DOTNET_STARTUP_HOOKS, APPLICATIONINSIGHTS_* or OTEL_*.
#   * builds also never reuse shared build servers, MSBuild worker nodes or the Roslyn compiler server
#     (--disable-build-servers -m:1 -nr:false -p:UseSharedCompilation=false), because a worker started earlier keeps
#     the environment it was started with. The launcher never stops other processes' build servers (no
#     `dotnet build-server shutdown`: the host may be shared).
#   * the suites (pip, npm, pytest, node) keep the caller's environment, plus the NACHOS_* settings from the env file.
#
# Usage: start-nachos-for-conformance.sh [--run] [--require-auth | --allow-auth-disabled] [--env-file PATH] [--timeout SECONDS]
set -euo pipefail

usage() { sed -n '/^# Usage:/s/^# //p' "${BASH_SOURCE[0]}" >&2; }

run=0
require_auth=0
allow_auth_disabled=0
env_file=""
timeout_seconds=90
while [[ $# -gt 0 ]]; do
  case "$1" in
    --run) run=1; shift ;;
    --require-auth) require_auth=1; shift ;;
    --allow-auth-disabled) allow_auth_disabled=1; shift ;;
    --env-file) env_file="${2:?--env-file needs a path}"; shift 2 ;;
    --timeout) timeout_seconds="${2:?--timeout needs a number of seconds}"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "error: unknown argument '$1'" >&2; usage; exit 2 ;;
  esac
done
if ((require_auth && allow_auth_disabled)); then
  echo "error: --require-auth and --allow-auth-disabled contradict each other; pass at most one" >&2
  usage
  exit 2
fi
[[ "$timeout_seconds" =~ ^[0-9]+$ ]] || { echo "error: --timeout must be a whole number of seconds" >&2; exit 2; }

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
umask 077
work_dir="$(mktemp -d "${TMPDIR:-/tmp}/nachos-conformance.XXXXXX")"
env_file="${env_file:-$work_dir/conformance.env}"
api_log="$work_dir/api.log"
api_pid=""

stop_api() {
  [[ -n "$api_pid" ]] || return 0
  if kill -0 "$api_pid" 2>/dev/null; then
    kill "$api_pid" 2>/dev/null || true
    for _ in $(seq 1 100); do
      kill -0 "$api_pid" 2>/dev/null || break
      sleep 0.1
    done
    kill -9 "$api_pid" 2>/dev/null || true
  fi
  wait "$api_pid" 2>/dev/null || true
  api_pid=""
}

cleanup() {
  stop_api
  rm -rf "$work_dir"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

fail() { echo "error: $*" >&2; exit 1; }

# Replaces the calling process (call it inside a subshell) with "$2…" running under the allow-listed environment.
# $1 names the extra variables to keep, space separated. Variables are unset rather than passed to `env -i` so that
# the signing secret never appears on a command line, and exported shell functions are dropped too.
hermetic_exec() {
  local keep=" PATH HOME DOTNET_ROOT DOTNET_CLI_TELEMETRY_OPTOUT DOTNET_NOLOGO LANG LC_ALL TMPDIR TEMP TMP $1 "
  shift
  local name
  for name in $(compgen -e); do
    [[ "$keep" == *" $name "* ]] || unset "$name" 2>/dev/null || true
  done
  for name in $(compgen -A function); do
    unset -f "$name"
  done
  export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
  exec "$@"
}

# What a build step may additionally see (package-feed access only), when the caller has it set.
build_environment="HTTP_PROXY HTTPS_PROXY NO_PROXY ALL_PROXY http_proxy https_proxy no_proxy all_proxy SSL_CERT_FILE SSL_CERT_DIR REQUESTS_CA_BUNDLE NUGET_PACKAGES NUGET_HTTP_CACHE_PATH DOTNET_NUGET_SIGNATURE_VERIFICATION DOTNET_CLI_HOME"
venv_python="$work_dir/venv/bin/python"
case "$(uname -s)" in
  MINGW*|MSYS*)
    build_environment+=" USERPROFILE APPDATA LOCALAPPDATA ProgramData"
    venv_python="$work_dir/venv/Scripts/python.exe"
    ;;
esac

# Build once; the output paths are asked of MSBuild rather than guessed. Builds never reuse shared build servers, MSBuild
# worker nodes or the Roslyn compiler server: a worker started earlier keeps the environment it was started with, so
# it could carry an ambient SQL/auth setting (or lack a needed one) into the "hermetic" build.
no_shared_workers=(--disable-build-servers -m:1 -nr:false -p:UseSharedCompilation=false)
build_output() (
  hermetic_exec "$build_environment" dotnet msbuild "$repo_root/src/$1/$1.csproj" -p:Configuration=Release -getProperty:TargetPath \
    "${no_shared_workers[@]}" | tr -d '\r'
)
build_project() (
  hermetic_exec "$build_environment" dotnet build "$repo_root/src/$1/$1.csproj" -c Release -v q --nologo \
    "${no_shared_workers[@]}" >&2
)
build_project Nachos.Api || fail "building Nachos.Api failed"
build_project Nachos.Cli || fail "building Nachos.Cli failed"
api_dll="$(build_output Nachos.Api)"
cli_dll="$(build_output Nachos.Cli)"

# The signing secret is exported only into the API and CLI processes below; it is never printed or written.
conformance_secret="$(openssl rand -base64 32)"

mint_key() (
  export NACHOS_CONFORMANCE_SECRET="$conformance_secret"
  hermetic_exec "NACHOS_CONFORMANCE_SECRET" \
    dotnet "$cli_dll" keys create --signing-secret-env NACHOS_CONFORMANCE_SECRET --kid dev "$@"
)

# Starts the API on a kernel-chosen port (no race for a free one) and waits for /health/ready.
# Sets api_pid and base_url.
start_api() {
  local auth_enabled="$1"
  : > "$api_log"
  (
    cd "$(dirname "$api_dll")"
    export ASPNETCORE_ENVIRONMENT=Development
    export ASPNETCORE_URLS="http://127.0.0.1:0"
    export Nachos__Auth__Enabled="$auth_enabled"
    export Nachos__Auth__NachosKey__Keys__0__Kid=dev
    export Nachos__Auth__NachosKey__Keys__0__Secret="$conformance_secret"
    hermetic_exec "ASPNETCORE_ENVIRONMENT ASPNETCORE_URLS Nachos__Auth__Enabled Nachos__Auth__NachosKey__Keys__0__Kid Nachos__Auth__NachosKey__Keys__0__Secret" \
      dotnet "$api_dll"
  ) >"$api_log" 2>&1 &
  api_pid=$!

  local deadline=$((SECONDS + timeout_seconds))
  base_url=""
  while ((SECONDS < deadline)); do
    kill -0 "$api_pid" 2>/dev/null || { tail -n 20 "$api_log" >&2; fail "the API exited during startup"; }
    if [[ -z "$base_url" ]]; then
      base_url="$(grep -o -m1 'http://127\.0\.0\.1:[0-9]*' "$api_log" || true)"
    fi
    if [[ -n "$base_url" ]] && curl -fsS -o /dev/null --max-time 2 "$base_url/health/ready" 2>/dev/null; then
      return 0
    fi
    sleep 0.2
  done
  tail -n 20 "$api_log" >&2
  fail "the API was not ready within ${timeout_seconds}s"
}

admin_key="$(mint_key --admin)"
peer_key="$(mint_key --workspace conformance-auth --peer member)"

# The key travels on curl's stdin (-K -), not its command line.
admin_status() {
  printf 'header = "Authorization: Bearer %s"\n' "$admin_key" |
    curl -sS -o /dev/null -w '%{http_code}' --max-time 5 -K - -X POST \
      -H 'Content-Type: application/json' -d '{}' "$base_url/v3/workspaces/list" || true
}

auth_mode=enforced
start_api true
probe_status="$(admin_status)"
case "$probe_status" in
  200) ;;
  401|501)
    # The two answers a fail-closed API gives (401: the placeholder gate; 501: auth routes not implemented).
    if ((allow_auth_disabled == 0)); then
      echo "error: authentication does not work: the API answered an admin key with HTTP $probe_status instead of 200." >&2
      echo "       No suite was run. Pass --allow-auth-disabled only while auth is not published on this branch." >&2
      exit 1
    fi
    echo "note: the API answered an admin key with HTTP $probe_status; --allow-auth-disabled restarts it with authentication disabled (scoped-key scenario will not execute)" >&2
    stop_api
    auth_mode=disabled
    start_api false
    ;;
  *)
    # A 5xx, a refused connection (000) or a timeout is a broken API, not an unpublished feature: no fallback.
    echo "error: the authentication probe got HTTP $probe_status (000 means no answer); only 401 or 501 count as 'auth not published', so --allow-auth-disabled does not apply." >&2
    exit 1
    ;;
esac

{
  printf 'NACHOS_BASE_URL=%s\n' "$base_url"
  printf 'NACHOS_AUTH_MODE=%s\n' "$auth_mode"
  printf 'NACHOS_ADMIN_KEY=%s\n' "$admin_key"
  printf 'NACHOS_PEER_KEY=%s\n' "$peer_key"
  printf 'NACHOS_AUTH_WORKSPACE=conformance-auth\n'
  printf 'NACHOS_AUTH_PEER=member\n'
} > "$env_file"
chmod 600 "$env_file"
echo "Nachos is ready at $base_url (auth: $auth_mode); environment file: $env_file" >&2

if ((run == 0)); then
  echo "Press Ctrl+C to stop the API." >&2
  wait "$api_pid" || true
  exit 0
fi

# Both suites always run, so one language's failure does not hide the other's.
status=0
python_dir="$repo_root/test/conformance/python"
typescript_dir="$repo_root/test/conformance/typescript"

# The suites append one JSON line per SDK call to NACHOS_SDK_RESULTS. A caller-supplied path is passed through
# unchanged (not truncated, printed or deleted); otherwise the launcher owns an empty file in its work directory,
# which the EXIT trap removes with the directory.
sdk_results_owned=0
if [[ -z "${NACHOS_SDK_RESULTS:-}" ]]; then
  NACHOS_SDK_RESULTS="$work_dir/sdk-results.jsonl"
  : > "$NACHOS_SDK_RESULTS"
  sdk_results_owned=1
fi
export NACHOS_SDK_RESULTS

echo "== Python (honcho-ai) ==" >&2
if python3 -m venv "$work_dir/venv" &&
   "$venv_python" -m pip install -q --disable-pip-version-check --require-hashes -r "$python_dir/requirements.lock"; then
  (cd "$python_dir" && set -a && . "$env_file" && set +a && "$venv_python" -m pytest -rs) || status=1
else
  echo "error: installing the Python suite failed" >&2; status=1
fi

echo "== TypeScript (@honcho-ai/sdk) ==" >&2
if (cd "$typescript_dir" && npm ci --ignore-scripts --no-audit --no-fund --silent); then
  (cd "$typescript_dir" && set -a && . "$env_file" && set +a && node --test --test-reporter=spec) || status=1
else
  echo "error: installing the TypeScript suite failed" >&2; status=1
fi

# Printed even when a suite failed; the suites' exit status is kept.
if ((sdk_results_owned)); then
  echo "== SDK call records =="
  cat "$NACHOS_SDK_RESULTS" || true
fi

exit "$status"
