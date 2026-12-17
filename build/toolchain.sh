# Local prerequisites shared by the full gate and focused checks. Linux or macOS.
case "$(uname -s)" in
  Linux) ;;
  Darwin)
    # The browser checks use an installed browser. macOS keeps it inside an application bundle.
    if [[ -z "${CHROME_BIN:-}" && ! -x "${CHROME_PATH:-}" && ! -x "${PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH:-}" ]]; then
      for candidate in "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome" \
                       "/Applications/Chromium.app/Contents/MacOS/Chromium"; do
        if [[ -x "$candidate" ]]; then
          export CHROME_BIN="$candidate"
          break
        fi
      done
    fi ;;
  *)
    echo "Full verification requires Linux or macOS." >&2
    exit 2 ;;
esac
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
printf 'local verification revision=%s\n' "$(git rev-parse HEAD)"
node -v
npm -v
python3 --version
dotnet --version
command -v zsh >/dev/null || { echo "zsh is required for the terminal checks." >&2; exit 2; }
# #123: the legacy-reuse step compiles Longe.Subprocess.Local's process-group helper. Report it before step one.
command -v cc >/dev/null || {
  echo "A C compiler (cc) is required: the legacy-reuse step builds the process-group helper of Longe.Subprocess.Local." >&2
  exit 2
}
node -e 'if (+process.versions.node.split(".")[0] < 24) throw Error("Node 24 or higher required")'
python3 -c 'import sys; sys.exit(0 if sys.version_info >= (3,11) else 1)'
