#!/usr/bin/env bash
# Build from source:
#   scripts/build-local.sh        everything: the AI mod, the .NET 10 search
#                                 host, the restoration mod, and platform helpers
#   scripts/build-local.sh host   the AI mod and the .NET 10 search host only
# Tools: distribution packages, or copies placed in .local
# (MinGW in .local/tools, nginx source in .local/nginx-*).
set -euo pipefail
ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$ROOT"
TOOLS="$ROOT/.local/tools/usr"
GCC_VERSION=16.2.1
NGINX_VERSION=1.30.5
export DOTNET_CLI_HOME="$ROOT/.local/dotnet"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_NOLOGO=1
mkdir -p dist

# Card tables and runtime data come from the user's client.
# A build writes only .local; setup installs the runtime files into the client.
if python3 -c 'import sys; sys.path.insert(0, "scripts"); import clientdata; sys.exit(not clientdata.DEFINITIONS.exists())'; then
  [[ -f data/cards/roles.json ]] || python3 scripts/card_roles.py
  python3 scripts/answer_kinds.py
  card_client="$(python3 -c 'import sys; sys.path.insert(0, "scripts"); import clientdata; print(clientdata.CLIENT)')"
  python3 scripts/install-card-data.py --client "$card_client" --out "$ROOT/.local/runtime-cards"
fi

# GwentHost.Core builds the GwentAI mod too (dist/GwentAI.dll, dist/host-core/).
core_build_args=(-c Release --ignore-failed-sources)
if [[ -n "${GWENT_ORT_PROVIDER:-${GWENT_V2_ORT_PROVIDER:-}}" ]]; then
  core_build_args+=("-p:V2OrtProvider=${GWENT_ORT_PROVIDER:-${GWENT_V2_ORT_PROVIDER}}")
fi
dotnet build GwentHost.Core/GwentHost.Core.csproj "${core_build_args[@]}"

# The build stamp: the commit and whether tracked files have uncommitted
# changes (game records do not count as changes).
if git rev-parse HEAD >/dev/null 2>&1; then
  if [[ -n "$(git status --porcelain --untracked-files=no -- ':(top)' \
        ':(top,exclude)data/*-games')" ]]; then
    dirty=true
  else
    dirty=false
  fi
  printf '{"commit": "%s", "dirty": %s, "built": "%s"}\n' "$(git rev-parse HEAD)" "$dirty" "$(date -Iseconds)" \
    > dist/host-core/build.json
fi

# Keep the host with its locally generated card data.
if [[ -d dist/host-core && -d .local/runtime-cards ]]; then
  mkdir -p dist/host-core/card-data
  cp .local/runtime-cards/{roles.json,answer-params.json,manifest.json} dist/host-core/card-data/
fi

# Compare this line with the card table hash in the release notes.
card_table() {
  [[ -f data/cards/roles.json ]] || return 0
  printf 'card table: sha256 %s\n' "$(python3 -c 'import hashlib, sys; print(hashlib.sha256(open(sys.argv[1], "rb").read()).hexdigest()[:16])' data/cards/roles.json)"
}
if [[ "${1:-}" == host ]]; then
  printf '\nBuilt the AI mod and the .NET 10 search host.\n'
  card_table
  exit 0
fi

dotnet build server/GwentBetaRestorationMod/GwentBetaRestorationMod.csproj -c Release --ignore-failed-sources

if [[ -x "$TOOLS/bin/x86_64-w64-mingw32-gcc" ]]; then
  CC=("$TOOLS/bin/x86_64-w64-mingw32-gcc"
      -B "$TOOLS/libexec/gcc/x86_64-w64-mingw32/$GCC_VERSION/"
      -B "$TOOLS/lib/gcc/x86_64-w64-mingw32/$GCC_VERSION/"
      -B "$TOOLS/x86_64-w64-mingw32/bin/"
      -I "$TOOLS/x86_64-w64-mingw32/sys-root/mingw/include"
      -L "$TOOLS/x86_64-w64-mingw32/sys-root/mingw/lib")
elif command -v x86_64-w64-mingw32-gcc >/dev/null; then
  CC=(x86_64-w64-mingw32-gcc)
else
  echo 'build-local: no MinGW compiler (x86_64-w64-mingw32-gcc); run scripts/setup.sh --play' >&2
  exit 1
fi
"${CC[@]}" -O2 -Wall -Wextra server/comet-main/dummy-service/communication_wine.c \
  -o dist/GalaxyCommunication.exe -ladvapi32 -mwindows -Wl,--no-insert-timestamp
"${CC[@]}" -O2 -Wall -Wextra platform/netprobe.c -o dist/netprobe.exe -lws2_32 -Wl,--no-insert-timestamp
# Windows: name routing inside the client's process and the plugin that loads it.
"${CC[@]}" -O2 -Wall -Wextra -shared platform/windows/session_net.c -o dist/session_net.dll \
  -lws2_32 -lpsapi -lcrypt32 -s -Wl,--no-insert-timestamp
dotnet build platform/windows/SessionNet/GwentSessionNet.csproj -c Release --ignore-failed-sources
if [[ "$(uname -s)" == Darwin ]]; then
  # Wine on macOS is an x86_64 program (Rosetta 2 on Apple silicon).
  # The install name is the bare file name so a released binary carries no machine path.
  clang -arch x86_64 -O2 -Wall -Wextra -dynamiclib platform/macos/session_net.c \
    -install_name session_net.dylib -o dist/session_net.dylib
fi

# A distribution nginx needs no build (scripts/local_session.py finds it).
if [[ ! -x "$ROOT/.local/nginx/sbin/nginx" ]] && ! command -v nginx >/dev/null && [[ ! -x /usr/sbin/nginx ]]; then
  if [[ ! -d "$ROOT/.local/nginx-$NGINX_VERSION" ]]; then
    echo 'build-local: no nginx; install your distribution nginx package' >&2
    exit 1
  fi
  (cd "$ROOT/.local/nginx-$NGINX_VERSION"
   ./configure --with-cc=/usr/bin/gcc --prefix="$ROOT/.local/nginx" \
     --with-http_ssl_module --with-http_v2_module
   make -j "${GWENT_BUILD_JOBS:-8}"
   make install)
fi
printf '\nBuilt the AI mod, .NET 10 search host, restoration mod and Galaxy helper.\n'
card_table
