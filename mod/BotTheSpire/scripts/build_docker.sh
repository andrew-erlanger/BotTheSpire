#!/usr/bin/env bash
# Cross-compile BotTheSpire locally on macOS/Linux using Docker (.NET 9.0 SDK)
# for STS2 v0.115.0, v0.114.0, and v0.111.1 into mod/BotTheSpire/dist/.
# Zero remote SSH dependencies — mounts local repo/worktree, .local/sts2-refs/,
# mod/SpireAdvisor/mod/HostSrc, and persists NuGet cache in .local/nuget-cache/.
#
# Set WORKSHOP_BUILD=1 to also build 100% pure-C# Steam Workshop artifacts
# (zero Process.Start, zero System.Net.Sockets, zero DllImport, zero unsafe).
# Optional env overrides:
#   STS2_REFS_ROOT       Path to refs-{v0115,v0114,v0111} + vocab (default: .local/sts2-refs)
#   SPIRE_HOST_SRC       Path to SpireAdvisor HostSrc (default: mod/SpireAdvisor/mod/HostSrc)
#   NUGET_CACHE_DIR      Path to persistent NuGet cache (default: .local/nuget-cache)
#   DOTNET_DOCKER_IMAGE  Docker SDK image (default: mcr.microsoft.com/dotnet/sdk:9.0)
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
MOD_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
WORK_ROOT="$(cd "$MOD_ROOT/../.." && pwd)"
WORKSHOP_BUILD="${WORKSHOP_BUILD:-0}"
DOCKER_IMAGE="${DOTNET_DOCKER_IMAGE:-mcr.microsoft.com/dotnet/sdk:9.0}"
GIT_SHA="$(git -C "$WORK_ROOT" rev-parse --short HEAD 2>/dev/null || echo dev)"
if [[ ! "$GIT_SHA" =~ ^[0-9a-fA-F]{7,40}$ ]]; then
  GIT_SHA="dev"
fi

# Single-source mod version: root VERSION file -> BotTheSpire.json "version" -> 0.3.0
BTS_MOD_VER=""
if [[ -f "$WORK_ROOT/VERSION" ]]; then
  BTS_MOD_VER="$(tr -d '[:space:]' < "$WORK_ROOT/VERSION" | sed 's/^[vV]//')"
fi
if [[ -z "$BTS_MOD_VER" && -f "$MOD_ROOT/BotTheSpire.json" ]]; then
  BTS_MOD_VER="$(python3 -c 'import json,sys; print(str(json.load(open(sys.argv[1])).get("version","")).strip().lstrip("vV"))' "$MOD_ROOT/BotTheSpire.json" 2>/dev/null || true)"
fi
if [[ -z "$BTS_MOD_VER" ]]; then
  BTS_MOD_VER="0.3.0"
fi
BTS_NUMERIC_VER="$(printf '%s' "$BTS_MOD_VER" | sed -E 's/^([0-9]+\.[0-9]+\.[0-9]+).*/\1/')"
if [[ ! "$BTS_NUMERIC_VER" =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
  BTS_NUMERIC_VER="0.3.0"
fi

# Resolve main repo root so gitignored .local/sts2-refs & mod/SpireAdvisor work in git worktrees too.
COMMON_GIT_DIR="$(git -C "$WORK_ROOT" rev-parse --git-common-dir 2>/dev/null || true)"
if [[ -n "$COMMON_GIT_DIR" ]]; then
  if [[ "$COMMON_GIT_DIR" != /* ]]; then
    COMMON_GIT_DIR="$WORK_ROOT/$COMMON_GIT_DIR"
  fi
  MAIN_REPO_ROOT="$(cd "$COMMON_GIT_DIR/.." && pwd)"
else
  MAIN_REPO_ROOT="$WORK_ROOT"
fi

if [[ -n "${STS2_REFS_ROOT:-}" ]]; then
  REFS_ROOT="$STS2_REFS_ROOT"
elif [[ -d "$WORK_ROOT/.local/sts2-refs" ]]; then
  REFS_ROOT="$WORK_ROOT/.local/sts2-refs"
else
  REFS_ROOT="$MAIN_REPO_ROOT/.local/sts2-refs"
fi

if [[ -n "${SPIRE_HOST_SRC:-}" ]]; then
  HOST_SRC_DIR="$SPIRE_HOST_SRC"
elif [[ -d "$WORK_ROOT/mod/SpireAdvisor/mod/HostSrc" ]]; then
  HOST_SRC_DIR="$WORK_ROOT/mod/SpireAdvisor/mod/HostSrc"
else
  HOST_SRC_DIR="$MAIN_REPO_ROOT/mod/SpireAdvisor/mod/HostSrc"
fi

NUGET_CACHE_DIR="${NUGET_CACHE_DIR:-$MAIN_REPO_ROOT/.local/nuget-cache}"
mkdir -p "$NUGET_CACHE_DIR" "$MOD_ROOT/dist"

for req_dir in refs-v0115 refs-v0114 refs-v0111 vocab; do
  if [[ ! -d "$REFS_ROOT/$req_dir" ]]; then
    echo "Error: missing STS2 references directory '$REFS_ROOT/$req_dir'." >&2
    echo "Set STS2_REFS_ROOT or populate $MAIN_REPO_ROOT/.local/sts2-refs/." >&2
    exit 1
  fi
done

if [[ ! -d "$HOST_SRC_DIR" ]]; then
  echo "Error: missing SpireAdvisor HostSrc directory '$HOST_SRC_DIR'." >&2
  echo "Set SPIRE_HOST_SRC or ensure mod/SpireAdvisor/mod/HostSrc exists." >&2
  exit 1
fi

PIN_FILE="$SCRIPT_DIR/spireadvisor.pin"
if [[ "${ALLOW_UNPINNED_HOSTSRC:-0}" != "1" ]]; then
  if [[ ! -f "$PIN_FILE" ]]; then
    echo "Error: missing HostSrc pin file '$PIN_FILE'." >&2
    exit 1
  fi
  EXPECTED_HOSTSRC_SHA="$(grep -vE '^[[:space:]]*(#|$)' "$PIN_FILE" | head -n 1 | tr -d '[:space:]')"
  if [[ ! "$EXPECTED_HOSTSRC_SHA" =~ ^[0-9a-fA-F]{40}$ ]]; then
    echo "Error: invalid commit SHA '$EXPECTED_HOSTSRC_SHA' in '$PIN_FILE'." >&2
    exit 1
  fi
  ACTUAL_HOSTSRC_SHA="$(git -C "$HOST_SRC_DIR" rev-parse HEAD 2>/dev/null || true)"
  if [[ -z "$ACTUAL_HOSTSRC_SHA" ]]; then
    echo "Error: HostSrc '$HOST_SRC_DIR' is not a git checkout; cannot verify pin '$EXPECTED_HOSTSRC_SHA'." >&2
    echo "Set ALLOW_UNPINNED_HOSTSRC=1 only for intentional unpinned upgrades." >&2
    exit 1
  fi
  if [[ "$ACTUAL_HOSTSRC_SHA" != "$EXPECTED_HOSTSRC_SHA" ]]; then
    echo "Error: SpireAdvisor HostSrc commit mismatch!" >&2
    echo "  Expected (spireadvisor.pin): $EXPECTED_HOSTSRC_SHA" >&2
    echo "  Actual   ($HOST_SRC_DIR): $ACTUAL_HOSTSRC_SHA" >&2
    echo "Checkout the pinned commit, or set ALLOW_UNPINNED_HOSTSRC=1 and update spireadvisor.pin for an intentional upgrade." >&2
    exit 1
  fi
fi

if ! command -v docker >/dev/null 2>&1; then
  echo "Error: docker CLI not found. Start Docker Desktop on Mac and retry." >&2
  exit 1
fi

echo "Compiling BotTheSpire locally in Docker ($DOCKER_IMAGE) for v0.115.0, v0.114.0, and v0.111.1 (WORKSHOP_BUILD=$WORKSHOP_BUILD)..."
echo "  Workspace : $WORK_ROOT"
echo "  Refs      : $REFS_ROOT"
echo "  HostSrc   : $HOST_SRC_DIR"
echo "  NuGet     : $NUGET_CACHE_DIR"
echo "  Mod Ver   : $BTS_MOD_VER"
echo "  Git SHA   : $GIT_SHA"

docker run --rm --cpus=4 \
  -e "BTS_GIT_SHA=$GIT_SHA" \
  -e "BTS_MOD_VER=$BTS_MOD_VER" \
  -e "BTS_NUMERIC_VER=$BTS_NUMERIC_VER" \
  -v "$WORK_ROOT:/workspace" \
  -v "$REFS_ROOT:/refs:ro" \
  -v "$HOST_SRC_DIR:/hostsrc:ro" \
  -v "$NUGET_CACHE_DIR:/root/.nuget/packages" \
  "$DOCKER_IMAGE" bash -c '
set -euo pipefail
cd /workspace/mod/BotTheSpire
PURECS=/workspace/mod/BotTheSpire.PureCs

build_target() {
  local tag="$1" ref="$2" def="$3" ws="$4" out="$5"
  echo "=== Building BotTheSpire ($tag, ver=${BTS_MOD_VER}+${BTS_GIT_SHA}, workshop=$ws) ==="
  local extra=(
    -p:Sts2RefsDir="$ref"
    -p:SpireHostObsSrc=/hostsrc
    -p:PureCsSrcDir="$PURECS"
    -p:Version="$BTS_NUMERIC_VER"
    -p:AssemblyVersion="${BTS_NUMERIC_VER}.0"
    -p:FileVersion="${BTS_NUMERIC_VER}.0"
    -p:SourceRevisionId="$BTS_GIT_SHA"
    -p:IncludeSourceRevisionInInformationalVersion=false
    -p:InformationalVersion="${BTS_MOD_VER}+${BTS_GIT_SHA}"
  )
  if [[ -n "$def" ]]; then extra+=(-p:Sts2Define="$def"); fi
  if [[ "$ws" == "1" ]]; then extra+=(-p:WorkshopBuild=true); fi
  rm -rf "$out"
  dotnet build BotTheSpire.csproj -c Release "${extra[@]}" -o "$out" --nologo -v minimal
  cp BotTheSpire.json "$out/"
  mkdir -p "$out/vocab"
  cp -r /refs/vocab/* "$out/vocab/"
}

build_target v0.115.0 /refs/refs-v0115 STS2_V0115 0 /workspace/mod/BotTheSpire/dist/BotTheSpire-v0115
build_target v0.114.0 /refs/refs-v0114 ""         0 /workspace/mod/BotTheSpire/dist/BotTheSpire-v0114
build_target v0.111.1 /refs/refs-v0111 STS2_V0111 0 /workspace/mod/BotTheSpire/dist/BotTheSpire-v0111

if [[ "'"$WORKSHOP_BUILD"'" == "1" ]]; then
  build_target v0.115.0 /refs/refs-v0115 STS2_V0115 1 /workspace/mod/BotTheSpire/dist/BotTheSpire-Workshop-v0115
  build_target v0.114.0 /refs/refs-v0114 ""         1 /workspace/mod/BotTheSpire/dist/BotTheSpire-Workshop-v0114
  build_target v0.111.1 /refs/refs-v0111 STS2_V0111 1 /workspace/mod/BotTheSpire/dist/BotTheSpire-Workshop-v0111
fi
'

echo "All BotTheSpire builds succeeded -> $MOD_ROOT/dist/"
