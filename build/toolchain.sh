# Sourced on a calltable Linux worker. Only use installed toolchains.
if [[ -z "${CALLTABLE_JOB_ID:-}" ]] || [[ "$(uname -s)" != Linux ]]; then
  echo "Use ct run verify from the project root (longe, linux)." >&2
  exit 2
fi
export PATH="$HOME/.elan/bin:$PATH"
if ! command -v dotnet >/dev/null && [[ -x "$HOME/.dotnet/dotnet" ]]; then
  export PATH="$HOME/.dotnet:$PATH"
  export DOTNET_ROOT="$HOME/.dotnet"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 PYTHONDONTWRITEBYTECODE=1
export PLAYWRIGHT_SKIP_BROWSER_DOWNLOAD=1
export npm_config_audit=false npm_config_fund=false npm_config_fetch_retries=1
report="$PWD/artifacts/verification"
mkdir -p "$report"
printf 'calltable=%s revision=%s\n' "$CALLTABLE_JOB_ID" "$(git rev-parse HEAD)"
node -v
npm -v
python3 --version
dotnet --version
node -e 'if (+process.versions.node.split(".")[0] < 24) throw Error("Node 24 or higher required")'
python3 -c 'import sys; sys.exit(0 if sys.version_info >= (3,11) else 1)'
