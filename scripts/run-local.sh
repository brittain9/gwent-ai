#!/usr/bin/env bash
set -euo pipefail
ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)"
[[ -x "$ROOT/.venv/bin/python" ]] || { echo 'run-local: no .venv; run scripts/setup.sh --play' >&2; exit 1; }
source "$ROOT/scripts/lib/playtest-env.sh"
playtest_env "$ROOT"
# Emotes, Arena and local Casual are on unless the saved settings turn them off.
export GWENT_AI_EMOTES="${GWENT_AI_EMOTES:-1}"
export GWENT_AI_ARENA="${GWENT_AI_ARENA:-1}"
export GWENT_AI_CASUAL="${GWENT_AI_CASUAL:-1}"
# The opponent's human look (name, avatar, border, title) is off unless set to 1.
export GWENT_AI_PROFILES="${GWENT_AI_PROFILES:-0}"

# Practice games are recorded in data/human-games; the sandbox needs the directory.
mkdir -p "$ROOT/data/human-games"
# The Python program that runs the session in the sandbox: scripts/local_session.py,
# or another that extends it (GWENT_SESSION_PROGRAM, relative to the project root).
export GWENT_SESSION_PROGRAM="${GWENT_SESSION_PROGRAM:-scripts/local_session.py}"

if [[ "$(uname -s)" == Darwin ]]; then
    # Wine: GWENT_WINE_ROOT, else a local msync/crossover build if present, else .local/wine-macos.
    if [[ -n "${GWENT_WINE_ROOT:-}" ]]; then
        WINE_ROOT="$GWENT_WINE_ROOT"
    elif [[ -x "$ROOT/.local/wine-crossover-macos/bin/wine" ]]; then
        WINE_ROOT="$ROOT/.local/wine-crossover-macos"
        export GWENT_WINE_MSYNC="${GWENT_WINE_MSYNC:-1}"
    else
        WINE_ROOT="$ROOT/.local/wine-macos"
    fi
    [[ -x "$WINE_ROOT/bin/wine" ]] || { echo "run-local: no Wine at $WINE_ROOT; run scripts/setup.sh --play" >&2; exit 1; }
    [[ -f "$ROOT/dist/session_net.dylib" ]] || { echo 'run-local: no dist/session_net.dylib; run scripts/build-local.sh' >&2; exit 1; }
    if [[ -n "${GWENT_EPHEMERAL:-}" ]]; then
        echo 'run-local: GWENT_EPHEMERAL needs overlay mounts, which macOS does not offer; run one session at a time' >&2
        exit 1
    fi
    CLIENT="$(cd -- "$ROOT/../client" 2>/dev/null && pwd -P)" \
      || { echo "run-local: no client at $ROOT/../client; see the install guide" >&2; exit 1; }
    # The kernel confines the session and everything it starts to loopback
    # networking and writes to .runtime, the client and data/human-games
    # (platform/macos/session.sb). Its rules match real paths, without symlinks.
    cd "$ROOT"
    exec sandbox-exec -D RUNTIME="$ROOT/.runtime" -D CLIENT="$CLIENT" \
      -D GAMES="$ROOT/data/human-games" \
      -f "$ROOT/platform/macos/session.sb" \
      env HOME="$ROOT/.runtime/home" WINEPREFIX="$ROOT/.runtime/wine" \
          GWENT_WINE_ROOT="$WINE_ROOT" GWENT_SANDBOX=sandbox-exec \
      "$ROOT/.venv/bin/python" "$GWENT_SESSION_PROGRAM" "$@"
fi

# Wine: GWENT_WINE_ROOT, else a copy in .local, else the distribution's (the prefix above its bin/wine).
if [[ -n "${GWENT_WINE_ROOT:-}" ]]; then
    WINE_ROOT="$GWENT_WINE_ROOT"
elif [[ -x "$ROOT/.local/wine-fedora/usr/bin/wine64" ]]; then
    WINE_ROOT="$ROOT/.local/wine-fedora/usr"
elif command -v wine >/dev/null; then
    WINE_ROOT="$(dirname "$(dirname "$(readlink -f "$(command -v wine)")")")"
else
    echo 'run-local: Wine not found; see the install guide' >&2
    exit 1
fi
export GWENT_WINE_ROOT="$WINE_ROOT"
export GWENT_PROJECT_ROOT="$ROOT"
# All network and hostname changes are confined to child namespaces.
# GWENT_EPHEMERAL=1 keeps every write out of the tree, except to the directories
# in GWENT_EPHEMERAL_KEEP (separated by colons).
exec unshare --user --map-root-user --net bash -c '
    set -euo pipefail
    ip link set lo up
    # The client may be a symlink (a checkout that links it from another
    # one); bwrap mounts onto the real directory only.
    client="$(readlink -f "$(dirname "$GWENT_PROJECT_ROOT")/client")"
    writable=("$GWENT_PROJECT_ROOT/.runtime" "$client")
    mounts=()
    for dir in "${writable[@]}"; do
        if [[ -n "${GWENT_EPHEMERAL:-}" ]]; then
            # Private copy-on-write view, discarded on exit, so several
            # sessions can share one prefix, client and database.
            mounts+=(--overlay-src "$dir" --tmp-overlay "$dir")
        else
            mounts+=(--bind "$dir" "$dir")
        fi
    done
    if [[ -n "${GWENT_EPHEMERAL:-}" ]]; then
        IFS=: read -ra keep <<< "${GWENT_EPHEMERAL_KEEP:-}"
        for dir in "${keep[@]}"; do
            mounts+=(--bind "$dir" "$dir")
        done
    else
        # Practice games are recorded in data/human-games.
        mounts+=(--bind "$GWENT_PROJECT_ROOT/data/human-games" "$GWENT_PROJECT_ROOT/data/human-games")
    fi
    # In a Toolbox or Distrobox container the root of the host is mounted at
    # /run/host, so the real home folder stays readable there (also through
    # /run/host/sysroot on an ostree host). Hide the whole mount like /home.
    # /etc/hosts and /etc/resolv.conf link into it, so their binds go to the
    # first path of each chain inside it (bind-target.sh). The other links into
    # it (/etc/localtime, /etc/host.conf) dangle in the sandbox: UTC, defaults.
    # On a host with toolbox installed /run/host is a symlink to /, not a mount.
    source "$GWENT_PROJECT_ROOT/scripts/lib/bind-target.sh"
    host=''
    hide_host=()
    if [[ -d /run/host && ! -L /run/host ]]; then
        host=/run/host
        hide_host=(--tmpfs "$host")
    fi
    # On distros like Arch/Omarchy, /etc/nsswitch.conf puts `resolve` before `files`,
    # letting libnss_resolve bypass our bound /etc/hosts via the host systemd-resolved
    # socket and return public IPs inside the loopback-only namespace. Bind a copy with
    # `hosts: files dns` so every *.gog.com lookup resolves to 127.0.0.1.
    nss_mounts=()
    if [[ -r /etc/nsswitch.conf ]]; then
        sed "s/^hosts:.*/hosts: files dns/" /etc/nsswitch.conf > "$GWENT_PROJECT_ROOT/.runtime/nsswitch.conf"
        nss_mounts=(--ro-bind "$GWENT_PROJECT_ROOT/.runtime/nsswitch.conf" "$(bind_target /etc/nsswitch.conf "$host")")
    fi
    exec bwrap --ro-bind / / --dev-bind /dev /dev --tmpfs "$(readlink -f /home)" --tmpfs /opt --tmpfs /tmp \
      "${hide_host[@]}" \
      --ro-bind /tmp/.X11-unix /tmp/.X11-unix \
      --ro-bind "$(dirname "$client")" "$(dirname "$client")" \
      "${mounts[@]}" \
      --ro-bind "$GWENT_WINE_ROOT" /opt/gwent-wine \
      --ro-bind "$GWENT_PROJECT_ROOT/.runtime/hosts" "$(bind_target /etc/hosts "$host")" \
      --ro-bind "$GWENT_PROJECT_ROOT/.runtime/resolv.conf" "$(bind_target /etc/resolv.conf "$host")" \
      "${nss_mounts[@]}" \
      --unshare-pid --proc /proc --cap-add CAP_NET_BIND_SERVICE --die-with-parent \
      --setenv HOME "$GWENT_PROJECT_ROOT/.runtime/home" \
      --setenv WINEPREFIX "$GWENT_PROJECT_ROOT/.runtime/wine" \
      --setenv GWENT_WINE_ROOT /opt/gwent-wine \
      --setenv GWENT_SANDBOX bwrap \
      --chdir "$GWENT_PROJECT_ROOT" \
      "$GWENT_PROJECT_ROOT/.venv/bin/python" "$GWENT_SESSION_PROGRAM" "$@"
' bash "$@"
